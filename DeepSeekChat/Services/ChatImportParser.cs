using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeepSeekChat.Services;

/// <summary>
/// Парсер файлов экспорта чата. Поддерживает два формата:
/// - v2: Markdown с YAML-фронтматтером (текущий формат экспорта, .md)
/// - v1: JSON (старый формат, .json)
/// </summary>
public static class ChatImportParser
{
    public class Result
    {
        public string? Uuid { get; set; }
        public string Title { get; set; } = "Импортированный чат";
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public List<ImportedMessage> Messages { get; set; } = new();
    }

    public record ImportedMessage(string Role, string Content, string CreatedAt, string? ToolCallsJson = null, string? ToolCallId = null);

    public static Result Parse(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidDataException("Файл пустой");

        // Нормализуем переводы строк
        content = content.Replace("\r\n", "\n").Replace("\r", "\n");

        var trimmed = content.TrimStart();
        if (trimmed.StartsWith("{"))
            return ParseLegacyJson(trimmed);
        if (content.StartsWith("---\n"))
            return ParseMarkdown(content);

        throw new InvalidDataException("Неизвестный формат файла. Ожидается Markdown с фронтматтером или JSON экспорт DeepSeek Chat.");
    }

    // ----- v2: Markdown с YAML-фронтматтером -----

    private static Result ParseMarkdown(string content)
    {
        const string opener = "---\n";
        const string closer = "\n---\n";

        int fmStart = opener.Length;
        int fmEnd = content.IndexOf(closer, fmStart, StringComparison.Ordinal);
        if (fmEnd < 0)
            throw new InvalidDataException("Не найден закрывающий разделитель фронтматтера (---)");

        var fmText = content.Substring(fmStart, fmEnd - fmStart);
        int bodyStart = fmEnd + closer.Length;

        var fm = ParseFrontmatter(fmText);

        if (!fm.TryGetValue("format", out var format) || format != "deepseek-chat-export")
            throw new InvalidDataException("Файл не помечен как deepseek-chat-export");

        var result = new Result
        {
            Uuid = fm.GetValueOrDefault("uuid"),
            Title = string.IsNullOrWhiteSpace(fm.GetValueOrDefault("title")) ? "Импортированный чат" : fm["title"]!,
            CreatedAt = fm.GetValueOrDefault("createdAt") ?? DateTime.UtcNow.ToString("o"),
            UpdatedAt = fm.GetValueOrDefault("updatedAt") ?? ""
        };
        if (string.IsNullOrEmpty(result.UpdatedAt))
            result.UpdatedAt = result.CreatedAt;

        // Разбираем тело по заголовкам:
        //   "# user [ts]"
        //   "# assistant [ts]"
        //   "# tool [ts] id:<call_id>"     (v3+)
        var body = content.Substring(bodyStart);
        var headerRx = new Regex(@"^# (user|assistant|tool) \[([^\]]+)\](?:[ \t]+id:(\S+))?[ \t]*$", RegexOptions.Multiline);
        var fenceRx = new Regex(@"\n?```deepseek-tool-calls[ \t]*\n(.*?)\n```\s*$", RegexOptions.Singleline);
        var matches = headerRx.Matches(body);

        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            int contentStart = m.Index + m.Length;
            int contentEnd = (i + 1 < matches.Count) ? matches[i + 1].Index : body.Length;
            var msgContent = body.Substring(contentStart, contentEnd - contentStart).Trim('\n', ' ', '\t');
            var role = m.Groups[1].Value;
            var ts = m.Groups[2].Value;
            var callId = m.Groups[3].Success ? m.Groups[3].Value : null;

            string? toolCallsJson = null;
            if (role == "assistant")
            {
                var fenceMatch = fenceRx.Match(msgContent);
                if (fenceMatch.Success)
                {
                    toolCallsJson = fenceMatch.Groups[1].Value.Trim();
                    msgContent = msgContent.Substring(0, fenceMatch.Index).TrimEnd('\n', ' ', '\t');
                }
            }

            result.Messages.Add(new ImportedMessage(role, msgContent, ts, toolCallsJson, callId));
        }

        return result;
    }

    private static Dictionary<string, string> ParseFrontmatter(string text)
    {
        var dict = new Dictionary<string, string>();
        foreach (var line in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            int colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line.Substring(0, colon).Trim();
            var value = line.Substring(colon + 1).Trim();
            // Снимаем двойные кавычки, если есть
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value.Substring(1, value.Length - 2)
                             .Replace("\\\"", "\"")
                             .Replace("\\\\", "\\");
            }
            dict[key] = value;
        }
        return dict;
    }

    // ----- v1 (legacy): JSON -----

    private static Result ParseLegacyJson(string content)
    {
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        if (!root.TryGetProperty("format", out var fmtEl) || fmtEl.GetString() != "deepseek-chat-export")
            throw new InvalidDataException("Файл не помечен как deepseek-chat-export");

        var result = new Result();

        if (root.TryGetProperty("chat", out var chatEl))
        {
            if (chatEl.TryGetProperty("uuid", out var u)) result.Uuid = u.GetString();
            if (chatEl.TryGetProperty("title", out var t) && !string.IsNullOrWhiteSpace(t.GetString()))
                result.Title = t.GetString()!;
            if (chatEl.TryGetProperty("createdAt", out var c)) result.CreatedAt = c.GetString() ?? "";
            if (chatEl.TryGetProperty("updatedAt", out var u2)) result.UpdatedAt = u2.GetString() ?? "";
        }

        if (root.TryGetProperty("messages", out var msgsEl) && msgsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in msgsEl.EnumerateArray())
            {
                var role = m.TryGetProperty("role", out var r) ? r.GetString() ?? "" : "";
                var mcontent = m.TryGetProperty("content", out var cc) ? cc.GetString() ?? "" : "";
                var ts = m.TryGetProperty("createdAt", out var cAt) ? cAt.GetString() ?? "" : "";
                if (role == "user" || role == "assistant")
                    result.Messages.Add(new ImportedMessage(role, mcontent, ts));
            }
        }

        if (string.IsNullOrEmpty(result.CreatedAt)) result.CreatedAt = DateTime.UtcNow.ToString("o");
        if (string.IsNullOrEmpty(result.UpdatedAt)) result.UpdatedAt = result.CreatedAt;
        return result;
    }
}
