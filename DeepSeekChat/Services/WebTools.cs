using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using DeepSeekChat.Models;
using Serilog;

namespace DeepSeekChat.Services;

/// <summary>
/// Веб-инструменты для модели: чтение страницы по ссылке (fetch_url).
/// HTML очищается до читаемого текста. Только http/https, с таймаутом и лимитом размера.
/// </summary>
public class WebTools
{
    private readonly HttpClient _http;
    private readonly LimitsProvider _limits;

    public WebTools(HttpClient http, LimitsProvider limits)
    {
        _http = http;
        _limits = limits;
        // HttpClient.Timeout фиксируется первым запросом — в дальнейшем используем
        // per-request CancellationTokenSource, чтобы изменение настройки работало
        // без перезапуска. Базовый таймаут оставляем большим как «верхний потолок».
        _http.Timeout = TimeSpan.FromMinutes(5);
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (DeepSeekDevChat)");
    }

    public static List<ToolDefinition> Definitions => new()
    {
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "fetch_url",
                Description = "Загружает веб-страницу по URL (http/https) и возвращает её текстовое содержимое " +
                              "(HTML очищается до текста). Используй, когда пользователь дал ссылку или для ответа " +
                              "нужны данные со страницы.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        url = new { type = "string", description = "Полный URL страницы (http:// или https://)." }
                    },
                    required = new[] { "url" }
                }
            }
        }
    };

    public async Task<string> FetchUrlAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "Ошибка: пустой URL.";
        url = url.Trim();

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return "Ошибка: нужен абсолютный http/https URL.";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_limits.WebTimeoutSeconds));
            using var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode)
                return $"Ошибка: страница вернула HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}.";

            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
            var (bytes, bytesTruncated) = await ReadLimitedAsync(resp, _limits.WebMaxBytes, cts.Token);
            if (bytesTruncated)
                Log.Information(
                    "[limit-hit] fetch_url: загрузка обрезана до {Limit} байт (страница длиннее). limit=web_max_bytes, url={Url}",
                    _limits.WebMaxBytes, uri);
            var body = DecodeBody(bytes, resp.Content.Headers.ContentType);

            if (mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) || body.TrimStart().StartsWith("<"))
            {
                var (title, text) = HtmlToText(body);
                var header = (string.IsNullOrEmpty(title) ? "" : $"Заголовок: {title}\n") + $"URL: {uri}\n\n";
                return Truncate(header + text, uri.ToString());
            }

            // не-HTML (json/текст) — отдаём как есть
            return Truncate($"URL: {uri}\n\n" + body, uri.ToString());
        }
        catch (TaskCanceledException)
        {
            return "Ошибка: таймаут загрузки страницы.";
        }
        catch (Exception e)
        {
            return "Ошибка загрузки: " + e.Message;
        }
    }

    // Возвращает (данные, флаг обрезки по байтам). Флаг нужен только для лога — основная
    // логика поведения не меняется: при достижении maxBytes чтение прекращается.
    private static async Task<(byte[] Data, bool Truncated)> ReadLimitedAsync(HttpResponseMessage resp, long maxBytes, CancellationToken ct)
    {
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        long total = 0;
        int read;
        var truncated = false;
        while ((read = await s.ReadAsync(buf, ct)) > 0)
        {
            if (total + read > maxBytes)
            {
                ms.Write(buf, 0, (int)(maxBytes - total));
                truncated = true;
                break;
            }
            ms.Write(buf, 0, read);
            total += read;
        }
        return (ms.ToArray(), truncated);
    }

    private static string DecodeBody(byte[] bytes, MediaTypeHeaderValue? contentType)
    {
        try
        {
            var cs = contentType?.CharSet;
            if (!string.IsNullOrWhiteSpace(cs))
                return Encoding.GetEncoding(cs.Trim('"', ' ')).GetString(bytes);
        }
        catch { /* неизвестная кодировка — UTF-8 */ }
        return Encoding.UTF8.GetString(bytes);
    }

    private static (string title, string text) HtmlToText(string html)
    {
        var title = "";
        var tm = Regex.Match(html, "<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (tm.Success) title = WebUtility.HtmlDecode(tm.Groups[1].Value).Trim();

        // вырезаем неинформативные блоки
        html = Regex.Replace(html, "<(script|style|head|noscript|svg)[^>]*>.*?</\\1>", " ",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        html = Regex.Replace(html, "<!--.*?-->", " ", RegexOptions.Singleline);
        // блочные теги -> переносы строк
        html = Regex.Replace(html, "<(br|/p|/div|/li|/tr|/h[1-6]|/section|/article)[^>]*>", "\n",
            RegexOptions.IgnoreCase);
        // остальные теги убираем
        html = Regex.Replace(html, "<[^>]+>", " ");
        html = WebUtility.HtmlDecode(html);
        // схлопываем пробелы и лишние пустые строки
        html = Regex.Replace(html, "[ \\t]+", " ");
        html = Regex.Replace(html, "\\n\\s*\\n\\s*\\n+", "\n\n");
        return (title, html.Trim());
    }

    private string Truncate(string s, string url)
    {
        var limit = _limits.WebMaxOutputChars;
        if (s.Length <= limit) return s;
        Log.Information(
            "[limit-hit] fetch_url: текст обрезан до {Limit} символов (исходно ~{Actual}). limit=web_max_output_chars, url={Url}",
            limit, s.Length, url);
        return s.Substring(0, limit) + "\n…(обрезано)";
    }
}
