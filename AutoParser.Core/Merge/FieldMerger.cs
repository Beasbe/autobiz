using System.Text.RegularExpressions;
using AutoParser.Core.Model;
using AutoParser.Core.Parsing;
using AutoParser.Core.Text;
using AutoParser.Core.Validate;

namespace AutoParser.Core.Merge;

/// <summary>
/// Сводит кандидатов в итоговые значения: приоритеты источников, голосование, уверенность, конфликты,
/// затем вычисляемые поля (категория, регион, СТС/ПТС, ЛКП, полис со страховщиком).
/// </summary>
public static partial class FieldMerger
{
    /// <summary>Вес документа как источника поля (0..1).</summary>
    public static double Weight(DocumentType type, FieldKey key)
    {
        switch (key)
        {
            case FieldKey.ClaimNumber:
                return type == DocumentType.FuLetter ? 1 : 0.5;
            case FieldKey.VehicleType or FieldKey.Category or FieldKey.Power or FieldKey.Pts:
                if (type is DocumentType.Sts or DocumentType.PersonalDocs) return 1;
                break;
            case FieldKey.VictimPolicy:
                return type switch
                {
                    DocumentType.InsuranceAct => 1, DocumentType.Policy => 0.95, DocumentType.Payment => 0.8,
                    DocumentType.Application => 0.75, DocumentType.InsurerAnswer => 0.6, _ => 0.4,
                };
            case FieldKey.AccidentPlace:
                return type switch
                {
                    DocumentType.InsuranceAct or DocumentType.AccidentDocs => 1, DocumentType.Application => 0.8,
                    DocumentType.InspectionAct => 0.6, DocumentType.InsurerReport => 0.8, _ => 0.5,
                };
            case FieldKey.Insurer:
                return type == DocumentType.FuLetter ? 1 : 0.7;
        }
        return type switch
        {
            DocumentType.InsurerReport => 1,
            DocumentType.Sts => 0.9,
            DocumentType.InsuranceAct => 0.85,
            DocumentType.InspectionAct => 0.8,
            DocumentType.Policy => 0.8,
            DocumentType.ApplicantExpertise => 0.7,
            DocumentType.PersonalDocs => 0.7,
            DocumentType.FuLetter => 0.7,
            DocumentType.Application => 0.6,
            DocumentType.AccidentDocs => 0.6,
            DocumentType.InsurerAnswer => 0.55,
            DocumentType.Payment => 0.5,
            _ => 0.4,
        };
    }

    /// <summary>Ключ сравнения значений одного поля.</summary>
    public static string CompareKey(FieldKey key, string value) => key switch
    {
        FieldKey.VictimPolicy => new string(value.Where(char.IsDigit).ToArray()),
        FieldKey.Vin or FieldKey.BodyNumber or FieldKey.Plate or FieldKey.Sts or FieldKey.Mileage
            or FieldKey.Year or FieldKey.AccidentDate or FieldKey.ManufactureDate or FieldKey.ClaimNumber
            => new string(TextNorm.Key(value).Where(char.IsLetterOrDigit).ToArray()),
        FieldKey.MakeModel => string.Join(" ", TextNorm.Key(value).Split(' ').Take(2)),
        FieldKey.Owner => string.Join(" ", TextNorm.Key(value).Split(' ').Take(3)),
        FieldKey.AccidentPlace or FieldKey.Insurer => TextNorm.Key(value),
        _ => TextNorm.Key(value),
    };

    /// <param name="expertiseKind">Вид экспертизы (НТЭ / ИРУ): влияет на оформление составных полей.</param>
    public static Dictionary<FieldKey, FieldValue> Merge(IEnumerable<FieldCandidate> candidates, string expertiseKind = "НТЭ")
    {
        var all = candidates.ToList();
        // Значения, замеченные в контексте виновника (его ГРЗ, VIN, полис), — не данные потерпевшего.
        // Отбрасываем, если «виновных» упоминаний (по документам) не меньше, чем обычных.
        var culpritDocs = all.Where(c => c.IsCulprit).GroupBy(c => (c.Key, CompareKey(c.Key, c.Value)))
            .ToDictionary(g => g.Key, g => g.Select(c => c.Source.FilePath).Distinct().Count());
        var victimDocs = all.Where(c => !c.IsCulprit).GroupBy(c => (c.Key, CompareKey(c.Key, c.Value)))
            .ToDictionary(g => g.Key, g => g.Select(c => c.Source.FilePath).Distinct().Count());
        var culprit = culpritDocs.Where(kv => kv.Value >= victimDocs.GetValueOrDefault(kv.Key)).Select(kv => kv.Key).ToHashSet();
        var result = new Dictionary<FieldKey, FieldValue>();
        foreach (var byKey in all.Where(c => !c.IsCulprit).GroupBy(c => c.Key))
        {
            var list = byKey.Where(c => !culprit.Contains((c.Key, CompareKey(c.Key, c.Value)))).ToList();
            if (list.Count == 0) continue;
            result[byKey.Key] = MergeOne(byKey.Key, list);
        }
        foreach (var k in Enum.GetValues<FieldKey>())
            result.TryAdd(k, new FieldValue { Key = k });
        Derive(result, expertiseKind);
        return result;
    }

    private sealed class Group
    {
        public required string Key;
        public List<FieldCandidate> Items = [];
        public double Score;
        public int Docs;
        public FieldCandidate Best = null!;
    }

    private static FieldValue MergeOne(FieldKey key, List<FieldCandidate> cands)
    {
        var groups = new List<Group>();
        foreach (var c in cands.OrderByDescending(c => c.Confidence * Weight(c.DocumentType, key)))
        {
            var ck = CompareKey(key, c.Value);
            var g = groups.FirstOrDefault(g => Same(key, g.Key, ck));
            if (g is null) groups.Add(g = new Group { Key = ck });
            g.Items.Add(c);
        }

        foreach (var g in groups)
        {
            // Один документ голосует один раз (лучшим своим кандидатом).
            var perDoc = g.Items.GroupBy(i => i.Source.FilePath)
                .Select(d => d.Max(i => i.Confidence * Weight(i.DocumentType, key))).ToList();
            g.Docs = perDoc.Count;
            g.Score = 1 - perDoc.Aggregate(1.0, (acc, p) => acc * (1 - Math.Min(p, 0.97)));
            // Представитель группы: из текстового слоя, затем по уверенности.
            // Тип ТС, выведенный из типа кузова, уступает записанному в документе; полис с серией — полису без серии.
            var ranked = g.Items.AsEnumerable();
            if (key == FieldKey.VehicleType && g.Items.Any(i => !FromBody(i))) ranked = ranked.OrderByDescending(i => !FromBody(i));
            if (key == FieldKey.VictimPolicy) ranked = ranked.OrderByDescending(i => i.Value.Contains('№'));
            if (key == FieldKey.Owner) ranked = ranked.OrderByDescending(i => i.Value.Count(char.IsLetter));
            g.Best = ranked.OrderByDescending(i => i.Source.Origin == TextOrigin.TextLayer)
                .ThenByDescending(i => i.Confidence * Weight(i.DocumentType, key)).First();
        }

        var ordered = groups.OrderByDescending(g => g.Score).ToList();
        var best = ordered[0];
        // «Легковой» и «Легковой купе» — берём более подробное (среди того же происхождения: документ или тип кузова).
        if (key is FieldKey.VehicleType or FieldKey.Category)
            best.Best = best.Items.Where(i => FromBody(i) == FromBody(best.Best))
                .OrderByDescending(i => i.Value.Length).ThenByDescending(i => i.Confidence).First();
        var rival = ordered.Skip(1).FirstOrDefault();
        var fv = new FieldValue
        {
            Key = key,
            Value = best.Best.Value,
            Source = best.Best.Source,
            Candidates = cands.OrderByDescending(c => c.Confidence).ToList(),
            Confidence = Math.Round(Math.Min(best.Score, 0.99), 3),
        };

        // Одиночное OCR-значение против подтверждённого — не конфликт, а шум распознавания.
        // Расхождение существенно, когда за другим значением два и более документов — либо когда лучших тоже мало.
        bool bestHasText = best.Items.Any(i => i.Source.Origin == TextOrigin.TextLayer);
        bool rivalHasText = rival?.Items.Any(i => i.Source.Origin == TextOrigin.TextLayer && i.DocumentType != DocumentType.Unknown) == true;
        bool rivalWeighty = rival is not null
            && (rival.Docs >= 2 || (rival.Docs == 1 && best.Docs <= 2 && (best.Docs == 1 && !bestHasText || rivalHasText)));
        if (rival is not null && rivalWeighty && rival.Score >= best.Score * 0.6 && rival.Score > 0.35)
        {
            fv.Status = FieldStatus.Conflict;
            fv.Confidence = Math.Round(fv.Confidence * 0.7, 3);
            fv.Note = $"Расхождение: «{rival.Best.Value}» ({rival.Best.Source})";
        }
        else if (best.Docs >= 2 && fv.Confidence >= 0.8) fv.Status = FieldStatus.Ok;
        else if (fv.Confidence >= 0.9) fv.Status = FieldStatus.Ok;
        else
        {
            fv.Status = FieldStatus.Check;
            fv.Note = best.Docs == 1 ? "Найдено в одном источнике" : "Низкая уверенность";
        }
        // Единственный несогласный документ не меняет результат, но эксперт должен о нём знать.
        if (rival is not null && fv.Status != FieldStatus.Conflict && rival.Docs == 1 && rival.Score > 0.5)
            fv.Note = fv.Note is null ? $"В одном документе иначе: «{rival.Best.Value}» ({rival.Best.Source.FileName})" : $"{fv.Note}; в одном документе иначе: «{rival.Best.Value}»";
        if (best.Best.Note is not null) fv.Note = fv.Note is null ? best.Best.Note : $"{fv.Note}; {best.Best.Note}";
        return fv;
    }

    private static bool FromBody(FieldCandidate c) => c.Note == "Из типа кузова";

    private static bool Same(FieldKey key, string a, string b)
    {
        if (a == b) return true;
        // VIN/кузов из OCR СТС часто отличаются на 1–2 символа — считаем подтверждением.
        if (key is FieldKey.Vin or FieldKey.BodyNumber && a.Length == 17 && b.Length == 17)
            return VinValidator.Distance(a.ToUpperInvariant(), b.ToUpperInvariant()) <= 2;
        if (key is FieldKey.Category or FieldKey.VehicleType) return a.StartsWith(b) || b.StartsWith(a);
        // «Бабухин Э.О.» и «Бабухин Эдуард Олегович»: фамилия совпадает, остальные слова — с тех же букв, и хотя бы одно — инициал.
        if (key == FieldKey.Owner)
        {
            var ta = a.Split(' '); var tb = b.Split(' ');
            if (ta.Length >= 2 && ta.Length == tb.Length && ta[0] == tb[0]
                && Enumerable.Range(1, ta.Length - 1).All(i => ta[i][0] == tb[i][0] && (ta[i].Length == 1 || tb[i].Length == 1)))
                return true;
        }
        // Одно и то же место из двух документов с опечатками OCR: «Тульская область, Ленинский район» / «Т льская область, Ленинский айон».
        if (key == FieldKey.AccidentPlace && PlaceTokensMatch(a, b)) return true;
        // «DAEWOO NEXIA» и «CHEVROLET DAEWOO, Nexia II (N150)» — одна машина: общие слова марки/модели.
        if (key == FieldKey.MakeModel)
        {
            var wa = a.Split(' ').Where(w => w.Length >= 2).ToHashSet();
            if (b.Split(' ').Any(w => w.Length >= 2 && (wa.Contains(w) || wa.Any(x => x.StartsWith(w) || w.StartsWith(x))))) return true;
        }
        if (key == FieldKey.AccidentPlace && RegionDirectory.Default.ByPlace(a) is { } ra && RegionDirectory.Default.ByPlace(b) is { } rb)
            return ra == rb;
        if (key is FieldKey.MakeModel or FieldKey.Owner or FieldKey.Insurer or FieldKey.AccidentPlace)
            return a.StartsWith(b) || b.StartsWith(a) || TextNorm.Levenshtein(a, b) <= Math.Max(1, Math.Min(a.Length, b.Length) / 8);
        return false;
    }

    /// <summary>Вычисляемые и составные поля.</summary>
    private static void Derive(Dictionary<FieldKey, FieldValue> f, string expertiseKind)
    {
        FieldValue F(FieldKey k) => f[k];
        bool Has(FieldKey k) => F(k).Value.Length > 0;

        void SetDerived(FieldKey k, string value, string note, double conf, FieldStatus status = FieldStatus.Derived)
        {
            var v = F(k);
            v.Value = value; v.Note = note; v.Confidence = conf; v.Status = status;
            v.Source ??= SourceRef.Derived(note);
        }

        // Марка и модель из обозначения ТС перед его ГРЗ/VIN — так ТС записано в заявлении и документах о ДТП.
        // Сверяем по ГРЗ/VIN потерпевшего, чтобы не взять обозначение ТС виновника.
        var ids = new[] { F(FieldKey.Plate).Value, F(FieldKey.Vin).Value }.Where(x => x.Length > 0).Select(IdKey).ToList();
        var designations = F(FieldKey.MakeModel).Candidates
            .Where(c => c.Note == Parsing.ContextRegexParser.DesignationNote && c.Source.Snippet is { } sn && ids.Any(id => IdKey(sn).Contains(id)))
            .ToList();
        if (designations.Count > 0)
        {
            var mm = F(FieldKey.MakeModel);
            // Написание на латинице (как в СТС) предпочтительнее кириллической транслитерации («Дэу Нексиа»).
            bool Latin(string s) => s.Any(char.IsLetter) && !s.Any(c => c is >= 'А' and <= 'я' or 'Ё' or 'ё');
            if (!(Has(FieldKey.MakeModel) && Latin(mm.Value) && !Latin(designations[0].Value)))
            {
                // Чаще всего ТС так обозначено в нескольких документах; при равенстве — текстовый слой, затем вес типа документа.
                string Norm(FieldCandidate c) => Latin(c.Value) ? c.Value.ToUpperInvariant() : c.Value;
                // Различающиеся написания и опечатки OCR («BMW K1600GT», «BMW K 1600 GT») — один вариант: группируем по сходимости.
                var clusters = new List<List<FieldCandidate>>();
                foreach (var c in designations.OrderByDescending(c => c.Confidence * Weight(c.DocumentType, FieldKey.MakeModel)))
                {
                    var ck = CompareKey(FieldKey.MakeModel, c.Value);
                    var cluster = clusters.FirstOrDefault(g => Same(FieldKey.MakeModel, CompareKey(FieldKey.MakeModel, g[0].Value), ck));
                    if (cluster is null) clusters.Add([c]);
                    else cluster.Add(c);
                }
                var group = clusters.OrderByDescending(g => g.Select(c => c.Source.FilePath).Distinct().Count())
                    .ThenByDescending(g => g.Any(c => c.Source.Origin == TextOrigin.TextLayer))
                    .ThenByDescending(g => g.Max(c => Weight(c.DocumentType, FieldKey.MakeModel))).First();
                var chosen = group.OrderByDescending(c => c.Source.Origin == TextOrigin.TextLayer)
                    .ThenByDescending(c => c.Confidence * Weight(c.DocumentType, FieldKey.MakeModel)).First();
                var value = Norm(chosen);
                // Другой документ называет ТС подробнее, дописывая цифровую часть модели: «MITSUBISHI OUTLANDER» → «… 3.0».
                int baseWords = chosen.Value.Split(' ').Length;
                var extra = designations.Where(c => c.Value.Split(' ').Length > baseWords
                        && Same(FieldKey.MakeModel, CompareKey(FieldKey.MakeModel, value), CompareKey(FieldKey.MakeModel, c.Value)))
                    .Select(c => c.Value.Split(' ').Skip(baseWords).ToList())
                    .Where(tail => tail.All(t => char.IsDigit(t[0])))
                    .OrderByDescending(tail => tail.Count).FirstOrDefault();
                if (extra is not null) value += " " + string.Join(" ", extra);

                var perDoc = designations.GroupBy(c => c.Source.FilePath).Select(g => g.Max(c => c.Confidence * Weight(c.DocumentType, FieldKey.MakeModel))).ToList();
                double score = 1 - perDoc.Aggregate(1.0, (acc, p) => acc * (1 - Math.Min(p, 0.97)));
                mm.Value = value;
                mm.Source = chosen.Source;
                mm.Confidence = Math.Round(Math.Min(score, 0.97), 3);
                mm.Status = perDoc.Count >= 2 && score >= 0.8 ? FieldStatus.Ok : FieldStatus.Check;
                mm.Note = perDoc.Count >= 2 ? "По обозначению ТС в документах — рядом с его ГРЗ/VIN" : "По обозначению ТС в одном документе — рядом с его ГРЗ/VIN";
            }
        }

        // «Потерпевший (владелец ТС)» в заключении страховщика: потерпевший не всегда собственник.
        // Если собственник назван прямо («Собственник», «Владелец»), строки о потерпевшем не учитываются.
        var owner = F(FieldKey.Owner);
        if (owner.Candidates.Any(c => c.Note != Parsing.LabelValueParser.VictimRowNote))
        {
            var named = owner.Candidates.Where(c => c.Note != Parsing.LabelValueParser.VictimRowNote).ToList();
            if (named.Count != owner.Candidates.Count) f[FieldKey.Owner] = MergeOne(FieldKey.Owner, named);
        }

        bool motorcycle = TextNorm.Key(F(FieldKey.VehicleType).Value).Contains("мотоцикл") || F(FieldKey.Category).Value.StartsWith("A");

        // Год ↔ дата изготовления.
        if (!Has(FieldKey.Year) && Has(FieldKey.ManufactureDate) && F(FieldKey.ManufactureDate).Value.Length >= 4)
            SetDerived(FieldKey.Year, F(FieldKey.ManufactureDate).Value[^4..], "Из даты изготовления", F(FieldKey.ManufactureDate).Confidence);
        if (!Has(FieldKey.ManufactureDate) && Has(FieldKey.Year))
            SetDerived(FieldKey.ManufactureDate, F(FieldKey.Year).Value, "Нет в документах: указан год выпуска — проверить по ПТС/калькуляции", 0.4, FieldStatus.Check);

        // Категория из типа ТС.
        if (!Has(FieldKey.Category) && Has(FieldKey.VehicleType) && ValueTypes.CategoryFromType(F(FieldKey.VehicleType).Value) is { } cat)
            SetDerived(FieldKey.Category, cat, "Из типа ТС", F(FieldKey.VehicleType).Confidence * 0.95);
        else if (Has(FieldKey.Category) && F(FieldKey.Category).Value.Length == 1 && Has(FieldKey.VehicleType)
                 && ValueTypes.CategoryFromType(F(FieldKey.VehicleType).Value) is { } full && full.StartsWith(F(FieldKey.Category).Value))
            F(FieldKey.Category).Value = full;

        // Тип ТС из категории: категория A — мотоцикл (в документах поле «тип ТС» часто пустое).
        if (!Has(FieldKey.VehicleType) && F(FieldKey.Category).Value.StartsWith("A"))
            SetDerived(FieldKey.VehicleType, "Мотоцикл", "Из категории ТС (A)", F(FieldKey.Category).Confidence * 0.9);

        // Мотоцикл: КПП в документах обычно не указана, коробка механическая.
        if (!Has(FieldKey.Gearbox) && motorcycle)
            SetDerived(FieldKey.Gearbox, "МКПП", "Мотоцикл: в документах не указана, принята механическая — проверить", 0.5, FieldStatus.Check);

        // Рама: у мотоцикла кузова нет, «Кузов № / Рама №» — номер рамы, совпадающий с VIN.
        var frame = F(FieldKey.Frame).Value.Length == 17 ? F(FieldKey.Frame).Value : motorcycle && Has(FieldKey.Vin) ? F(FieldKey.Vin).Value : "";
        if (frame.Length == 17 && (!Has(FieldKey.BodyNumber) || ValueTypes.IsAbsent(F(FieldKey.BodyNumber).Value)))
            SetDerived(FieldKey.BodyNumber, frame,
                F(FieldKey.Frame).Value.Length == 17 ? "Кузова нет: указан номер рамы" : "Мотоцикл: кузова нет, номер рамы совпадает с VIN — проверить по СТС",
                (F(FieldKey.Frame).Value.Length == 17 ? F(FieldKey.Frame).Confidence : F(FieldKey.Vin).Confidence) * 0.9, FieldStatus.Check);

        // Номер кузова из OCR, отличающийся от VIN парой символов, — это тот же VIN, распознанный с ошибками.
        if (Has(FieldKey.BodyNumber) && Has(FieldKey.Vin) && F(FieldKey.BodyNumber).Value != F(FieldKey.Vin).Value
            && F(FieldKey.BodyNumber).Value.Length is >= 15 and <= 18
            && TextNorm.Levenshtein(F(FieldKey.BodyNumber).Value, F(FieldKey.Vin).Value) <= 5
            && F(FieldKey.BodyNumber).Confidence < F(FieldKey.Vin).Confidence)
        {
            var ocrBody = F(FieldKey.BodyNumber).Value;
            SetDerived(FieldKey.BodyNumber, F(FieldKey.Vin).Value, $"Номер кузова в OCR («{ocrBody}») совпадает с VIN с точностью до ошибок распознавания",
                F(FieldKey.Vin).Confidence * 0.8, FieldStatus.Check);
        }

        // Кузов = VIN, если номер кузова не указан отдельно.
        if (!Has(FieldKey.BodyNumber) && Has(FieldKey.Vin))
            SetDerived(FieldKey.BodyNumber, F(FieldKey.Vin).Value, "Номер кузова не найден: совпадает с VIN — проверить", F(FieldKey.Vin).Confidence * 0.6, FieldStatus.Check);

        // Тип и цвет ЛКП.
        if (Has(FieldKey.Color) || Has(FieldKey.PaintType))
        {
            var color = F(FieldKey.Color).Value;
            var type = F(FieldKey.PaintType).Value;
            // Металлик — двухслойное покрытие: в заключении его так и записывают.
            if (TextNorm.Key(type).Contains("металлик"))
                type = "Двухслойный металлик";
            var paint = F(FieldKey.Paint);
            if (!Has(FieldKey.Paint))
            {
                paint.Value = type.Length > 0 && color.Length > 0 ? $"{color} / {type}" : color.Length > 0 ? color : type;
                paint.Confidence = Math.Min(F(FieldKey.Color).Confidence > 0 ? F(FieldKey.Color).Confidence : 1, type.Length > 0 ? F(FieldKey.PaintType).Confidence : 0.6);
                paint.Source = F(FieldKey.Color).Source ?? F(FieldKey.PaintType).Source;
                paint.Status = type.Length > 0 && color.Length > 0 ? FieldStatus.Derived : FieldStatus.Check;
                paint.Note = type.Length == 0 ? "Тип покрытия не найден — ручной ввод" : color.Length == 0 ? "Цвет не найден" : "Цвет + тип покрытия";
                paint.Candidates.AddRange(F(FieldKey.Color).Candidates.Concat(F(FieldKey.PaintType).Candidates));
            }
        }

        // В заявке два бланка СТС (старый и новый): берём тот, на котором напечатан текущий ГРЗ.
        var stsField = F(FieldKey.Sts);
        if (Has(FieldKey.Plate) && stsField.Candidates.Any(c => c.Note?.Contains(Parsing.ContextRegexParser.BlankPlatePrefix) == true))
        {
            var current = IdKey(F(FieldKey.Plate).Value);
            // ГРЗ на фото бланка распознан с ошибкой («2543НС31» вместо «2543МС31») — допускаем одну замену.
            var keep = stsField.Candidates.Where(c => BlankPlate(c) is not { } onBlank
                                                   || onBlank == current || TextNorm.Levenshtein(onBlank, current) <= 1).ToList();
            if (keep.Count > 0 && keep.Count != stsField.Candidates.Count) f[FieldKey.Sts] = MergeOne(FieldKey.Sts, keep);
        }

        // СТС/ПТС. В заключениях НТЭ указывают только СТС (ПТС — прочерк), в шаблоне ИРУ — оба.
        if (Has(FieldKey.Sts) || Has(FieldKey.Pts))
        {
            var sts = F(FieldKey.Sts);
            var pts = F(FieldKey.Pts);
            var v = F(FieldKey.StsPts);
            if (sts.Value.Length > 0)
            {
                v.Value = Has(FieldKey.Pts) && expertiseKind == "ИРУ" ? $"{sts.Value} / {pts.Value}" : sts.Value;
                v.Confidence = sts.Confidence;
                v.Status = sts.Status;
                v.Source = sts.Source;
                v.Note = sts.Note;
                if (Has(FieldKey.Pts) && expertiseKind != "ИРУ") v.Note = v.Note is null ? $"ПТС: {pts.Value}" : $"{v.Note}; ПТС: {pts.Value}";
            }
            else
            {
                v.Value = pts.Value;
                v.Confidence = pts.Confidence * 0.8;
                v.Status = FieldStatus.Check;
                v.Source = pts.Source;
                v.Note = "СТС не найден — указан ПТС";
            }
            v.Candidates.AddRange(sts.Candidates.Concat(pts.Candidates));
        }

        // Дата ДТП в формате шаблона: «28.03.2024 г.».
        if (Has(FieldKey.AccidentDate) && !F(FieldKey.AccidentDate).Value.EndsWith("г."))
            F(FieldKey.AccidentDate).Value += " г.";

        // Место ДТП → «г. Нижний Новгород», региональный рынок по справочнику субъектов.
        var regions = RegionDirectory.Default;
        if (Has(FieldKey.AccidentPlace))
        {
            var place = F(FieldKey.AccidentPlace);
            var city = regions.FindCity(place.Value);
            var region = regions.ByPlace(place.Value);
            if (city is not null && CityOnlyRx().IsMatch(place.Value)) place.Value = $"г. {city}";
            if (region is not null && !Has(FieldKey.RegionalMarket))
                SetDerived(FieldKey.RegionalMarket, region.Name, "По месту ДТП (справочник субъектов РФ)", Math.Min(0.95, place.Confidence));
        }
        if (!Has(FieldKey.RegionalMarket) && Has(FieldKey.Plate) && regions.ByPlate(F(FieldKey.Plate).Value) is { } byPlate)
            SetDerived(FieldKey.RegionalMarket, byPlate.Name, $"По коду региона ГРЗ ({PlateNormalizer.RegionCode(F(FieldKey.Plate).Value)}) — место ДТП не найдено, проверить", 0.5, FieldStatus.Check);

        // Полис потерпевшего + страховщик.
        var pol = F(FieldKey.VictimPolicy);
        if (pol.Value.Length > 0)
        {
            if (Has(FieldKey.Insurer) && !pol.Value.Contains('«')) pol.Value = $"{pol.Value} {F(FieldKey.Insurer).Value}";
        }
        else
        {
            pol.Value = "Не предоставлено";
            pol.Status = FieldStatus.Missing;
            pol.Note = "Полис не найден в документах";
        }

        // Номер кузова «отсутствует» при раме и т.п. — оставляем как есть.
        foreach (var k in FieldInfo.ReportFields)
            if (F(k).Value.Length == 0) { F(k).Status = FieldStatus.Missing; F(k).Note ??= "Не найдено — ручной ввод"; }
    }

    // Место уровня населённого пункта без улицы: «г. Н. Новгород», «Нижний Новгород».
    [GeneratedRegex(@"^\s*(г\.?\s*|город\s+)?[А-ЯЁ][\w\.\-\s]{2,30}$")]
    private static partial Regex CityOnlyRx();

    /// <summary>ГРЗ или VIN для поиска в тексте: только буквы и цифры, двойники приведены к кириллице.</summary>
    private static string IdKey(string s) => new(TextNorm.Key(s).Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Все значимые слова (от четырёх букв, без «Россия») более короткой записи места находятся в более длинной.</summary>
    private static bool PlaceTokensMatch(string a, string b)
    {
        var shortTokens = (a.Length <= b.Length ? a : b).Split(' ').Where(t => t.Length >= 4 && t != "россия").ToList();
        var longTokens = (a.Length <= b.Length ? b : a).Split(' ');
        return shortTokens.Count >= 2 && shortTokens.All(s => longTokens.Any(l => l == s
                   || TextNorm.Levenshtein(l, s) <= (s.Length >= 7 ? 2 : 1)));
    }

    private static string? BlankPlate(FieldCandidate c)
    {
        var i = c.Note?.IndexOf(Parsing.ContextRegexParser.BlankPlatePrefix, StringComparison.Ordinal) ?? -1;
        return i < 0 ? null : IdKey(c.Note![(i + Parsing.ContextRegexParser.BlankPlatePrefix.Length)..]);
    }
}
