using DeepSeekChat.Models;

namespace DeepSeekChat.Services;

/// <summary>
/// Диспетчер вызовов инструментов (function calling) для SSE tool-loop'а в /api/chat/stream.
/// Каждый метод: разобрать аргументы, отправить прогресс-событие через writeSse, выполнить
/// конкретный сервис и вернуть текстовый результат для сообщения role=tool. Что делать с
/// результатом дальше (сохранить в БД, добавить в тело запроса) — забота вызывающего кода
/// в DeepSeekHost, это уже не "как выполнить инструмент", а "как встроить его в чат".
/// </summary>
public class ToolDispatcher
{
    private readonly ConfirmationRegistry _confirms;
    private readonly QuestionRegistry _questions;
    private readonly ContextTools _contextTools;
    private readonly TavilyService _tavily;
    private readonly DocumentGenerator _docGen;
    private readonly WebTools _webTools;
    private readonly FileTools _fileTools;
    private readonly PowerShellTool _psTool;
    private readonly ChatStore _store;
    private readonly LimitsProvider _limits;

    public ToolDispatcher(
        ConfirmationRegistry confirms,
        QuestionRegistry questions,
        ContextTools contextTools,
        TavilyService tavily,
        DocumentGenerator docGen,
        WebTools webTools,
        FileTools fileTools,
        PowerShellTool psTool,
        ChatStore store,
        LimitsProvider limits)
    {
        _confirms = confirms;
        _questions = questions;
        _contextTools = contextTools;
        _tavily = tavily;
        _docGen = docGen;
        _webTools = webTools;
        _fileTools = fileTools;
        _psTool = psTool;
        _store = store;
        _limits = limits;
    }

    // Данные конкретного раунда/чата (не DI-зависимости) — то, что раньше было
    // локальными переменными метода-обработчика /api/chat/stream.
    public sealed record ToolCallContext(
        long ChatId,
        string? WorkingDir,
        IReadOnlyList<string> ProtectedPatterns,
        string TavilyKey,
        bool TavilyAdvanced);

    public Task<string> ExecuteAsync(ToolCall call, ToolCallContext ctx, Func<object, Task> writeSse)
    {
        var toolName = call.Function.Name ?? "";
        var argsJson = call.Function.Arguments ?? "{}";

        return toolName switch
        {
            "run_powershell" => RunPowerShellAsync(argsJson, ctx, writeSse),
            "ask_user" => AskUserAsync(argsJson, writeSse),
            "list_context" or "read_context" => ExecuteContextAsync(toolName, argsJson, ctx, writeSse),
            "web_search" => WebSearchAsync(argsJson, ctx, writeSse),
            "create_docx" or "create_xlsx" => CreateDocumentAsync(toolName, argsJson, ctx, writeSse),
            _ => RunGenericToolAsync(toolName, argsJson, ctx, writeSse), // fetch_url + все FileTools-инструменты
        };
    }

    // Опасная операция — ждём явного подтверждения пользователя, прежде чем выполнить.
    private async Task<string> RunPowerShellAsync(string argsJson, ToolCallContext ctx, Func<object, Task> writeSse)
    {
        var command = FileTools.GetStringArg(argsJson, "command");
        var (confirmId, confirmTask) = _confirms.Create();
        await writeSse(new { confirm = new { id = confirmId, command } });

        var done = await Task.WhenAny(confirmTask, Task.Delay(TimeSpan.FromSeconds(_limits.PowerShellConfirmTimeoutSeconds)));
        var approved = done == confirmTask && confirmTask.Result;
        if (done != confirmTask) _confirms.Cancel(confirmId); // таймаут

        if (!approved)
        {
            await writeSse(new { confirmStatus = new { id = confirmId, status = "rejected" } });
            return "Команда отклонена пользователем — не выполнена.";
        }

        await writeSse(new { confirmStatus = new { id = confirmId, status = "running" } });
        var result = await _psTool.RunAsync(command, ctx.WorkingDir);
        await writeSse(new { confirmStatus = new { id = confirmId, status = "done" } });
        return result;
    }

    // Режим Plan: модель просит уточнения. Разбираем questions[], отдаём фронту одну
    // плашку, ждём ответа пользователя (или таймаута — тот же лимит, что и для confirm).
    private async Task<string> AskUserAsync(string argsJson, Func<object, Task> writeSse)
    {
        var parsedQuestions = PlanTools.ParseQuestions(argsJson);
        if (parsedQuestions.Count == 0)
        {
            return "Ошибка: ask_user вызван без валидного массива questions[]. " +
                   "Каждый элемент должен содержать поля question и options.";
        }

        var (askId, askTask) = _questions.Create();
        await writeSse(new
        {
            question = new
            {
                id = askId,
                questions = parsedQuestions.Select(q => new
                {
                    question = q.Question,
                    options = q.Options,
                    allow_free_text = q.AllowFreeText
                }).ToArray()
            }
        });

        var doneAsk = await Task.WhenAny(
            askTask,
            Task.Delay(TimeSpan.FromSeconds(_limits.PowerShellConfirmTimeoutSeconds)));
        if (doneAsk != askTask)
        {
            _questions.Cancel(askId); // таймаут
            await writeSse(new { questionStatus = new { id = askId, status = "timeout" } });
            return PlanTools.TimeoutMessage();
        }

        var answers = askTask.Result;
        await writeSse(new { questionStatus = new { id = askId, status = "answered" } });
        return PlanTools.FormatAnswers(parsedQuestions, answers);
    }

    private async Task<string> ExecuteContextAsync(string toolName, string argsJson, ToolCallContext ctx, Func<object, Task> writeSse)
    {
        await writeSse(new { tool = toolName, arg = FileTools.GetStringArg(argsJson, "name") });
        return _contextTools.Execute(toolName, argsJson, ctx.ChatId);
    }

    private async Task<string> WebSearchAsync(string argsJson, ToolCallContext ctx, Func<object, Task> writeSse)
    {
        await writeSse(new { tool = "web_search", arg = FileTools.GetStringArg(argsJson, "query") });

        // Модель сама выбирает глубину; галочка advanced — потолок-разрешение.
        // Если advanced не разрешён, любой запрос опускается до basic.
        var requestedAdvanced = FileTools.GetStringArg(argsJson, "depth") == "advanced";
        var useAdvanced = ctx.TavilyAdvanced && requestedAdvanced;

        var result = await _tavily.SearchAsync(
            FileTools.GetStringArg(argsJson, "query"), ctx.TavilyKey, useAdvanced);
        // Считаем по фактически использованной глубине (basic=1, advanced=2).
        if (!result.StartsWith("Ошибка"))
            _store.IncrementTavily(useAdvanced ? 2 : 1);
        return result;
    }

    private async Task<string> CreateDocumentAsync(string toolName, string argsJson, ToolCallContext ctx, Func<object, Task> writeSse)
    {
        await writeSse(new { tool = toolName, arg = FileTools.GetStringArg(argsJson, "path") });
        return _docGen.Execute(toolName, argsJson, ctx.WorkingDir, ctx.ProtectedPatterns);
    }

    private async Task<string> RunGenericToolAsync(string toolName, string argsJson, ToolCallContext ctx, Func<object, Task> writeSse)
    {
        await writeSse(new { tool = toolName, arg = FileTools.ArgSummary(argsJson) });

        return toolName == "fetch_url"
            ? await _webTools.FetchUrlAsync(FileTools.GetStringArg(argsJson, "url"))
            : _fileTools.Execute(toolName, argsJson, ctx.WorkingDir, ctx.ProtectedPatterns);
    }
}
