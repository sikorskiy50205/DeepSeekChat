namespace DeepSeekChat.Services;

/// <summary>
/// Резолвит расположение всех пользовательских данных приложения (БД, логи, прикреплённые
/// файлы, локальный конфиг). Поддерживает два режима:
///
///   - <b>portable</b>: рядом с exe (или в CWD при <c>dotnet run</c>) есть папка <c>data/</c>
///     — всё пишем туда. Удобно для разработки и для раздачи zip-архивом.
///   - <b>installed</b>: маркера <c>data/</c> нет — пишем в <c>%LOCALAPPDATA%\DeepSeekChat\</c>
///     (на Linux/macOS — <c>~/.local/share/DeepSeekChat</c>). Это стандартный путь
///     для user-state на Windows; работает при установке в <c>Program Files</c>, где сама папка
///     приложения read-only для не-админа.
///
/// Резолвится один раз на старте, кладётся в DI как singleton, ChatStore/ContextTools и
/// эндпоинты, работающие с локальным конфигом, инжектят его и берут готовые поля.
/// </summary>
public class UserDataPaths
{
    public string Root { get; }
    public string DatabaseFile { get; }
    public string ContextDir { get; }
    public string LogsDir { get; }
    public string LocalSettingsFile { get; }
    public bool IsPortable { get; }

    public UserDataPaths(string root, bool isPortable)
    {
        Root = root;
        IsPortable = isPortable;
        DatabaseFile      = Path.Combine(root, "chats.db");
        ContextDir        = Path.Combine(root, "context");
        LogsDir           = Path.Combine(root, "logs");
        LocalSettingsFile = Path.Combine(root, "appsettings.Local.json");

        // Создаём заранее, чтобы Serilog/SQLite/save-attachment не падали на «folder not found».
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(ContextDir);
    }

    /// <summary>
    /// Решает, какой режим выбрать. Поиск маркера <c>data/</c> идёт в двух местах
    /// (на случай разных способов запуска):
    ///   1) рядом с exe (<c>AppContext.BaseDirectory</c>) — обычный portable-сценарий;
    ///   2) в CWD (<c>Directory.GetCurrentDirectory</c>) — <c>dotnet run</c> из корня проекта,
    ///      где маркер логично класть рядом с .csproj, а не в <c>bin/Debug/net9.0/</c>.
    /// Если ни там, ни там — installed-режим.
    /// </summary>
    public static UserDataPaths Resolve()
    {
        var nextToExe = Path.Combine(AppContext.BaseDirectory, "data");
        if (Directory.Exists(nextToExe))
            return new UserDataPaths(nextToExe, isPortable: true);

        var nextToCwd = Path.Combine(Directory.GetCurrentDirectory(), "data");
        if (Directory.Exists(nextToCwd))
            return new UserDataPaths(nextToCwd, isPortable: true);

        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeepSeekChat");
        return new UserDataPaths(installed, isPortable: false);
    }
}
