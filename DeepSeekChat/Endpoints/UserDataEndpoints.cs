using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

public static class UserDataEndpoints
{
    public static void MapUserDataEndpoints(this WebApplication app)
    {
        // ===== API: служебная папка пользовательских данных =====

        // Отдаёт где приложение хранит БД, логи и конфиг — для секции «О программе».
        app.MapGet("/api/userdata", (UserDataPaths paths) =>
        {
            return Results.Ok(new
            {
                isPortable = paths.IsPortable,
                root = paths.Root,
                logsDir = paths.LogsDir,
                databaseFile = paths.DatabaseFile,
                contextDir = paths.ContextDir
            });
        });

        // Открывает в проводнике корень данных, папку логов или папку с БД (с выделением файла).
        app.MapPost("/api/userdata/open", (string? kind, UserDataPaths paths) =>
        {
            string target;
            bool selectFile = false;
            switch (kind)
            {
                case "logs":     target = paths.LogsDir; break;
                case "db":       target = paths.DatabaseFile; selectFile = true; break;
                case null:
                case "":
                case "root":     target = paths.Root; break;
                default:
                    return Results.BadRequest(new { error = "Неизвестный kind: " + kind });
            }

            try
            {
                if (selectFile && OperatingSystem.IsWindows() && File.Exists(target))
                {
                    // /select подсветит файл в проводнике (БД отдельно открывать смысла нет).
                    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{target}\"");
                }
                else
                {
                    var openPath = selectFile ? (Path.GetDirectoryName(target) ?? paths.Root) : target;
                    if (!Directory.Exists(openPath))
                        return Results.NotFound(new { error = "Папка не найдена: " + openPath });
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = openPath,
                        UseShellExecute = true
                    });
                }
                return Results.Ok(new { success = true });
            }
            catch (Exception e)
            {
                return Results.Json(new { error = "Не удалось открыть: " + e.Message }, statusCode: 500);
            }
        });
    }
}
