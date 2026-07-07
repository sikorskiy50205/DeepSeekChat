using DeepSeekChat.Endpoints;
using DeepSeekChat.Models;
using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace DeepSeekChat;

/// <summary>
/// Точка сборки веб-приложения DeepSeekChat. Используется обоими entry-point'ами:
///   - Program.cs (standalone-режим — Kestrel + Chrome --app);
///   - DeepSeekChat.Desktop (WPF-окно + WebView2).
///
/// Сама сборка — только DI-регистрации и middleware. Сами API-эндпоинты сгруппированы
/// по фиче в DeepSeekChat.Endpoints (см. Map*Endpoints ниже) — так проще найти нужный
/// обработчик, не скроллить один файл на полторы тысячи строк.
/// </summary>
public static class DeepSeekHost
{
    /// <summary>
    /// Собирает <see cref="WebApplication"/> со всеми сервисами и зарегистрированными
    /// API-эндпоинтами. Не вызывает StartAsync — это делает caller (он же решает,
    /// какие URL слушать и как открывать UI).
    /// </summary>
    public static WebApplication BuildApp(string[] args, UserDataPaths userDataPaths)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });

        // Все логи ASP.NET идут через Serilog.
        builder.Host.UseSerilog();

        // Локальный конфиг ищем в user-data, а не рядом с exe — в Program Files на запись прав нет.
        builder.Configuration.AddJsonFile(userDataPaths.LocalSettingsFile, optional: true, reloadOnChange: true);

        // Делаем доступным через DI — ChatStore/ContextTools/эндпоинты возьмут оттуда конкретные пути.
        builder.Services.AddSingleton(userDataPaths);

        // Биндим настройки в строго типизированный класс
        builder.Services.Configure<AppSettings>(builder.Configuration);

        // Регистрируем HttpClient + DeepSeekService
        builder.Services.AddHttpClient<DeepSeekService>();

        // SQLite-хранилище чатов
        builder.Services.AddSingleton<ChatStore>();

        // Централизованный провайдер лимитов/таймаутов (читает app_settings, кэширует в памяти).
        builder.Services.AddSingleton<LimitsProvider>();

        // Файловые инструменты (function calling)
        builder.Services.AddSingleton<FileTools>();

        // Прикреплённые файлы (папка context/<chatId>)
        builder.Services.AddSingleton<ContextTools>();

        // Извлечение текста из docx/xlsx/pdf (для /api/context/extract).
        // Stateless, потокобезопасен — держим синглтоном.
        builder.Services.AddSingleton<AttachmentExtractor>();

        // Создание docx/xlsx (инструменты create_docx/create_xlsx). Stateless — синглтон.
        builder.Services.AddSingleton<DocumentGenerator>();

        // Веб-инструменты (fetch_url)
        builder.Services.AddHttpClient<WebTools>();

        // Веб-поиск Tavily (web_search)
        builder.Services.AddHttpClient<TavilyService>();

        // PowerShell-инструмент + реестр подтверждений
        builder.Services.AddSingleton<PowerShellTool>();
        builder.Services.AddSingleton<ConfirmationRegistry>();

        // Режим Plan: реестр вопросов пользователю (инструмент ask_user).
        builder.Services.AddSingleton<QuestionRegistry>();

        // Диспетчер вызовов инструментов (function calling) для tool-loop'а в /api/chat/stream.
        // Собирает воедино все сервисы-инструменты выше — сам эндпоинт их напрямую не трогает.
        builder.Services.AddSingleton<ToolDispatcher>();

        var app = builder.Build();

        // Лог HTTP-запросов + сообщение о штатной остановке.
        app.UseSerilogRequestLogging();

        // Срабатывает при нормальном завершении процесса
        AppDomain.CurrentDomain.ProcessExit += (_, __) => Log.Information("========== Application stopped ==========");

        // Раздаём статику (index.html, style.css, chat.js, ripple.js).
        // no-cache на всю статику: WebView2 (Chromium) при отсутствии заголовков применяет
        // эвристическое кэширование (~10% от возраста файла по Last-Modified), из-за чего
        // после релиза дочерние окна (например, «Настройки → Подключение») могут продолжать
        // крутить старый JS/CSS до Ctrl+F5. С no-cache браузер каждый раз отправляет
        // условный GET, а Kestrel отдаёт 304, если файл не менялся — трафик минимальный,
        // а свежесть гарантирована.
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx =>
            {
                ctx.Context.Response.Headers["Cache-Control"] = "no-cache";
            }
        });

        // ===== API: health-check (для индикатора подключения в шапке) =====
        app.MapGet("/api/health", () => Results.Ok(new { ok = true, time = DateTime.UtcNow.ToString("o") }));

        // Остальные эндпоинты сгруппированы по фиче — см. DeepSeekChat.Endpoints.
        app.MapWorkdirEndpoints();
        app.MapContextSettingsEndpoints();
        app.MapOcrEndpoints();
        app.MapAttachmentExtractEndpoints();
        app.MapLimitsEndpoints();
        app.MapPowerShellSettingsEndpoints();
        app.MapTavilySettingsEndpoints();
        app.MapChatEndpoints();
        app.MapChatsEndpoints();
        app.MapChatImportExportEndpoints();
        app.MapUserDataEndpoints();
        app.MapBalanceEndpoints();
        app.MapSettingsEndpoints();

        return app;
    }
}
