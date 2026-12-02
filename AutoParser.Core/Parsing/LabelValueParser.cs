using System.Text.Json;
using System.Text.RegularExpressions;
using AutoParser.Core.Model;
using AutoParser.Core.Text;
using AutoParser.Core.Validate;

namespace AutoParser.Core.Parsing;

/// <summary>
/// Универсальный разбор «метка – значение» по словарю синонимов (Config/labels.json).
/// Значение ищется: в той же строке после метки → правее на той же высоте (колонка таблицы) → в строке ниже.
/// Работает и с текстовым слоем, и с OCR, потому что опирается на координаты, а не на порядок строк.
/// </summary>
public sealed partial class LabelValueParser : IDocumentParser
{
    public sealed record LabelDef(string Key, ValueType Type, string Label, string LabelKey, int WordCount);

    private sealed record FieldConfig(string Key, string Type, string[] Labels);
    private sealed record Config(FieldConfig[] Fields, string[] CulpritMarkers);

    private readonly List<LabelDef> _labels;
    private readonly List<string> _culpritMarkers;

    public string Name => "LabelValue";

    private static readonly Lazy<LabelValueParser> _default = new(() => new LabelValueParser());
    public static LabelValueParser Default => _default.Value;

    public LabelValueParser(string? configJson = null)
    {
        configJson ??= ReadEmbedded("labels.json");
        var cfg = JsonSerializer.Deserialize<Config>(configJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        _labels = cfg.Fields
            .SelectMany(f => f.Labels.Select(l =>
            {
                var key = TextNorm.Key(l);
                return new LabelDef(f.Key, Enum.Parse<ValueType>(f.Type), l, key, key.Split(' ').Length);
            }))
            .OrderByDescending(l => l.LabelKey.Length)
            .ToList();
        _culpritMarkers = cfg.CulpritMarkers.Select(TextNorm.Key).ToList();
    }

    internal static string ReadEmbedded(string name)
    {
        using var s = typeof(LabelValueParser).Assembly.GetManifestResourceStream($"AutoParser.Core.Config.{name}")
            ?? throw new InvalidOperationException($"{name} не найден");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    public bool CanParse(CaseDocument doc) => doc.Text is not null && DocumentTypes.IsFieldSource(doc.Type);

    public IEnumerable<FieldCandidate> Parse(CaseDocument doc, ParseContext ctx)
    {
        var text = doc.Text!;
        var cutoff = FindCulpritCutoff(text);
        foreach (var page in text.Pages)
        {
            if (cutoff is { } c && page.PageNumber > c.Page) yield break;
            var lines = page.Lines;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (cutoff is { } cc && page.PageNumber == cc.Page && line.Box.Y >= cc.Y) continue;

                var match = MatchLabel(line, page.Origin == TextOrigin.Ocr);
                if (match is null || match.Value.Def.Type == ValueType.Stop) continue;
                var (def, wordsUsed, fuzzy) = match.Value;
                if (!Enum.TryParse<FieldKey>(def.Key, out var key)) continue;
                // Графа «Привод» бланка осмотра: варианты «Передний | Задний | Полный» — отдельные строки
                // рядом с меткой, отметка (квадрат) текстом не видна. Значение берём только из строки «Привод: Полный».
                if (def.Type == ValueType.Drive && DriveOptionLines(page) >= 2) continue;

                // Метка перенесена на следующую строку («Место ДТП (субъект Российской» / «Федерации)»):
                // значение выровнено по середине обеих строк.
                var labelLines = new List<TextLine> { line };
                var usedKey = TextNorm.Key(string.Join(" ", line.Words.Take(wordsUsed).Select(w => w.Text)));
                if (def.LabelKey.Length > usedKey.Length && def.LabelKey.StartsWith(usedKey + " "))
                {
                    var restKey = def.LabelKey[(usedKey.Length + 1)..];
                    labelLines.AddRange(ContinuationLines(page, line, restKey));
                }
                var labelBox = BBox.Union(labelLines.Select(l => l.Box));

                foreach (var (raw, valueBox, how) in ValueCandidates(page, labelLines, labelBox, wordsUsed))
                {
                    var box = valueBox;
                    var parsed = ValueTypes.Parse(def.Type, raw, TextNorm.Key(line.Text), page.Origin == TextOrigin.Ocr);
                    if (parsed is null) continue;

                    var value = parsed.Value.Value;
                    // Многострочные значения: «РЕЗНИКОВА ГАЛИНА» / «НИКОЛАЕВНА».
                    if (def.Type is ValueType.Person or ValueType.Place && how != Position.SameLine)
                        value = AppendContinuation(page, box, def.Type, value, out box);

                    var conf = BaseConfidence(page, line) * parsed.Value.Factor * (fuzzy ? 0.9 : 1) * (how == Position.Below ? 0.92 : 1);
                    yield return new FieldCandidate(key, value, Math.Round(conf, 3),
                        new SourceRef(doc.FilePath, page.PageNumber, BBox.Union([labelBox, box]), page.Origin, $"{line.Text} → {raw}"),
                        doc.Type, Name, CandidateNote(def, fuzzy));
                    break;
                }
            }
        }
    }

    /// <summary>Примечание кандидата из строки «Потерпевший (владелец ТС)»: потерпевший не всегда собственник.</summary>
    public const string VictimRowNote = "Строка «Потерпевший (владелец ТС)»: потерпевший не всегда собственник";

    private static string? CandidateNote(LabelDef def, bool fuzzy) =>
        def.LabelKey == "потерпевший владелец тс" ? VictimRowNote : fuzzy ? $"Метка «{def.Label}» найдена нечётко" : null;

    private static IEnumerable<TextLine> ContinuationLines(PageText page, TextLine label, string restKey)
    {
        var h = Math.Max(label.Box.Height, 1);
        return page.Lines.Where(l => l != label
                                     && l.Box.Y > label.Box.CenterY && l.Box.Y < label.Box.Bottom + h * 1.6
                                     && l.Box.X < label.Box.Right && l.Box.Right > label.Box.X - h
                                     && (restKey == TextNorm.Key(l.Text) || restKey.EndsWith(" " + TextNorm.Key(l.Text))));
    }

    private enum Position { SameLine, Right, Below }

    /// <summary>Возможные места значения в порядке приоритета.</summary>
    private IEnumerable<(string Raw, BBox Box, Position How)> ValueCandidates(PageText page, List<TextLine> labelLines, BBox labelBox, int wordsUsed)
    {
        var rest = labelLines[0].Words.Skip(wordsUsed).ToList();
        if (rest.Count > 0)
        {
            var restLine = TextLine.FromWords(rest);
            yield return (restLine.Text, restLine.Box, Position.SameLine);
        }

        var h = Math.Max(labelBox.Height / labelLines.Count, 1);
        // Правее на той же высоте (колонка значений таблицы): сначала все колонки вместе
        // («Марка / модель / год выпуска | Subaru | Forester | 2011» → «Subaru Forester»), затем первую.
        var right = page.Lines
            .Where(l => !labelLines.Contains(l) && l.Box.X >= labelBox.Right - h * 0.5
                        && Math.Abs(l.Box.CenterY - labelBox.CenterY) < Math.Max(h, l.Box.Height) * 0.6 * labelLines.Count
                        && !IsLabelLike(l, page.Origin == TextOrigin.Ocr))
            .OrderBy(l => l.Box.X)
            .ToList();
        if (right.Count > 0)
        {
            var labelKey = TextNorm.Key(string.Join(" ", labelLines.Select(l => l.Text)));
            // В той же строке — отдельная колонка года: в марку она не входит.
            bool yearColumn = labelKey.Contains("год") && right.Count > 1 && YearOnly().IsMatch(right[^1].Text);
            var joined = yearColumn ? right.SkipLast(1).ToList() : right;
            if (joined.Count > 1)
                yield return (string.Join(" ", joined.Select(r => r.Text)), BBox.Union(joined.Select(r => r.Box)), Position.Right);
            yield return (right[0].Text, right[0].Box, Position.Right);
        }

        // Ниже метки (значение под подписью поля).
        var below = page.Lines
            .Where(l => !labelLines.Contains(l) && l.Box.Y > labelBox.CenterY && l.Box.Y < labelBox.Bottom + h * 2.2
                        && l.Box.X < labelBox.Right && l.Box.Right > labelBox.X - h)
            .OrderBy(l => l.Box.Y)
            .FirstOrDefault();
        if (below is not null && !IsLabelLike(below, page.Origin == TextOrigin.Ocr))
            yield return (below.Text, below.Box, Position.Below);
    }

    private string AppendContinuation(PageText page, BBox valueBox, ValueType type, string value, out BBox box)
    {
        box = valueBox;
        var h = Math.Max(valueBox.Height, 1);
        for (int guard = 0; guard < 2; guard++)
        {
            var current = box;
            var next = page.Lines
                .Where(l => l.Box.Y > current.Bottom - h * 0.3 && l.Box.Y < current.Bottom + h * 1.4
                            && Math.Abs(l.Box.X - current.X) < h * 1.5)
                .OrderBy(l => l.Box.Y).FirstOrDefault();
            if (next is null || MatchLabel(next, page.Origin == TextOrigin.Ocr) is not null) break;
            // Слева от продолжения не должно быть новой метки (новая строка таблицы).
            bool newRow = page.Lines.Any(l => l.Box.Right < next.Box.X && Math.Abs(l.Box.CenterY - next.Box.CenterY) < h * 0.6);
            if (newRow) break;
            var joined = value + " " + next.Text;
            var parsed = ValueTypes.Parse(type, joined);
            if (parsed is null) break;
            value = parsed.Value.Value;
            box = BBox.Union([box, next.Box]);
        }
        return value;
    }

    /// <summary>Строка — метка или её начало («Государственный регистрационный» без «знак»).</summary>
    public bool IsLabelLike(TextLine line, bool ocr)
    {
        if (MatchLabel(line, ocr) is not null) return true;
        var k = TextNorm.Key(line.Text);
        return k.Length >= 10 && _labels.Any(l => l.LabelKey.StartsWith(k));
    }

    /// <summary>Сопоставляет начало строки с меткой. Для OCR допускаются опечатки (расстояние Левенштейна).</summary>
    public (LabelDef Def, int WordsUsed, bool Fuzzy)? MatchLabel(TextLine line, bool ocr)
    {
        var words = line.Words;
        if (words.Count == 0) return null;
        // Нумерация «4.1.», маркеры списков.
        int skip = 0;
        while (skip < words.Count && TextNorm.Key(words[skip].Text) is var k && (k.Length == 0 || k.All(char.IsDigit) && words[skip].Text.Contains('.')))
            skip++;

        var prefixKeys = new string[Math.Min(words.Count - skip, 12) + 1];
        for (int n = 1; n < prefixKeys.Length; n++)
            prefixKeys[n] = TextNorm.Key(string.Join(" ", words.Skip(skip).Take(n).Select(w => w.Text)));

        (LabelDef, int, bool)? best = null;
        // Метка перенесена на следующую строку («Место ДТП (субъект Российской» / «Федерации)»): строка —
        // начало более длинной метки. Берём, только если все её продолжения ведут к одному полю
        // (иначе «Дата» нельзя решить: ДТП, изготовление, осмотр…).
        LabelDef? LongerSameField()
        {
            var whole = TextNorm.Key(string.Join(" ", words.Skip(skip).Select(w => w.Text)));
            if (whole.Length < 8 || words.Skip(skip).Count() > 12) return null;
            var tails = _labels.Where(l => l.LabelKey.Length > whole.Length && l.LabelKey.StartsWith(whole + " ")).ToList();
            return tails.Count > 0 && tails.All(l => l.Key == tails[0].Key) ? tails[0] : null;
        }

        foreach (var def in _labels)
        {
            for (int n = Math.Max(1, def.WordCount - 1); n <= Math.Min(def.WordCount + 1, prefixKeys.Length - 1); n++)
            {
                var pk = prefixKeys[n];
                if (pk == def.LabelKey)
                {
                    // Короткая метка и строка-начало длинной того же поля («Место ДТП» vs «Место ДТП (субъект
                    // Российской Федерации)»): длинная точнее — значение выровнено по обеим её строкам.
                    var longer = LongerSameField();
                    if (longer is not null && longer.Key == def.Key && longer.LabelKey.Length > def.LabelKey.Length)
                        return (longer, words.Count, false);
                    return (def, skip + n, false);
                }
                if (!ocr || def.LabelKey.Length < 5) continue;
                var tol = Math.Max(1, def.LabelKey.Length / 7);
                if (Math.Abs(pk.Length - def.LabelKey.Length) <= tol && TextNorm.Levenshtein(pk, def.LabelKey) <= tol)
                    best ??= (def, skip + n, true);
            }
        }
        if (best is not null) return best;
        return LongerSameField() is { } tailDef ? (tailDef, words.Count, false) : null;
    }

    [GeneratedRegex(@"^(19|20)\d{2}$")]
    private static partial Regex YearOnly();

    /// <summary>Сколько разных вариантов привода («Передний», «Задний», «Полный») — отдельные строки-слова на странице.</summary>
    private static int DriveOptionLines(PageText page) => page.Lines
        .Select(l => TextNorm.Key(l.Text))
        .Where(t => t is "передний" or "задний" or "полный" or "передн" or "задн" or "полн")
        .Distinct().Count();

    /// <summary>Начало раздела о виновнике / втором участнике: ниже него поля потерпевшего не ищем.</summary>
    public (int Page, double Y)? FindCulpritCutoff(DocumentText text)
    {
        foreach (var p in text.Pages)
            foreach (var l in p.Lines)
            {
                var k = TextNorm.Key(l.Text);
                if (_culpritMarkers.Any(m => k.StartsWith(m) || (m.Length > 15 && k.Contains(m))))
                    return (p.PageNumber, l.Box.Y);
            }
        return null;
    }

    internal static double BaseConfidence(PageText page, TextLine line) =>
        page.Origin == TextOrigin.Ocr ? Math.Clamp(0.45 + 0.35 * line.Confidence, 0.3, 0.8) : 0.95;
}
