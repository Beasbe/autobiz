using AutoParser.Core.Model;
using AutoParser.Core.Text;
using AutoParser.Ocr.Windows;

namespace AutoParser.Tests;

/// <summary>Доступ к папке data/ с реальными заявками (тесты пропускаются, если её нет).</summary>
public static class TestData
{
    public static string? Root { get; } = Find();

    private static string? Find()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var p = Path.Combine(dir.FullName, "AutoParser", "data");
            if (Directory.Exists(p)) return p;
            dir = dir.Parent;
        }
        return null;
    }

    public static string Case(string startsWith) =>
        Directory.EnumerateDirectories(Root!).First(d => Path.GetFileName(d).StartsWith(startsWith));

    public static string File(string caseStart, string fileName) =>
        Directory.EnumerateFiles(Case(caseStart), fileName, SearchOption.AllDirectories).First();

    private static readonly Lazy<DocumentTextService> _service = new(() => new DocumentTextService(new WindowsOcrEngine(), new TextCache()));
    public static DocumentTextService Service => _service.Value;

    public static async Task<CaseDocument> LoadAsync(string path, DocumentType type)
    {
        var text = await Service.LoadAsync(path);
        return new CaseDocument { FilePath = path, Hash = "", Type = type, Text = text };
    }
}

/// <summary>[Fact], который пропускается без папки data/.</summary>
public sealed class DataFactAttribute : FactAttribute
{
    public DataFactAttribute()
    {
        if (TestData.Root is null) Skip = "Нет папки AutoParser/data с образцами заявок";
    }
}
