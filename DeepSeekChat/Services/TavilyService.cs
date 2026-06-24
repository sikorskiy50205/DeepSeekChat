using System.Text;
using System.Text.Json;
using DeepSeekChat.Models;
using Serilog;

namespace DeepSeekChat.Services;

/// <summary>
/// Веб-поиск через Tavily (api.tavily.com). Инструмент web_search.
/// </summary>
public class TavilyService
{
    private readonly HttpClient _http;
    private readonly LimitsProvider _limits;

    public TavilyService(HttpClient http, LimitsProvider limits)
    {
        _http = http;
        _limits = limits;
        // См. WebTools — Timeout фиксируем большой, реальный таймаут идёт CTS.
        _http.Timeout = TimeSpan.FromMinutes(5);
    }

    public static ToolDefinition Definition => new()
    {
        Function = new ToolFunctionDef
        {
            Name = "web_search",
            Description = "Ищет актуальную информацию в интернете (через Tavily). Используй, когда нужны свежие " +
                          "данные, которых нет в твоих знаниях, либо факты/новости из интернета. Возвращает краткий " +
                          "ответ и список источников со ссылками.",
            Parameters = new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Поисковый запрос." },
                    depth = new
                    {
                        type = "string",
                        @enum = new[] { "basic", "advanced" },
                        description = "Глубина поиска. \"basic\" (по умолчанию) — быстро и дёшево, для простых запросов. " +
                                      "\"advanced\" — тщательнее, но дороже; бери для сложных/глубоких тем. " +
                                      "Если advanced не разрешён в настройках, запрос автоматически выполнится как basic."
                    }
                },
                required = new[] { "query" }
            }
        }
    };

    public async Task<string> SearchAsync(string? query, string apiKey, bool advanced)
    {
        if (string.IsNullOrWhiteSpace(query))
            return "Ошибка: пустой поисковый запрос.";
        if (string.IsNullOrWhiteSpace(apiKey))
            return "Ошибка: не задан Tavily API ключ.";

        var reqBody = new
        {
            api_key = apiKey,
            query,
            search_depth = advanced ? "advanced" : "basic",
            max_results = 5,
            include_answer = true
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search")
            {
                Content = new StringContent(JsonSerializer.Serialize(reqBody), Encoding.UTF8, "application/json")
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_limits.TavilyTimeoutSeconds));
            using var resp = await _http.SendAsync(req, cts.Token);
            var json = await resp.Content.ReadAsStringAsync(cts.Token);

            if (!resp.IsSuccessStatusCode)
                return $"Ошибка Tavily: HTTP {(int)resp.StatusCode}. {Trim(json, 300)}";

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var sb = new StringBuilder();
            if (root.TryGetProperty("answer", out var ans) && ans.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(ans.GetString()))
            {
                sb.Append("Ответ: ").Append(ans.GetString()!.Trim()).Append("\n\n");
            }

            sb.Append("Источники:\n");
            var n = 0;
            var perResultTruncated = 0;
            if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in results.EnumerateArray())
                {
                    n++;
                    var title = r.TryGetProperty("title", out var t) ? t.GetString() : "";
                    var url = r.TryGetProperty("url", out var u) ? u.GetString() : "";
                    var content = r.TryGetProperty("content", out var c) ? c.GetString() : "";
                    sb.Append(n).Append(". ").Append(title).Append('\n');
                    sb.Append("   ").Append(url).Append('\n');
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        var trimmed = content!.Trim();
                        if (trimmed.Length > _limits.TavilyPerResultChars) perResultTruncated++;
                        sb.Append("   ").Append(Trim(trimmed, _limits.TavilyPerResultChars)).Append('\n');
                    }
                }
            }
            if (n == 0) sb.Append("(ничего не найдено)");

            // Один свёрнутый лог на все обрезанные сниппеты — без построчного спама.
            if (perResultTruncated > 0)
                Log.Information(
                    "[limit-hit] web_search: {Count}/{Total} сниппетов обрезаны до {Limit} символов. limit=tavily_per_result_chars, query=\"{Query}\"",
                    perResultTruncated, n, _limits.TavilyPerResultChars, query);

            var output = sb.ToString();
            if (output.Length > _limits.TavilyMaxOutputChars)
                Log.Information(
                    "[limit-hit] web_search: общий вывод обрезан до {Limit} символов (исходно ~{Actual}). limit=tavily_max_output_chars, query=\"{Query}\"",
                    _limits.TavilyMaxOutputChars, output.Length, query);

            return Trim(output, _limits.TavilyMaxOutputChars);
        }
        catch (TaskCanceledException)
        {
            return "Ошибка Tavily: таймаут запроса.";
        }
        catch (Exception e)
        {
            return "Ошибка Tavily: " + e.Message;
        }
    }

    private static string Trim(string s, int max)
        => s.Length <= max ? s : s.Substring(0, max) + "…";
}
