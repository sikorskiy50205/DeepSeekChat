using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using DeepSeekChat;
using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace DeepSeekChat.Desktop
{
    public partial class App : Application
    {
        private WebApplication? _kestrel;
        private string _currentTheme = "dark";

        /// <summary>
        /// Текущая активная тема ("dark" | "light"). Нужна MainWindow, чтобы подкрасить
        /// WebView2.DefaultBackgroundColor под тему — иначе при светлом старте между
        /// шапкой и страницей проскакивает тёмно-серая плашка.
        /// </summary>
        public string CurrentTheme => _currentTheme;

        /// <summary>
        /// Подменяет активную тему шапки (первая запись в Resources.MergedDictionaries —
        /// см. App.xaml). DynamicResource в WindowButtonStyles и MainWindow подхватит
        /// новые кисти автоматически. Сохраняет выбор в Properties.Settings (user.config),
        /// чтобы при следующем запуске стартовать в той же теме. Веб-тему персистит независимо
        /// (в своём localStorage), эти два хранилища не пересекаются.
        /// </summary>
        public void ApplyTheme(string mode)
        {
            var normalized = string.Equals(mode, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
            if (normalized == _currentTheme) return; // та же тема — нет смысла пересобирать словарь
            _currentTheme = normalized;

            var themeFile = normalized == "light" ? "Theme.Light.xaml" : "Theme.Dark.xaml";
            var newDict = new System.Windows.ResourceDictionary
            {
                Source = new Uri($"Styles/{themeFile}", UriKind.Relative)
            };

            // Тема — всегда index 0 in MergedDictionaries (см. App.xaml). Если по какой-то
            // причине список пуст — добавим в начало.
            var dicts = Resources.MergedDictionaries;
            if (dicts.Count > 0) dicts[0] = newDict;
            else dicts.Insert(0, newDict);

            try
            {
                DeepSeekChat.Desktop.Properties.Settings.Default.Theme = normalized;
                DeepSeekChat.Desktop.Properties.Settings.Default.Save();
            }
            catch (Exception ex)
            {
                // Не критично: при следующем запуске просто откатимся к дефолту "dark".
                Log.Warning(ex, "DeepSeekChat.Desktop: не удалось сохранить Settings.Theme");
            }
        }

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Serilog настраиваем тут же — DeepSeekHost.BuildApp подключит его к ASP.NET
            // через builder.Host.UseSerilog(), но статический Log.Logger должен быть готов
            // ещё до этого вызова.
            var userDataPaths = UserDataPaths.Resolve();
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .WriteTo.Console()
                .WriteTo.File(
                    Path.Combine(userDataPaths.LogsDir, "dschat-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14)
                .CreateLogger();

            Log.Information("[startup] DeepSeekChat.Desktop. Папка пользовательских данных: {Root} (режим: {Mode})",
                userDataPaths.Root,
                userDataPaths.IsPortable ? "portable" : "installed");

            string url;
            try
            {
                _kestrel = DeepSeekHost.BuildApp(e.Args, userDataPaths);

                // Фиксированный порт на loopback. Можно было бы взять 0 (любой свободный),
                // но тогда у WebView2 каждый запуск новый origin (host+port), а localStorage
                // в браузере привязан к origin — веб-тема обнулялась бы при каждом старте.
                // 5710 выбран чтобы не пересекаться со standalone-режимом (launchSettings 5106).
                _kestrel.Urls.Clear();
                _kestrel.Urls.Add("http://127.0.0.1:5710");

                Log.Information("DeepSeekChat: запуск веб-приложения (desktop)");
                await _kestrel.StartAsync();

                // Реальный URL с назначенным портом — берём из IServerAddressesFeature после StartAsync.
                var addresses = _kestrel.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()?.Addresses;
                url = addresses?.FirstOrDefault(u => u.StartsWith("http://")) ?? "http://127.0.0.1:5000";
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "DeepSeekChat.Desktop: не удалось запустить веб-приложение");
                MessageBox.Show(
                    "Не удалось запустить веб-сервер DeepSeekChat:\n\n" + ex.Message,
                    "DeepSeek Chat",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }

            // Восстанавливаем сохранённую WPF-тему ДО показа окна, иначе шапка моргнёт тёмной
            // (Resources.MergedDictionaries[0] из App.xaml — Theme.Dark.xaml). Источник — стандартный
            // WPF Settings (Properties.Settings.Default.Theme), сохраняется в %LOCALAPPDATA%\...\user.config.
            // Веб-тему отдельно восстанавливает inline-script в index.html из своего localStorage —
            // они не пересекаются.
            try
            {
                var savedTheme = DeepSeekChat.Desktop.Properties.Settings.Default.Theme;
                if (string.Equals(savedTheme, "light", StringComparison.OrdinalIgnoreCase))
                {
                    Resources.MergedDictionaries[0] = new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("Styles/Theme.Light.xaml", UriKind.Relative)
                    };
                    _currentTheme = "light";
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "DeepSeekChat.Desktop: не удалось прочитать Settings.Theme — старт в Dark");
            }

            var window = new MainWindow(url, userDataPaths);
            MainWindow = window;
            window.Show();
        }

        protected override async void OnExit(ExitEventArgs e)
        {
            try
            {
                if (_kestrel != null)
                {
                    Log.Information("DeepSeekChat: остановка веб-приложения (desktop)");
                    using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await _kestrel.StopAsync(cts.Token);
                    await _kestrel.DisposeAsync();
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "DeepSeekChat.Desktop: ошибка при остановке Kestrel");
            }
            finally
            {
                Log.CloseAndFlush();
            }
            base.OnExit(e);
        }
    }
}
