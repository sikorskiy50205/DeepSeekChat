using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

public static class ChatImportExportEndpoints
{
    public static void MapChatImportExportEndpoints(this WebApplication app)
    {
        // ===== API: импорт чата из файла =====
        // Принимает либо multipart с полем "file", либо сырое тело (text/plain, text/markdown, application/json).
        // Поддерживает Markdown v2 (с YAML-фронтматтером) и legacy JSON v1.
        app.MapPost("/api/chats/import", async (HttpRequest request, ChatStore store) =>
        {
            try
            {
                string content;
                if (request.HasFormContentType)
                {
                    var form = await request.ReadFormAsync();
                    var file = form.Files.GetFile("file");
                    if (file == null)
                        return Results.BadRequest(new { error = "Файл не предоставлен" });
                    using var reader = new StreamReader(file.OpenReadStream(), System.Text.Encoding.UTF8);
                    content = await reader.ReadToEndAsync();
                }
                else
                {
                    using var reader = new StreamReader(request.Body, System.Text.Encoding.UTF8);
                    content = await reader.ReadToEndAsync();
                }

                var parsed = ChatImportParser.Parse(content);

                // Если uuid уже занят (повторный импорт того же файла) — генерируем новый,
                // чтобы получился независимый дубль.
                var uuid = string.IsNullOrWhiteSpace(parsed.Uuid) || store.UuidExists(parsed.Uuid!)
                    ? Guid.NewGuid().ToString()
                    : parsed.Uuid!;

                // updatedAt = сейчас, чтобы импортированный чат всплыл наверх списка
                // (список сортируется по updated_at DESC). Исторический createdAt сохраняем.
                var newId = store.ImportChat(
                    title: parsed.Title,
                    uuid: uuid,
                    createdAt: parsed.CreatedAt,
                    updatedAt: DateTime.UtcNow.ToString("o"),
                    messages: parsed.Messages.Select(m => (m.Role, m.Content, m.CreatedAt, m.ToolCallsJson, m.ToolCallId))
                );

                return Results.Ok(new
                {
                    id = newId,
                    title = parsed.Title,
                    messageCount = parsed.Messages.Count
                });
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (System.Text.Json.JsonException ex)
            {
                return Results.BadRequest(new { error = $"Ошибка разбора JSON: {ex.Message}" });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = $"Ошибка импорта: {ex.Message}" }, statusCode: 500);
            }
        });

        // ===== API: экспорт чата в JSON-файл =====
        // Формат рассчитан на восстановление обратно в программу.
        app.MapGet("/api/chats/{id:long}/export", (long id, ChatStore store) =>
        {
            var chat = store.GetChat(id);
            if (chat == null)
                return Results.NotFound(new { error = "Чат не найден" });

            var all = store.GetMessages(id);

            // В хвосте сохраняем последние N tool-вызовов (с привязкой к assistant-сообщениям,
            // у которых эти tool_calls). Логика повторяет /compact mode=tail.
            const int ExportToolTail = 25;
            int boundary;
            {
                int counted = 0;
                int b = 0;
                bool found = false;
                for (int i = all.Count - 1; i >= 0; i--)
                {
                    if (all[i].Role == "tool") counted++;
                    if (counted >= ExportToolTail) { b = i; found = true; break; }
                }
                if (found)
                {
                    while (b > 0 && all[b - 1].Role == "tool") b--;
                    if (b > 0 && all[b - 1].Role == "assistant"
                              && !string.IsNullOrEmpty(all[b - 1].ToolCallsJson))
                        b--;
                    boundary = b;
                }
                else
                {
                    // tool-вызовов меньше 25 — оставляем все
                    boundary = 0;
                }
            }

            // Markdown с YAML-фронтматтером. Формат v3 умеет нести tool_calls и role=tool:
            //   - assistant с tool_calls: за content идёт fence ```deepseek-tool-calls\n<json>\n```
            //   - tool-сообщение: заголовок "# tool [ts] id:<call_id>"
            // Старые v1/v2 файлы продолжают парситься без изменений.
            var sb = new System.Text.StringBuilder();
            sb.Append("---\n");
            sb.Append("format: deepseek-chat-export\n");
            sb.Append("version: 3\n");
            sb.Append($"uuid: {chat.Uuid}\n");
            sb.Append($"title: {QuoteYaml(chat.Title)}\n");
            sb.Append($"createdAt: {chat.CreatedAt}\n");
            sb.Append($"updatedAt: {chat.UpdatedAt}\n");
            sb.Append($"exportedAt: {DateTime.UtcNow:o}\n");
            sb.Append("---\n\n");

            for (int i = 0; i < all.Count; i++)
            {
                var m = all[i];
                bool keepFull = i >= boundary;

                if (m.Role == "tool")
                {
                    if (!keepFull) continue;
                    sb.Append($"\n# tool [{m.CreatedAt}] id:{m.ToolCallId ?? ""}\n\n");
                    sb.Append(m.Content);
                    if (m.Content.Length == 0 || m.Content[^1] != '\n') sb.Append('\n');
                    sb.Append('\n');
                    continue;
                }

                if (m.Role == "assistant")
                {
                    bool hasContent = !string.IsNullOrEmpty(m.Content);
                    bool hasToolCalls = keepFull && !string.IsNullOrEmpty(m.ToolCallsJson);
                    if (!hasContent && !hasToolCalls) continue;

                    sb.Append($"\n# assistant [{m.CreatedAt}]\n\n");
                    if (hasContent)
                    {
                        sb.Append(m.Content);
                        if (m.Content[^1] != '\n') sb.Append('\n');
                    }
                    if (hasToolCalls)
                    {
                        if (hasContent) sb.Append('\n');
                        sb.Append("```deepseek-tool-calls\n");
                        sb.Append(m.ToolCallsJson);
                        if (m.ToolCallsJson![^1] != '\n') sb.Append('\n');
                        sb.Append("```\n");
                    }
                    sb.Append('\n');
                    continue;
                }

                if (m.Role == "user")
                {
                    if (string.IsNullOrEmpty(m.Content)) continue;
                    sb.Append($"\n# user [{m.CreatedAt}]\n\n");
                    sb.Append(m.Content);
                    if (m.Content[^1] != '\n') sb.Append('\n');
                    sb.Append('\n');
                }
            }

            var safeName = SanitizeFileName(chat.Title);
            if (string.IsNullOrWhiteSpace(safeName))
                safeName = $"chat-{chat.Id}";

            return Results.File(
                System.Text.Encoding.UTF8.GetBytes(sb.ToString()),
                contentType: "text/markdown; charset=utf-8",
                fileDownloadName: safeName + ".md");
        });
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        var result = sb.ToString().Trim().TrimEnd('.');
        if (result.Length > 200) result = result.Substring(0, 200);
        return result;
    }

    // Безопасно оборачиваем строку в двойные кавычки для YAML-фронтматтера.
    // Заголовок может содержать ':' / '#' / другие спецсимволы — без квотинга парсер сломается.
    private static string QuoteYaml(string? s)
    {
        if (s == null) return "\"\"";
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
