using System.Globalization;
using System.Text.RegularExpressions;
using AutoParser.Core.Model;
using AutoParser.Core.Validate;
using ClosedXML.Excel;

namespace AutoParser.Core.Export;

/// <summary>Поиск книги расчёта («Расчет 2.4.7 …xlsx») в папке заявки.</summary>
public static class CalcWorkbookLocator
{
    /// <summary>Книга расчёта рыночной стоимости в папке заявки: «Расчет …xlsx» (не наши выгрузки).</summary>
    public static string? Find(string caseFolder)
    {
        if (!Directory.Exists(caseFolder)) return null;
        return Directory.EnumerateFiles(caseFolder, "*.xlsx", SearchOption.AllDirectories)
            .Where(p => !Path.GetRelativePath(caseFolder, p).StartsWith("AutoParser" + Path.DirectorySeparatorChar)
                        && Path.GetFileName(p).StartsWith("расчет", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Length)
            .FirstOrDefault();
    }
}

/// <summary>
/// Заполняет книгу расчёта рыночной стоимости («Расчет 2.4.7 без мощности …xlsx»):
/// лист «Расчет легковое ТС» либо «Расчет мотоцикл» (по типу ТС) — только ячейки ручного ввода,
/// остальное в книге считают формулы. Заполненная книга сохраняется рядом с отчётом.
/// </summary>
public static partial class CalcWorkbookFiller
{
    public const string CarSheet = "Расчет легковое ТС";
    public const string MotoSheet = "Расчет мотоцикл";

    public static string Fill(string workbookPath, CaseReport report, string outDir, DateTime? expertiseDate = null)
    {
        Directory.CreateDirectory(outDir);
        var output = Path.Combine(outDir, ReportNaming.BaseName(report) + "_расчет.xlsx");
        File.Copy(workbookPath, output, overwrite: true);

        using var wb = new XLWorkbook(output);
        bool moto = IsMotorcycle(report);
        var ws = wb.Worksheets.FirstOrDefault(w => w.Name == (moto ? MotoSheet : CarSheet))
                 ?? throw new InvalidOperationException($"В книге нет листа «{(moto ? MotoSheet : CarSheet)}»");
        string V(FieldKey k) => report.Get(k);

        // Общие ячейки обоих листов.
        ws.Cell("C3").Value = Origin(V(FieldKey.MakeModel));           // страна происхождения
        PutDate(ws, "C4", expertiseDate ?? DateTime.Today);            // дата проведения экспертизы
        PutDate(ws, "C5", ManufactureDate(report));                    // дата изготовления (выпуска) ТС
        PutDate(ws, "C6", ParseDate(V(FieldKey.AccidentDate)));        // дата ДТП

        if (moto)
        {
            ws.Cell("C8").Value = "Мотоцикл свыше 350 см3";            // вид мототехники (объём двигателя в документах не указан)
            ws.Cell("C11").Value = V(FieldKey.MakeModel);              // наименование ТС
            PutInt(ws, "C15", V(FieldKey.Mileage));                    // пробег, км
            PutInt(ws, "C16", V(FieldKey.Year));                       // год выпуска
            // Годные остатки: те же даты предложения и изготовления.
            PutDate(ws, "C52", ParseDate(V(FieldKey.AccidentDate)));
            PutDate(ws, "C53", ManufactureDate(report));
        }
        else
        {
            ws.Cell("C8").Value = BodyKind(V(FieldKey.VehicleType));   // тип кузова (список листа «Техлист»)
            ws.Cell("C13").Value = V(FieldKey.MakeModel);              // наименование ТС
            ws.Cell("C18").Value = GearboxKind(V(FieldKey.Gearbox));   // коробка передач (тип двигателя не извлекается)
            ws.Cell("C19").Value = DriveKind(V(FieldKey.Drive));       // привод
            PutInt(ws, "C20", V(FieldKey.Mileage));                    // пробег, км
            PutInt(ws, "C21", V(FieldKey.Year));                       // год выпуска
        }
        wb.Save();
        return output;
    }

    /// <summary>Мотоцикл: категория A или тип ТС «мотоцикл».</summary>
    public static bool IsMotorcycle(CaseReport report) =>
        TextNorm.Key(report.Get(FieldKey.VehicleType)).Contains("мотоцикл")
        || report.Get(FieldKey.Category).StartsWith("A");

    // «Иностранный», пока марка не кириллическая (ЛАДА, ВАЗ, УАЗ, ГАЗ…).
    private static string Origin(string makeModel) =>
        makeModel.Any(c => c is >= 'А' and <= 'я' or 'Ё' or 'ё') ? "Отечественный" : "Иностранный";

    // Тип кузова из списка листа «Техлист»: Типовой | Джип | Пикап | Минивэн | Купе | Кабриолет.
    private static string BodyKind(string vehicleType)
    {
        var t = TextNorm.Key(vehicleType);
        if (t.Contains("кабриолет") || t.Contains("ландо")) return "Кабриолет";
        if (t.Contains("купе")) return "Купе";
        if (t.Contains("пикап")) return "Пикап";
        if (t.Contains("минивэн") || t.Contains("микроавтоб") || t.Contains("фургон")) return "Минивэн";
        if (t.Contains("внедорожник") || t.Contains("джип") || t.Contains("кроссовер") || t.Contains("проходимост")) return "Джип";
        return "Типовой";
    }

    // Коробка передач из списка: Автоматическая | Механическая | Роботизированная | Вариатор.
    private static string GearboxKind(string gearbox)
    {
        var g = TextNorm.Key(gearbox);
        if (g.Contains("вариатор") || g.Contains("cvt")) return "Вариатор";
        if (g.Contains("робот") || g.Contains("ркпп")) return "Роботизированная";
        if (g.Contains("акпп") || g.Contains("автомат")) return "Автоматическая";
        if (g.Contains("мкпп") || g.Contains("механ")) return "Механическая";
        return gearbox; // как есть — эксперт поправит
    }

    // Привод из списка: Передний | Задний | Полный.
    private static string DriveKind(string drive) => TextNorm.Key(drive) switch
    {
        var d when d.Contains("передн") => "Передний",
        var d when d.Contains("задн") => "Задний",
        var d when d.Contains("полн") => "Полный",
        _ => drive,
    };

    private static void PutDate(IXLWorksheet ws, string address, DateTime? date)
    {
        if (date is { } d) ws.Cell(address).Value = d;
    }

    private static void PutInt(IXLWorksheet ws, string address, string raw)
    {
        if (int.TryParse(new string(raw.Where(char.IsDigit).ToArray()), out var n)) ws.Cell(address).Value = n;
    }

    /// <summary>«14.06.2026 г.» → дата; «2018» → null (это год, не дата).</summary>
    private static DateTime? ParseDate(string raw)
    {
        var m = DateRx().Match(raw);
        if (!m.Success) return null;
        return DateTime.TryParseExact(m.Groups[1].Value, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    /// <summary>Дата изготовления: точная дата либо 1 января известного года.</summary>
    private static DateTime? ManufactureDate(CaseReport report)
    {
        var exact = ParseDate(report.Get(FieldKey.ManufactureDate));
        if (exact is not null) return exact;
        return int.TryParse(new string(report.Get(FieldKey.Year).Where(char.IsDigit).ToArray()), out var y) && y is >= 1900 and <= 2100
            ? new DateTime(y, 1, 1)
            : null;
    }

    [GeneratedRegex(@"(\d{2}\.\d{2}\.\d{4})")]
    private static partial Regex DateRx();
}
