using DeepSeekChat.Models;
using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace DeepSeekChat;

/// <summary>
/// Точка сборки веб-приложения DeepSeekChat. Используется обоими entry-point'ами:
///   - Program.cs (standalone-режим — Kestrel + Chrome --app);
///   - DeepSeekChat.Desktop (WPF-окно + WebView2).
/// </summary>
public static class DeepSeekHost
{
    /// <summary>
    /// Собирает <see cref="WebApplication"/> со всеми сервисами и зарегистрированными
    /// API-эндпоинтами. Не вызывает StartAsync — это делает caller (он же решает,
    /// какие URL слушать и как открывать UI).
    /// </summary>
    public static WebApplication BuildApp(string[] args, UserDataPaths userDataPaths)
    {
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

// Все логи ASP.NET идут через Serilog.
builder.Host.UseSerilog();

// Локальный конфиг ищем в user-data, а не рядом с exe — в Program Files на запись прав нет.
builder.Configuration.AddJsonFile(userDataPaths.LocalSettingsFile, optional: true, reloadOnChange: true);

// Делаем доступным через DI — ChatStore/ContextTools/эндпоинты возьмут оттуда конкретные пути.
builder.Services.AddSingleton(userDataPaths);

// Биндим настройки в строго типизированный класс
builder.Services.Configure<AppSettings>(builder.Configuration);

// Регистрируем HttpClient + DeepSeekService
builder.Services.AddHttpClient<DeepSeekService>();

// SQLite-хранилище чатов
builder.Services.AddSingleton<ChatStore>();

// Централизованный провайдер лимитов/таймаутов (читает app_settings, кэширует в памяти).
builder.Services.AddSingleton<LimitsProvider>();

// Файловые инструменты (function calling)
builder.Services.AddSingleton<FileTools>();

// Прикреплённые файлы (папка context/<chatId>)
builder.Services.AddSingleton<ContextTools>();

// Веб-инструменты (fetch_url)
builder.Services.AddHttpClient<WebTools>();

// Веб-поиск Tavily (web_search)
builder.Services.AddHttpClient<TavilyService>();

// PowerShell-инструмент + реестр подтверждений
builder.Services.AddSingleton<PowerShellTool>();
builder.Services.AddSingleton<ConfirmationRegistry>();

var app = builder.Build();

// Лог HTTP-запросов + сообщение о штатной остановке.
app.UseSerilogRequestLogging();

// Срабатывает при нормальном завершении процесса
AppDomain.CurrentDomain.ProcessExit += (_, __) => Log.Information("========== Application stopped ==========");

// Раздаём статику (index.html, style.css, chat.js, ripple.js).
// no-cache на всю статику: WebView2 (Chromium) при отсутствии заголовков применяет
// эвристическое кэширование (~10% от возраста файла по Last-Modified), из-за чего
// после релиза дочерние окна (например, «Настройки → Подключение») могут продолжать
// крутить старый JS/CSS до Ctrl+F5. С no-cache браузер каждый раз отправляет
// условный GET, а Kestrel отдаёт 304, если файл не менялся — трафик минимальный,
// а свежесть гарантирована.
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-cache";
    }
});

// ===== API: health-check (для индикатора подключения в шапке) =====
app.MapGet("/api/health", () => Results.Ok(new { ok = true, time = DateTime.UtcNow.ToString("o") }));

// ===== API: проверка рабочей директории =====
// Бэкенд работает на машине пользователя, поэтому Directory.Exists проверяет
// реальную локальную ФС. Браузер сам этого сделать не может.
app.MapPost("/api/workdir/validate", (WorkdirRequest req) =>
{
    var path = (req?.Path ?? "").Trim().Trim('"');
    if (string.IsNullOrWhiteSpace(path))
        return Results.Ok(new { valid = false, path = "", reason = "Пустой путь" });

    bool exists;
    string normalized = path;
    try
    {
        normalized = Path.GetFullPath(path);
        exists = Directory.Exists(normalized);
    }
    catch (Exception ex)
    {
        return Results.Ok(new { valid = false, path, reason = $"Некорректный путь: {ex.Message}" });
    }

    return exists
        ? Results.Ok(new { valid = true, path = normalized, reason = "" })
        : Results.Ok(new { valid = false, path = normalized, reason = "Папка не найдена" });
});

// ===== API: выбрать рабочую директорию через нативный диалог =====
// Браузер из соображений безопасности не отдаёт абсолютный путь к папке,
// поэтому открываем современный диалог выбора папки Windows (в стиле
// Проводника) на стороне сервера — это та же локальная машина. Возвращаем
// выбранный путь — фронт прогоняет его через обычный applyWorkdir
// (общий механизм назначения директории не меняется).
app.MapPost("/api/workdir/pick", () =>
{
    if (!OperatingSystem.IsWindows())
        return Results.Json(new { error = "Выбор папки доступен только на Windows." }, statusCode: 500);
    try
    {
        var path = FolderPicker.Pick("Выберите рабочую директорию проекта");
        if (string.IsNullOrWhiteSpace(path))
            return Results.Ok(new { cancelled = true, path = "" }); // нажали «Отмена»
        return Results.Ok(new { cancelled = false, path });
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = "Ошибка выбора папки: " + ex.Message }, statusCode: 500);
    }
});

// ===== API: настройки секции «Контекст» =====
// Тут живут: защищённые пути и настройки сжатия истории чата (режим + хвост).
const string DefaultChatCompactMode = "tail";
const int DefaultChatCompactTailCount = 25;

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

// ===== API: языки OCR (Tesseract.js) =====
// Список tesseract-кодов (rus, eng, fra…), которые фронт передаёт в Tesseract.recognize().
// Хранится CSV-строкой в app_settings.ocr_languages. Дефолт: "rus,eng".
const string DefaultOcrLanguages = "rus,eng";

static List<string> ParseOcrLanguages(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
    return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
              .Where(s => System.Text.RegularExpressions.Regex.IsMatch(s, "^[a-z_]{2,12}$"))
              .Distinct()
              .ToList();
}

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

// ===== API: лимиты / таймауты =====
// Все ключи хранятся в ChatStore.app_settings и кэшируются в LimitsProvider.
// GET возвращает полный набор; POST принимает любой подсетв ключей, сохраняет
// и инвалидирует кэш. Эндпоинт обслуживает обе секции UI (Лимиты и Таймауты).
// Для удобства фронта группируем выдачу по секциям, но входной формат POST — плоский.

(string Key, string Group, long Min, long Max, Func<LimitsProvider, long> Read)[] limitsSpec = new (string, string, long, long, Func<LimitsProvider, long>)[]
{
    // Запрос к модели
    ("max_request_chars",                  "limits",   1_000,     10_000_000, l => l.MaxRequestChars),
    ("history_tool_result_limit",          "limits",     100,        100_000, l => l.HistoryToolResultLimit),
    ("history_bulk_arg_limit",             "limits",      50,        100_000, l => l.HistoryBulkArgLimit),
    ("max_rounds",                         "limits",       5,            200, l => l.MaxRounds),

    // Файловые инструменты
    ("file_max_output_chars",              "limits",   5_000,        200_000, l => l.FileMaxOutputChars),
    ("file_max_read_bytes",                "limits",   1_024,    100L * 1024 * 1024, l => l.FileMaxReadBytes),
    ("file_max_edit_bytes",                "limits",   1_024,    100L * 1024 * 1024, l => l.FileMaxEditBytes),

    // Поиск
    ("search_max_file_bytes",              "limits",   1_024,    100L * 1024 * 1024, l => l.SearchMaxFileBytes),
    ("search_max_matches",                 "limits",       1,         10_000, l => l.SearchMaxMatches),
    ("find_max_results",                   "limits",       1,         10_000, l => l.FindMaxResults),

    // Веб / Tavily (только размерные)
    ("web_max_bytes",                      "limits",   1_024,    500L * 1024 * 1024, l => l.WebMaxBytes),
    ("web_max_output_chars",               "limits",   5_000,        200_000, l => l.WebMaxOutputChars),
    ("tavily_max_output_chars",            "limits",   5_000,        200_000, l => l.TavilyMaxOutputChars),
    ("tavily_per_result_chars",            "limits",     100,         50_000, l => l.TavilyPerResultChars),

    // Прикреплённые файлы
    ("context_max_read_bytes",             "limits",   1_024,    100L * 1024 * 1024, l => l.ContextMaxReadBytes),
    ("context_max_output_chars",           "limits",   5_000,        200_000, l => l.ContextMaxOutputChars),
    ("attachment_max_bytes",               "limits",   1_024,    100L * 1024 * 1024, l => l.AttachmentMaxBytes),

    // Таймауты
    ("web_timeout_seconds",                "timeouts",     1,          3_600, l => l.WebTimeoutSeconds),
    ("tavily_timeout_seconds",             "timeouts",     1,          3_600, l => l.TavilyTimeoutSeconds),
    ("health_ping_interval_ms",            "timeouts",  1_000,        600_000, l => l.HealthPingIntervalMs),
    ("health_ping_timeout_ms",             "timeouts",    500,         60_000, l => l.HealthPingTimeoutMs),

    // PowerShell (живут в секции PowerShell, отдаются и здесь — UI берёт оттуда).
    ("powershell_max_output_chars",        "powershell", 5_000,       200_000, l => l.PowerShellMaxOutputChars),
    ("powershell_timeout_seconds",         "powershell",     1,         3_600, l => l.PowerShellTimeoutSeconds),
    ("powershell_confirm_timeout_seconds", "powershell",     1,         3_600, l => l.PowerShellConfirmTimeoutSeconds),
};

app.MapGet("/api/limits", (LimitsProvider limits) =>
{
    var data = new Dictionary<string, object>();
    foreach (var spec in limitsSpec)
        data[spec.Key] = spec.Read(limits);
    return Results.Ok(data);
});

app.MapPost("/api/limits", async (HttpRequest request, ChatStore store, LimitsProvider limits) =>
{
    Dictionary<string, System.Text.Json.JsonElement>? body;
    try { body = await request.ReadFromJsonAsync<Dictionary<string, System.Text.Json.JsonElement>>(); }
    catch (Exception ex) { return Results.BadRequest(new { error = "Не удалось разобрать тело: " + ex.Message }); }
    if (body == null) return Results.BadRequest(new { error = "Пустое тело запроса" });

    foreach (var kv in body)
    {
        var spec = limitsSpec.FirstOrDefault(s => s.Key == kv.Key);
        if (spec.Key == null) continue; // неизвестный ключ — игнорируем тихо

        long parsed;
        if (kv.Value.ValueKind == System.Text.Json.JsonValueKind.Number)
        {
            if (!kv.Value.TryGetInt64(out parsed))
                return Results.BadRequest(new { error = $"{kv.Key}: некорректное число" });
        }
        else if (kv.Value.ValueKind == System.Text.Json.JsonValueKind.String
                 && long.TryParse(kv.Value.GetString(), out var p)) parsed = p;
        else return Results.BadRequest(new { error = $"{kv.Key}: ожидается число" });

        if (parsed < spec.Min || parsed > spec.Max)
            return Results.BadRequest(new { error = $"{kv.Key}: должно быть в диапазоне [{spec.Min}, {spec.Max}]" });

        store.SetSetting(spec.Key, parsed.ToString());
    }
    limits.Invalidate();
    return Results.Ok(new { success = true });
});

// Сброс значений к дефолтам. ?group=limits|timeouts|powershell ограничивает
// область сброса; без параметра — сбрасывает всё, что описано в limitsSpec.
// Реализация: удаляем строки из app_settings, после чего LimitsProvider при
// следующем чтении вернёт значения по умолчанию из кода. Возвращаем актуальные
// значения, чтобы клиент сразу обновил поля без второго запроса.
app.MapPost("/api/limits/reset", (string? group, ChatStore store, LimitsProvider limits) =>
{
    var validGroups = new HashSet<string> { "limits", "timeouts", "powershell" };
    if (!string.IsNullOrWhiteSpace(group) && !validGroups.Contains(group))
        return Results.BadRequest(new { error = "group должна быть одной из: limits, timeouts, powershell." });

    var targets = string.IsNullOrWhiteSpace(group)
        ? limitsSpec
        : limitsSpec.Where(s => s.Group == group).ToArray();

    foreach (var spec in targets)
        store.DeleteSetting(spec.Key);

    limits.Invalidate();

    var data = new Dictionary<string, object>();
    foreach (var spec in limitsSpec)
        data[spec.Key] = spec.Read(limits);
    return Results.Ok(new { success = true, reset = targets.Length, values = data });
});

// ===== API: тумблер PowerShell (Настройки → PowerShell) =====
app.MapGet("/api/powershell", (ChatStore store) =>
    Results.Ok(new { enabled = store.GetSetting("powershell_enabled") == "true" }));

app.MapPost("/api/powershell", (PowershellSettingsRequest req, ChatStore store) =>
{
    store.SetSetting("powershell_enabled", (req?.Enabled ?? false) ? "true" : "false");
    return Results.Ok(new { success = true });
});

// ===== API: настройки Tavily (Настройки → Подключение) =====
app.MapGet("/api/tavily", (ChatStore store) =>
{
    var (queries, credits) = store.GetTavilyUsage();
    return Results.Ok(new
    {
        enabled = store.GetSetting("tavily_enabled") == "true",
        apiKey = store.GetSetting("tavily_api_key") ?? "",
        advanced = store.GetSetting("tavily_advanced") == "true",
        queries,
        credits
    });
});

app.MapPost("/api/tavily", (TavilySettingsRequest req, ChatStore store) =>
{
    store.SetSetting("tavily_enabled", (req?.Enabled ?? false) ? "true" : "false");
    store.SetSetting("tavily_advanced", (req?.Advanced ?? false) ? "true" : "false");
    if (req?.ApiKey != null) // null = не менять ключ; "" = очистить
        store.SetSetting("tavily_api_key", req.ApiKey.Trim());
    return Results.Ok(new { success = true });
});

app.MapPost("/api/tavily/reset", (ChatStore store) =>
{
    store.ResetTavilyUsage();
    return Results.Ok(new { success = true });
});

// ===== API: подтверждение/отклонение команды =====
app.MapPost("/api/chat/confirm", (ConfirmRequest req, ConfirmationRegistry confirms) =>
{
    if (string.IsNullOrWhiteSpace(req?.Id))
        return Results.BadRequest(new { error = "Не указан id" });
    var ok = confirms.Resolve(req!.Id, req.Approved);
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
app.MapPost("/api/chat/stream", async (ChatRequest request, DeepSeekService service, ChatStore store, FileTools fileTools, WebTools webTools, PowerShellTool psTool, ConfirmationRegistry confirms, TavilyService tavily, ContextTools contextTools, LimitsProvider limits, HttpContext httpContext) =>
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
            TruncateBulkToolCallArgs(dm.ToolCalls, historyBulkArgLimit);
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
            var reqSize = ComputeRequestSize(body.Messages);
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

            // Выполняем каждый инструмент и возвращаем результат сообщением role=tool.
            foreach (var call in result.ToolCalls)
            {
                var toolName = call.Function.Name ?? "";
                var argsJson = call.Function.Arguments ?? "{}";
                string toolResult;

                if (toolName == "run_powershell")
                {
                    // Опасная операция — ждём явного подтверждения пользователя.
                    var command = FileTools.GetStringArg(argsJson, "command");
                    var (confirmId, confirmTask) = confirms.Create();
                    await WriteSse(new { confirm = new { id = confirmId, command } });

                    var done = await Task.WhenAny(confirmTask, Task.Delay(TimeSpan.FromSeconds(limits.PowerShellConfirmTimeoutSeconds)));
                    var approved = done == confirmTask && confirmTask.Result;
                    if (done != confirmTask) confirms.Cancel(confirmId); // таймаут

                    if (approved)
                    {
                        await WriteSse(new { confirmStatus = new { id = confirmId, status = "running" } });
                        toolResult = await psTool.RunAsync(command, request.WorkingDir);
                        await WriteSse(new { confirmStatus = new { id = confirmId, status = "done" } });
                    }
                    else
                    {
                        toolResult = "Команда отклонена пользователем — не выполнена.";
                        await WriteSse(new { confirmStatus = new { id = confirmId, status = "rejected" } });
                    }
                }
                else if (toolName == "list_context" || toolName == "read_context")
                {
                    await WriteSse(new { tool = toolName, arg = FileTools.GetStringArg(argsJson, "name") });
                    toolResult = contextTools.Execute(toolName, argsJson, chatId);
                }
                else if (toolName == "web_search")
                {
                    await WriteSse(new { tool = toolName, arg = FileTools.GetStringArg(argsJson, "query") });

                    // Модель сама выбирает глубину; галочка advanced — потолок-разрешение.
                    // Если advanced не разрешён, любой запрос опускается до basic.
                    var requestedAdvanced = FileTools.GetStringArg(argsJson, "depth") == "advanced";
                    var useAdvanced = tavilyAdvanced && requestedAdvanced;

                    toolResult = await tavily.SearchAsync(
                        FileTools.GetStringArg(argsJson, "query"), tavilyKey, useAdvanced);
                    // Считаем по фактически использованной глубине (basic=1, advanced=2).
                    if (!toolResult.StartsWith("Ошибка"))
                        store.IncrementTavily(useAdvanced ? 2 : 1);
                }
                else
                {
                    await WriteSse(new { tool = toolName, arg = FileTools.ArgSummary(argsJson) });

                    toolResult = toolName == "fetch_url"
                        ? await webTools.FetchUrlAsync(FileTools.GetStringArg(argsJson, "url"))
                        : fileTools.Execute(toolName, argsJson, request.WorkingDir, protectedPatterns);
                }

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
            TruncateBulkToolCallArgs(dm.ToolCalls, historyBulkArgLimit);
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

    var size = ComputeRequestSize(body.Messages);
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

// ===== API: служебная папка пользовательских данных =====

// Отдаёт где приложение хранит БД, логи и конфиг — для секции «О программе».
app.MapGet("/api/userdata", (UserDataPaths paths) =>
{
    return Results.Ok(new
    {
        isPortable = paths.IsPortable,
        root = paths.Root,
        logsDir = paths.LogsDir,
        databaseFile = paths.DatabaseFile,
        contextDir = paths.ContextDir
    });
});

// Открывает в проводнике корень данных, папку логов или папку с БД (с выделением файла).
app.MapPost("/api/userdata/open", (string? kind, UserDataPaths paths) =>
{
    string target;
    bool selectFile = false;
    switch (kind)
    {
        case "logs":     target = paths.LogsDir; break;
        case "db":       target = paths.DatabaseFile; selectFile = true; break;
        case null:
        case "":
        case "root":     target = paths.Root; break;
        default:
            return Results.BadRequest(new { error = "Неизвестный kind: " + kind });
    }

    try
    {
        if (selectFile && OperatingSystem.IsWindows() && File.Exists(target))
        {
            // /select подсветит файл в проводнике (БД отдельно открывать смысла нет).
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{target}\"");
        }
        else
        {
            var openPath = selectFile ? (Path.GetDirectoryName(target) ?? paths.Root) : target;
            if (!Directory.Exists(openPath))
                return Results.NotFound(new { error = "Папка не найдена: " + openPath });
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = openPath,
                UseShellExecute = true
            });
        }
        return Results.Ok(new { success = true });
    }
    catch (Exception e)
    {
        return Results.Json(new { error = "Не удалось открыть: " + e.Message }, statusCode: 500);
    }
});

// ===== API: баланс =====

// Последний сохранённый баланс из БД (без обращения к DeepSeek).
app.MapGet("/api/balance", (ChatStore store) =>
{
    var last = store.GetLastBalance();
    if (last == null) return Results.Ok((object?)null);
    return Results.Ok(new
    {
        id = last.Id,
        balance = last.Balance,
        currency = last.Currency,
        checkedAt = last.CheckedAt
    });
});

// Запросить актуальный баланс у DeepSeek и сохранить новую запись в историю.
app.MapPost("/api/balance/refresh", async (DeepSeekService service, ChatStore store) =>
{
    try
    {
        var (balance, currency) = await service.GetBalanceAsync();
        var rec = store.AddBalance(balance, currency);
        return Results.Ok(new
        {
            id = rec.Id,
            balance = rec.Balance,
            currency = rec.Currency,
            checkedAt = rec.CheckedAt
        });
    }
    catch (HttpRequestException ex)
    {
        return Results.Json(new { error = $"Ошибка API DeepSeek: {ex.Message}" }, statusCode: 502);
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = $"Ошибка: {ex.Message}" }, statusCode: 500);
    }
});

// История балансов (последние 100 записей, новые сверху).
app.MapGet("/api/balance/history", (ChatStore store) =>
{
    var list = store.GetBalanceHistory(100).Select(b => new
    {
        id = b.Id,
        balance = b.Balance,
        currency = b.Currency,
        checkedAt = b.CheckedAt
    });
    return Results.Ok(list);
});

// Очистить таблицу истории.
app.MapDelete("/api/balance/history", (ChatStore store) =>
{
    store.ClearBalanceHistory();
    return Results.Ok(new { success = true });
});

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

// ===== API: получить настройки =====
app.MapGet("/api/settings", (IConfiguration config, ChatStore store) =>
{
    var deepSeek = config.GetSection("DeepSeek");
    var appUi = config.GetSection("App");

    static object ReadBehaviorMode(IConfiguration config, string mode)
    {
        var section = config.GetSection($"Behavior:{mode}");
        return new
        {
            systemPrompt = section["SystemPrompt"] ?? "",
            temperature = section["Temperature"] ?? "1",
            topP = section["TopP"] ?? "1",
            maxTokens = section["MaxTokens"] ?? "8192",
            presencePenalty = section["PresencePenalty"] ?? "0",
            frequencyPenalty = section["FrequencyPenalty"] ?? "0"
        };
    }

    // ApiKey хранится в БД, а не в конфиге (чтобы репо можно было шарить без утечки секрета).
    // Fallback на конфиг — только на случай старых установок, миграция в БД делается на старте.
    var apiKeyFromDb = store.GetSetting("deepseek_api_key");
    var effectiveApiKey = !string.IsNullOrWhiteSpace(apiKeyFromDb) ? apiKeyFromDb : (deepSeek["ApiKey"] ?? "");

    return Results.Ok(new
    {
        deepSeek = new
        {
            apiKey = effectiveApiKey,
            baseUrl = deepSeek["BaseUrl"] ?? "https://api.deepseek.com",
            defaultModel = deepSeek["DefaultModel"] ?? "deepseek-v4-flash",
            models = string.Join(", ", deepSeek.GetSection("Models").Get<List<string>>() ?? new List<string> { "deepseek-v4-flash", "deepseek-v4-pro" }),
            defaultMode = deepSeek["DefaultMode"] ?? "chat"
        },
        behavior = new
        {
            common = new { systemPrompt = config["Behavior:Common:SystemPrompt"] ?? "" },
            chat = ReadBehaviorMode(config, "Chat"),
            code = ReadBehaviorMode(config, "Code"),
            custom = ReadBehaviorMode(config, "Custom")
        },
        app = new
        {
            theme = appUi["Theme"] ?? "dark",
            leftPanelWidth = int.TryParse(appUi["LeftPanelWidth"], out var w) ? w : 250
        }
    });
});

// ===== API: сохранить настройки =====
app.MapPost("/api/settings", async (HttpRequest request, ChatStore store, UserDataPaths paths) =>
{
    try
    {
        var body = await request.ReadFromJsonAsync<Dictionary<string, object>>();
        if (body == null)
            return Results.BadRequest(new { error = "Пустое тело запроса" });

        // ApiKey — отдельной веткой в БД, не в JSON. Это позволяет коммитить
        // appsettings.Local.json (или удалять его) без утечки секрета.
        if (body.TryGetValue("apiKey", out var apiKeyValRaw))
        {
            var apiKeyStr = (apiKeyValRaw?.ToString() ?? "").Trim();
            store.SetSetting("deepseek_api_key", apiKeyStr);
        }

        var localPath = paths.LocalSettingsFile;

        var localJson = "{}";
        if (File.Exists(localPath))
            localJson = await File.ReadAllTextAsync(localPath);

        using var doc = System.Text.Json.JsonDocument.Parse(localJson);
        using var stream = new MemoryStream();
        using var writer = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions
        {
            Indented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

        writer.WriteStartObject();

        var root = doc.RootElement;

        // DeepSeek
        writer.WritePropertyName("DeepSeek");
        writer.WriteStartObject();

        var hasDeepSeek = root.TryGetProperty("DeepSeek", out var existingDeepSeek);

        // ApiKey в JSON больше не пишем — он живёт в БД (см. ветку выше).
        // Если в существующем appsettings.Local.json остался старый ApiKey, его не переносим:
        // на старте приложения сделана миграция этого значения в БД, дальше JSON-копия не нужна.

        if (body.TryGetValue("baseUrl", out var baseUrl))
            writer.WriteString("BaseUrl", baseUrl.ToString());
        else if (hasDeepSeek && existingDeepSeek.TryGetProperty("BaseUrl", out var existingBaseUrl))
        {
            writer.WritePropertyName("BaseUrl");
            existingBaseUrl.WriteTo(writer);
        }

        if (body.TryGetValue("defaultModel", out var defaultModel))
            writer.WriteString("DefaultModel", defaultModel.ToString());
        else if (hasDeepSeek && existingDeepSeek.TryGetProperty("DefaultModel", out var existingDefaultModel))
        {
            writer.WritePropertyName("DefaultModel");
            existingDefaultModel.WriteTo(writer);
        }

        if (body.TryGetValue("models", out var models))
        {
            writer.WritePropertyName("Models");
            writer.WriteStartArray();
            foreach (var m in models.ToString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                writer.WriteStringValue(m);
            writer.WriteEndArray();
        }
        else if (hasDeepSeek && existingDeepSeek.TryGetProperty("Models", out var existingModels))
        {
            writer.WritePropertyName("Models");
            existingModels.WriteTo(writer);
        }

        if (body.TryGetValue("defaultMode", out var defaultMode))
            writer.WriteString("DefaultMode", defaultMode.ToString());
        else if (hasDeepSeek && existingDeepSeek.TryGetProperty("DefaultMode", out var existingDefaultMode))
        {
            writer.WritePropertyName("DefaultMode");
            existingDefaultMode.WriteTo(writer);
        }

        writer.WriteEndObject(); // DeepSeek

        // Behavior
        writer.WritePropertyName("Behavior");
        writer.WriteStartObject();

        var hasBehavior = root.TryGetProperty("Behavior", out var existingBehavior);

        writer.WritePropertyName("Common");
        writer.WriteStartObject();
        if (body.TryGetValue("commonSystemPrompt", out var commonPrompt))
        {
            writer.WriteString("SystemPrompt", commonPrompt?.ToString() ?? "");
        }
        else if (existingBehavior.ValueKind != System.Text.Json.JsonValueKind.Undefined
                 && existingBehavior.TryGetProperty("Common", out var existingCommon)
                 && existingCommon.TryGetProperty("SystemPrompt", out var existingCommonPrompt))
        {
            writer.WritePropertyName("SystemPrompt");
            existingCommonPrompt.WriteTo(writer);
        }
        writer.WriteEndObject();

        WriteBehaviorMode(writer, body, existingBehavior, "Chat");
        WriteBehaviorMode(writer, body, existingBehavior, "Code");
        WriteBehaviorMode(writer, body, existingBehavior, "Custom");

        writer.WriteEndObject(); // Behavior

        // App
        writer.WritePropertyName("App");
        writer.WriteStartObject();

        var hasApp = root.TryGetProperty("App", out var existingApp);

        if (body.TryGetValue("theme", out var theme))
            writer.WriteString("Theme", theme.ToString());
        else if (hasApp && existingApp.TryGetProperty("Theme", out var existingTheme))
        {
            writer.WritePropertyName("Theme");
            existingTheme.WriteTo(writer);
        }

        if (body.TryGetValue("leftPanelWidth", out var leftPanelWidth) && int.TryParse(leftPanelWidth.ToString(), out var w))
            writer.WriteNumber("LeftPanelWidth", w);
        else if (hasApp && existingApp.TryGetProperty("LeftPanelWidth", out var existingWidth))
        {
            writer.WritePropertyName("LeftPanelWidth");
            existingWidth.WriteTo(writer);
        }

        writer.WriteEndObject(); // App

        writer.WriteEndObject();
        writer.Flush();

        stream.Position = 0;
        var newJson = new StreamReader(stream).ReadToEnd();
        await File.WriteAllTextAsync(localPath, newJson);

        return Results.Ok(new { success = true });
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = $"Ошибка сохранения: {ex.Message}" }, statusCode: 500);
    }
});
    return app;
    }

    // ===== Хелперы, использовавшиеся в Program.cs как static-функции верхнего уровня =====
static void SanitizeHistoryForApi(List<DeepSeekMessage> history, Microsoft.Extensions.Logging.ILogger logger, long chatId)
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

static void TruncateBulkToolCallArgs(List<ToolCall>? calls, int limit)
{
    if (calls == null || calls.Count == 0) return;
    foreach (var call in calls)
    {
        var args = call.Function?.Arguments;
        if (string.IsNullOrEmpty(args)) continue;

        System.Text.Json.Nodes.JsonNode? node;
        try { node = System.Text.Json.Nodes.JsonNode.Parse(args); }
        catch { continue; }
        if (node is not System.Text.Json.Nodes.JsonObject obj) continue;

        var changed = false;
        foreach (var key in new[] { "content", "old_string", "new_string" })
        {
            if (!obj.TryGetPropertyValue(key, out var v)) continue;
            if (v is not System.Text.Json.Nodes.JsonValue jv) continue;
            if (!jv.TryGetValue<string>(out var s) || s == null) continue;
            if (s.Length <= limit) continue;
            obj[key] = s.Substring(0, limit) + "\n…(контент обрезан в истории — перечитай файл через read_file)";
            changed = true;
        }
        if (changed) call.Function!.Arguments = obj.ToJsonString();
    }
}

// Сворачивает tool_calls в массив { name, arg } для UI-плашек в истории чата.
// arg выбирается по тому же принципу, что и при живом стриминге (см. SSE):
// human-friendly параметр инструмента (path/query/command/...).
static object[] ExtractToolCallSummaries(string? toolCallsJson)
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

// Подсчёт «размера» запроса для индикатора N% — сумма длин всего содержательного:
// Content всех сообщений + Name/Arguments каждого tool-call (это тоже улетает в API).
static int ComputeRequestSize(List<DeepSeekMessage> messages)
{
    int total = 0;
    foreach (var m in messages)
    {
        total += m.Content?.Length ?? 0;
        if (m.ToolCalls != null)
            foreach (var tc in m.ToolCalls)
            {
                total += tc.Function?.Name?.Length ?? 0;
                total += tc.Function?.Arguments?.Length ?? 0;
            }
    }
    return total;
}

static void WriteBehaviorMode(System.Text.Json.Utf8JsonWriter writer, Dictionary<string, object> body, System.Text.Json.JsonElement existingBehavior, string mode)
{
    writer.WritePropertyName(mode);
    writer.WriteStartObject();

    var fields = new[] { "SystemPrompt", "Temperature", "TopP", "MaxTokens", "PresencePenalty", "FrequencyPenalty" };
    var camelFields = new[] { "systemPrompt", "temperature", "topP", "maxTokens", "presencePenalty", "frequencyPenalty" };

    for (int i = 0; i < fields.Length; i++)
    {
        if (body.TryGetValue($"{mode}{fields[i]}", out var val)
            || body.TryGetValue($"{mode.ToLower()}{fields[i]}", out val)
            || body.TryGetValue(camelFields[i], out val))
        {
            writer.WriteString(fields[i], val.ToString());
        }
        else if (existingBehavior.ValueKind != System.Text.Json.JsonValueKind.Undefined
                 && existingBehavior.TryGetProperty(mode, out var existingMode)
                 && existingMode.TryGetProperty(fields[i], out var existingVal))
        {
            writer.WritePropertyName(fields[i]);
            existingVal.WriteTo(writer);
        }
    }

    writer.WriteEndObject();
}

static string SanitizeFileName(string name)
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
static string QuoteYaml(string? s)
{
    if (s == null) return "\"\"";
    return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
}
