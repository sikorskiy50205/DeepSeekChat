using DeepSeekChat.Models;
using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

public static class PowerShellSettingsEndpoints
{
    public static void MapPowerShellSettingsEndpoints(this WebApplication app)
    {
        // ===== API: тумблер PowerShell (Настройки → PowerShell) =====
        app.MapGet("/api/powershell", (ChatStore store) =>
            Results.Ok(new { enabled = store.GetSetting("powershell_enabled") == "true" }));

        app.MapPost("/api/powershell", (PowershellSettingsRequest req, ChatStore store) =>
        {
            store.SetSetting("powershell_enabled", (req?.Enabled ?? false) ? "true" : "false");
            return Results.Ok(new { success = true });
        });
    }
}
