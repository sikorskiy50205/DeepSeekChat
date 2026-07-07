using DeepSeekChat.Models;
using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Serilog;

namespace DeepSeekChat.Endpoints;

/// <summary>
/// Живой чат: подтверждение/отклонение опасных команд, ответы на ask_user,
/// одноразовый /api/chat и потоковый /api/chat/stream (SSE) с tool-loop'ом.
/// </summary>
public static class ChatEndpoints
{
    public static void MapChatEndpoints(this WebApplication app)
    {
        // ===== API: подтверждение/отклонение команды =====
        app.MapPost("/api/chat/confirm", (ConfirmRequest req, ConfirmationRegistry confirms) =>
        {
            if (string.IsNullOrWhiteSpace(req?.Id))
                return Results.BadRequest(new { error = "Не указан id" });
            var ok = confirms.Resolve(req!.Id, req.Approved);
            return Results.Ok(new { resolved = ok });
        });

        // ===== API: ответы пользователя на вопросы ask_user (режим Plan) =====
        // Тело: { id, answers: [строка|null, ...] } — порядок ответов соответствует
        // порядку вопросов в исходном вызове инструмента. null допустим — значит вопрос
        // пропущен, модели вернётся «(нет ответа)».
        app.MapPost("/api/chat/answer", (AnswerRequest req, QuestionRegistry questions) =>
        {
            if (string.IsNullOrWhiteSpace(req?.Id))
                return Results.BadRequest(new { error = "Не указан id" });
            var answers = (IReadOnlyList<string?>)(req!.Answers ?? new List<string?>());
            var ok = questions.Resolve(req.Id, answers);
            return Results.Ok(new { resolved = ok });
        });

        // ===== API: чат =====
        app.MapPost("/api/chat", async (ChatRequest request, DeepSeekService service) =>
        {
            try
            {
                var reply = await service.ChatAsync(request);
                return Results.Ok(new { content = reply });
            }
            catch (HttpRequestException ex)
            {
                return Results.Json(
                    new { error = $"Ошибка API DeepSeek: {ex.Message}" },
                    statusCode: 502);
            }
            catch (Exception ex)
            {
                return Results.Json(
                    new { error = $"Внутренняя ошибка: {ex.Message}" },
                    statusCode: 500);
            }
        });

        // ===== API: стриминг чата (SSE) с tool-loop (function calling) =====
        app.MapPost("/api/chat/stream", async (ChatRequest request, DeepSeekService service, ChatStore store, ContextTools contextTools, ToolDispatcher dispatcher, LimitsProvider limits, HttpContext httpContext) =>
        {
            httpContext.Response.ContentType = "text/event-stream";
            httpContext.Response.Headers["Cache-Control"] = "no-cache";
            httpContext.Response.Headers["Connection"] = "keep-alive";

            async Task WriteSse(object payload)
            {
                await httpContext.Response.WriteAsync($"data: {System.Text.Json.JsonSerializer.Serialize(payload)}\n\n");
                await httpContext.Response.Body.FlushAsync();
            }

            // Если чат не указан — создаём новый. Отдаём id клиенту первым событием.
            long chatId = request.ChatId ?? store.CreateChat();
            if (request.ChatId == null)
                await WriteSse(new { chatId });

            // Синхронизируем рабочую директорию чата с присланной (источник правды — БД).
            if (!string.IsNullOrWhiteSpace(request.WorkingDir))
                store.SetWorkingDir(chatId, request.WorkingDir);

            // Сохраняем прикреплённые файлы в папку контекста чата.
            if (request.Attachments != null)
                foreach (var a in request.Attachments)
                    if (!string.IsNullOrWhiteSpace(a.Name))
                        contextTools.SaveAttachment(chatId, a.Name, a.Content);

            // Сохраняем сообщение пользователя
            store.AddMessage(chatId, "user", request.Message);

            // Грузим всю переписку чата, ВКЛЮЧАЯ траекторию инструментов
            // (assistant с tool_calls и сообщения role=tool) — чтобы модель видела,
            // что она реально вызывала функции. Результаты прошлых вызовов обрезаем,
            // чтобы не раздувать контекст (важен сам факт вызова, а не полный вывод).
            var historyToolResultLimit = limits.HistoryToolResultLimit;
            var historyBulkArgLimit    = limits.HistoryBulkArgLimit;
            var history = new List<DeepSeekMessage>();
            foreach (var m in store.GetMessages(chatId))
            {
                var dm = new DeepSeekMessage { Role = m.Role, Content = m.Content };
                if (m.Role == "tool" && dm.Content.Length > historyToolResultLimit)
                    dm.Content = dm.Content.Substring(0, historyToolResultLimit) + "\n…(результат обрезан в истории)";
                if (!string.IsNullOrEmpty(m.ToolCallsJson))
                {
                    try { dm.ToolCalls = System.Text.Json.JsonSerializer.Deserialize<List<ToolCall>>(m.ToolCallsJson); }
                    catch { /* битый JSON — игнорируем tool_calls */ }
                    // Режем большие текстовые аргументы write_file/edit_file в истории —
                    // полное содержимое в API повторно не уходит.
                    ChatHistoryUtils.TruncateBulkToolCallArgs(dm.ToolCalls, historyBulkArgLimit);
                }
                if (!string.IsNullOrEmpty(m.ToolCallId)) dm.ToolCallId = m.ToolCallId;
                history.Add(dm);
            }

            // Защитная санация: убираем «сирот» из истории, прежде чем слать модели.
            // Источники сирот: старая баговая логика compact, прерванные стримы, ручная
            // правка БД и т.п. DeepSeek API на любую несогласованность отвечает 400.
            SanitizeHistoryForApi(history, app.Logger, chatId);

            var body = service.BuildChatBody(request, history);
            var protectedPatterns = FileTools.ParseProtected(store.GetSetting("protected_patterns") ?? FileTools.DefaultProtected);

            // PowerShell-инструмент добавляем, только если:
            //  1) включён тумблер в настройках,
            //  2) у чата задана рабочая директория (иначе команды побегут в папке
            //     самого .exe приложения — это реальная угроза целостности установки;
            //     один промпт «без директории не выполняй» модель может проигнорировать).
            var powershellEnabled = store.GetSetting("powershell_enabled") == "true";
            var hasWorkdir = !string.IsNullOrWhiteSpace(request.WorkingDir) && Directory.Exists(request.WorkingDir);
            if (powershellEnabled && hasWorkdir)
                (body.Tools ??= new List<ToolDefinition>()).Add(PowerShellTool.Definition);

            // Веб-поиск Tavily — только если включён и задан ключ.
            var tavilyKey = store.GetSetting("tavily_api_key") ?? "";
            var tavilyEnabled = store.GetSetting("tavily_enabled") == "true" && !string.IsNullOrWhiteSpace(tavilyKey);
            var tavilyAdvanced = store.GetSetting("tavily_advanced") == "true";
            if (tavilyEnabled)
                (body.Tools ??= new List<ToolDefinition>()).Add(TavilyService.Definition);

            // Прикреплённые файлы: инструменты + подсказка, если они есть в папке контекста.
            var contextFiles = contextTools.ListFileNames(chatId);
            if (contextFiles.Count > 0)
            {
                (body.Tools ??= new List<ToolDefinition>()).AddRange(ContextTools.Definitions);
                body.Messages.Insert(0, new DeepSeekMessage
                {
                    Role = "system",
                    Content = "Пользователь прикрепил к чату файлы: " + string.Join(", ", contextFiles)
                              + ". Если они нужны для ответа — прочитай нужный инструментом read_context(name) "
                              + "(полный список — list_context). Не выдумывай их содержимое."
                });
            }

            // Подсказываем модели о защищённых путях, чтобы не тратила раунды на запрещённое.
            if (protectedPatterns.Count > 0 && !string.IsNullOrWhiteSpace(request.WorkingDir))
                body.Messages.Insert(0, new DeepSeekMessage
                {
                    Role = "system",
                    Content = "Защищённые пути/расширения — только чтение, изменять/удалять/переименовывать их НЕЛЬЗЯ: "
                              + string.Join(", ", protectedPatterns)
                              + ". Не пытайся их менять — такие операции будут отклонены."
                });

            var assistantBuffer = new System.Text.StringBuilder();
            var currentRoundBuffer = new System.Text.StringBuilder(); // только текущий раунд (нужно при Stop)
            var pendingSeparator = false; // вставить разделитель перед текстом нового раунда
            var maxRounds = limits.MaxRounds; // защита от бесконечного цикла вызовов инструментов
            var maxRequestChars = limits.MaxRequestChars;
            var stoppingToken = httpContext.RequestAborted; // клиент рвёт SSE-соединение → отмена
            var maxRoundsHit = false; // true, если for-цикл закончился без break (исчерпан лимит раундов)

            try
            {
                for (int round = 0; round < maxRounds; round++)
                {
                    if (stoppingToken.IsCancellationRequested) break;

                    // Размер тела перед этим раундом — отправляем индикатору в шапке.
                    var reqSize = ChatHistoryUtils.ComputeRequestSize(body.Messages);
                    var reqPct = maxRequestChars > 0 ? (int)Math.Round(reqSize * 100.0 / maxRequestChars) : 0;
                    await WriteSse(new { requestSize = new { size = reqSize, limit = maxRequestChars, pct = reqPct } });

                    currentRoundBuffer.Clear();
                    var result = await service.StreamRoundAsync(body, async chunk =>
                    {
                        // Между текстом разных раундов (до и после вызова инструментов)
                        // вставляем пустую строку, чтобы фрагменты не слипались.
                        if (pendingSeparator)
                        {
                            pendingSeparator = false;
                            assistantBuffer.Append("\n\n");
                            currentRoundBuffer.Append("\n\n");
                            await WriteSse(new { content = "\n\n" });
                        }
                        assistantBuffer.Append(chunk);
                        currentRoundBuffer.Append(chunk);
                        await WriteSse(new { content = chunk });
                    }, stoppingToken);

                    if (stoppingToken.IsCancellationRequested) break;

                    // Финальный ответ — инструменты больше не запрашиваются.
                    if (result.FinishReason != "tool_calls" || result.ToolCalls.Count == 0)
                    {
                        // Сохраняем итоговый текст ответа (финальное assistant-сообщение).
                        if (!string.IsNullOrEmpty(result.Content))
                            store.AddMessage(chatId, "assistant", result.Content);

                        // Сообщаем клиенту о причинах НЕнормального завершения. Логируем
                        // на INFO, чтобы такие случаи были видны без включения Debug.
                        if (result.FinishReason == "length")
                        {
                            app.Logger.LogInformation(
                                "DeepSeek прервал ответ: finish_reason=length (упёрся в max_tokens={MaxTokens}). chatId={ChatId}",
                                body.MaxTokens, chatId);
                            await WriteSse(new { warning = new
                            {
                                reason = "length",
                                message = $"Ответ модели обрезан: достигнут лимит токенов ({body.MaxTokens}). "
                                        + "Подними «Max Tokens» в Настройки → Поведение для текущего режима."
                            }});
                        }
                        else if (result.FinishReason == "content_filter")
                        {
                            app.Logger.LogInformation(
                                "DeepSeek прервал ответ: finish_reason=content_filter. chatId={ChatId}", chatId);
                            await WriteSse(new { warning = new
                            {
                                reason = "content_filter",
                                message = "Ответ модели остановлен контент-фильтром DeepSeek."
                            }});
                        }
                        break;
                    }
                    // Дошли до последней итерации, и модель снова просит инструменты —
                    // дальше отвечать ей не дадим (защита от бесконечного цикла).
                    if (round == maxRounds - 1) maxRoundsHit = true;

                    // Если в этом раунде уже был текст — следующий текст отделим пустой строкой.
                    if (assistantBuffer.Length > 0)
                        pendingSeparator = true;

                    // Сохраняем assistant-сообщение с запросами инструментов — и в БД (история),
                    // и в тело запроса (для следующего раунда). Это и есть «яркий» сигнал модели.
                    var toolCallsJson = System.Text.Json.JsonSerializer.Serialize(result.ToolCalls);
                    store.AddMessage(chatId, "assistant", result.Content, toolCallsJson, null);
                    body.Messages.Add(new DeepSeekMessage
                    {
                        Role = "assistant",
                        Content = result.Content,
                        ToolCalls = result.ToolCalls
                    });

                    // Выполняем каждый инструмент (делегируем ToolDispatcher) и возвращаем
                    // результат сообщением role=tool.
                    var toolCallContext = new ToolDispatcher.ToolCallContext(
                        chatId, request.WorkingDir, protectedPatterns, tavilyKey, tavilyAdvanced);
                    foreach (var call in result.ToolCalls)
                    {
                        var toolResult = await dispatcher.ExecuteAsync(call, toolCallContext, WriteSse);

                        // Результат инструмента — в БД (история) и в тело запроса.
                        store.AddMessage(chatId, "tool", toolResult, null, call.Id);
                        body.Messages.Add(new DeepSeekMessage
                        {
                            Role = "tool",
                            ToolCallId = call.Id,
                            Content = toolResult
                        });
                    }
                }

                // Цикл закончился НЕ через break (т.е. модель на последнем раунде снова
                // попросила инструменты, и мы их даже выполнили, но дальше идти нельзя).
                if (maxRoundsHit && !stoppingToken.IsCancellationRequested)
                {
                    app.Logger.LogInformation(
                        "Tool-loop остановлен: достигнут лимит раундов maxRounds={MaxRounds}. chatId={ChatId}",
                        maxRounds, chatId);
                    await WriteSse(new { warning = new
                    {
                        reason = "max_rounds",
                        message = $"Достигнут лимит раундов tool-loop ({maxRounds}) — модель остановлена. "
                                + "Если задача недоделана, напиши «продолжай» или подними лимит в Настройки → Лимиты → Запрос к модели."
                    }});
                }
            }
            catch (OperationCanceledException) { /* пользователь нажал Stop — норм. */ }
            catch (HttpRequestException) when (stoppingToken.IsCancellationRequested) { /* обрыв из-за Stop */ }
            catch (HttpRequestException ex)
            {
                Log.Warning(ex, "SSE stream: ошибка HTTP при обращении к DeepSeek. chatId={ChatId}", chatId);
                try { await WriteSse(new { error = $"Ошибка API DeepSeek: {ex.Message}" }); } catch { }
            }
            catch (Exception ex)
            {
                // Сюда падает всё непрофильное: TLS-глюки при чтении SSE-стрима DeepSeek
                // (CryptographicException от SslStream), неожиданные NullReference и т.п.
                // Логируем со стеком — без этого диагностика «Внутренняя ошибка: …» в плашке
                // упирается в одно сообщение без контекста (chatId, на каком раунде упало).
                Log.Error(ex, "SSE stream: непрофильная ошибка. chatId={ChatId}, exceptionType={Type}",
                    chatId, ex.GetType().FullName);
                try { await WriteSse(new { error = $"Внутренняя ошибка: {ex.Message}" }); } catch { }
            }
            finally
            {
                // Если клиент оборвал стрим в середине раунда, накопленный текст этого
                // раунда ещё нигде не сохранён (его сохраняли бы либо в финальном break,
                // либо вместе с assistant+tool_calls при следующем раунде). Сохраним сами,
                // чтобы прерванный ответ остался в истории чата.
                if (stoppingToken.IsCancellationRequested && currentRoundBuffer.Length > 0)
                {
                    try { store.AddMessage(chatId, "assistant", currentRoundBuffer.ToString()); } catch { }
                }
            }
        });
    }

    // Защитная санация истории перед отправкой в DeepSeek API: убирает "сирот" —
    // tool_call_id без ответа или tool-сообщения без соответствующего assistant.tool_calls.
    // Источники сирот: старая баговая логика compact, прерванные стримы, ручная правка БД.
    // DeepSeek API на любую несогласованность отвечает 400, поэтому чистим перед каждой отправкой.
    private static void SanitizeHistoryForApi(List<DeepSeekMessage> history, Microsoft.Extensions.Logging.ILogger logger, long chatId)
    {
        var cleaned = new List<DeepSeekMessage>(history.Count);
        HashSet<string>? expected = null; // ожидаемые tool_call_id после assistant.tool_calls
        int droppedTools = 0;
        int trimmedCalls = 0;
        int droppedAssistants = 0;

        // Если в конец «пачки» приходит non-tool сообщение, а expected ещё не пуст —
        // значит у предыдущего assistant.tool_calls остались id без ответов. Удаляем
        // эти id из его tool_calls; если в нём не остаётся ни одного — режем сам
        // assistant (если у него нет content) или просто чистим tool_calls.
        void CloseOpenBatch()
        {
            if (expected == null || expected.Count == 0) { expected = null; return; }
            for (int j = cleaned.Count - 1; j >= 0; j--)
            {
                var prev = cleaned[j];
                if (prev.Role != "assistant" || prev.ToolCalls == null || prev.ToolCalls.Count == 0) continue;
                var kept = prev.ToolCalls.Where(tc => tc.Id == null || !expected!.Contains(tc.Id)).ToList();
                trimmedCalls += prev.ToolCalls.Count - kept.Count;
                if (kept.Count == 0)
                {
                    if (string.IsNullOrEmpty(prev.Content))
                    {
                        cleaned.RemoveAt(j);
                        droppedAssistants++;
                    }
                    else
                    {
                        prev.ToolCalls = null;
                    }
                }
                else
                {
                    prev.ToolCalls = kept;
                }
                break;
            }
            expected = null;
        }

        foreach (var m in history)
        {
            if (m.Role == "tool")
            {
                if (expected != null && m.ToolCallId != null && expected.Contains(m.ToolCallId))
                {
                    expected.Remove(m.ToolCallId);
                    if (expected.Count == 0) expected = null;
                    cleaned.Add(m);
                }
                else
                {
                    droppedTools++;
                }
                continue;
            }

            // Non-tool сообщение закрывает текущую пачку tool_calls.
            CloseOpenBatch();

            cleaned.Add(m);

            if (m.Role == "assistant" && m.ToolCalls != null && m.ToolCalls.Count > 0)
            {
                expected = new HashSet<string>(
                    m.ToolCalls.Where(tc => tc.Id != null).Select(tc => tc.Id!),
                    StringComparer.Ordinal);
                if (expected.Count == 0) expected = null;
            }
        }

        // История кончилась с открытой пачкой — закроем тем же способом.
        CloseOpenBatch();

        if (droppedTools > 0 || trimmedCalls > 0 || droppedAssistants > 0)
        {
            logger.LogWarning(
                "История чата {ChatId} санирована: удалено tool-сирот {Tools}, " +
                "обрезано неответенных tool_call id {Calls}, удалено пустых assistant {Asst}.",
                chatId, droppedTools, trimmedCalls, droppedAssistants);
        }

        history.Clear();
        history.AddRange(cleaned);
    }
}
