using System.Diagnostics;
using System.Text;
using DeepSeekChat.Models;
using Serilog;

namespace DeepSeekChat.Services;

/// <summary>
/// Выполнение PowerShell-команд по запросу модели (с подтверждением пользователя).
/// Запуск в рабочей директории проекта, non-interactive, с таймаутом и лимитом вывода.
/// </summary>
public class PowerShellTool
{
    private readonly LimitsProvider _limits;
    public PowerShellTool(LimitsProvider limits) { _limits = limits; }

    public static ToolDefinition Definition => new()
    {
        Function = new ToolFunctionDef
        {
            Name = "run_powershell",
            Description = "Выполняет команду в Windows PowerShell в папке проекта (сборка, тесты, git, dotnet, " +
                          "структура папок и т.п.). Каждая команда требует подтверждения пользователя. " +
                          "Команды НЕ интерактивны (ввод недоступен). Возвращает stdout/stderr и код выхода. " +
                          "ВАЖНО: не используй этот инструмент для правки содержимого исходных файлов " +
                          "(Get-Content + -replace + Set-Content) — Set-Content в Windows PowerShell 5.1 " +
                          "пишет UTF-16 LE с BOM и ломает кодировку, а regex по \\r?\\n оставляет висящие \\r, " +
                          "из-за чего строки в файле обрезаются. Для изменения файлов используй edit_file " +
                          "(точечная замена) или write_file (полная перезапись).",
            Parameters = new
            {
                type = "object",
                properties = new
                {
                    command = new { type = "string", description = "PowerShell-команда (одна, можно с пайпами/`;`)." }
                },
                required = new[] { "command" }
            }
        }
    };

    public async Task<string> RunAsync(string command, string? workingDir)
    {
        if (string.IsNullOrWhiteSpace(command))
            return "Ошибка: пустая команда.";

        var cwd = (!string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir))
            ? workingDir!
            : Environment.CurrentDirectory;

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command -",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = cwd,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = new Process { StartInfo = psi };

        try
        {
            proc.Start();
        }
        catch (Exception e)
        {
            return "Ошибка запуска PowerShell: " + e.Message;
        }

        // Команда подаётся через stdin (избегаем ада экранирования в -Command "...").
        await proc.StandardInput.WriteLineAsync("[Console]::OutputEncoding = [System.Text.Encoding]::UTF8");
        await proc.StandardInput.WriteLineAsync(command);
        proc.StandardInput.Close();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        var timeoutSeconds = _limits.PowerShellTimeoutSeconds;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* уже завершён */ }
            Log.Warning(
                "[limit-hit] run_powershell: таймаут {Timeout}c — процесс убит. limit=powershell_timeout_seconds, command=\"{Command}\"",
                timeoutSeconds, command);
            return $"Ошибка: команда превысила таймаут {timeoutSeconds} c и была остановлена.";
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(stdout)) sb.Append(stdout.TrimEnd());
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("[stderr]\n").Append(stderr.TrimEnd());
        }
        if (proc.ExitCode != 0)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append($"[код выхода: {proc.ExitCode}]");
        }

        var text = sb.ToString().Trim();
        if (text.Length == 0) text = "(команда выполнена, вывод пуст)";
        var maxOutputChars = _limits.PowerShellMaxOutputChars;
        if (text.Length > maxOutputChars)
        {
            Log.Information(
                "[limit-hit] run_powershell: вывод обрезан до {Limit} символов (исходно ~{Actual}). limit=powershell_max_output_chars, command=\"{Command}\"",
                maxOutputChars, text.Length, command);
            text = text.Substring(0, maxOutputChars) + "\n…(вывод обрезан)";
        }
        return text;
    }
}
