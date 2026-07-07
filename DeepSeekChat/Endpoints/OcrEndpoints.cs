using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

/// <summary>
/// Языки OCR (Tesseract.js) для распознавания прикреплённых изображений на клиенте.
/// Список tesseract-кодов (rus, eng, fra…) хранится CSV-строкой в app_settings.ocr_languages.
/// </summary>
public static class OcrEndpoints
{
    private const string DefaultOcrLanguages = "rus,eng";

    public static void MapOcrEndpoints(this WebApplication app)
    {
        app.MapGet("/api/ocr/languages", (ChatStore store) =>
        {
            var saved = store.GetSetting("ocr_languages");
            var langs = ParseOcrLanguages(saved);
            if (langs.Count == 0) langs = ParseOcrLanguages(DefaultOcrLanguages);
            return Results.Ok(new { languages = langs });
        });

        app.MapPost("/api/ocr/languages", async (HttpRequest request, ChatStore store) =>
        {
            Dictionary<string, System.Text.Json.JsonElement>? body = null;
            try { body = await request.ReadFromJsonAsync<Dictionary<string, System.Text.Json.JsonElement>>(); }
            catch { return Results.BadRequest(new { error = "Не удалось разобрать тело запроса." }); }
            if (body == null || !body.TryGetValue("languages", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array)
                return Results.BadRequest(new { error = "Поле 'languages' (массив строк) обязательно." });

            var raw = new List<string>();
            foreach (var el in arr.EnumerateArray())
                if (el.ValueKind == System.Text.Json.JsonValueKind.String)
                    raw.Add(el.GetString() ?? "");

            var langs = ParseOcrLanguages(string.Join(",", raw));
            if (langs.Count == 0)
                return Results.BadRequest(new { error = "Нужен хотя бы один язык (коды в формате 2–12 латинских букв, e.g. 'rus', 'chi_sim')." });

            store.SetSetting("ocr_languages", string.Join(",", langs));
            return Results.Ok(new { languages = langs });
        });
    }

    private static List<string> ParseOcrLanguages(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                  .Where(s => System.Text.RegularExpressions.Regex.IsMatch(s, "^[a-z_]{2,12}$"))
                  .Distinct()
                  .ToList();
    }
}
