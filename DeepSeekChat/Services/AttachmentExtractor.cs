using System.Text;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Serilog;
using UglyToad.PdfPig;

namespace DeepSeekChat.Services;

/// <summary>
/// Извлекает текст из бинарных Office/PDF файлов, чтобы дальше он лёг в папку
/// контекста чата как обычный .txt (или .ocr.txt для сканированного PDF).
///
/// Все методы работают на сервере (не в браузере), потому что доступные C#-парсеры
/// значительно проще и надёжнее, чем их JS-аналоги, и не требуют скачивания больших
/// wasm-бандлов на каждом старте.
///
/// Для PDF используется двухступенчатая стратегия:
///   1) PdfPig пытается достать встроенный текст (случай «оцифрованный PDF»);
///   2) если текста практически нет — PDFtoImage растрирует страницы в PNG,
///      и клиент прогоняет их через уже настроенный Tesseract.js (тот же путь,
///      что и для картинок drag-and-drop).
/// </summary>
public class AttachmentExtractor
{
    // Верхний потолок на размер файла для распаковки. Совпадает с клиентским лимитом
    // и с дефолтом Kestrel MaxRequestBodySize (30 МБ), чтобы не упереться в лимит
    // тела запроса — держим с запасом в 5 МБ.
    public const long MaxInputBytes = 25L * 1024 * 1024;

    // Максимум страниц PDF, которые растрируем на OCR. При 200 DPI каждая ~500 КБ PNG,
    // при 30 страницах получится ~15 МБ base64 в ответе — уже ощутимо, дальше уже
    // просаживает и сервер, и WebView. Разумный компромисс.
    private const int MaxPdfPagesForOcr = 30;

    // Если общий объём извлечённого текста меньше этого порога на страницу — считаем,
    // что PDF отсканирован (текстового слоя нет), и уходим на растеризацию.
    // 20 символов — это примерно «номер страницы + пара служебных символов».
    private const int PdfTextMinCharsPerPage = 20;

    public enum ExtractKind
    {
        Unsupported, // расширение неизвестно — пусть клиент читает как обычный текст
        Text,        // готовый текст (docx/xlsx/текстовый pdf)
        PdfImages,   // сканированный PDF — вернули картинки страниц, OCR делает клиент
        Error        // формат опознан, но что-то пошло не так
    }

    public class ExtractResult
    {
        public ExtractKind Kind { get; set; }
        public string? Text { get; set; }
        public List<string>? PageImagesBase64 { get; set; } // "data:image/png;base64,..."
        public string? Error { get; set; }
        public int PageCount { get; set; } // для логов/диагностики
    }

    public static bool IsSupported(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext is ".docx" or ".xlsx" or ".pdf";
    }

    public ExtractResult Extract(string fileName, byte[] bytes)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        try
        {
            return ext switch
            {
                ".docx" => ExtractDocx(bytes),
                ".xlsx" => ExtractXlsx(bytes),
                ".pdf" => ExtractPdf(bytes),
                _ => new ExtractResult { Kind = ExtractKind.Unsupported }
            };
        }
        catch (Exception e)
        {
            Log.Warning(e, "AttachmentExtractor: непредвиденная ошибка при разборе {File}", fileName);
            return new ExtractResult { Kind = ExtractKind.Error, Error = e.Message };
        }
    }

    private static ExtractResult ExtractDocx(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var doc = WordprocessingDocument.Open(ms, isEditable: false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body == null)
            return new ExtractResult { Kind = ExtractKind.Text, Text = "" };

        // Сохраняем структуру: каждый абзац на своей строке. InnerText берёт весь текст
        // разом и склеивает абзацы без разделителей — модели труднее читать.
        var sb = new StringBuilder();
        foreach (var para in body.Descendants<Paragraph>())
        {
            var t = para.InnerText;
            if (!string.IsNullOrEmpty(t)) sb.AppendLine(t);
            else sb.AppendLine(); // сохраняем пустые строки как разделители секций
        }
        return new ExtractResult { Kind = ExtractKind.Text, Text = sb.ToString().TrimEnd() };
    }

    private static ExtractResult ExtractXlsx(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var wb = new XLWorkbook(ms);

        var sb = new StringBuilder();
        foreach (var ws in wb.Worksheets)
        {
            sb.Append("# Лист: ").AppendLine(ws.Name);
            var used = ws.RangeUsed();
            if (used == null)
            {
                sb.AppendLine("(пусто)").AppendLine();
                continue;
            }
            // TSV — не идеально для модели, но компактнее CSV (не нужно экранировать запятые)
            // и однозначно разбирается глазами.
            foreach (var row in used.Rows())
            {
                var cells = row.Cells().Select(c => c.GetFormattedString() ?? "");
                sb.AppendLine(string.Join("\t", cells));
            }
            sb.AppendLine();
        }
        return new ExtractResult { Kind = ExtractKind.Text, Text = sb.ToString().TrimEnd() };
    }

    private static ExtractResult ExtractPdf(byte[] bytes)
    {
        // Первый заход — пытаемся достать встроенный текст (быстро, без нативных вызовов).
        int pageCount = 0;
        string text;
        try
        {
            var sb = new StringBuilder();
            using var pdf = PdfDocument.Open(bytes);
            pageCount = pdf.NumberOfPages;
            foreach (var page in pdf.GetPages())
            {
                sb.AppendLine(page.Text);
                sb.AppendLine();
            }
            text = sb.ToString().Trim();
        }
        catch (Exception e)
        {
            Log.Warning(e, "AttachmentExtractor: PdfPig не смог прочитать PDF");
            return new ExtractResult { Kind = ExtractKind.Error, Error = "PDF повреждён или защищён паролем: " + e.Message };
        }

        // Если текста достаточно — отдаём как есть.
        var minChars = Math.Max(PdfTextMinCharsPerPage, pageCount * PdfTextMinCharsPerPage);
        if (text.Length >= minChars)
            return new ExtractResult { Kind = ExtractKind.Text, Text = text, PageCount = pageCount };

        // Текстового слоя нет (или почти нет) — растрируем страницы и просим клиент прогнать OCR.
        Log.Information(
            "AttachmentExtractor: PDF без встроенного текста ({Chars} симв. / {Pages} стр.) — растрируем для клиентского OCR",
            text.Length, pageCount);

        var images = new List<string>();
        try
        {
            // PDFtoImage помечен атрибутами SupportedOSPlatform для мобильных ОС —
            // компилятор не может доказать, что мы на Windows. Приложение работает
            // только под Windows (WinExe + WPF Desktop), поэтому предупреждение шумовое.
#pragma warning disable CA1416
            int actualPages = PDFtoImage.Conversion.GetPageCount(bytes);
            int limit = Math.Min(actualPages, MaxPdfPagesForOcr);
            for (int i = 0; i < limit; i++)
            {
                using var mem = new MemoryStream();
                PDFtoImage.Conversion.SavePng(mem, bytes, page: i,
                    options: new PDFtoImage.RenderOptions(Dpi: 200));
                images.Add("data:image/png;base64," + Convert.ToBase64String(mem.ToArray()));
            }
#pragma warning restore CA1416
            if (actualPages > MaxPdfPagesForOcr)
                Log.Information(
                    "AttachmentExtractor: PDF содержит {Total} страниц, растрированы только первые {Limit} — остальные не пойдут в OCR",
                    actualPages, MaxPdfPagesForOcr);

            return new ExtractResult
            {
                Kind = ExtractKind.PdfImages,
                PageImagesBase64 = images,
                PageCount = actualPages
            };
        }
        catch (Exception e)
        {
            Log.Warning(e, "AttachmentExtractor: не удалось растрировать PDF через PDFtoImage");
            return new ExtractResult
            {
                Kind = ExtractKind.Error,
                Error = "Не удалось растрировать PDF для OCR: " + e.Message
            };
        }
    }
}
