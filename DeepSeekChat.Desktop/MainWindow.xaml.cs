using System;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using DeepSeekChat.Services;
using Microsoft.Web.WebView2.Core;

namespace DeepSeekChat.Desktop
{
    public partial class MainWindow : Window
    {
        public static readonly RoutedCommand CtrlDCommand = new RoutedCommand();

        private bool _isFullscreen = false;
        private WindowState _previousWindowState;
        private const double TitleBarHeight = 32;
        private readonly double _taskbarHeight;
        private readonly string _kestrelUrl;
        private readonly string _webView2UserDataFolder;

        public MainWindow(string kestrelUrl, UserDataPaths userDataPaths)
        {
            _kestrelUrl = kestrelUrl;
            // WebView2 по умолчанию создаёт <exe>.WebView2 рядом с exe — это валится в Program Files
            // (нет прав на запись). Кладём кэш в наш user-data-корень: portable → data/WebView2,
            // installed → %LOCALAPPDATA%\DeepSeekChat\WebView2.
            _webView2UserDataFolder = Path.Combine(userDataPaths.Root, "WebView2");
            InitializeComponent();

            // Высота панели задач = разница между полной высотой экрана и рабочей областью
            _taskbarHeight = SystemParameters.PrimaryScreenHeight - SystemParameters.WorkArea.Height;

            CommandBindings.Add(new CommandBinding(CtrlDCommand, ToggleFullscreen));
            StateChanged += MainWindow_StateChanged;
            Loaded += OnLoaded;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(_webView2UserDataFolder);
            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: _webView2UserDataFolder);
            await Web.EnsureCoreWebView2Async(env);

            // Подгоняем фон WebView2 под активную WPF-тему. DefaultBackgroundColor — это
            // цвет, который контрол показывает ДО первого paint'а страницы (~100–300 мс при
            // навигации). Берём значение CSS-переменной --bg-main из style.css, чтобы
            // загрузочный фон совпадал с фоном чата и не было «ступеньки» при переходе.
            //   dark:  --bg-main = #1E1E1E
            //   light: --bg-main = #F2F2F2
            var theme = (Application.Current as App)?.CurrentTheme ?? "dark";
            Web.DefaultBackgroundColor = theme == "light"
                ? System.Drawing.Color.FromArgb(0xFF, 0xF2, 0xF2, 0xF2)
                : System.Drawing.Color.FromArgb(0xFF, 0x1E, 0x1E, 0x1E);

            // Подписываемся ДО Navigate — inline-script в index.html шлёт стартовую тему
            // ещё в <head>, нам важно поймать это первое сообщение.
            Web.CoreWebView2.WebMessageReceived += OnWebMessage;

            // Полностью отключаем DevTools — F12, Ctrl+Shift+I и пункт «Просмотреть код»
            // в контекстном меню перестают что-либо делать.
            Web.CoreWebView2.Settings.AreDevToolsEnabled = false;

            Web.CoreWebView2.Navigate(_kestrelUrl);
        }

        // Канал из веба в WPF. Сейчас единственное сообщение — { type: 'theme', value: 'dark'|'light' }
        // от inline-скрипта в index.html (при загрузке и при клике на theme-toggle). Если в будущем
        // появятся другие типы — добавь switch по message.type.
        private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                if (!doc.RootElement.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                    return;
                if (typeEl.GetString() != "theme") return;

                if (doc.RootElement.TryGetProperty("value", out var valueEl) && valueEl.ValueKind == JsonValueKind.String)
                {
                    var mode = valueEl.GetString() ?? "dark";
                    if (Application.Current is App app)
                        app.ApplyTheme(mode);
                }
            }
            catch (JsonException)
            {
                // Нестрого: получили мусор вместо JSON — игнорируем.
            }
        }

        #region ToggleFullscreen() - Включение/выключение fullscreen по Ctrl+D
        private void ToggleFullscreen(object sender, ExecutedRoutedEventArgs e)
        {
            if (!_isFullscreen)
            {
                // Вход в fullscreen
                _previousWindowState = WindowState;
                _isFullscreen = true;
                TitleRow.Height = new GridLength(0);
                TitleBarGrid.Visibility = Visibility.Collapsed;
                MainBorder.Margin = new Thickness(0); // без панели задач
                WindowState = WindowState.Maximized;
            }
            else
            {
                // Выход из fullscreen
                _isFullscreen = false;
                TitleRow.Height = new GridLength(TitleBarHeight);
                TitleBarGrid.Visibility = Visibility.Visible;

                if (_previousWindowState == WindowState.Maximized)
                {
                    // Возврат в максимизированный — отступ под панель задач
                    MainBorder.Margin = new Thickness(0, 0, 0, _taskbarHeight);
                }
                else
                {
                    MainBorder.Margin = new Thickness(0);
                }

                WindowState = _previousWindowState;
            }
        }
        #endregion

        #region Управление окном

        private void MinimizeClick(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void MaximizeRestoreClick(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void CloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
                MaximizeRestoreClick(sender, e);
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            if (MaxRestoreButton == null) return;

            if (WindowState == WindowState.Maximized)
            {
                if (_isFullscreen)
                {
                    // Fullscreen — перекрываем панель задач
                    MainBorder.Margin = new Thickness(0);
                }
                else
                {
                    // Обычная максимизация — отступ, чтобы не залезать под панель задач
                    MainBorder.Margin = new Thickness(0, 0, 0, _taskbarHeight);
                }
                MaxRestoreButton.Style = (Style)FindResource("RestoreButtonStyle");
            }
            else
            {
                MainBorder.Margin = new Thickness(0);
                MaxRestoreButton.Style = (Style)FindResource("MaximizeButtonStyle");
            }
        }

        #endregion
    }
}
