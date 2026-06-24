using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DeepSeekChat.Services;

/// <summary>
/// Открывает UI при старте: Chrome/Edge в режиме <c>--app=URL</c> (отдельное окно без вкладок
/// и адресной строки, своё место в Alt+Tab и на панели задач) либо браузером по умолчанию.
///
/// Поведение управляется ключом <c>App:LaunchMode</c> в конфиге:
///   - <c>app</c> (по умолчанию) — Chrome → Edge → fallback на дефолтный браузер
///   - <c>browser</c> — сразу дефолтный браузер (как было раньше)
///   - <c>none</c> — ничего не открывать (для headless-сценариев)
///
/// Для <c>--app</c> используется отдельная папка профиля рядом с данными приложения, иначе
/// Chrome склеивает запуск с уже открытыми окнами того же профиля и флаг <c>--app</c>
/// иногда игнорируется.
/// </summary>
public static class BrowserLauncher
{
    public enum Mode { App, Browser, None }

    private const int DesiredWidth = 1300;
    private const int DesiredHeight = 900;
    private const double MaxScreenFraction = 0.85;

    public static Mode ParseMode(string? raw) =>
        (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "browser" => Mode.Browser,
            "none"    => Mode.None,
            _         => Mode.App
        };

    /// <summary>
    /// Возвращает процесс браузера, если удалось запустить в режиме <c>--app</c> (по нему вызывающий
    /// код навешивает «закрыли окно → останавливаем приложение»). Для fallback на дефолтный браузер
    /// или режима <c>browser</c>/<c>none</c> возвращает <c>null</c> — отследить закрытие там нельзя.
    /// </summary>
    public static Process? Launch(string url, Mode mode, string profileDir, Serilog.ILogger log)
    {
        if (mode == Mode.None)
        {
            log.Information("[ui] LaunchMode=none — UI не открываем автоматически. Адрес: {Url}", url);
            return null;
        }

        if (mode == Mode.App && OperatingSystem.IsWindows())
        {
            var chrome = FindBrowser("chrome.exe", new[]
            {
                @"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
                @"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe",
                @"%LOCALAPPDATA%\Google\Chrome\Application\chrome.exe",
            });
            if (chrome != null)
            {
                var p = TryLaunchAppMode(chrome, url, profileDir, log);
                if (p != null) return p;
            }

            var edge = FindBrowser("msedge.exe", new[]
            {
                @"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe",
                @"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe",
            });
            if (edge != null)
            {
                var p = TryLaunchAppMode(edge, url, profileDir, log);
                if (p != null) return p;
            }

            log.Information("[ui] Chrome/Edge не найдены — открываем в браузере по умолчанию.");
        }

        TryLaunchDefault(url, log);
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? FindBrowser(string exeName, string[] fallbackPaths)
    {
        // App Paths — официальный механизм Windows для поиска exe-шников зарегистрированных программ.
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
                if (key?.GetValue(null) is string path && File.Exists(path))
                    return path;
            }
            catch { /* реестр недоступен — пробуем фолбэки */ }
        }

        foreach (var raw in fallbackPaths)
        {
            var expanded = Environment.ExpandEnvironmentVariables(raw);
            if (File.Exists(expanded)) return expanded;
        }
        return null;
    }

    private static Process? TryLaunchAppMode(string exePath, string url, string profileDir, Serilog.ILogger log)
    {
        try
        {
            Directory.CreateDirectory(profileDir);
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false
            };
            var (w, h) = ComputeWindowSize(log);
            psi.ArgumentList.Add($"--app={url}");
            psi.ArgumentList.Add($"--user-data-dir={profileDir}");
            psi.ArgumentList.Add($"--window-size={w},{h}");
            psi.ArgumentList.Add("--no-first-run");
            psi.ArgumentList.Add("--no-default-browser-check");
            var proc = Process.Start(psi);
            log.Information("[ui] UI открыт в окне приложения ({Exe}, PID {Pid}). Адрес: {Url}",
                Path.GetFileName(exePath), proc?.Id, url);
            return proc;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[ui] Не удалось запустить {Exe} в режиме --app", Path.GetFileName(exePath));
            return null;
        }
    }

    /// <summary>
    /// Подгоняет целевой размер окна под основной монитор: если 1300×900 не вмещаются в 85%
    /// от его ширины/высоты — обрезаем до этих 85%. Иначе оставляем как есть. На не-Windows
    /// и при ошибке WinAPI возвращаем целевой размер без изменений — Chrome сам подгонит.
    /// </summary>
    private static (int width, int height) ComputeWindowSize(Serilog.ILogger log)
    {
        if (!OperatingSystem.IsWindows())
            return (DesiredWidth, DesiredHeight);

        try
        {
            int screenW = GetSystemMetrics(SM_CXSCREEN);
            int screenH = GetSystemMetrics(SM_CYSCREEN);
            if (screenW <= 0 || screenH <= 0)
                return (DesiredWidth, DesiredHeight);

            int maxW = (int)(screenW * MaxScreenFraction);
            int maxH = (int)(screenH * MaxScreenFraction);
            int w = Math.Min(DesiredWidth, maxW);
            int h = Math.Min(DesiredHeight, maxH);

            if (w != DesiredWidth || h != DesiredHeight)
                log.Information("[ui] Размер окна обрезан до 85% монитора ({Screen}): {W}×{H}",
                    $"{screenW}×{screenH}", w, h);
            return (w, h);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[ui] Не удалось определить размер монитора — используем целевой {W}×{H}",
                DesiredWidth, DesiredHeight);
            return (DesiredWidth, DesiredHeight);
        }
    }

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    [DllImport("user32.dll")]
    [SupportedOSPlatform("windows")]
    private static extern int GetSystemMetrics(int nIndex);

    private static void TryLaunchDefault(string url, Serilog.ILogger log)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            log.Information("[ui] UI открыт в браузере по умолчанию. Адрес: {Url}", url);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[ui] Не удалось открыть URL: {Url}", url);
        }
    }
}
