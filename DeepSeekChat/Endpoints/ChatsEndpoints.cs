using DeepSeekChat.Models;
using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

/// <summary>
/// CRUD чатов: список/создание/переименование/удаление, сообщения истории,
/// рабочая директория чата, оценка размера следующего запроса, прикреплённые файлы.
/// </summary>
public static class ChatsEndpoints
{
    public static void MapChatsEndpoints(this WebApplication app)
    {
        // ===== API: список чатов =====
        app.MapGet("/api/chats", (ChatStore store) =>
        {
            var chats = store.ListChats().Select(c => new
            {
                id = c.Id,
                title = c.Title,
                createdAt = c.CreatedAt,
                updatedAt = c.UpdatedAt,
                workingDir = c.WorkingDir,
                messageCount = c.MessageCount
            });
            return Results.Ok(chats);
        });

        // ===== API: создать чат =====
        app.MapPost("/api/chats", (ChatStore store) =>
        {
            var id = store.CreateChat();
            var chat = store.GetChat(id);
            return Results.Ok(new
            {
                id = chat!.Id,
                title = chat.Title,
                createdAt = chat.CreatedAt,
                updatedAt = chat.UpdatedAt
            });
        });

        // ===== API: сообщения чата =====
        app.MapGet("/api/chats/{id:long}/messages", (long id, ChatStore store) =>
        {
            if (store.GetChat(id) == null)
                return Results.NotFound(new { error = "Чат не найден" });

            // role=tool (результаты вызовов) скрываем — это служебная нагрузка для модели,
            // в UI её не показываем. Зато ассистентские сообщения с tool_calls отдаём
            // даже при пустом content (в раунде модель могла только вызвать инструменты),
            // чтобы UI восстановил плашки инструментов на своих местах в истории.
            var messages = store.GetMessages(id)
                .Where(m => m.Role != "tool")
                .Where(m => !string.IsNullOrEmpty(m.Content) || !string.IsNullOrEmpty(m.ToolCallsJson))
                .Select(m => new
                {
                    id = m.Id,
                    role = m.Role,
                    content = m.Content,
                    createdAt = m.CreatedAt,
                    toolCalls = ExtractToolCallSummaries(m.ToolCallsJson)
                });
            return Results.Ok(messages);
        });

        // ===== API: переименовать чат =====
        app.MapPut("/api/chats/{id:long}", (long id, RenameChatRequest req, ChatStore store) =>
        {
            var title = (req?.Title ?? "").Trim();
            if (string.IsNullOrEmpty(title))
                return Results.BadRequest(new { error = "Название не может быть пустым" });

            if (!store.RenameChat(id, title))
                return Results.NotFound(new { error = "Чат не найден" });

            return Results.Ok(new { success = true });
        });

        // ===== API: задать рабочую директорию чата (валидирует и сохраняет) =====
        app.MapPut("/api/chats/{id:long}/workdir", (long id, WorkdirRequest req, ChatStore store) =>
        {
            if (store.GetChat(id) == null)
                return Results.NotFound(new { error = "Чат не найден" });

            var path = (req?.Path ?? "").Trim().Trim('"');

            // Пустой путь — снимаем рабочую директорию с чата.
            if (string.IsNullOrWhiteSpace(path))
            {
                store.SetWorkingDir(id, null);
                return Results.Ok(new { valid = false, path = "", reason = "Путь очищен" });
            }

            string normalized;
            try { normalized = Path.GetFullPath(path); }
            catch (Exception ex) { return Results.Ok(new { valid = false, path, reason = $"Некорректный путь: {ex.Message}" }); }

            if (!Directory.Exists(normalized))
                return Results.Ok(new { valid = false, path = normalized, reason = "Папка не найдена" });

            store.SetWorkingDir(id, normalized);
            return Results.Ok(new { valid = true, path = normalized, reason = "" });
        });

        // ===== API: оценить размер запроса для текущей истории чата =====
        // Используется индикатором "N%" при открытии чата (включая чат, импортированный
        // из файла). Повторяет логику сборки body из SSE: история + системные подсказки
        // про контекст/защищённые пути. Само сообщение пользователя пока не введено,
        // поэтому считаем «размер будущего запроса как есть».
        app.MapGet("/api/chats/{id:long}/size", (long id, ChatStore store, ContextTools contextTools, DeepSeekService service, LimitsProvider limits) =>
        {
            var chat = store.GetChat(id);
            if (chat == null) return Results.NotFound(new { error = "Чат не найден" });

            var historyToolResultLimit = limits.HistoryToolResultLimit;
            var historyBulkArgLimit    = limits.HistoryBulkArgLimit;
            var history = new List<DeepSeekMessage>();
            foreach (var m in store.GetMessages(id))
            {
                var dm = new DeepSeekMessage { Role = m.Role, Content = m.Content };
                if (m.Role == "tool" && dm.Content.Length > historyToolResultLimit)
                    dm.Content = dm.Content.Substring(0, historyToolResultLimit) + "\n…(результат обрезан в истории)";
                if (!string.IsNullOrEmpty(m.ToolCallsJson))
                {
                    try { dm.ToolCalls = System.Text.Json.JsonSerializer.Deserialize<List<ToolCall>>(m.ToolCallsJson); }
                    catch { /* битый JSON — игнорируем */ }
                    // Зеркалим поведение SSE — индикатор должен видеть тот же размер,
                    // что реально уйдёт модели при следующем запросе.
                    ChatHistoryUtils.TruncateBulkToolCallArgs(dm.ToolCalls, historyBulkArgLimit);
                }
                if (!string.IsNullOrEmpty(m.ToolCallId)) dm.ToolCallId = m.ToolCallId;
                history.Add(dm);
            }

            // Эмулируем то же тело, что построится при следующей отправке: системные
            // промпты из конфига, рабочая директория чата, режим chat (модель не важна
            // для подсчёта длин). Message="" — само новое сообщение ещё не введено.
            var fake = new ChatRequest
            {
                ChatId = id, Mode = "chat", Model = "", Message = "",
                WorkingDir = chat.WorkingDir
            };
            var body = service.BuildChatBody(fake, history);

            // Подсказка про прикреплённые файлы (как в SSE).
            var contextFiles = contextTools.ListFileNames(id);
            if (contextFiles.Count > 0)
            {
                body.Messages.Insert(0, new DeepSeekMessage
                {
                    Role = "system",
                    Content = "Пользователь прикрепил к чату файлы: " + string.Join(", ", contextFiles)
                              + ". Если они нужны для ответа — прочитай нужный инструментом read_context(name) "
                              + "(полный список — list_context). Не выдумывай их содержимое."
                });
            }
            // Подсказка про защищённые пути (как в SSE).
            var protectedPatterns = FileTools.ParseProtected(store.GetSetting("protected_patterns") ?? FileTools.DefaultProtected);
            if (protectedPatterns.Count > 0 && !string.IsNullOrWhiteSpace(chat.WorkingDir))
            {
                body.Messages.Insert(0, new DeepSeekMessage
                {
                    Role = "system",
                    Content = "Защищённые пути/расширения — только чтение, изменять/удалять/переименовывать их НЕЛЬЗЯ: "
                              + string.Join(", ", protectedPatterns)
                              + ". Не пытайся их менять — такие операции будут отклонены."
                });
            }

            var size = ChatHistoryUtils.ComputeRequestSize(body.Messages);
            var limit = limits.MaxRequestChars;
            var pct = limit > 0 ? (int)Math.Round(size * 100.0 / limit) : 0;
            return Results.Ok(new { size, limit, pct });
        });

        // ===== API: удалить чат =====
        app.MapDelete("/api/chats/{id:long}", (long id, ChatStore store, ContextTools contextTools) =>
        {
            if (!store.DeleteChat(id))
                return Results.NotFound(new { error = "Чат не найден" });
            contextTools.DeleteChatContext(id); // удаляем папку прикреплённых файлов
            return Results.Ok(new { success = true });
        });

        // ===== API: список прикреплённых файлов чата =====
        app.MapGet("/api/chats/{id:long}/context", (long id, ContextTools contextTools) =>
            Results.Ok(new { files = contextTools.ListFileNames(id) }));

        // ===== API: удалить прикреплённый файл (имя — в query, чтобы не ломалось на спецсимволах) =====
        app.MapDelete("/api/chats/{id:long}/context", (long id, string name, ContextTools contextTools) =>
        {
            if (!contextTools.DeleteFile(id, name))
                return Results.NotFound(new { error = "Файл не найден" });
            return Results.Ok(new { success = true });
        });

        // ===== API: открыть папку контекста в проводнике =====
        app.MapPost("/api/chats/{id:long}/context/open", (long id, ContextTools contextTools) =>
        {
            var dir = contextTools.GetChatDir(id);
            if (!Directory.Exists(dir))
                return Results.NotFound(new { error = "Папка контекста ещё не создана — прикрепите хотя бы один файл." });
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true // на Windows откроет в проводнике
                });
                return Results.Ok(new { success = true });
            }
            catch (Exception e)
            {
                return Results.Json(new { error = "Не удалось открыть папку: " + e.Message }, statusCode: 500);
            }
        });
    }

    // Сворачивает tool_calls в массив { name, arg } для UI-плашек в истории чата.
    // arg выбирается по тому же принципу, что и при живом стриминге (см. SSE):
    // human-friendly параметр инструмента (path/query/command/...).
    private static object[] ExtractToolCallSummaries(string? toolCallsJson)
    {
        if (string.IsNullOrEmpty(toolCallsJson)) return Array.Empty<object>();
        try
        {
            var calls = System.Text.Json.JsonSerializer.Deserialize<List<ToolCall>>(toolCallsJson);
            if (calls == null || calls.Count == 0) return Array.Empty<object>();
            var result = new List<object>(calls.Count);
            foreach (var c in calls)
            {
                var name = c.Function?.Name ?? "";
                var args = c.Function?.Arguments ?? "{}";
                string arg = name switch
                {
                    "run_powershell" => FileTools.GetStringArg(args, "command"),
                    "web_search"     => FileTools.GetStringArg(args, "query"),
                    "list_context"   => FileTools.GetStringArg(args, "name"),
                    "read_context"   => FileTools.GetStringArg(args, "name"),
                    "ask_user"       => PlanTools.ParseQuestions(args).FirstOrDefault()?.Question ?? "",
                    _                => FileTools.ArgSummary(args)
                };
                result.Add(new { name, arg });
            }
            return result.ToArray();
        }
        catch
        {
            return Array.Empty<object>();
        }
    }
}
