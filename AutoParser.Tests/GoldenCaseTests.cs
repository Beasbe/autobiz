using AutoParser.Core.Export;
using AutoParser.Core.Model;
using AutoParser.Core.Pipeline;
using DocumentFormat.OpenXml.Packaging;
using Xunit.Abstractions;

namespace AutoParser.Tests;

/// <summary>
/// «Золотые» тесты: полный прогон папки заявки и сравнение с эталоном.
/// Эталон по 10878 взят из готового заключения эксперта (У-26-130531_3020-005_Михайлова Т.В._НТЭ.docx).
/// Первый прогон медленный (OCR), дальше результаты берутся из кэша.
/// </summary>
public class GoldenCaseTests(ITestOutputHelper output)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, CaseReport> Cache = [];

    private async Task<CaseReport> ProcessAsync(string caseStart)
    {
        await Gate.WaitAsync();
        try
        {
            if (!Cache.TryGetValue(caseStart, out var report))
                Cache[caseStart] = report = await new CaseProcessor(TestData.Service).ProcessAsync(TestData.Case(caseStart));
            foreach (var k in FieldInfo.ReportFields)
                output.WriteLine($"{report[k].Title}: {report[k].Value} [{report[k].Status} {report[k].Confidence:P0}] {report[k].Source}");
            return report;
        }
        finally { Gate.Release(); }
    }

    [DataFact]
    public async Task Case10878_BmwZ4_MatchesExpertReport()
    {
        var r = await ProcessAsync("Заявка№10878");
        Assert.Equal("У-26-130531/3020-005", r.Get(FieldKey.ClaimNumber));
        Assert.StartsWith("BMW Z4", r.Get(FieldKey.MakeModel));
        Assert.Equal("Н222ОУ152", r.Get(FieldKey.Plate));
        Assert.Equal("WBAHF31020WX16362", r.Get(FieldKey.Vin));
        Assert.Equal("42157", r.Get(FieldKey.Mileage));
        Assert.Equal("Легковой купе", r.Get(FieldKey.VehicleType));
        Assert.Equal("B/М1", r.Get(FieldKey.Category));
        Assert.Equal("2021", r.Get(FieldKey.Year));
        Assert.Equal("WBAHF31020WX16362", r.Get(FieldKey.BodyNumber));
        Assert.Equal("190/258,3", r.Get(FieldKey.Power));
        Assert.Equal("АКПП", r.Get(FieldKey.Gearbox));
        Assert.Equal("Белый / Акриловая двухслойная", r.Get(FieldKey.Paint));
        Assert.StartsWith("99 65 № 680398", r.Get(FieldKey.StsPts));
        Assert.Equal("Михайлова Татьяна Владимировна", r.Get(FieldKey.Owner));
        Assert.Equal("28.03.2024 г.", r.Get(FieldKey.AccidentDate));
        Assert.Equal("г. Нижний Новгород", r.Get(FieldKey.AccidentPlace));
        Assert.Equal("Нижегородская область", r.Get(FieldKey.RegionalMarket));
        Assert.Equal("ХХХ №0390237711 АО «ГСК «Югория»", r.Get(FieldKey.VictimPolicy));

        // Калькуляция: замена накладки зеркала, окраска крыла (в Audatex — «боковая стенка»).
        Assert.Contains(r.Damages, d => d.Element.StartsWith("Накладка нижняя зеркала") && d.Conclusion == "Замена");
        Assert.Contains(r.Damages, d => d.Element == "Крыло переднее левое" && d.Conclusion.Contains("окраска", StringComparison.OrdinalIgnoreCase));
    }

    [DataFact]
    public async Task Case27742_DaewooNexia()
    {
        var r = await ProcessAsync("Заявка№27742");
        Assert.Equal("У-26-154015/3020-004", r.Get(FieldKey.ClaimNumber));
        Assert.Equal("DAEWOO NEXIA", r.Get(FieldKey.MakeModel));
        Assert.Equal("Е410ТУ36", r.Get(FieldKey.Plate));
        Assert.Equal("XWB3L32EDBA265960", r.Get(FieldKey.Vin));
        Assert.Equal("221049", r.Get(FieldKey.Mileage));
        Assert.Equal("Легковой седан", r.Get(FieldKey.VehicleType));
        Assert.Equal("B/М1", r.Get(FieldKey.Category));
        Assert.Equal("2011", r.Get(FieldKey.Year));
        Assert.Equal("XWB3L32EDBA265960", r.Get(FieldKey.BodyNumber));
        Assert.Equal("58,8/80", r.Get(FieldKey.Power));
        Assert.Equal("МКПП", r.Get(FieldKey.Gearbox));
        Assert.StartsWith("Черный", r.Get(FieldKey.Paint));
        Assert.StartsWith("99 62 № 435851", r.Get(FieldKey.StsPts));
        Assert.Equal("Резникова Галина Николаевна", r.Get(FieldKey.Owner));
        Assert.Equal("15.07.2026 г.", r.Get(FieldKey.AccidentDate));
        Assert.Equal("Воронежская область", r.Get(FieldKey.RegionalMarket));
        Assert.Equal("ХХХ №0622257614 АО «МАКС»", r.Get(FieldKey.VictimPolicy));

        // Дубликаты «(1)» не обрабатываются повторно.
        Assert.All(r.Documents.Where(d => d.FileName.Contains("(1)")), d => Assert.NotNull(d.DuplicateOf));
        // Перечень повреждений из акта осмотра «МАКС» (подшит внутрь «док.pdf»).
        Assert.Contains(r.Damages, d => d.Element == "Капот");
        Assert.Contains(r.Damages, d => d.Element == "Крыло переднее левое");
    }

    /// <summary>Мотоцикл BMW K1600GT: ГРЗ мото-формата, рама=VIN, категория A/L3, КПП по умолчанию.</summary>
    [DataFact]
    public async Task Case10805_Motorcycle()
    {
        var r = await ProcessAsync("Заявка№10805");
        Assert.Equal("У-26-122490/3020-004", r.Get(FieldKey.ClaimNumber));
        Assert.StartsWith("BMW K 1600", r.Get(FieldKey.MakeModel));
        Assert.Equal("2543МС31", r.Get(FieldKey.Plate));
        Assert.Equal("WB10F0103JZ505067", r.Get(FieldKey.Vin));
        Assert.Equal("36324", r.Get(FieldKey.Mileage));
        Assert.Equal("Мотоцикл", r.Get(FieldKey.VehicleType));
        Assert.Equal("A/L3", r.Get(FieldKey.Category));
        Assert.Equal("2018", r.Get(FieldKey.Year));
        Assert.Equal("WB10F0103JZ505067", r.Get(FieldKey.BodyNumber));
        Assert.Equal("78,7/107", r.Get(FieldKey.Power));
        Assert.Equal("МКПП", r.Get(FieldKey.Gearbox));
        Assert.StartsWith("Черный", r.Get(FieldKey.Paint));
        Assert.Equal("Сериков Алексей Иванович", r.Get(FieldKey.Owner));
        Assert.Equal("14.06.2026 г.", r.Get(FieldKey.AccidentDate));
        Assert.Equal("Тульская область", r.Get(FieldKey.RegionalMarket));
        Assert.StartsWith("ТТТ №7098771932", r.Get(FieldKey.VictimPolicy));
    }

    /// <summary>Subaru Forester: марка по обозначению ТС, двухстрочная метка «Место ДТП (субъект РФ)».</summary>
    [DataFact]
    public async Task Case10858_SubaruForester()
    {
        var r = await ProcessAsync("Заявка№10858");
        Assert.Equal("У-26-129431/3020-004", r.Get(FieldKey.ClaimNumber));
        Assert.Equal("SUBARU FORESTER", r.Get(FieldKey.MakeModel));
        Assert.Equal("А282РХ69", r.Get(FieldKey.Plate));
        Assert.Equal("JF1SHJLW4CG272904", r.Get(FieldKey.Vin));
        Assert.Equal("Легковой", r.Get(FieldKey.VehicleType));
        Assert.Equal("B/М1", r.Get(FieldKey.Category));
        Assert.Equal("2011", r.Get(FieldKey.Year));
        Assert.Equal("110,3/150", r.Get(FieldKey.Power));
        Assert.StartsWith("Серебристый", r.Get(FieldKey.Paint));
        Assert.StartsWith("69 23 № 047697", r.Get(FieldKey.StsPts));
        Assert.Equal("Бабухин Эдуард Олегович", r.Get(FieldKey.Owner));
        Assert.Equal("21.01.2026 г.", r.Get(FieldKey.AccidentDate));
        Assert.Equal("Тверская обл, Калининский р-н", r.Get(FieldKey.AccidentPlace));
        Assert.Equal("Тверская область", r.Get(FieldKey.RegionalMarket));
        Assert.Equal("ХХХ №0526077748 ООО СК «СБЕРБАНК СТРАХОВАНИЕ»", r.Get(FieldKey.VictimPolicy));
    }

    /// <summary>Mitsubishi Outlander: тип ТС из типа кузова, страховщик РЕСО в полисе.</summary>
    [DataFact]
    public async Task Case10860_MitsubishiOutlander()
    {
        var r = await ProcessAsync("Заявка№10860");
        Assert.Equal("У-26-131061/3020-004", r.Get(FieldKey.ClaimNumber));
        Assert.Equal("MITSUBISHI OUTLANDER", r.Get(FieldKey.MakeModel));
        Assert.Equal("К804ОК154", r.Get(FieldKey.Plate));
        Assert.Equal("JMBXLCW6W8Z010507", r.Get(FieldKey.Vin));
        Assert.Equal("220452", r.Get(FieldKey.Mileage));
        Assert.Equal("Легковой универсал", r.Get(FieldKey.VehicleType));
        Assert.Equal("B/М1", r.Get(FieldKey.Category));
        Assert.Equal("2008", r.Get(FieldKey.Year));
        Assert.Equal("161,8/220", r.Get(FieldKey.Power)); // в документах 161,8 кВт (в заключении эксперта — 162)
        Assert.Equal("АКПП", r.Get(FieldKey.Gearbox));
        Assert.StartsWith("Серебристый", r.Get(FieldKey.Paint));
        Assert.StartsWith("99 23 № 183273", r.Get(FieldKey.StsPts));
        Assert.Equal("Акинина Александра Валерьевна", r.Get(FieldKey.Owner));
        Assert.Equal("21.12.2023 г.", r.Get(FieldKey.AccidentDate));
        Assert.Equal("Новосибирская область", r.Get(FieldKey.RegionalMarket));
        Assert.Equal("ТТТ №7030135964 САО «РЕСО-Гарантия»", r.Get(FieldKey.VictimPolicy));
    }

    /// <summary>Книга расчёта «Расчет 2.4.7 …xlsx»: заполнение листа мотоцикла по данным заявки.</summary>
    [DataFact]
    public async Task CalcWorkbook_FillsMotoSheet()
    {
        var r = await ProcessAsync("Заявка№10805");
        var workbook = CalcWorkbookLocator.Find(TestData.Case("Заявка№10805"));
        Assert.NotNull(workbook);
        var outDir = Path.Combine(Path.GetTempPath(), "AutoParserTests", Guid.NewGuid().ToString("N"));
        try
        {
            var path = CalcWorkbookFiller.Fill(workbook!, r, outDir, new DateTime(2026, 9, 1));
            using var wb = new ClosedXML.Excel.XLWorkbook(path);
            var ws = wb.Worksheet(CalcWorkbookFiller.MotoSheet);
            Assert.Equal("Иностранный", ws.Cell("C3").GetString());
            Assert.Equal(new DateTime(2026, 9, 1), ws.Cell("C4").GetDateTime());
            Assert.Equal(new DateTime(2018, 1, 1), ws.Cell("C5").GetDateTime());
            Assert.Equal(new DateTime(2026, 6, 14), ws.Cell("C6").GetDateTime());
            Assert.Equal("Мотоцикл свыше 350 см3", ws.Cell("C8").GetString());
            Assert.Equal("BMW K 1600 GT", ws.Cell("C11").GetString());
            Assert.Equal(36324, ws.Cell("C15").GetValue<int>());
            Assert.Equal(2018, ws.Cell("C16").GetValue<int>());
        }
        finally { try { Directory.Delete(outDir, true); } catch { } }
    }

    [DataFact]
    public async Task Export_FillsTemplateAndXlsx()
    {
        var r = await ProcessAsync("Заявка№10878");
        var outDir = Path.Combine(Path.GetTempPath(), "AutoParserTests", Guid.NewGuid().ToString("N"));
        try
        {
            var template = TemplateLocator.Find("НТЭ");
            Assert.NotNull(template);
            var docx = DocxTemplateFiller.Fill(template!, r, outDir);
            Assert.EndsWith("У-26-130531_3020-005_Михайлова Т.В._НТЭ.docx", docx);

            using (var doc = WordprocessingDocument.Open(docx, false))
            {
                var text = doc.MainDocumentPart!.Document!.Body!.InnerText;
                Assert.DoesNotContain("SUBARU", text);           // образцовые значения шаблона заменены
                Assert.DoesNotContain("Б225ББ111", text);
                Assert.DoesNotContain("У-25-000/3020-004", text);
                Assert.Contains("BMW Z4", text);
                Assert.Contains("Н222ОУ152", text);
                Assert.Contains("У-26-130531/3020-005", text);
                Assert.Contains("Нижегородская область", text);
                Assert.Contains("Крыло переднее левое", text);
            }

            var xlsx = DamageXlsxExporter.Export(r, Path.Combine(outDir, "damages.xlsx"));
            using var wb = new ClosedXML.Excel.XLWorkbook(xlsx);
            var ws = wb.Worksheet("Повреждения");
            Assert.Equal("Поврежденный элемент", ws.Cell(4, 2).GetString());
            Assert.Equal(r.Damages[0].Element, ws.Cell(5, 2).GetString());
            Assert.Equal("Н222ОУ152", wb.Worksheet("Данные ТС").Cell(4, 2).GetString());
        }
        finally
        {
            try { Directory.Delete(outDir, true); } catch { }
        }
    }
}
