using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

public static class AttachmentExtractEndpoints
{
    public static void MapAttachmentExtractEndpoints(this WebApplication app)
    {
        // ===== API: извлечение текста из docx/xlsx/pdf =====
        // Клиент шлёт бинарник multipart-формой; сервер возвращает:
        //   { kind: "text",       content: "..." }                  — готовый текст (docx/xlsx/текстовый PDF)
        //   { kind: "pdf-images", pages: ["data:image/png;base64,...", ...] } — сканированный PDF, OCR делает клиент
        //   { error: "..." }                                        — не удалось распаковать
        // Ничего не сохраняет — конечный .txt/.ocr.txt пишется через существующий SaveAttachment
        // вместе с обычным потоком attachments в /api/chat/stream.
        app.MapPost("/api/context/extract", async (HttpRequest request, AttachmentExtractor extractor) =>
        {
            if (!request.HasFormContentType)
                return Results.BadRequest(new { error = "Ожидалась multipart-форма с полем 'file'." });

            Microsoft.AspNetCore.Http.IFormCollection form;
            try { form = await request.ReadFormAsync(); }
            catch (Exception e) { return Results.BadRequest(new { error = "Не удалось разобрать форму: " + e.Message }); }

            var file = form.Files["file"];
            if (file == null || file.Length == 0)
                return Results.BadRequest(new { error = "Файл не приложен (ожидалось поле 'file')." });

            if (file.Length > AttachmentExtractor.MaxInputBytes)
                return Results.BadRequest(new
                {
                    error = $"Файл слишком большой ({file.Length} байт), лимит {AttachmentExtractor.MaxInputBytes} байт."
                });

            if (!AttachmentExtractor.IsSupported(file.FileName))
                return Results.BadRequest(new
                {
                    error = $"Формат не поддерживается серверным извлекателем: {Path.GetExtension(file.FileName)}"
                });

            byte[] bytes;
            using (var ms = new MemoryStream())
            {
                await file.CopyToAsync(ms);
                bytes = ms.ToArray();
            }

            var res = extractor.Extract(file.FileName, bytes);
            return res.Kind switch
            {
                AttachmentExtractor.ExtractKind.Text =>
                    Results.Ok(new { kind = "text", name = file.FileName, content = res.Text ?? "" }),

                AttachmentExtractor.ExtractKind.PdfImages =>
                    Results.Ok(new
                    {
                        kind = "pdf-images",
                        name = file.FileName,
                        pages = res.PageImagesBase64 ?? new List<string>(),
                        pageCount = res.PageCount
                    }),

                AttachmentExtractor.ExtractKind.Error =>
                    Results.Json(new { error = res.Error ?? "Ошибка извлечения." }, statusCode: 500),

                _ => Results.BadRequest(new { error = "Неподдерживаемый формат." })
            };
        }).DisableAntiforgery();
    }
}
