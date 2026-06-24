using DeepSeekChat;
using DeepSeekChat.Services;
using Serilog;

// Резолвим папку пользовательских данных ДО конфига Serilog (логи кладём туда же).
// Логика выбора режима portable/installed — в UserDataPaths.Resolve().
var userDataPaths = UserDataPaths.Resolve();

// Serilog: лог в консоль и в файл (ротация по дням, хранить 14 файлов).
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    //.MinimumLevel.Override("DeepSeekChat", Serilog.Events.LogEventLevel.Debug) // тело запросов к модели
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(userDataPaths.LogsDir, "dschat-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14)
    .CreateLogger();

// Чтобы при «не вижу логов / где БД» — был один внятный ответ в самой первой строке лога.
Log.Information("[startup] Папка пользовательских данных: {Root} (режим: {Mode})",
    userDataPaths.Root,
    userDataPaths.IsPortable ? "portable" : "installed");

try
{
    var app = DeepSeekHost.BuildApp(args, userDataPaths);

    Log.Information("");
    Log.Information("DeepSeekChat: запуск веб-приложения (standalone)");
    await app.StartAsync();

    // Открываем UI в окне приложения (Chrome/Edge --app) или в браузере — см. App:LaunchMode.
    // В desktop-режиме (DeepSeekChat.Desktop) этот блок не выполняется — там WPF-окно открывается
    // независимо и сам же останавливает Kestrel при закрытии.
    var mode = BrowserLauncher.ParseMode(app.Configuration["App:LaunchMode"]);
    var url = app.Urls.FirstOrDefault(u => u.StartsWith("http://"))
              ?? app.Urls.FirstOrDefault()
              ?? "http://localhost:5000";
    // Kestrel может биндиться на 0.0.0.0 / [::] / + — для UI нужен валидный hostname.
    url = url.Replace("://0.0.0.0", "://localhost")
             .Replace("://[::]",    "://localhost")
             .Replace("://+",       "://localhost");

    var profileDir = Path.Combine(userDataPaths.Root, "browser-profile");
    var uiProc = BrowserLauncher.Launch(url, mode, profileDir, Log.Logger);

    // Закрыли окно — останавливаем процесс. Только для режима --app:
    // там запущенный нами Process — это сама вкладка-окно (отдельный профиль гарантирует,
    // что Chrome/Edge не подцепится к уже открытому браузеру и не отдаст управление чужому процессу).
    if (uiProc != null)
    {
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        _ = Task.Run(async () =>
        {
            try { await uiProc.WaitForExitAsync(); }
            catch (Exception ex) { Log.Warning(ex, "[ui] Ошибка ожидания выхода процесса UI"); }
            Log.Information("[ui] Окно UI закрыто — останавливаем сервер.");
            lifetime.StopApplication();
        });
    }

    await app.WaitForShutdownAsync();
    Log.Information("DeepSeekChat: штатная остановка");
}
catch (Exception ex)
{
    Log.Fatal(ex, "DeepSeekChat: аварийное завершение приложения");
}
finally
{
    Log.CloseAndFlush();
}
