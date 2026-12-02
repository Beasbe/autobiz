using System.Text.Json;
using System.Text.RegularExpressions;
using AutoParser.Core.Validate;

namespace AutoParser.Core.Parsing;

/// <summary>
/// Разворачивает сокращённые названия Audatex в нормальные:
/// «НАКЛ Н ЗЕРКАЛО НАР Л» → «Накладка нижняя зеркала наружного левого», «ДВЕРЬ П Л» → «Дверь передняя левая».
/// Правило: первое существительное — в именительном падеже, следующие — в родительном; признаки положения
/// (передний, левый…) относятся к предыдущему существительному, прочие признаки — к следующему, если оно есть.
/// </summary>
public sealed partial class AudatexNames
{
    /// <param name="Central">У детали нет стороны (бампер, капот): «Л/ПР» после неё относятся к главному слову.</param>
    private sealed record Noun(string Nom, string Gen, char Gender, bool Central = false);
    private sealed record Config(Dictionary<string, string> Phrases, Dictionary<string, string[]> Nouns,
        Dictionary<string, string> Adjectives, Dictionary<string, string> Fixed, string[] Skip);

    private static readonly Lazy<AudatexNames> _default = new(() => new AudatexNames(LabelValueParser.ReadEmbedded("audatex.json")));
    public static AudatexNames Default => _default.Value;

    private readonly List<KeyValuePair<string, string>> _phrases;
    private readonly Dictionary<string, Noun> _nouns;
    private readonly Dictionary<string, string> _adjectives;
    private readonly Dictionary<string, string> _fixed;
    private readonly HashSet<string> _skip;

    public AudatexNames(string json)
    {
        var c = JsonSerializer.Deserialize<Config>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        _phrases = c.Phrases.OrderByDescending(p => p.Key.Length).ToList();
        _nouns = c.Nouns.ToDictionary(kv => kv.Key, kv => new Noun(kv.Value[0], kv.Value[1], kv.Value[2][0], kv.Value.Length > 3 && kv.Value[3] == "c"));
        _adjectives = c.Adjectives;
        _fixed = c.Fixed;
        _skip = [.. c.Skip];
    }

    public bool IsSkipWord(string word) => _skip.Contains(word.ToUpperInvariant());

    /// <summary>В названии есть известная деталь (отсекает мусор OCR и служебные строки).</summary>
    public bool HasKnownNoun(string audatex)
    {
        var s = " " + Normalize(audatex) + " ";
        foreach (var (from, to) in _phrases) s = s.Replace(" " + from.Replace('Ё', 'Е') + " ", " " + to + " ");
        return s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(_nouns.ContainsKey);
    }

    private static string Normalize(string s)
    {
        s = TextNorm.CollapseSpaces(Regex.Replace(s.ToUpperInvariant().Replace('Ё', 'Е'), @"[^\w\-\s]", " "));
        // Частые ошибки OCR: «ЬОКОВАЯ» → «БОКОВАЯ», слитные «ПЛ» → «П Л».
        s = Regex.Replace(s, @"\bЬ", "Б");
        s = Regex.Replace(s, @"\b(П|З)(Л|ПР)\b", "$1 $2");
        return s;
    }

    public string Expand(string audatex)
    {
        var s = " " + Normalize(audatex) + " ";
        foreach (var (from, to) in _phrases)
            s = s.Replace(" " + from.Replace('Ё', 'Е') + " ", " " + to + " ");

        var tokens = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int firstNoun = Array.FindIndex(tokens, _nouns.ContainsKey);
        var parts = new List<string>();
        for (int i = 0; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            if (_fixed.TryGetValue(tok, out var fixedText)) { parts.Add(fixedText); continue; }
            if (_nouns.TryGetValue(tok, out var noun))
            {
                parts.Add(i == firstNoun ? noun.Nom : noun.Gen);
                continue;
            }
            if (_adjectives.TryGetValue(tok, out var adj))
            {
                // «ДВЕРЬ П П» — повтор признака (обычно ошибка OCR), второй не пишем.
                if (i > 0 && _adjectives.TryGetValue(tokens[i - 1], out var previous) && previous == adj) continue;
                // Положение (передний, левый…) пишется после своей детали; прочие признаки — перед своей:
                // «КРОНШТ Л БАМПЕР П» → кронштейн левый, бампера переднего; «НАКЛ Н НАР ЗЕРК ПР» → накладка нижняя, зеркала наружного правого.
                var owner = IsPosition(adj) ? PrevNoun(tokens, i) ?? NextNoun(tokens, i) : NextNoun(tokens, i) ?? PrevNoun(tokens, i);
                if (owner is null) { parts.Add(adj); continue; }
                // Сторона (левый/правый) у «центральной» детали относится к главному слову: «Молдинг бампера левый».
                bool side = adj is "левый" or "правый";
                if (side && owner.Value.Noun.Central && firstNoun >= 0 && owner.Value.Index != firstNoun)
                    parts.Add(Decline(adj, _nouns[tokens[firstNoun]].Gender, false));
                else
                    parts.Add(Decline(adj, owner.Value.Noun.Gender, owner.Value.Index != firstNoun));
                continue;
            }
            if (tok.Any(char.IsDigit) || tok.Length == 1) continue; // артикулы, «К3», одиночные неизвестные буквы
            parts.Add(tok.ToLowerInvariant());
        }
        var text = string.Join(" ", parts);
        return text.Length == 0 ? audatex : char.ToUpperInvariant(text[0]) + text[1..];
    }

    // Признаки положения детали: в Audatex идут после существительного.
    private static readonly HashSet<string> PositionAdjectives =
        ["передний", "задний", "левый", "правый", "нижний", "верхний", "средний", "центральный", "внутренний"];

    private bool IsPosition(string adj) => PositionAdjectives.Contains(adj);

    private (int Index, Noun Noun)? PrevNoun(string[] tokens, int from)
    {
        for (int j = from - 1; j >= 0; j--)
            if (_nouns.TryGetValue(tokens[j], out var noun)) return (j, noun);
        return null;
    }

    /// <summary>Существительное после признака — пока не встретился признак положения (за ним детали уже нет).</summary>
    private (int Index, Noun Noun)? NextNoun(string[] tokens, int from)
    {
        for (int j = from + 1; j < tokens.Length && j <= from + 2; j++)
        {
            if (_nouns.TryGetValue(tokens[j], out var noun)) return (j, noun);
            if (_adjectives.TryGetValue(tokens[j], out var next) && IsPosition(next)) return null;
        }
        return null;
    }

    /// <summary>Склонение прилагательного (полная форма м.р. им.п.) по роду и падежу.</summary>
    internal static string Decline(string adj, char gender, bool genitive)
    {
        bool soft = adj.EndsWith("ний");
        bool stressed = adj.EndsWith("ой");
        var stem = adj[..^2];
        if (soft)
            return (gender, genitive) switch
            {
                ('f', false) => stem + "яя", ('n', false) => stem + "ее", ('m', false) => adj,
                ('f', true) => stem + "ей", (_, true) => stem + "его",
                _ => adj,
            };
        return (gender, genitive) switch
        {
            ('f', false) => stem + "ая", ('n', false) => stem + "ое", ('m', false) => stressed ? adj : adj,
            ('f', true) => stem + "ой", (_, true) => stem + "ого",
            _ => adj,
        };
    }
}
