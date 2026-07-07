using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DeepSeekChat.Models;

namespace DeepSeekChat.Services;

/// <summary>
/// Бросается, когда модель пытаются дернуть, а API-ключ DeepSeek не задан.
/// Пользователь должен ввести его в Настройках → Подключение (значение хранится в chats.db).
/// </summary>
public class ApiKeyMissingException : InvalidOperationException
{
    public ApiKeyMissingException()
        : base("API-ключ DeepSeek не задан. Откройте Настройки → Подключение и сохраните ключ.") { }
}

public class DeepSeekService
{
    private readonly HttpClient _http;
    private readonly IConfiguration _config;
    private readonly ChatStore _store;
    private readonly ILogger<DeepSeekService> _logger;
    private readonly string _baseUrl;

    // Опции сериализации только для лога: читаемый отступ + кириллица как есть.
    private static readonly JsonSerializerOptions LogJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public DeepSeekService(HttpClient http, IConfiguration config, ChatStore store, ILogger<DeepSeekService> logger)
    {
        _http = http;
        _config = config;
        _store = store;
        _logger = logger;
        _baseUrl = config["DeepSeek:BaseUrl"] ?? "https://api.deepseek.com";
    }

    /// <summary>
    /// Возвращает актуальный API-ключ. Источник — БД (app_settings.deepseek_api_key),
    /// записывается из UI Настройки → Подключение. Fallback на конфиг — на случай
    /// старых установок, где ключ ещё лежит в appsettings.Local.json (миграция в БД
    /// делается на старте, см. Program.cs). Если нигде нет — бросаем понятное исключение.
    /// </summary>
    private string GetApiKey()
    {
        var key = _store.GetSetting("deepseek_api_key");
        if (string.IsNullOrWhiteSpace(key))
            key = _config["DeepSeek:ApiKey"];
        if (string.IsNullOrWhiteSpace(key))
            throw new ApiKeyMissingException();
        return key;
    }

    /// <summary>
    /// Запрашивает баланс пользователя у DeepSeek API.
    /// Возвращает строковое значение баланса и валюту (первой записи из balance_infos).
    /// </summary>
    public async Task<(string Balance, string Currency)> GetBalanceAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/user/balance");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GetApiKey());

        var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();

        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("balance_infos", out var infos) || infos.ValueKind != JsonValueKind.Array || infos.GetArrayLength() == 0)
            return ("0", "");

        var first = infos[0];
        var balance = first.TryGetProperty("total_balance", out var b) ? (b.GetString() ?? "0") : "0";
        var currency = first.TryGetProperty("currency", out var c) ? (c.GetString() ?? "") : "";
        return (balance, currency);
    }

    public async Task<string> ChatAsync(ChatRequest request, IReadOnlyList<DeepSeekMessage>? history = null)
    {
        var body = BuildRequestBody(request, history);
        body.Stream = false;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/chat/completions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GetApiKey());
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();

        var json = await resp.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<DeepSeekResponse>(json);

        return result?.Choices?.FirstOrDefault()?.Message?.Content
               ?? "Пустой ответ от модели";
    }

    public async IAsyncEnumerable<string> ChatStreamAsync(ChatRequest request, IReadOnlyList<DeepSeekMessage>? history = null)
    {
        var body = BuildRequestBody(request, history);
        body.Stream = true;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/chat/completions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GetApiKey());
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();

        using var stream = await resp.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);

        while (true)
        {
            var line = await reader.ReadLineAsync();
            if (line == null) break;
            if (!line.StartsWith("data: ")) continue;

            var json = line.Substring(6);
            if (json == "[DONE]") break;

            var chunk = JsonSerializer.Deserialize<DeepSeekStreamChunk>(json);
            var content = chunk?.Choices?.FirstOrDefault()?.Delta?.Content;
            if (!string.IsNullOrEmpty(content))
                yield return content;
        }
    }

    // Публичная сборка тела запроса (для tool-loop в эндпоинте).
    public DeepSeekRequest BuildChatBody(ChatRequest request, IReadOnlyList<DeepSeekMessage>? history = null)
        => BuildRequestBody(request, history);

    /// <summary>
    /// Один раунд стриминга: отдаёт текстовые куски через onContent, собирает
    /// возможные вызовы инструментов и финальную причину остановки.
    /// </summary>
    public async Task<RoundResult> StreamRoundAsync(DeepSeekRequest body, Func<string, Task> onContent, CancellationToken ct = default)
    {
        body.Stream = true;

        var requestJson = JsonSerializer.Serialize(body);

        // Лог точного тела запроса, которое уходит модели (что она реально получает).
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug(
                "DeepSeek → запрос (model={Model}, messages={Count}, tools={Tools}):\n{Body}",
                body.Model, body.Messages.Count, body.Tools?.Count ?? 0,
                JsonSerializer.Serialize(body, LogJsonOptions));

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/chat/completions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GetApiKey());
        req.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

        var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        var content = new StringBuilder();
        var acc = new Dictionary<int, ToolAccum>();
        string? finishReason = null;

        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            if (!line.StartsWith("data: ")) continue;

            var json = line.Substring(6);
            if (json == "[DONE]") break;

            DeepSeekStreamChunk? chunk;
            try { chunk = JsonSerializer.Deserialize<DeepSeekStreamChunk>(json); }
            catch { continue; }

            var choice = chunk?.Choices?.FirstOrDefault();
            if (choice == null) continue;
            if (choice.FinishReason != null) finishReason = choice.FinishReason;

            var delta = choice.Delta;
            if (delta == null) continue;

            if (!string.IsNullOrEmpty(delta.Content))
            {
                content.Append(delta.Content);
                await onContent(delta.Content!);
            }

            if (delta.ToolCalls != null)
            {
                foreach (var tc in delta.ToolCalls)
                {
                    if (!acc.TryGetValue(tc.Index, out var a))
                    {
                        a = new ToolAccum();
                        acc[tc.Index] = a;
                    }
                    if (tc.Id != null) a.Id = tc.Id;
                    if (tc.Function?.Name != null) a.Name = tc.Function.Name;
                    if (tc.Function?.Arguments != null) a.Arguments.Append(tc.Function.Arguments);
                }
            }
        }

        var toolCalls = acc.OrderBy(kv => kv.Key).Select(kv => new ToolCall
        {
            Id = kv.Value.Id,
            Type = "function",
            Function = new ToolCallFunction
            {
                Name = kv.Value.Name,
                Arguments = kv.Value.Arguments.ToString()
            }
        }).ToList();

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            var calls = string.Join(", ", toolCalls.Select(t => t.Function.Name));
            _logger.LogDebug("DeepSeek ← ответ: finish={Finish}, инструментов={Count} [{Calls}], текст={Len} симв.",
                finishReason, toolCalls.Count, calls, content.Length);
        }

        return new RoundResult
        {
            Content = content.ToString(),
            ToolCalls = toolCalls,
            FinishReason = finishReason
        };
    }

    private DeepSeekRequest BuildRequestBody(ChatRequest request, IReadOnlyList<DeepSeekMessage>? history = null)
    {
        var messages = new List<DeepSeekMessage>();
        var mode = request.Mode ?? "chat";
        var modeSection = $"Behavior:{mode}";

        // Статус рабочей директории — отдельной системной директивой.
        // Проверяем реальное существование папки при КАЖДОЙ отправке (источник
        // правды — серверная ФС, клиентский индикатор может устареть).
        // Три состояния: задана и доступна / задана, но пропала / не задана.
        var wd = (request.WorkingDir ?? "").Trim();
        var toolsEnabled = false;
        string workdirNote;
        if (string.IsNullOrWhiteSpace(wd))
        {
            workdirNote =
                "Рабочая директория проекта не задана. Если задача требует работы с файлами " +
                "(в том числе создание/копирование/удаление файлов, запуск команд через " +
                "run_powershell, генерация проектов dotnet/npm и т.п.) — попроси пользователя " +
                "указать папку проекта (кнопка «+» вверху приложения) и НИЧЕГО не выполняй " +
                "до того, как директория будет задана. Без неё нет безопасного места для " +
                "файлов: команды будут работать в папке самого приложения и могут испортить " +
                "его установку.";
        }
        else
        {
            bool exists;
            try { exists = Directory.Exists(wd); } catch { exists = false; }
            toolsEnabled = exists; // инструменты доступны только при валидной папке

            workdirNote = exists
                ? $"Рабочая директория проекта: {wd}\n" +
                  "Если пользователь явно не указал другой путь, все операции с файлами " +
                  "(чтение, создание, изменение) выполняй относительно этой директории."
                : $"Рабочая директория \"{wd}\" указана, но сейчас недоступна (папка не найдена). " +
                  "Сообщи об этом пользователю и не выполняй никаких файловых операций, " +
                  "пока путь не будет исправлен.";
        }
        messages.Add(new DeepSeekMessage { Role = "system", Content = workdirNote });

        // Текущая дата и время — отдельной системной директивой, формируется заново
        // при КАЖДОМ запросе (в истории не хранится). Модель сама не знает "сейчас",
        // а в длинных чатах легко теряет счёт дням — особенно критично для
        // web_search, где нужна реальная точка отсчёта "свежих" новостей.
        var now = DateTimeOffset.Now;
        var dayOfWeekRu = now.ToString("dddd", new CultureInfo("ru-RU"));
        var offset = now.Offset;
        var offsetStr = (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString("hh\\:mm");
        var dateNote = $"Текущая дата и время: {now:yyyy-MM-dd} ({dayOfWeekRu}), {now:HH:mm}, часовой пояс UTC{offsetStr}. " +
                       "Это источник истины о \"сегодня\"/\"сейчас\" — не полагайся на дату из своих знаний, " +
                       "особенно при поиске в интернете (web_search) и при упоминании \"последних\"/\"свежих\" событий.";
        messages.Add(new DeepSeekMessage { Role = "system", Content = dateNote });

        // Общий системный промпт (применяется ко всем режимам) — в истории не хранится.
        var commonPrompt = _config["Behavior:Common:SystemPrompt"];
        if (!string.IsNullOrWhiteSpace(commonPrompt))
            messages.Add(new DeepSeekMessage { Role = "system", Content = commonPrompt });

        // Системный промпт (из настроек режима) — в истории он не хранится.
        var systemPrompt = _config[$"{modeSection}:SystemPrompt"];
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            messages.Add(new DeepSeekMessage { Role = "system", Content = systemPrompt });

        if (history != null && history.Count > 0)
        {
            // Вся переписка чата, включая траекторию инструментов
            // (assistant с tool_calls и сообщения role=tool).
            messages.AddRange(history);
        }
        else
        {
            // Фоллбэк (например, для /api/chat без сохранённой истории).
            messages.Add(new DeepSeekMessage { Role = "user", Content = request.Message });
        }

        var body = new DeepSeekRequest
        {
            Model = request.Model,
            Messages = messages
        };

        // Инструменты: файловые — только при валидной рабочей директории;
        // веб-чтение (fetch_url) — всегда (не требует рабочей папки);
        // ask_user — только в режиме Plan (не имеет смысла в chat/code/custom).
        var tools = new List<ToolDefinition>();
        if (toolsEnabled) tools.AddRange(FileTools.Definitions);
        // Генерация Office-файлов (create_docx/create_xlsx) — тоже требует рабочей папки.
        if (toolsEnabled) tools.AddRange(DocumentGenerator.Definitions);
        tools.AddRange(WebTools.Definitions);
        if (string.Equals(mode, "plan", StringComparison.OrdinalIgnoreCase))
            tools.AddRange(PlanTools.Definitions);
        if (tools.Count > 0) body.Tools = tools;

        // ПРИМЕЧАНИЕ: раньше для режима code ставились body.Prefix="```" и
        // body.Stop=["```"]. Это обрывало любой ответ на первом же код-блоке
        // (stop-последовательность). Убрано — режим code теперь задаётся только
        // системным промптом (Behavior:Code:SystemPrompt). Полноценный
        // prefix-completion (если понадобится) делается через beta-эндпоинт и
        // флаг prefix на сообщении, а не этим способом.

        // Max tokens действует всегда (в thinking-режиме ограничивает и CoT).
        body.MaxTokens = request.MaxTokens
            ?? (_config[$"{modeSection}:MaxTokens"] is { } mtStr && int.TryParse(mtStr, out var mt) ? mt : 4096);

        if (request.Thinking)
        {
            // Thinking-режим: включаем размышления и уровень усилий.
            // DeepSeek в этом режиме игнорирует temperature/top_p/penalties —
            // поэтому их не отправляем.
            body.Thinking = new ThinkingConfig
            {
                Type = "enabled",
                ReasoningEffort = request.ReasoningEffort == "max" ? "max" : "high"
            };
        }
        else
        {
            // Явно выключаем (у моделей v4 thinking включён по умолчанию).
            body.Thinking = new ThinkingConfig { Type = "disabled" };

            body.Temperature = request.Temperature
                ?? (_config[$"{modeSection}:Temperature"] is { } tempStr && double.TryParse(tempStr, out var t) ? t : 1.0);
            body.TopP = request.TopP
                ?? (_config[$"{modeSection}:TopP"] is { } topPStr && double.TryParse(topPStr, out var tp) ? tp : 1.0);
            body.PresencePenalty = request.PresencePenalty
                ?? (_config[$"{modeSection}:PresencePenalty"] is { } ppStr && double.TryParse(ppStr, out var pp) ? pp : 0.0);
            body.FrequencyPenalty = request.FrequencyPenalty
                ?? (_config[$"{modeSection}:FrequencyPenalty"] is { } fpStr && double.TryParse(fpStr, out var fp) ? fp : 0.0);
        }

        return body;
    }

    // Аккумулятор фрагментов одного вызова инструмента из стрима.
    private sealed class ToolAccum
    {
        public string? Id;
        public string? Name;
        public StringBuilder Arguments = new();
    }
}

// Результат одного раунда стриминга.
public class RoundResult
{
    public string Content { get; set; } = "";
    public List<ToolCall> ToolCalls { get; set; } = new();
    public string? FinishReason { get; set; }
}
