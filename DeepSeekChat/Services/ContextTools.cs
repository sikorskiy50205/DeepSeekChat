using System.Text.Json;
using DeepSeekChat.Models;
using Serilog;

namespace DeepSeekChat.Services;

/// <summary>
/// Прикреплённые к чату файлы (папка context/&lt;chatId&gt;). Модель читает их лениво
/// инструментами list_context / read_context.
/// </summary>
public class ContextTools
{
    private readonly string _root;
    private readonly LimitsProvider _limits;

    public ContextTools(UserDataPaths paths, LimitsProvider limits)
    {
        _root = paths.ContextDir;
        _limits = limits;
    }

    private string ChatDir(long chatId) => Path.Combine(_root, chatId.ToString());

    // Папка контекста чата (для эндпоинтов «открыть в проводнике»).
    public string GetChatDir(long chatId) => ChatDir(chatId);

    // Удаление одного прикреплённого файла. Имя очищается от путей.
    public bool DeleteFile(long chatId, string name)
    {
        var safe = Path.GetFileName(name?.Trim() ?? "");
        if (string.IsNullOrWhiteSpace(safe)) return false;
        var full = Path.Combine(ChatDir(chatId), safe);
        if (!File.Exists(full)) return false;
        try { File.Delete(full); return true; }
        catch { return false; }
    }

    // Сохраняет вложение в папку контекста чата. Имя очищается от путей.
    public void SaveAttachment(long chatId, string name, string content)
    {
        var safe = Path.GetFileName(name?.Trim() ?? "");
        if (string.IsNullOrWhiteSpace(safe)) return;
        var dir = ChatDir(chatId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, safe), content ?? "");
    }

    public List<string> ListFileNames(long chatId)
    {
        var dir = ChatDir(chatId);
        if (!Directory.Exists(dir)) return new List<string>();
        return Directory.GetFiles(dir)
            .Select(Path.GetFileName)
            .Where(n => n != null)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList()!;
    }

    public void DeleteChatContext(long chatId)
    {
        var dir = ChatDir(chatId);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* не критично */ }
    }

    // Определения инструментов (добавляются, только если в папке чата есть файлы).
    public static List<ToolDefinition> Definitions => new()
    {
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "list_context",
                Description = "Список файлов, прикреплённых пользователем к этому чату (папка контекста).",
                Parameters = new { type = "object", properties = new { }, required = Array.Empty<string>() }
            }
        },
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "read_context",
                Description = "Читает прикреплённый к чату файл по имени (из папки контекста).",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        name = new { type = "string", description = "Имя прикреплённого файла." }
                    },
                    required = new[] { "name" }
                }
            }
        }
    };

    public string Execute(string toolName, string? argumentsJson, long chatId)
    {
        string? name = null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson!);
            if (doc.RootElement.TryGetProperty("name", out var n)) name = n.GetString();
        }
        catch { return "Ошибка: не удалось разобрать аргументы."; }

        return toolName switch
        {
            "list_context" => ListContext(chatId),
            "read_context" => ReadContext(chatId, name),
            _ => $"Ошибка: неизвестный инструмент \"{toolName}\"."
        };
    }

    private string ListContext(long chatId)
    {
        // Для модели сортируем по времени изменения (новые сверху) и показываем таймстемп.
        // Так при нескольких *.ocr.txt модель без подсказок берёт самый свежий — то, что
        // пользователь обычно имеет в виду под «что на скриншоте».
        // UI-список (ListFileNames) намеренно остаётся в алфавитном порядке — там стабильность важнее.
        var dir = ChatDir(chatId);
        if (!Directory.Exists(dir)) return "Прикреплённых файлов нет.";

        var files = Directory.GetFiles(dir)
            .Select(p => new FileInfo(p))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .ToList();
        if (files.Count == 0) return "Прикреплённых файлов нет.";

        var lines = files.Select(fi =>
            "  " + fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + "  " + fi.Name);
        return "Прикреплённые файлы (свежие сверху):\n" + string.Join("\n", lines);
    }

    private string ReadContext(long chatId, string? name)
    {
        var safe = Path.GetFileName(name?.Trim() ?? "");
        if (string.IsNullOrWhiteSpace(safe)) return "Ошибка: не указано имя файла.";
        var full = Path.Combine(ChatDir(chatId), safe);
        if (!File.Exists(full)) return $"Ошибка: прикреплённый файл не найден: {safe}";

        var info = new FileInfo(full);
        if (info.Length > _limits.ContextMaxReadBytes)
        {
            Log.Warning(
                "[limit-hit] read_context: файл превышает лимит {Limit} байт (фактически {Actual}). limit=context_max_read_bytes, chatId={ChatId}, name={Name}",
                _limits.ContextMaxReadBytes, info.Length, chatId, safe);
            return $"Ошибка: файл слишком большой ({info.Length} байт).";
        }

        try
        {
            var text = File.ReadAllText(full);
            var max = _limits.ContextMaxOutputChars;
            if (text.Length > max)
            {
                Log.Information(
                    "[limit-hit] read_context: вывод обрезан до {Limit} символов (исходно ~{Actual}). limit=context_max_output_chars, chatId={ChatId}, name={Name}",
                    max, text.Length, chatId, safe);
                text = text.Substring(0, max) + "\n…(обрезано)";
            }
            return text;
        }
        catch (Exception e) { return "Ошибка чтения: " + e.Message; }
    }
}
