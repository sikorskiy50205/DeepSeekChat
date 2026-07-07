using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

/// <summary>
/// Лимиты/таймауты (Настройки → Лимиты / Таймауты / часть секции PowerShell).
/// Все ключи хранятся в ChatStore.app_settings и кэшируются в LimitsProvider.
/// GET возвращает полный набор; POST принимает любой подсет ключей, сохраняет
/// и инвалидирует кэш. Эндпоинт обслуживает обе секции UI (Лимиты и Таймауты).
/// Для удобства фронта группируем выдачу по секциям, но входной формат POST — плоский.
/// </summary>
public static class LimitsEndpoints
{
    private static readonly (string Key, string Group, long Min, long Max, Func<LimitsProvider, long> Read)[] LimitsSpec =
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

    public static void MapLimitsEndpoints(this WebApplication app)
    {
        app.MapGet("/api/limits", (LimitsProvider limits) =>
        {
            var data = new Dictionary<string, object>();
            foreach (var spec in LimitsSpec)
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
                var spec = LimitsSpec.FirstOrDefault(s => s.Key == kv.Key);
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
        // область сброса; без параметра — сбрасывает всё, что описано в LimitsSpec.
        // Реализация: удаляем строки из app_settings, после чего LimitsProvider при
        // следующем чтении вернёт значения по умолчанию из кода. Возвращаем актуальные
        // значения, чтобы клиент сразу обновил поля без второго запроса.
        app.MapPost("/api/limits/reset", (string? group, ChatStore store, LimitsProvider limits) =>
        {
            var validGroups = new HashSet<string> { "limits", "timeouts", "powershell" };
            if (!string.IsNullOrWhiteSpace(group) && !validGroups.Contains(group))
                return Results.BadRequest(new { error = "group должна быть одной из: limits, timeouts, powershell." });

            var targets = string.IsNullOrWhiteSpace(group)
                ? LimitsSpec
                : LimitsSpec.Where(s => s.Group == group).ToArray();

            foreach (var spec in targets)
                store.DeleteSetting(spec.Key);

            limits.Invalidate();

            var data = new Dictionary<string, object>();
            foreach (var spec in LimitsSpec)
                data[spec.Key] = spec.Read(limits);
            return Results.Ok(new { success = true, reset = targets.Length, values = data });
        });
    }
}
