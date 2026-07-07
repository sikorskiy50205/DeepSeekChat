using DeepSeekChat.Models;

namespace DeepSeekChat.Endpoints;

/// <summary>
/// Общие утилиты подготовки истории чата для отправки в DeepSeek API — используются
/// и в live-стриме (<see cref="ChatEndpoints"/>), и в оценке размера запроса
/// (<see cref="ChatsEndpoints"/>), поэтому вынесены отдельно, а не продублированы.
/// </summary>
internal static class ChatHistoryUtils
{
    // Режет большие текстовые аргументы write_file/edit_file в истории —
    // полное содержимое в API повторно не уходит.
    public static void TruncateBulkToolCallArgs(List<ToolCall>? calls, int limit)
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

    // Подсчёт «размера» запроса для индикатора N% — сумма длин всего содержательного:
    // Content всех сообщений + Name/Arguments каждого tool-call (это тоже улетает в API).
    public static int ComputeRequestSize(List<DeepSeekMessage> messages)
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
}
