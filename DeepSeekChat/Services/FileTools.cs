using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeepSeekChat.Models;
using Serilog;

namespace DeepSeekChat.Services;

/// <summary>
/// Файловые инструменты для модели: list_dir, read_file, write_file.
/// Все операции строго внутри рабочей директории — побеги через ".." отклоняются.
/// </summary>
public class FileTools
{
    private readonly LimitsProvider _limits;
    private readonly AttachmentExtractor _extractor;
    public FileTools(LimitsProvider limits, AttachmentExtractor extractor)
    {
        _limits = limits;
        _extractor = extractor;
    }

    // Лимиты берутся из LimitsProvider (настройки) — меняются без перезапуска.
    private long MaxReadBytes        => _limits.FileMaxReadBytes;
    private int  MaxOutputChars      => _limits.FileMaxOutputChars;
    private long MaxEditBytes        => _limits.FileMaxEditBytes;
    private long MaxSearchFileBytes  => _limits.SearchMaxFileBytes;
    private int  MaxSearchMatches    => _limits.SearchMaxMatches;
    private int  MaxFindResults      => _limits.FindMaxResults;

    // Папки, которые пропускаем при поиске (мусор/служебные).
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", "bin", "obj", ".vs", ".vscode",
        ".idea", "dist", "build", "out", "packages", ".dschat-backups"
    };

    // Значение по умолчанию для защищённых путей/расширений (только чтение).
    public const string DefaultProtected = "bin, obj, .git, .vs, *.dll, *.exe, *.pdb";

    // Разбирает строку настройки в список паттернов.
    public static List<string> ParseProtected(string? raw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        foreach (var part in raw.Split(new[] { ',', ';', '\n', '\r' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            list.Add(part);
        return list;
    }

    // Защищён ли путь от изменения (совпадение с паттерном: имя папки/префикс пути/расширение).
    public static bool IsPathProtected(string? relative, IReadOnlyList<string> patterns)
    {
        if (string.IsNullOrWhiteSpace(relative) || patterns.Count == 0) return false;

        var rel = relative.Replace('\\', '/').Trim().TrimStart('/');
        var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var fileName = segments.Length > 0 ? segments[^1] : rel;

        foreach (var raw in patterns)
        {
            var p = raw.Trim();
            if (p.Length == 0) continue;

            // Явное расширение: "*.dll"
            if (p.StartsWith("*."))
            {
                if (fileName.EndsWith(p.Substring(1), StringComparison.OrdinalIgnoreCase)) return true;
                continue;
            }

            // Путь с разделителем: префикс ("src/secret")
            var token = p.Replace('\\', '/').TrimEnd('/');
            if (token.Contains('/'))
            {
                if (string.Equals(rel, token, StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith(token + "/", StringComparison.OrdinalIgnoreCase)) return true;
                continue;
            }

            // Иначе — имя сегмента (папка/файл, в т.ч. ".git") в любом месте пути,
            // плюс проверка как расширения для записей вида ".dll".
            foreach (var seg in segments)
                if (string.Equals(seg, token, StringComparison.OrdinalIgnoreCase)) return true;
            if (token.StartsWith(".") && fileName.EndsWith(token, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    // Определения инструментов, отправляемые в DeepSeek (поле "tools").
    public static List<ToolDefinition> Definitions => new()
    {
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "list_dir",
                Description = "Возвращает список файлов и подпапок внутри рабочей директории проекта.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new
                        {
                            type = "string",
                            description = "Относительный путь от корня проекта. Пусто или \".\" — корень."
                        }
                    },
                    required = Array.Empty<string>()
                }
            }
        },
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "read_file",
                Description = "Читает содержимое текстового файла из рабочей директории проекта. " +
                              "Также понимает .docx, .xlsx и .pdf — извлекает из них текст автоматически " +
                              "(для отсканированных PDF без текстового слоя текст недоступен).",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new
                        {
                            type = "string",
                            description = "Относительный путь к файлу от корня проекта."
                        }
                    },
                    required = new[] { "path" }
                }
            }
        },
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "write_file",
                Description = "Создаёт новый файл или перезаписывает существующий в рабочей директории проекта. " +
                              "Недостающие папки создаются автоматически. Указывай ПОЛНОЕ итоговое содержимое файла.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new
                        {
                            type = "string",
                            description = "Относительный путь к файлу от корня проекта."
                        },
                        content = new
                        {
                            type = "string",
                            description = "Полное содержимое файла (целиком, не фрагмент)."
                        }
                    },
                    required = new[] { "path", "content" }
                }
            }
        },
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "delete_file",
                Description = "Удаляет файл из рабочей директории проекта. Операция откатывается " +
                              "(содержимое восстанавливается).",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string", description = "Относительный путь к удаляемому файлу." }
                    },
                    required = new[] { "path" }
                }
            }
        },
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "rename",
                Description = "Переименовывает или перемещает файл внутри рабочей директории проекта. " +
                              "Путь назначения не должен уже существовать. Операция откатывается.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string", description = "Текущий относительный путь файла." },
                        new_path = new { type = "string", description = "Новый относительный путь файла." }
                    },
                    required = new[] { "path", "new_path" }
                }
            }
        },
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "edit_file",
                Description = "Точечно изменяет существующий файл: заменяет точное вхождение old_string на new_string, " +
                              "не переписывая файл целиком. old_string должен совпадать ПОБУКВЕННО (включая пробелы и отступы) " +
                              "и по умолчанию встречаться ровно один раз — иначе добавь контекста или укажи replace_all=true.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string", description = "Относительный путь к файлу от корня проекта." },
                        old_string = new { type = "string", description = "Точный фрагмент, который нужно заменить." },
                        new_string = new { type = "string", description = "На что заменить (может быть пустым для удаления фрагмента)." },
                        replace_all = new { type = "boolean", description = "Заменить все вхождения (по умолчанию false)." }
                    },
                    required = new[] { "path", "old_string", "new_string" }
                }
            }
        },
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "search_text",
                Description = "Ищет подстроку в содержимом текстовых файлов проекта (без учёта регистра). " +
                              "Возвращает совпадения в формате путь:строка: текст. Пропускает служебные папки и бинарные файлы.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        query = new { type = "string", description = "Искомая подстрока." },
                        path = new { type = "string", description = "Необязательно: подпапка для ограничения поиска (от корня проекта)." },
                        glob = new { type = "string", description = "Необязательно: маска имени файла, напр. *.cs" }
                    },
                    required = new[] { "query" }
                }
            }
        },
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "find_files",
                Description = "Ищет файлы по имени или маске (glob, напр. *.cs или Program*) в проекте.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        pattern = new { type = "string", description = "Имя/подстрока или glob-маска (* и ?)." },
                        path = new { type = "string", description = "Необязательно: подпапка для ограничения поиска." }
                    },
                    required = new[] { "pattern" }
                }
            }
        }
    };

    // Диспетчер: имя инструмента + JSON-аргументы -> текстовый результат для модели.
    public string Execute(string toolName, string? argumentsJson, string? workingDir, IReadOnlyList<string>? protectedPatterns = null)
    {
        if (string.IsNullOrWhiteSpace(workingDir))
            return "Ошибка: рабочая директория не задана.";

        string? path = null, content = null, query = null, pattern = null, glob = null;
        string? oldString = null, newString = null, newPath = null;
        var replaceAll = false;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson!);
            var root = doc.RootElement;
            if (root.TryGetProperty("path", out var p)) path = p.GetString();
            if (root.TryGetProperty("content", out var c)) content = c.GetString();
            if (root.TryGetProperty("query", out var q)) query = q.GetString();
            if (root.TryGetProperty("pattern", out var pt)) pattern = pt.GetString();
            if (root.TryGetProperty("glob", out var g)) glob = g.GetString();
            if (root.TryGetProperty("old_string", out var os)) oldString = os.GetString();
            if (root.TryGetProperty("new_string", out var ns)) newString = ns.GetString();
            if (root.TryGetProperty("new_path", out var np)) newPath = np.GetString();
            if (root.TryGetProperty("replace_all", out var ra) &&
                (ra.ValueKind == JsonValueKind.True || ra.ValueKind == JsonValueKind.False))
                replaceAll = ra.GetBoolean();
        }
        catch
        {
            return "Ошибка: не удалось разобрать аргументы инструмента.";
        }

        // Защита от изменения: чтение/поиск разрешены всегда, модификация — нет.
        var prot = protectedPatterns ?? (IReadOnlyList<string>)Array.Empty<string>();
        if (toolName is "write_file" or "edit_file" or "delete_file")
        {
            if (IsPathProtected(path, prot))
                return $"Ошибка: путь \"{path}\" защищён настройками (Настройки → Контекст) — разрешено только чтение, изменение/удаление запрещено.";
        }
        else if (toolName == "rename")
        {
            if (IsPathProtected(path, prot))
                return $"Ошибка: путь \"{path}\" защищён настройками — переименование/перемещение запрещено.";
            if (IsPathProtected(newPath, prot))
                return $"Ошибка: путь назначения \"{newPath}\" защищён настройками.";
        }

        return toolName switch
        {
            "list_dir" => ListDir(workingDir!, path),
            "read_file" => ReadFile(workingDir!, path),
            "write_file" => WriteFile(workingDir!, path, content),
            "edit_file" => EditFile(workingDir!, path, oldString, newString, replaceAll),
            "delete_file" => DeleteFile(workingDir!, path),
            "rename" => Rename(workingDir!, path, newPath),
            "search_text" => SearchText(workingDir!, query, path, glob),
            "find_files" => FindFiles(workingDir!, pattern, path),
            _ => $"Ошибка: неизвестный инструмент \"{toolName}\"."
        };
    }

    // Путь из аргументов (нужно для снимка перед записью).
    public static string PathSummary(string? argumentsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson!);
            if (doc.RootElement.TryGetProperty("path", out var p))
                return p.GetString() ?? "";
        }
        catch { }
        return "";
    }

    // Возвращает строковое значение конкретного аргумента (или "").
    public static string GetStringArg(string? argumentsJson, string key)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson!);
            if (doc.RootElement.TryGetProperty(key, out var v))
                return v.GetString() ?? "";
        }
        catch { }
        return "";
    }

    // Наиболее осмысленный аргумент для статус-строки (path / query / pattern).
    public static string ArgSummary(string? argumentsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson!);
            var root = doc.RootElement;
            foreach (var key in new[] { "path", "query", "pattern", "url" })
                if (root.TryGetProperty(key, out var v) && !string.IsNullOrEmpty(v.GetString()))
                    return v.GetString()!;
        }
        catch { }
        return "";
    }

    public string ListDir(string workingDir, string? relative)
    {
        if (!TryResolve(workingDir, relative, out var full, out var err))
            return "Ошибка: " + err;
        if (!Directory.Exists(full))
            return $"Ошибка: папка не найдена: {relative}";

        var dirs = Directory.GetDirectories(full).Select(Path.GetFileName)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var files = Directory.GetFiles(full).Select(Path.GetFileName)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Содержимое: {(string.IsNullOrWhiteSpace(relative) ? "<корень проекта>" : relative)}");
        foreach (var d in dirs) sb.AppendLine($"[DIR]  {d}/");
        foreach (var f in files) sb.AppendLine($"       {f}");
        if (dirs.Count == 0 && files.Count == 0) sb.AppendLine("(пусто)");

        return Truncate(sb.ToString(), "list_dir", relative);
    }

    public string ReadFile(string workingDir, string? relative)
    {
        if (!TryResolve(workingDir, relative, out var full, out var err))
            return "Ошибка: " + err;
        if (!File.Exists(full))
            return $"Ошибка: файл не найден: {relative}";

        var isOfficeOrPdf = AttachmentExtractor.IsSupported(full);
        var limit = isOfficeOrPdf ? AttachmentExtractor.MaxInputBytes : MaxReadBytes;

        var info = new FileInfo(full);
        if (info.Length > limit)
        {
            Log.Warning(
                "[limit-hit] read_file: файл превышает лимит {Limit} байт (фактически {Actual}). limit=file_max_read_bytes, path={Path}",
                limit, info.Length, relative);
            return $"Ошибка: файл слишком большой ({info.Length} байт), лимит {limit} байт.";
        }

        if (isOfficeOrPdf)
            return ReadOfficeOrPdf(full, relative!);

        try
        {
            return Truncate(File.ReadAllText(full), "read_file", relative);
        }
        catch (Exception e)
        {
            return "Ошибка чтения файла: " + e.Message;
        }
    }

    private string ReadOfficeOrPdf(string full, string relative)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(full); }
        catch (Exception e) { return "Ошибка чтения файла: " + e.Message; }

        var result = _extractor.Extract(Path.GetFileName(full), bytes);
        return result.Kind switch
        {
            AttachmentExtractor.ExtractKind.Text =>
                Truncate(result.Text ?? "", "read_file", relative),
            AttachmentExtractor.ExtractKind.PdfImages =>
                $"Файл \"{relative}\" — отсканированный PDF без текстового слоя ({result.PageCount} стр.). " +
                "read_file не выполняет OCR: прикрепи файл в чат, чтобы распознать текст на клиенте.",
            AttachmentExtractor.ExtractKind.Error =>
                $"Ошибка чтения \"{relative}\": {result.Error}",
            _ => $"Ошибка: формат файла \"{relative}\" не поддерживается."
        };
    }

    public string WriteFile(string workingDir, string? relative, string? content)
    {
        if (string.IsNullOrWhiteSpace(relative))
            return "Ошибка: не указан путь файла.";
        if (!TryResolve(workingDir, relative, out var full, out var err))
            return "Ошибка: " + err;

        content ??= "";
        var existed = File.Exists(full);

        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(full, content);
        }
        catch (Exception e)
        {
            return "Ошибка записи: " + e.Message;
        }

        var action = existed ? "перезаписан" : "создан";
        return $"Файл {action}: {relative} ({content.Length} символов).";
    }

    public string EditFile(string workingDir, string? relative, string? oldString, string? newString, bool replaceAll)
    {
        if (string.IsNullOrWhiteSpace(relative))
            return "Ошибка: не указан путь файла.";
        if (string.IsNullOrEmpty(oldString))
            return "Ошибка: old_string пуст.";
        newString ??= "";

        if (!TryResolve(workingDir, relative, out var full, out var err))
            return "Ошибка: " + err;
        if (!File.Exists(full))
            return $"Ошибка: файл не найден: {relative}";

        var info = new FileInfo(full);
        if (info.Length > MaxEditBytes)
        {
            Log.Warning(
                "[limit-hit] edit_file: файл превышает лимит {Limit} байт (фактически {Actual}). limit=file_max_edit_bytes, path={Path}",
                MaxEditBytes, info.Length, relative);
            return $"Ошибка: файл слишком большой для edit_file ({info.Length} байт). Используй write_file.";
        }

        string text;
        try { text = File.ReadAllText(full); }
        catch (Exception e) { return "Ошибка чтения: " + e.Message; }

        var count = CountOccurrences(text, oldString!);
        if (count == 0)
            return "Ошибка: фрагмент old_string не найден. Скопируй его точно, включая пробелы и отступы.";
        if (!replaceAll && count > 1)
            return $"Ошибка: old_string встречается {count} раз — добавь контекст для уникальности или укажи replace_all=true.";

        var updated = replaceAll
            ? text.Replace(oldString!, newString)
            : ReplaceFirst(text, oldString!, newString);

        try { File.WriteAllText(full, updated); }
        catch (Exception e) { return "Ошибка записи: " + e.Message; }

        return $"Изменён файл: {relative} (заменено вхождений: {(replaceAll ? count : 1)}).";
    }

    public string DeleteFile(string workingDir, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
            return "Ошибка: не указан путь.";
        if (!TryResolve(workingDir, relative, out var full, out var err))
            return "Ошибка: " + err;

        var root = Path.GetFullPath(workingDir);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return "Ошибка: нельзя удалить корень рабочей директории.";

        try
        {
            if (File.Exists(full))
            {
                File.Delete(full);
                return $"Файл удалён: {relative}";
            }
            if (Directory.Exists(full))
            {
                Directory.Delete(full, recursive: true);
                return $"Папка удалена: {relative}";
            }
        }
        catch (Exception e)
        {
            return "Ошибка удаления: " + e.Message;
        }

        return $"Ошибка: путь не найден: {relative}";
    }

    public string Rename(string workingDir, string? relative, string? newRelative)
    {
        if (string.IsNullOrWhiteSpace(relative) || string.IsNullOrWhiteSpace(newRelative))
            return "Ошибка: нужно указать path и new_path.";
        if (!TryResolve(workingDir, relative, out var srcFull, out var srcErr))
            return "Ошибка (источник): " + srcErr;
        if (!TryResolve(workingDir, newRelative, out var dstFull, out var dstErr))
            return "Ошибка (назначение): " + dstErr;

        var srcIsFile = File.Exists(srcFull);
        var srcIsDir = Directory.Exists(srcFull);
        if (!srcIsFile && !srcIsDir)
            return $"Ошибка: путь не найден: {relative}";
        if (File.Exists(dstFull) || Directory.Exists(dstFull))
            return $"Ошибка: путь назначения уже существует: {newRelative}";

        try
        {
            var dir = Path.GetDirectoryName(dstFull);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (srcIsDir) Directory.Move(srcFull, dstFull);
            else File.Move(srcFull, dstFull);
        }
        catch (Exception e)
        {
            return "Ошибка переименования: " + e.Message;
        }

        return $"Переименован: {relative} -> {newRelative}";
    }

    private static int CountOccurrences(string text, string sub)
    {
        int count = 0, idx = 0;
        while ((idx = text.IndexOf(sub, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += sub.Length;
        }
        return count;
    }

    private static string ReplaceFirst(string text, string oldStr, string newStr)
    {
        var idx = text.IndexOf(oldStr, StringComparison.Ordinal);
        if (idx < 0) return text;
        return text.Substring(0, idx) + newStr + text.Substring(idx + oldStr.Length);
    }

    public string SearchText(string workingDir, string? query, string? relative, string? glob)
    {
        if (string.IsNullOrEmpty(query))
            return "Ошибка: пустой поисковый запрос.";
        if (!TryResolve(workingDir, relative, out var root, out var err))
            return "Ошибка: " + err;
        if (!Directory.Exists(root))
            return $"Ошибка: папка не найдена: {relative}";

        var globRx = string.IsNullOrWhiteSpace(glob) ? null : GlobToRegex(glob!);
        var rootFull = Path.GetFullPath(workingDir);
        var sb = new StringBuilder();
        var matches = 0;
        var truncated = false;

        foreach (var file in EnumerateProjectFiles(root, 5000))
        {
            if (globRx != null && !globRx.IsMatch(Path.GetFileName(file))) continue;

            FileInfo info;
            try { info = new FileInfo(file); } catch { continue; }
            if (info.Length > MaxSearchFileBytes) continue;

            string text;
            try { text = File.ReadAllText(file); } catch { continue; }
            if (text.IndexOf('\0') >= 0) continue; // бинарный файл — пропускаем

            var rel = RelPath(rootFull, file);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var line = lines[i].TrimEnd('\r').Trim();
                if (line.Length > 200) line = line.Substring(0, 200) + "…";
                sb.AppendLine($"{rel}:{i + 1}: {line}");
                if (++matches >= MaxSearchMatches) { truncated = true; break; }
            }
            if (truncated) break;
        }

        if (matches == 0) return $"Совпадений не найдено: \"{query}\".";
        if (truncated)
            Log.Information(
                "[limit-hit] search_text: достигнут лимит {Limit} совпадений — поиск остановлен. limit=search_max_matches, query=\"{Query}\"",
                MaxSearchMatches, query);
        var header = $"Найдено совпадений: {matches}{(truncated ? "+ (показаны первые)" : "")}\n";
        return Truncate(header + sb.ToString(), "search_text", query);
    }

    public string FindFiles(string workingDir, string? pattern, string? relative)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return "Ошибка: пустая маска поиска.";
        if (!TryResolve(workingDir, relative, out var root, out var err))
            return "Ошибка: " + err;
        if (!Directory.Exists(root))
            return $"Ошибка: папка не найдена: {relative}";

        var isGlob = pattern.IndexOf('*') >= 0 || pattern.IndexOf('?') >= 0;
        var rx = isGlob ? GlobToRegex(pattern) : null;
        var rootFull = Path.GetFullPath(workingDir);
        var sb = new StringBuilder();
        var found = 0;
        var truncated = false;

        foreach (var file in EnumerateProjectFiles(root, 20000))
        {
            var name = Path.GetFileName(file);
            var ok = isGlob
                ? rx!.IsMatch(name)
                : name.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;
            if (!ok) continue;

            sb.AppendLine(RelPath(rootFull, file));
            if (++found >= MaxFindResults) { truncated = true; break; }
        }

        if (found == 0) return $"Файлы не найдены по маске: \"{pattern}\".";
        if (truncated)
            Log.Information(
                "[limit-hit] find_files: достигнут лимит {Limit} файлов — обход остановлен. limit=find_max_results, pattern=\"{Pattern}\"",
                MaxFindResults, pattern);
        return Truncate($"Найдено файлов: {found}{(truncated ? "+ (показаны первые)" : "")}\n" + sb.ToString(), "find_files", pattern);
    }

    // Обход файлов проекта с пропуском служебных папок и ограничением количества.
    private static IEnumerable<string> EnumerateProjectFiles(string root, int maxFiles)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        var count = 0;

        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            string[] subdirs;
            try { subdirs = Directory.GetDirectories(dir); } catch { continue; }
            foreach (var sd in subdirs)
            {
                if (SkipDirs.Contains(Path.GetFileName(sd))) continue;
                stack.Push(sd);
            }

            string[] files;
            try { files = Directory.GetFiles(dir); } catch { continue; }
            foreach (var f in files)
            {
                yield return f;
                if (++count >= maxFiles) yield break;
            }
        }
    }

    private static Regex GlobToRegex(string glob)
    {
        var escaped = Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".");
        return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase);
    }

    private static string RelPath(string root, string full)
        => Path.GetRelativePath(root, full).Replace('\\', '/');

    // Резолвит относительный путь внутри рабочей директории, отклоняя побеги.
    // internal — чтобы DocumentGenerator переиспользовал ту же защиту путей без копипасты.
    internal static bool TryResolve(string workingDir, string? relative, out string fullPath, out string error)
    {
        fullPath = "";
        error = "";

        string root;
        try { root = Path.GetFullPath(workingDir); }
        catch { error = "некорректная рабочая директория."; return false; }

        var rel = (relative ?? "").Trim().Replace('\\', '/').TrimStart('/');
        if (rel == ".") rel = "";

        string combined;
        try { combined = Path.GetFullPath(Path.Combine(root, rel)); }
        catch { error = "некорректный путь."; return false; }

        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!combined.Equals(root, StringComparison.OrdinalIgnoreCase) &&
            !combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            error = "путь выходит за пределы рабочей директории.";
            return false;
        }

        fullPath = combined;
        return true;
    }

    // toolName/arg нужны только для лога — чтобы потом grep по logs/dschat-*.log показывал,
    // какой именно инструмент и аргумент упёрся в лимит. Само поведение Truncate не зависит от них.
    private string Truncate(string s, string toolName, string? arg = null)
    {
        var limit = MaxOutputChars;
        if (s.Length <= limit) return s;
        Log.Information(
            "[limit-hit] {Tool}: вывод обрезан до {Limit} символов (исходно ~{Actual}). limit=file_max_output_chars, arg={Arg}",
            toolName, limit, s.Length, arg ?? "");
        return s.Substring(0, limit) + "\n…(вывод обрезан)";
    }
}
