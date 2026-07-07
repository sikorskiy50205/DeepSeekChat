using DeepSeekChat.Models;
using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

/// <summary>
/// Настройки защищённых путей и сжатия истории чата (режим + хвост), плюс сам
/// эндпоинт "сжать историю сейчас" — все три используют одни и те же дефолты.
/// </summary>
public static class ContextSettingsEndpoints
{
    private const string DefaultChatCompactMode = "tail";
    private const int DefaultChatCompactTailCount = 25;

    public static void MapContextSettingsEndpoints(this WebApplication app)
    {
        // ===== API: настройки секции «Контекст» =====
        // Тут живут: защищённые пути и настройки сжатия истории чата (режим + хвост).
        app.MapGet("/api/context", (ChatStore store) =>
        {
            var raw = store.GetSetting("protected_patterns") ?? FileTools.DefaultProtected;
            var compactMode = store.GetSetting("chat_compact_mode") ?? DefaultChatCompactMode;
            if (compactMode != "full" && compactMode != "tail") compactMode = DefaultChatCompactMode;
            var tailRaw = store.GetSetting("chat_compact_tail_count");
            var tailCount = int.TryParse(tailRaw, out var t) && t > 0 ? t : DefaultChatCompactTailCount;
            return Results.Ok(new
            {
                protectedPaths = raw,
                compactMode,
                compactTailCount = tailCount
            });
        });

        app.MapPost("/api/context", (ContextRequest req, ChatStore store) =>
        {
            if (req?.ProtectedPaths != null)
                store.SetSetting("protected_patterns", req.ProtectedPaths);
            if (!string.IsNullOrWhiteSpace(req?.CompactMode))
            {
                var m = req.CompactMode.Trim().ToLowerInvariant();
                if (m == "full" || m == "tail") store.SetSetting("chat_compact_mode", m);
            }
            if (req?.CompactTailCount is int n && n > 0 && n <= 1000)
                store.SetSetting("chat_compact_tail_count", n.ToString());
            return Results.Ok(new { success = true });
        });

        // ===== API: сжатие истории чата =====
        // Удаляет «жирные» tool-следы (role=tool и tool_calls у assistant), уменьшая
        // размер контекста при следующих запросах к модели. Тексты ответов и сообщений
        // пользователя сохраняются.
        //   mode=full — чистит всю историю (равноценно export → import в Markdown);
        //   mode=tail — то же, но оставляет нетронутыми последние N tool_call'ов
        //               (модель видит, что она недавно вызывала).
        // Параметры берутся из тела запроса; если не заданы — из app_settings;
        // если и там пусто — дефолты ("tail", 25).
        app.MapPost("/api/chats/{id:long}/compact", async (long id, HttpRequest request, ChatStore store) =>
        {
            var chat = store.GetChat(id);
            if (chat == null) return Results.NotFound(new { error = "Чат не найден" });

            // Тело: { mode?: "full" | "tail", tailCount?: number } — все поля опциональны.
            Dictionary<string, System.Text.Json.JsonElement>? body = null;
            if (request.ContentLength is > 0)
            {
                try { body = await request.ReadFromJsonAsync<Dictionary<string, System.Text.Json.JsonElement>>(); }
                catch { /* пустое/битое тело — используем дефолты из настроек */ }
            }

            string mode = body != null && body.TryGetValue("mode", out var mv) && mv.ValueKind == System.Text.Json.JsonValueKind.String
                ? (mv.GetString() ?? "").Trim().ToLowerInvariant()
                : (store.GetSetting("chat_compact_mode") ?? DefaultChatCompactMode);
            if (mode != "full" && mode != "tail") mode = DefaultChatCompactMode;

            int tailCount = DefaultChatCompactTailCount;
            if (body != null && body.TryGetValue("tailCount", out var tv) && tv.ValueKind == System.Text.Json.JsonValueKind.Number
                && tv.TryGetInt32(out var tcParsed) && tcParsed > 0) tailCount = tcParsed;
            else if (int.TryParse(store.GetSetting("chat_compact_tail_count"), out var tcSaved) && tcSaved > 0) tailCount = tcSaved;

            var messages = store.GetMessages(id);

            // Для tail: идём с хвоста, считаем tool-сообщения. Найдя нужное N, ВАЖНО
            // сдвинуть границу влево до НАЧАЛА пачки (assistant с tool_calls), к которой
            // принадлежит этот tool. Иначе остаются «сироты»: либо assistant без своих
            // tool-результатов, либо tool-результат без матчинг-ассистента. DeepSeek
            // API на такое отвечает 400 Bad Request.
            // Для full стартуем с messages.Count — чистим всю историю.
            int boundary = mode == "full" ? messages.Count : 0;
            if (mode == "tail")
            {
                int counted = 0;
                int b = 0; // если счёт не дойдёт до N — ничего не удаляем (boundary=0 = чистить нечего)
                for (int i = messages.Count - 1; i >= 0; i--)
                {
                    if (messages[i].Role == "tool") counted++;
                    if (counted >= tailCount) { b = i; break; }
                }
                if (b > 0)
                {
                    // Скользим назад через все предыдущие tool-сообщения этой же пачки.
                    while (b > 0 && messages[b - 1].Role == "tool") b--;
                    // И включаем в keep-регион assistant, у которого эти tool_calls.
                    if (b > 0 && messages[b - 1].Role == "assistant"
                              && !string.IsNullOrEmpty(messages[b - 1].ToolCallsJson))
                        b--;
                }
                boundary = b;
            }

            int deleted = 0, cleared = 0;
            for (int i = 0; i < boundary; i++)
            {
                var m = messages[i];
                if (m.Role == "tool")
                {
                    if (store.DeleteMessage(m.Id)) deleted++;
                }
                else if (m.Role == "assistant" && !string.IsNullOrEmpty(m.ToolCallsJson))
                {
                    if (string.IsNullOrEmpty(m.Content))
                    {
                        if (store.DeleteMessage(m.Id)) deleted++;
                    }
                    else
                    {
                        if (store.ClearMessageToolCalls(m.Id)) cleared++;
                    }
                }
            }

            return Results.Ok(new
            {
                success = true,
                mode,
                tailCount = mode == "tail" ? tailCount : (int?)null,
                deleted,
                cleared,
                kept = messages.Count - boundary
            });
        });
    }
}
