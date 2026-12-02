using AutoParser.Core.Text;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using WinOcr = Windows.Media.Ocr.OcrEngine;

namespace AutoParser.Ocr.Windows;

/// <summary>
/// Локальный OCR, встроенный в Windows 10/11 (Windows.Media.Ocr). Работает офлайн и на ARM64.
/// Нужен языковой пакет «Русский» с компонентом распознавания текста.
/// </summary>
public sealed class WindowsOcrEngine : IOcrEngine
{
    public string Name => "Windows.Media.Ocr";

    public bool IsAvailable
    {
        get
        {
            try { return WinOcr.IsLanguageSupported(new Language("ru")); }
            catch { return false; }
        }
    }

    public static IReadOnlyList<string> InstalledLanguages =>
        WinOcr.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToList();

    public async Task<PageText> RecognizeAsync(byte[] image, int pageNumber, OcrOptions? options = null, CancellationToken ct = default)
    {
        options ??= new OcrOptions();
        var engine = WinOcr.TryCreateFromLanguage(new Language(options.Language))
            ?? throw new InvalidOperationException(
                $"Windows OCR: язык «{options.Language}» не установлен. Параметры → Время и язык → Язык → Русский → Распознавание текста.");

        var (srcW, srcH) = ImagePreprocessor.GetSize(image);
        if (!await HasText(engine, image, ct))
        {
            // Результат пустой, но с размерами исходника: превью и кэш работают как для обычных страниц.
            return new PageText { PageNumber = pageNumber, Width = srcW, Height = srcH, Lines = [], Origin = TextOrigin.Ocr, OcrEngine = Name, NoText = true };
        }
        int[] rotations = options.DetectOrientation ? [0, 90, 270, 180] : [0];

        Candidate? best = null;
        foreach (var rot in rotations)
        {
            ct.ThrowIfCancellationRequested();
            var c = await RecognizeRotatedAsync(engine, image, rot);
            if (best is null || c.Score > best.Score) best = c;
            // Нормальная страница с текстом — дальше не крутим.
            if (rot == 0 && c.Score >= 150) break;
            if (best.Score >= 400) break;
        }

        var b = best!;
        bool swap = b.Rotation is 90 or 270;
        return new PageText
        {
            PageNumber = pageNumber,
            Width = swap ? srcH : srcW,
            Height = swap ? srcW : srcH,
            Lines = b.Lines,
            Origin = TextOrigin.Ocr,
            OcrEngine = Name,
            Rotation = b.Rotation,
        };
    }

    /// <summary>
    /// Сторона уменьшенной копии для быстрой проверки: снимки ТС и места ДТП распознавать полностью не нужно.
    /// Мелкий шрифт документа на такой копии частично теряется, но осмысленных слов остаётся много.
    /// </summary>
    public const int QuickSide = 1300;

    /// <summary>Порог «осмысленных» букв на уменьшенной копии; ниже — на изображении нет документа.</summary>
    public const int MinDocumentScore = 60;

    /// <summary>
    /// Быстрый проход по уменьшенной копии во всех поворотах: фотография автомобиля даёт несколько десятков букв
    /// (шильдики, знаки), документ — сотни. Полное распознавание в четыре поворота нужно только документу.
    /// </summary>
    public static async Task<bool> HasText(WinOcr engine, byte[] image, CancellationToken ct)
    {
        int best = 0;
        foreach (var rot in new[] { 0, 90, 270, 180 })
        {
            ct.ThrowIfCancellationRequested();
            var (png, _) = ImagePreprocessor.Prepare(image, rot, QuickSide, 0);
            best = Math.Max(best, Score(await RunAsync(engine, png)));
            if (best >= MinDocumentScore) return true;
        }
        return false;
    }

    private sealed record Candidate(int Rotation, List<TextLine> Lines, int Score);

    private static async Task<Candidate> RecognizeRotatedAsync(WinOcr engine, byte[] image, int rotation)
    {
        var (png, k) = ImagePreprocessor.Prepare(image, rotation);
        var result = await RunAsync(engine, png);

        // Перекос: Windows OCR сообщает угол наклона текста — выравниваем и распознаём ещё раз.
        if (result.TextAngle is double angle && Math.Abs(angle) > 0.7 && Math.Abs(angle) < 30)
        {
            var straight = ImagePreprocessor.Deskew(png, angle);
            var second = await RunAsync(engine, straight);
            if (Score(second) >= Score(result)) result = second;
        }

        var lines = new List<TextLine>();
        foreach (var line in result.Lines)
        {
            var words = line.Words
                .Select(w => new TextWord(
                    w.Text,
                    new BBox(w.BoundingRect.X / k, w.BoundingRect.Y / k, w.BoundingRect.Width / k, w.BoundingRect.Height / k),
                    WordConfidence(w.Text)))
                .ToList();
            if (words.Count > 0) lines.Add(TextLine.FromWords(words));
        }
        return new Candidate(rotation, lines, Score(result));
    }

    private static async Task<OcrResult> RunAsync(WinOcr engine, byte[] png)
    {
        using var ms = new MemoryStream(png);
        using var ras = ms.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(ras);
        using var bmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        return await engine.RecognizeAsync(bmp);
    }

    /// <summary>Оценка «осмысленности» результата: суммарная длина слов из 3+ букв одного алфавита.</summary>
    private static int Score(OcrResult r) =>
        r.Lines.SelectMany(l => l.Words).Sum(w => LooksLikeWord(w.Text) ? w.Text.Length : 0);

    private static bool LooksLikeWord(string s)
    {
        var letters = s.Where(char.IsLetter).ToArray();
        if (letters.Length < 3 || letters.Length < s.Length * 0.7) return false;
        bool cyr = letters.All(IsCyrillic), lat = letters.All(c => c < 128);
        return cyr || lat;
    }

    private static bool IsCyrillic(char c) => c is >= 'А' and <= 'я' or 'Ё' or 'ё';

    /// <summary>Windows OCR не отдаёт уверенность — оцениваем эвристикой по составу слова.</summary>
    private static double WordConfidence(string s)
    {
        var letters = s.Where(char.IsLetter).ToArray();
        if (letters.Length == 0) return 0.8;
        bool mixed = letters.Any(IsCyrillic) && letters.Any(c => c < 128);
        if (mixed) return 0.55;
        if (s.Any(c => "|\\~^_{}[]".Contains(c))) return 0.5;
        return 0.85;
    }
}
