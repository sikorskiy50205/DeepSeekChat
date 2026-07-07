using DeepSeekChat.Models;
using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

public static class TavilySettingsEndpoints
{
    public static void MapTavilySettingsEndpoints(this WebApplication app)
    {
        // ===== API: настройки Tavily (Настройки → Подключение) =====
        app.MapGet("/api/tavily", (ChatStore store) =>
        {
            var (queries, credits) = store.GetTavilyUsage();
            return Results.Ok(new
            {
                enabled = store.GetSetting("tavily_enabled") == "true",
                apiKey = store.GetSetting("tavily_api_key") ?? "",
                advanced = store.GetSetting("tavily_advanced") == "true",
                queries,
                credits
            });
        });

        app.MapPost("/api/tavily", (TavilySettingsRequest req, ChatStore store) =>
        {
            store.SetSetting("tavily_enabled", (req?.Enabled ?? false) ? "true" : "false");
            store.SetSetting("tavily_advanced", (req?.Advanced ?? false) ? "true" : "false");
            if (req?.ApiKey != null) // null = не менять ключ; "" = очистить
                store.SetSetting("tavily_api_key", req.ApiKey.Trim());
            return Results.Ok(new { success = true });
        });

        app.MapPost("/api/tavily/reset", (ChatStore store) =>
        {
            store.ResetTavilyUsage();
            return Results.Ok(new { success = true });
        });
    }
}
