using System.Text.RegularExpressions;
using AutoParser.Core.Validate;

namespace AutoParser.Core.Parsing;

public enum ValueType
{
    Text, MakeModel, Plate, Vin, Body, Integer, Year, Date, Sts, Pts, Person, Color, VehicleType, Category, Policy, Place, Power, Gearbox, Org, Drive, Stop,
}

/// <summary>Проверка и нормализация значения по типу поля. Factor — множитель уверенности (правки OCR снижают её).</summary>
public static partial class ValueTypes
{
    public readonly record struct Parsed(string Value, double Factor);

    /// <param name="ocr">Значение получено распознаванием: допускаем типовые искажения слов («Штоцикл» → «мотоцикл»).</param>
    public static Parsed? Parse(ValueType type, string raw, string? labelKey = null, bool ocr = false)
    {
        raw = TextNorm.TrimSeparators(TextNorm.CollapseSpaces(JunkRx().Replace(raw.Replace('№', ' ').Replace("N9", " "), " ")));
        if (raw.Length == 0) return null;
        switch (type)
        {
            case ValueType.Plate:
            {
                var p = PlateNormalizer.Normalize(raw) ?? PlateNormalizer.FindAll(raw).FirstOrDefault();
                return p is null ? null : new Parsed(p, Changed(raw, p) ? 0.9 : 1);
            }
            case ValueType.Vin:
            {
                var v = VinValidator.Normalize(raw) ?? VinValidator.FindAll(raw).FirstOrDefault()
                        ?? VinValidator.Normalize(raw.Replace(" ", ""));
                if (v is null) return null;
                return new Parsed(v, raw.Replace(" ", "").Equals(v, StringComparison.OrdinalIgnoreCase) ? 1 : 0.8);
            }
            case ValueType.Body:
            {
                if (IsAbsent(raw)) return new Parsed("отсутствует", 1);
                var v = VinValidator.Normalize(raw.Replace(" ", ""));
                if (v is not null) return new Parsed(v, 1);
                var alnum = new string(raw.Where(char.IsLetterOrDigit).ToArray());
                // 16–18 символов — это почти наверняка испорченный OCR VIN: лучше взять VIN.
                if (alnum.Length is >= 16 and <= 20) return null;
                return alnum.Length is >= 6 and <= 20 && alnum.Count(char.IsDigit) >= 4 ? new Parsed(alnum.ToUpperInvariant(), 0.7) : null;
            }
            case ValueType.Integer:
            {
                var n = NumberNormalizer.Integer(raw, 1, 7);
                if (n is null || !raw.TrimStart().Take(3).Any(char.IsDigit)) return null;
                return new Parsed(n, 1);
            }
            case ValueType.Year:
            {
                var m = YearRx().Match(TextNorm.FixDigits(raw));
                return m.Success && int.Parse(m.Value) <= DateTime.Today.Year + 1 ? new Parsed(m.Value, 1) : null;
            }
            case ValueType.Date:
            {
                var d = DateNormalizer.First(raw);
                return d is null ? null : new Parsed(DateNormalizer.Format(d.Value), 1);
            }
            case ValueType.Sts:
            {
                var s = StsNormalizer.Normalize(raw);
                return s is null ? null : new Parsed(s, 1);
            }
            case ValueType.Pts:
            {
                var s = PtsNormalizer.Normalize(raw);
                return s is null ? null : new Parsed(s, 1);
            }
            case ValueType.Person:
            {
                var words = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(w => w.Trim('.', ',', '-', '–', '"', '«', '»', '(', ')', ':', ';'))
                    .Where(w => w.Length > 0).ToList();
                // ФИО — от двух до шести слов (инициалы — одиночные буквы: «Бабухин Э.О.»); после них допустимы
                // только телефон, дата и т.п. — не больше двух «неименных» слов («Сериков Алексей Иванович, 79202015544»).
                int n = 0;
                while (n < words.Count && n < 6 && IsNameWord(words[n])) n++;
                var tail = words.Skip(n).ToList();
                if (n < 2 || tail.Count > 2 || tail.Any(IsNameWord)) return null;
                // Слова-обрывки метки («Владелец ТС → те. АКИНИНА…», «(полное наименование юридического лица…») — не имя.
                if (words.Take(n).Any(w => StopWords.Contains(w.ToLowerInvariant()) || OrgRx().IsMatch(w))) return null;
                string value;
                if (n == 3 && words[1].Length == 1 && words[2].Length == 1)
                    value = TextNorm.TitleCasePerson(words[0]) + " " + char.ToUpperInvariant(words[1][0]) + "." + char.ToUpperInvariant(words[2][0]) + ".";
                else
                    value = TextNorm.TitleCasePerson(string.Join(" ", words.Take(n)));
                return new Parsed(value, 1);
            }
            case ValueType.Color:
            {
                if (!raw.Any(IsCyr) || raw.Length > 80) return null;
                // Только слова цвета: «цвет черный прилагаемые к заключению» → «Черный».
                var phrase = ColorPhrase(raw);
                return phrase is null ? null : new Parsed(phrase, 1);
            }
            case ValueType.Org:
            {
                var org = OrgNormalizer.Normalize(raw);
                return org is null ? null : new Parsed(org, 1);
            }
            case ValueType.Drive:
            {
                var drive = TextNorm.Key(raw) switch
                {
                    var k when k.StartsWith("полн") => "Полный",
                    var k when k.StartsWith("передн") => "Передний",
                    var k when k.StartsWith("задн") => "Задний",
                    _ => null,
                };
                return drive is null ? null : new Parsed(drive, 1);
            }
            case ValueType.VehicleType:
            {
                var key = TextNorm.Key(raw);
                if (NotVehicleRx().IsMatch(key)) return null;
                var canonical = CanonVehicleType(key, ocr);
                if (canonical is null) return null;
                return new Parsed(canonical, 1);
            }
            case ValueType.Category:
            {
                var c = NormalizeCategory(raw);
                return c is null ? null : new Parsed(c, 1);
            }
            case ValueType.Policy:
            {
                var p = PolicyNormalizer.FindAll(raw).FirstOrDefault();
                return p is null ? null : new Parsed(p.ToString(), 1);
            }
            case ValueType.Power:
            {
                var p = PowerParser.Parse(raw) ?? PowerParser.ParseBare(raw, labelKey ?? "");
                return p is null ? null : new Parsed(p.ToString(), p.Computed ? 0.85 : 1);
            }
            case ValueType.Gearbox:
            {
                var g = GearboxDetector.Detect(raw);
                return g is null ? null : new Parsed(g, 1);
            }
            case ValueType.Place:
            {
                if (raw.Count(IsCyr) < 4 || raw.Length > 200 || IsAbsent(raw)) return null;
                // Хвост метки «(субъект Российской Федерации)» вместо значения.
                if (raw.StartsWith('(') || TextNorm.Key(raw).Contains("российской федерации") && raw.Length < 45) return null;
                if (NotPlaceRx().IsMatch(TextNorm.Key(raw))) return null;
                // Мусор OCR: нужны «настоящие» слова.
                var tokens = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var good = tokens.Count(w => w.Count(IsCyr) >= 3 && w.Count(IsCyr) >= w.Count(char.IsLetter) * 0.8);
                if (good < 1 || good < tokens.Length * 0.4) return null;
                if (tokens.Length > 20) return null;
                if (!AddressRx().IsMatch(raw) && RegionDirectory.Default.ByPlace(raw) is null) return null;
                return new Parsed(TrimDanglingRoad(raw), 1);
            }
            case ValueType.MakeModel:
            {
                if (raw.Count(char.IsLetter) < 2 || raw.Length > 80) return null;
                var key = TextNorm.Key(raw);
                if (NotMakeRx().IsMatch(key)) return null;
                // Значение из соседней колонки таблицы (ГРЗ, VIN, год) маркой не является.
                if (raw.Split(' ').Any(w => !IsModelToken(w))) return null;
                // Год через разделитель («Subaru Forester, 2011»); без него 4 цифры могут быть моделью («PEUGEOT 2008»).
                var v = Regex.Replace(raw, @"\s*[/,]\s*(19|20)\d{2}\s*$", "");
                return new Parsed(TextNorm.CollapseSpaces(v), 1);
            }
            case ValueType.Text:
                return raw.Count(char.IsLetterOrDigit) >= 2 ? new Parsed(raw, 1) : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Категория в виде кода: «Б/М1», «В / M1» → «B/М1» (как в шаблоне: латинская B, кириллическая М).
    /// Вся строка должна быть кодом: «(категория »С« - N2,N3) → все брэнды» — не категория.
    /// </summary>
    public static string? NormalizeCategory(string raw)
    {
        var s = TextNorm.ToCyrillicLookalikes(raw.ToUpperInvariant()).Replace(" ", "");
        // OCR путает «A/L3» с «АЛЗ»: цифры восстанавливаем только во второй попытке.
        var code = CategoryCode(s) ?? CategoryCode(TextNorm.FixDigits(s));
        return code;
    }

    private static string? CategoryCode(string s)
    {
        var m = CategoryRx().Match(s);
        if (!m.Success || m.Length != s.Length) return null;
        var cat = m.Groups[1].Value switch { "Б" or "В" => "B", "А" => "A", "С" => "C", "Д" => "D", "Е" => "E", var x => x };
        var sub = m.Groups[2].Success && m.Groups[2].Value.Length > 0 ? m.Groups[2].Value.Replace('M', 'М').Replace('Л', 'L') : null;
        return sub is null ? cat : $"{cat}/{sub}";
    }

    /// <summary>Категория по типу ТС, если в документах её нет: «Легковой …» → B/М1.</summary>
    public static string? CategoryFromType(string vehicleType)
    {
        var k = TextNorm.Key(vehicleType);
        if (k.StartsWith("легков")) return "B/М1";
        if (k.Contains("грузов")) return "C/N2";
        if (k.Contains("автобус")) return "D/М3";
        if (k.Contains("мотоцикл")) return "A/L3";
        return null;
    }

    private static bool IsNameWord(string w) => w.Length >= 1 && w.All(c => IsCyr(c) || c == '-');

    // Слово не может быть частью марки/модели: ГРЗ, VIN или другой длинный номер, служебное сокращение.
    private static readonly HashSet<string> NotModelTokens = ["тс", "вин", "грз", "дтп", "гос", "огрн", "инн"];

    private static bool IsModelToken(string w)
    {
        var alnum = new string(w.Where(char.IsLetterOrDigit).ToArray());
        if (alnum.Length == 0 || alnum.Length >= 12) return false;
        if (alnum.Length is 8 or 9 && PlateNormalizer.Normalize(w) is not null) return false;
        return !NotModelTokens.Contains(TextNorm.Key(w));
    }

    /// <summary>Цвет — цепочка слов-цветов, начинающаяся с первого такого слова («темно синий», «серо-серебристый»).</summary>
    private static string? ColorPhrase(string raw)
    {
        string[] tokens = ColorSplit().Split(raw);
        int start = -1;
        for (int i = 0; i < tokens.Length; i++)
        {
            if (ColorRx().IsMatch(tokens[i])) { start = i; break; }
        }
        if (start < 0) return null;
        var words = new List<string>();
        for (int i = start; i < tokens.Length && ColorRx().IsMatch(tokens[i]); i++) words.Add(tokens[i]);
        return TextNorm.Capitalize(string.Join(" ", words));
    }

    /// <summary>
    /// Тип ТС по ключевым словам: «легковой седан», «мотоцикл». Для OCR первый символ слова может быть искажён
    /// («Штоцикл», «пегковой») — такое слово заменяем каноническим.
    /// </summary>
    private static string? CanonVehicleType(string key, bool ocr)
    {
        var parts = key.Split(' ');
        var words = new string[parts.Length];
        bool head = false;
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (VehicleKeywords.Any(k => p.StartsWith(k))) { words[i] = p; head |= i == 0; continue; }
            var fuzzy = ocr && p.Length >= 6
                ? VehicleKeywords.FirstOrDefault(k => k.Length >= 6 && Math.Abs(p.Length - k.Length) <= 2 && TextNorm.Levenshtein(p, k) <= 2)
                : null;
            if (fuzzy is not null) { words[i] = fuzzy; head |= i == 0; }
            else words[i] = p;
        }
        return head ? TextNorm.Capitalize(string.Join(" ", words)) : null;
    }

    private static readonly string[] VehicleKeywords =
    [
        "мотоцикл", "мопед", "квадроцикл", "легков", "грузов", "автобус", "прицеп", "седельн", "фургон",
        "специальн", "внедорожник", "трактор", "седан", "универсал", "купе", "хэтчбек", "комби", "кабриолет",
        "лифтбек", "фастбек", "минивэн", "пикап", "прочее",
    ];

    /// <summary>
    /// «…шоссе Золотое кольцо, шоссе» → «…шоссе Золотое кольцо»: в конце висит тип дороги, который уже назван,
    /// а названия после него нет. «Писарева ул» (тип дороги встречается один раз) не трогаем.
    /// </summary>
    private static string TrimDanglingRoad(string raw)
    {
        var m = DanglingRoad().Match(raw);
        if (!m.Success) return raw;
        var road = m.Groups[1].Value;
        if (RoadWord(road).Matches(raw[..m.Index]).Count == 0) return raw;
        return TrimDanglingRoad(raw[..m.Index].TrimEnd(' ', ',', '-', '–', '.', ':'));
    }

    private static Regex RoadWord(string road) =>
        new($@"(^|[\s,.;:])({Regex.Escape(road)})([\s,.;:]+|$)", RegexOptions.IgnoreCase);

    public static bool IsAbsent(string s) => AbsentRx().IsMatch(TextNorm.Key(s));

    private static bool Changed(string raw, string norm) =>
        !new string(raw.Where(char.IsLetterOrDigit).ToArray()).Equals(norm, StringComparison.OrdinalIgnoreCase);

    private static bool IsCyr(char c) => c is >= 'А' and <= 'я' or 'Ё' or 'ё';

    private static readonly HashSet<string> StopWords =
        ["серия", "номер", "дата", "адрес", "область", "улица", "паспорт", "российской", "федерации", "субъект", "владелец", "собственник", "транспортного", "средства",
         "отсутствует", "дтп", "полис", "страхователь", "потерпевший", "лицо", "те", "тс",
         // подписи граф бланка, попавшие в значение
         "полное", "наименование", "юридического", "юридическое", "или", "фамилия", "имя", "отчество", "тип", "кузова", "результаты", "осмотра", "отражены"];

    [GeneratedRegex(@"^(дата|время|номер|серия|сведения|данные|информация|фио|подпись|вид|наименование)|заявлени|возмещени|водител|управлявш|обстоятельств")]
    private static partial Regex NotPlaceRx();

    [GeneratedRegex(@"^(компани|групп|страхов|банк|обществ|ооо$|ао$|пао$|сао$|ип$|филиал)", RegexOptions.IgnoreCase)]
    private static partial Regex OrgRx();

    [GeneratedRegex(@"(^|[\s,.(])(г|гор|город|ул|улица|обл|область|край|респ|республика|р-н|район|с|село|пос|п|пгт|д|деревня|км|трасса|шоссе|пр-т|проспект|пер|переулок|наб|бульвар|автодорога|мкр|а/д)([\s.,]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AddressRx();

    // Слова-цвета (без «металлик»/«перламутр» — это тип покрытия): сравнение с началом слова.
    [GeneratedRegex(@"^(бел|черн|сер|серебр|красн|син|голуб|зел[её]н|желт|жёлт|оранж|коричн|беж|фиолет|бордо|вишн|золот|бронз|графит|асфальт|хаки|розов|пурпур|сирен|темн|тёмн|светл|бирюз|песочн|слонов|кремов|охр|антрацит|шоколад|кашемир|кофейн|медн|оливк|изумруд|рубин|сапфир|топаз|опал|жемчужн)", RegexOptions.IgnoreCase)]
    private static partial Regex ColorRx();

    // Разделители слов, кроме дефиса («серо-серебристый» — одно слово).
    [GeneratedRegex(@"[^\w\-]+")]
    private static partial Regex ColorSplit();

    [GeneratedRegex(@"^гос|категори|государствен|регистрац|идентифик|год выпуска|тип тс|номер|наименован|серия|свидетельств|потерпевш|виновн|причинител|^тип|^класс")]
    private static partial Regex NotMakeRx();

    [GeneratedRegex(@"[•·■□☐☑✓►▪¤°®©™'`´^~]+")]
    private static partial Regex JunkRx();

    [GeneratedRegex(@"(?<!\d)(19[5-9]\d|20[0-4]\d)(?!\d)")]
    private static partial Regex YearRx();

    [GeneratedRegex(@"^([АВБСДЕ])(?:\s*[/,]?\s*([МMNLЛ]\d[G]?))?(?:\s*,\s*[АВБСДЕ]\d?)*[.,;]?$")]
    private static partial Regex CategoryRx();

    // Место ДТП: тип дороги в самом конце, если такой же уже встречался, и после него ничего нет.
    [GeneratedRegex(@"[,;]?\s+(шоссе|трасса|автодорога|а/д|ул|улица|проспект|пр-т|переулок|пер|набережная|мкр|км)\s*[.,;]?$", RegexOptions.IgnoreCase)]
    private static partial Regex DanglingRoad();

    [GeneratedRegex(@"легковые|/|мотоциклы|грузовые|автобусы")]
    private static partial Regex NotVehicleRx();

    [GeneratedRegex(@"^(отсутств|нет|не установлен|не указан|б н$|\-$)")]
    private static partial Regex AbsentRx();
}

/// <summary>Тип КПП по описанию комплектации: «5-ступ КПП», «АКПП», «Nexia 1.5i МТ 80 л.с.».</summary>
public static partial class GearboxDetector
{
    public static string? Detect(string text)
    {
        var s = TextNorm.ToCyrillicLookalikes(text.ToUpperInvariant());
        if (AutoRx().IsMatch(s)) return "АКПП";
        if (CvtRx().IsMatch(s)) return "Вариатор";
        if (RobotRx().IsMatch(s)) return "РКПП";
        if (ManualRx().IsMatch(s)) return "МКПП";
        // «1.5i МТ 80 л.с.» — короткие обозначения только рядом с описанием двигателя.
        if (EngineContextRx().IsMatch(s))
        {
            if (ShortAutoRx().IsMatch(s)) return "АКПП";
            if (ShortManualRx().IsMatch(s)) return "МКПП";
        }
        return null;
    }

    [GeneratedRegex(@"\bАКПП\b|АВТОМАТ\w*\.?\s*(КПП|КОРОБК|ТРАНСМИС)|\d-?СТУП\w*\.?\s*АКПП|STEPTRONIC|ТИПТРОНИК")]
    private static partial Regex AutoRx();

    [GeneratedRegex(@"ВАРИАТОР|\bСVТ\b|\bCVT\b")]
    private static partial Regex CvtRx();

    [GeneratedRegex(@"\bРКПП\b|РОБОТ\w*\s*(КПП|КОРОБК)|\bDSG\b")]
    private static partial Regex RobotRx();

    [GeneratedRegex(@"\bМКПП\b|МЕХАНИЧ\w*\.?\s*(КПП|КОРОБК|ТРАНСМИС)|\d-?СТУП\w*\.?\s*(МЕХ\w*\s*)?КПП")]
    private static partial Regex ManualRx();

    [GeneratedRegex(@"\d[.,]\d\s*[IТТDД]?\b|Л\.\s?С|СМ3|СМЗ")]
    private static partial Regex EngineContextRx();

    [GeneratedRegex(@"\bАТ\b")]
    private static partial Regex ShortAutoRx();

    [GeneratedRegex(@"\bМТ\b")]
    private static partial Regex ShortManualRx();
}

/// <summary>
/// Тип ЛКП в виде, принятом в заключениях: «Акриловая двухслойная», «Металлик двухслойный», «Перламутровый трехслойный».
/// Понимает сокращения Audatex: «2-СЛ АКРИЛОВ ОКРАСКА», «2-СЛОЙН МЕТАЛЛИК».
/// </summary>
public static partial class PaintTypeDetector
{
    public static string? Detect(string text)
    {
        if (!ContextRx().IsMatch(text)) return null;
        string? baseWord = null; bool feminine = false;
        if (AcrylRx().IsMatch(text)) { baseWord = "Акриловая"; feminine = true; }
        else if (PearlRx().IsMatch(text)) baseWord = "Перламутровый";
        else if (MetallicRx().IsMatch(text)) baseWord = "Металлик";
        else if (MattRx().IsMatch(text)) { baseWord = "Матовая"; feminine = true; }

        string? layers = null;
        if (TwoRx().IsMatch(text)) layers = "двухслойн";
        else if (ThreeRx().IsMatch(text)) layers = "трехслойн";
        else if (OneRx().IsMatch(text)) layers = "однослойн";

        if (baseWord is null && layers is null) return null;
        if (baseWord is null) return char.ToUpperInvariant(layers![0]) + layers[1..] + "ая";
        return layers is null ? baseWord : $"{baseWord} {layers}{(feminine ? "ая" : "ый")}";
    }

    [GeneratedRegex(@"слойн|\d\s*-?\s*х?\s*СЛ\b|акрил|металлик|перламутр|матов|ЛКП|окрас|краск|эмал", RegexOptions.IgnoreCase)]
    private static partial Regex ContextRx();

    [GeneratedRegex(@"акрил", RegexOptions.IgnoreCase)]
    private static partial Regex AcrylRx();

    [GeneratedRegex(@"перламутр", RegexOptions.IgnoreCase)]
    private static partial Regex PearlRx();

    [GeneratedRegex(@"металлик", RegexOptions.IgnoreCase)]
    private static partial Regex MetallicRx();

    [GeneratedRegex(@"\bматов", RegexOptions.IgnoreCase)]
    private static partial Regex MattRx();

    [GeneratedRegex(@"двух\s*-?\s*сл|(?<!\d)2\s*-?\s*х?\s*-?\s*сл", RegexOptions.IgnoreCase)]
    private static partial Regex TwoRx();

    [GeneratedRegex(@"тр[её]х\s*-?\s*сл|(?<!\d)3\s*-?\s*х?\s*-?\s*сл", RegexOptions.IgnoreCase)]
    private static partial Regex ThreeRx();

    [GeneratedRegex(@"одно\s*-?\s*сл|(?<!\d)1\s*-?\s*сл", RegexOptions.IgnoreCase)]
    private static partial Regex OneRx();
}
