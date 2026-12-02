using System.Text;
using System.Text.RegularExpressions;
using AutoParser.Core.Model;
using AutoParser.Core.Text;
using AutoParser.Core.Validate;

namespace AutoParser.Core.Parsing;

/// <summary>
/// Поиск значений регулярками по всему тексту с учётом контекста строки:
/// номер заявки ФУ, VIN, ГРЗ рядом с «г/н», полисы (потерпевшего / виновника), мощность, КПП, тип ЛКП,
/// «Серия – 9965 / Номер – 680398», дата и место ДТП из заявлений, страховщик, марка и модель ТС.
/// </summary>
public sealed partial class ContextRegexParser : IDocumentParser
{
    public const string ParserName = "Regex";
    public string Name => ParserName;

    /// <summary>Примечание кандидата «марка, модель», взятого из свободного текста перед упоминанием ГРЗ/VIN ТС.</summary>
    public const string DesignationNote = "Марка и модель названы рядом с ГРЗ/VIN";

    public bool CanParse(CaseDocument doc) => doc.Text is not null && DocumentTypes.IsFieldSource(doc.Type);

    public IEnumerable<FieldCandidate> Parse(CaseDocument doc, ParseContext ctx)
    {
        var list = new List<FieldCandidate>();
        var cutoff = LabelValueParser.Default.FindCulpritCutoff(doc.Text!);
        foreach (var page in doc.Text!.Pages)
        {
            var lines = page.Lines.OrderBy(l => l.Box.Y).ThenBy(l => l.Box.X).ToList();
            bool prevCulprit = false;
            // Графы бланка с отметками («АКПП» / «Робот» / «Вариатор» отдельными строками) — варианты, а не значение.
            bool gearboxLegend = GearboxOptionTypes(lines).Count >= 2;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                var t = line.Text;
                var prev = string.Join(" ", lines.Skip(Math.Max(0, i - 3)).Take(Math.Min(3, i)).Select(l => l.Text));
                var conf = LabelValueParser.BaseConfidence(page, line);
                bool culpritLine = CulpritRx().IsMatch(t);
                bool afterCutoff = cutoff is { } cut && (page.PageNumber > cut.Page || page.PageNumber == cut.Page && line.Box.Y >= cut.Y);
                // Строка о виновнике и следующая за ней (номер часто переносится): ГРЗ/VIN/полис оттуда — не потерпевшего.
                // Контекст предложения: «Виновный … г/н …, страховая компания …, полис ХХХ …» может занимать несколько строк.
                if (culpritLine) prevCulprit = true;
                bool culprit = prevCulprit || afterCutoff;
                if (t.TrimEnd().EndsWith('.') && !culpritLine) prevCulprit = false;
                else if (t.TrimEnd().EndsWith('.')) prevCulprit = false;

                void Add(FieldKey k, string v, double c, string? note = null) =>
                    list.Add(new FieldCandidate(k, v, Math.Round(c, 3),
                        new SourceRef(doc.FilePath, page.PageNumber, line.Box, page.Origin, t), doc.Type, Name, note));

                if (culprit)
                {
                    foreach (var plate in PlateNormalizer.FindAll(t).Distinct())
                        list.Add(new FieldCandidate(FieldKey.Plate, plate, conf, new SourceRef(doc.FilePath, page.PageNumber, line.Box, page.Origin, t), doc.Type, Name, "Виновник", true));
                    foreach (var vin in VinValidator.FindAll(t).Distinct())
                        list.Add(new FieldCandidate(FieldKey.Vin, vin, conf, new SourceRef(doc.FilePath, page.PageNumber, line.Box, page.Origin, t), doc.Type, Name, "Виновник", true));
                    foreach (var pol in PolicyNormalizer.FindAll(t))
                        list.Add(new FieldCandidate(FieldKey.VictimPolicy, pol.ToString(), conf, new SourceRef(doc.FilePath, page.PageNumber, line.Box, page.Origin, t), doc.Type, Name, "Виновник", true));
                }

                // Номер заявки ФУ: «№ У-26-130531/3020-005».
                foreach (Match m in ClaimRx().Matches(t))
                    Add(FieldKey.ClaimNumber, $"У-{m.Groups[1].Value}-{m.Groups[2].Value}/{m.Groups[3].Value}-{m.Groups[4].Value}",
                        doc.Type == DocumentType.FuLetter ? conf : conf * 0.6);

                // Финансовая организация (страховщик потерпевшего). Обрывки фразы («…и дата его заключения: ТТТ №…»)
                // отсекает проверка названия: должна быть организационно-правовая форма или кавычки.
                var fo = FinOrgRx().Match(t);
                if (fo.Success && OrgNormalizer.Normalize(fo.Groups[1].Value) is { } finOrg) Add(FieldKey.Insurer, finOrg, conf);
                var org = OrgLabelRx().Match(t);
                if (org.Success && OrgNormalizer.Normalize(org.Groups[2].Value) is { } orgName) Add(FieldKey.Insurer, orgName, conf);
                if (doc.Type == DocumentType.InsurerReport)
                {
                    var cust = CustomerRx().Match(t);
                    if (cust.Success && OrgNormalizer.Normalize(cust.Groups[1].Value) is { } customer) Add(FieldKey.Insurer, customer, conf * 0.9);
                }

                // VIN в любом месте (кроме строк о виновнике).
                if (!culprit)
                    foreach (var vin in VinValidator.FindAll(t).Distinct())
                        Add(FieldKey.Vin, vin, conf * (VinContextRx().IsMatch(t + " " + prev) ? 0.95 : 0.7));

                // ГРЗ рядом с «г/н», «госномер», «регистрационный знак».
                if (!culprit && PlateContextRx().IsMatch(t))
                    foreach (var plate in PlateNormalizer.FindAll(t).Distinct())
                        Add(FieldKey.Plate, plate, conf * 0.85);

                // Полисы ОСАГО.
                foreach (var p in PolicyNormalizer.FindAll(t))
                {
                    var around = prev + " " + t;
                    if (culprit) continue;
                    double k = VictimRx().IsMatch(around) ? 0.95
                        : PvuRx().IsMatch(t) ? 0.85
                        : doc.Type == DocumentType.Policy && page.PageNumber == 1 ? 0.8
                        : 0.45;
                    Add(FieldKey.VictimPolicy, p.ToString(), conf * k);
                }

                // Мощность. Пара чисел без единиц («78,7/107») — только под подписью мощности.
                var power = PowerParser.Parse(t);
                if (power is not null && (PowerContextRx().IsMatch(t) || PowerContextRx().IsMatch(prev)))
                    Add(FieldKey.Power, power.ToString(), conf * (power.Computed ? 0.75 : 0.9),
                        power.Computed ? "Пересчитано кВт↔л.с." : null);

                // КПП. Перечень вариантов в бланке («□ вариатор робот», «(АКПП, МКПП, …)») — не значение.
                var gear = GearboxDetector.Detect(t);
                if (gear is not null && !culprit && !GearboxListRx().IsMatch(t) && !(gearboxLegend && GearboxOptionTypes([line]).Count > 0))
                    Add(FieldKey.Gearbox, gear, conf * 0.8);

                // Привод: «Привод: Полный».
                var drive = DriveRx().Match(t);
                if (drive.Success && !culprit)
                    Add(FieldKey.Drive, char.ToUpperInvariant(drive.Groups[1].Value[0]) + drive.Groups[1].Value.ToLowerInvariant()[1..], conf * 0.8);

                // Тип ЛКП. Перечень видов покрытия в бланке («Акрил / Металлик / Перламутр») — не значение.
                var paint = PaintTypeDetector.Detect(t);
                if (paint is not null && !culprit && PaintBases(t) < 2) Add(FieldKey.PaintType, paint, conf * 0.8);

                // Тип ТС по типу кузова из акта осмотра: «Тип кузова: Универсал» → «Легковой универсал».
                var body = BodyTypeRx().Match(t);
                if (body.Success && !culprit)
                    Add(FieldKey.VehicleType, "Легковой " + body.Groups[1].Value.ToLowerInvariant(), conf * 0.7, "Из типа кузова");

                // «Серия - 9965» + «Номер - 680398» (РАНЭ-М), «серия: 9965 № 680398».
                var ser = SeriesRx().Match(t);
                if (ser.Success)
                {
                    var next = i + 1 < lines.Count ? lines[i + 1].Text : "";
                    var num = NumberRx().Match(t.Length > ser.Index + ser.Length ? t[(ser.Index + ser.Length)..] + " " + next : next);
                    if (num.Success && StsNormalizer.FromSeriesNumber(ser.Groups[1].Value, num.Groups[1].Value) is { } sts
                        && StsContextRx().IsMatch(prev + " " + t))
                        Add(FieldKey.Sts, sts, conf * 0.95);
                }
                if (StsContextRx().IsMatch(t) && !PassportRx().IsMatch(t))
                    foreach (var s in StsNormalizer.FindAll(t))
                        Add(FieldKey.Sts, s, conf * 0.85);

                // Номер бланка СТС печатается внизу лицевой стороны без подписи: «99 35 579314».
                if (doc.Type == DocumentType.Sts && StsOnlyRx().IsMatch(t))
                {
                    var onBlank = PlateNormalizer.FindAll(page.FullText).FirstOrDefault();
                    foreach (var s in StsNormalizer.FindAll(t).Distinct())
                        Add(FieldKey.Sts, s, conf * 0.9, BlankNote + (onBlank is null ? "" : BlankPlatePrefix + onBlank));
                }

                // Дата ДТП в тексте заявлений: «15» Июля 2026г., произошло ДТП…; «ДТП от 28.03.2024».
                if (AccidentRx().IsMatch(t))
                {
                    var d = DateNormalizer.First(t);
                    if (d is not null) Add(FieldKey.AccidentDate, DateNormalizer.Format(d.Value), conf * 0.75);
                }

                // Место ДТП: «произошло ДТП по адресу: …», «ДТП, произошедшего … по адресу».
                var place = PlaceRx().Match(t);
                if (place.Success && (AccidentRx().IsMatch(prev + " " + t) || PlaceContextRx().IsMatch(prev + " " + t))
                    && !InspectionRx().IsMatch(prev + " " + t)
                    && ValueTypes.Parse(ValueType.Place, place.Groups[1].Value) is { } placeValue)
                    Add(FieldKey.AccidentPlace, placeValue.Value, conf * 0.7);
            }

            AddDesignations(doc, page, lines, list);
        }
        return list;
    }

    /// <summary>Примечание кандидата СТС — номера бланка; далее через разделитель ГРЗ, напечатанный на том же бланке.</summary>
    public const string BlankNote = "Номер бланка СТС";
    public const string BlankPlatePrefix = " · ГРЗ на бланке: ";

    /// <summary>
    /// Типы КПП в строках из одного-двух слов («АКПП», «вариатор робот», «о мкпп»): графы бланка с отметками,
    /// а не значение. Отметка-квадрат, распознанная как одиночная буква, отбрасывается.
    /// </summary>
    private static HashSet<string> GearboxOptionTypes(IEnumerable<TextLine> lines) => lines
        .Select(l => TextNorm.Key(l.Text).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .Select(tokens => tokens.Length > 1 && tokens[0].Length <= 1 ? tokens.Skip(1).ToArray() : tokens)
        .Where(tokens => tokens.Length is 1 or 2)
        .Select(tokens => GearboxDetector.Detect(string.Join(" ", tokens)))
        .Where(g => g is not null)
        .Select(g => g!)
        .ToHashSet();

    /// <summary>Сколько разных базовых типов покрытия названо в строке (акрил, перламутр, металлик, матовый).</summary>
    private static int PaintBases(string text) => new[] { AcrylRx(), PearlRx(), MetallicRx(), MattRx() }.Count(rx => rx.IsMatch(text));

    [GeneratedRegex(@"акрил", RegexOptions.IgnoreCase)]
    private static partial Regex AcrylRx();

    [GeneratedRegex(@"перламутр", RegexOptions.IgnoreCase)]
    private static partial Regex PearlRx();

    [GeneratedRegex(@"металлик", RegexOptions.IgnoreCase)]
    private static partial Regex MetallicRx();

    [GeneratedRegex(@"\bматов", RegexOptions.IgnoreCase)]
    private static partial Regex MattRx();

    /// <summary>
    /// Марка и модель в свободном тексте — сразу перед ГРЗ или VIN ТС:
    /// «…мотоцикл BMW K1600GT (государственный регистрационный знак 2543МС31…», «ТС SUBARU FORESTER г.р.з. А282РХ69».
    /// Так обозначают ТС в заявлениях и документах о ДТП; сверка с ГРЗ/VIN потерпевшего — при слиянии.
    /// </summary>
    private static void AddDesignations(CaseDocument doc, PageText page, List<TextLine> lines, List<FieldCandidate> list)
    {
        var sb = new StringBuilder();
        var starts = new int[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            starts[i] = sb.Length;
            sb.Append(lines[i].Text);
        }
        var joined = sb.ToString();
        foreach (Match m in DesignationRx().Matches(joined))
        {
            // В цепочку могли попасть соседние колонки таблицы — год, ГРЗ, VIN. Такое обозначение не берём.
            var tokens = m.Groups["name"].Value.Split(' ');
            if (tokens.Any(t => !IsModelToken(t))) continue;
            if (ValueTypes.Parse(ValueType.MakeModel, m.Groups["name"].Value) is not { } name) continue;
            int li = 0;
            while (li + 1 < starts.Length && starts[li + 1] <= m.Index) li++;
            var snippet = joined[m.Index..Math.Min(joined.Length, m.Index + m.Length + 90)];
            list.Add(new FieldCandidate(FieldKey.MakeModel, name.Value, Math.Round(LabelValueParser.BaseConfidence(page, lines[li]) * 0.85, 3),
                new SourceRef(doc.FilePath, page.PageNumber, lines[li].Box, page.Origin, snippet), doc.Type, ParserName, DesignationNote));
        }
    }

    private static readonly HashSet<string> NotModelTokens = ["ТС", "А/М", "VIN", "ГРЗ", "ДТП", "ГОС", "ГОСУДАРСТВЕННЫЙ", "ОГРН", "ИНН"];

    /// <summary>Слово может быть частью обозначения ТС: не год, не номер (ГРЗ, VIN, полис), не служебное слово.</summary>
    private static bool IsModelToken(string token)
    {
        var alnum = new string(token.Where(char.IsLetterOrDigit).ToArray());
        if (alnum.Length == 0 || alnum.Length >= 12) return false;
        if (YearOnlyRx().IsMatch(token) || PlateNormalizer.Normalize(token) is not null && alnum.Length is 8 or 9) return false;
        // Номер страницы или строки в цепочке («… GT 17 …»): короткие целые числа — не часть модели («3.0» остаётся).
        if (alnum.Length <= 2 && alnum.All(char.IsDigit)) return false;
        return !NotModelTokens.Contains(TextNorm.Key(token).ToUpperInvariant()) && !NotModelTokens.Contains(token.Trim('.', ','));
    }

    [GeneratedRegex(@"^(19|20)\d{2}$")]
    private static partial Regex YearOnlyRx();

    [GeneratedRegex(@"[УY]-(\d{2})-(\d{6})/(\d{4})-(\d{3})")]
    private static partial Regex ClaimRx();

    [GeneratedRegex(@"финансовой организаци\w+\s+(.+?)(?:\s+в целях|,|$)", RegexOptions.IgnoreCase)]
    private static partial Regex FinOrgRx();

    // «Сведения о финансовой организации: ПАО СК "Росгосстрах";», «Наименование страховщика: …», «Страховщик потерпевшего: …».
    [GeneratedRegex(@"(?:сведения\s+о\s+|наименование\s+)?(?:(?:финансов\w*|страхов\w*)\s+организац\w*|страховщик\w*\s+потерпевш\w*)\s*:?\s*(.+?)(?:\s*[;.]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex OrgLabelRx();

    [GeneratedRegex(@"^Заказчик(?: экспертизы)?\s*[:\-–]\s*((?:АО|ПАО|САО|ООО|СПАО|НАО)\s*(?:СК\s*)?[«""“][^,]+?)(?:,|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CustomerRx();

    [GeneratedRegex(@"виновн|причинител|второго участника|виновник|вследствие нарушения|нарушени\w* (ПДД|Правил)", RegexOptions.IgnoreCase)]
    private static partial Regex CulpritRx();

    [GeneratedRegex(@"потерпевш|заявител|прямое возмещение|ПВУ", RegexOptions.IgnoreCase)]
    private static partial Regex VictimRx();

    [GeneratedRegex(@"прямо\w* возмещени\w* убытк", RegexOptions.IgnoreCase)]
    private static partial Regex PvuRx();

    [GeneratedRegex(@"VIN|ВИН|идентификац|кузов", RegexOptions.IgnoreCase)]
    private static partial Regex VinContextRx();

    [GeneratedRegex(@"г/н|г\.н\.|гос\.?\s*(номер|знак|рег)|регистрационн\w* (знак|номер)|ГРЗ|г\.р\.з", RegexOptions.IgnoreCase)]
    private static partial Regex PlateContextRx();

    // Единицы мощности или подпись поля — рядом должно быть, чтобы верить паре чисел без единиц.
    [GeneratedRegex(@"мощност|квт|kw|л\.?\s?с\b|hp", RegexOptions.IgnoreCase)]
    private static partial Regex PowerContextRx();

    // Перечень вариантов КПП: список в скобках или отметка-квадрат перед вариантом.
    [GeneratedRegex(@"\([^)]*\b(?:АКПП|МКПП|РКПП|ВАРИАТОР|CVT|РОБОТ)\b[^)]*[,/]|[□☐☑✓√■▪]")]
    private static partial Regex GearboxListRx();

    [GeneratedRegex(@"\bпривод\s*[:\-–]\s*(полный|передний|задний)", RegexOptions.IgnoreCase)]
    private static partial Regex DriveRx();

    [GeneratedRegex(@"тип\s+кузова\s*[:\-–]?\s*(седан|универсал|купе|хэтчбек|комби|кабриолет|лифтбек|фастбек|минивэн|внедорожник|пикап)", RegexOptions.IgnoreCase)]
    private static partial Regex BodyTypeRx();

    [GeneratedRegex(@"Серия\s*[-–:]?\s*(\d{2}\s?[0-9А-ЯA-Z]{2})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesRx();

    [GeneratedRegex(@"(?:Номер|№)\s*[-–:]?\s*(\d{6})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex NumberRx();

    [GeneratedRegex(@"свидетельств\w* о регистрац|СТС|св-во о рег", RegexOptions.IgnoreCase)]
    private static partial Regex StsContextRx();

    // Вся строка — только номер бланка: «99 35 579314», «99 23 № 183273».
    [GeneratedRegex(@"^\s*\d{2}\s\d{2}\s(?:№\s*)?\d{6}\s*[.,;]?$")]
    private static partial Regex StsOnlyRx();

    [GeneratedRegex(@"паспорт\w* (гражданина|серия)|водительск", RegexOptions.IgnoreCase)]
    private static partial Regex PassportRx();

    [GeneratedRegex(@"произошл\w* (ДТП|дорожно)|ДТП от|дорожно-транспортно\w+ происшестви\w+ от|в результате ДТП|дата ДТП", RegexOptions.IgnoreCase)]
    private static partial Regex AccidentRx();

    [GeneratedRegex(@"происшестви\w*,? имевш\w* место|имевш\w* место|место совершения|происшествие произошло", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceContextRx();

    [GeneratedRegex(@"осмотр", RegexOptions.IgnoreCase)]
    private static partial Regex InspectionRx();

    [GeneratedRegex(@"(?:(?:по\s*)?[„""]?адресу\s*:|по\s*[„""]?адресу|место ДТП|на участке)\s*[:\-–]?\s*(.{6,150})", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceRx();

    // Обозначение ТС — до шести слов с заглавной буквы или цифры (первое — только буква; «ТС», «VIN» и т.п. не считаются),
    // затем сразу ГРЗ или VIN. Регистр в словах обозначения не учитывается (Mitsubishi Outlander).
    [GeneratedRegex(@"(?<![А-ЯA-ZЁё0-9\-/])(?!(?:ТС|А/М|VIN|ВИН|ГРЗ|ДТП|ФИО|ГОС|ОГРН|ИНН)(?=[\s(,]))(?<name>[А-ЯЁA-Z][А-ЯЁа-яёA-Za-z0-9.\-/]*(?:\s+(?:[А-ЯЁA-Z0-9][А-ЯЁа-яёA-Za-z0-9.\-/]*|\([^)\s]{1,30}\))){0,5})\s*[(,]?\s*(?<![А-ЯЁA-Zа-яёa-z0-9])(?i:государственн\w*\s+регистрационн\w*\s+(?:знак|номер)\w*|гос\.?\s*(?:рег\.?\s*)?(?:номер|знак)\w*|г/н|г\.?\s*р\.?\s*з\.?|ГРЗ|рег\.?\s*(?:номер|знак)\w*|VIN)\b")]
    private static partial Regex DesignationRx();
}
