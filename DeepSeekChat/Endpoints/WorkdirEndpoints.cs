using DeepSeekChat.Models;
using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

public static class WorkdirEndpoints
{
    public static void MapWorkdirEndpoints(this WebApplication app)
    {
        // ===== API: проверка рабочей директории =====
        // Бэкенд работает на машине пользователя, поэтому Directory.Exists проверяет
        // реальную локальную ФС. Браузер сам этого сделать не может.
        app.MapPost("/api/workdir/validate", (WorkdirRequest req) =>
        {
            var path = (req?.Path ?? "").Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(path))
                return Results.Ok(new { valid = false, path = "", reason = "Пустой путь" });

            bool exists;
            string normalized = path;
            try
            {
                normalized = Path.GetFullPath(path);
                exists = Directory.Exists(normalized);
            }
            catch (Exception ex)
            {
                return Results.Ok(new { valid = false, path, reason = $"Некорректный путь: {ex.Message}" });
            }

            return exists
                ? Results.Ok(new { valid = true, path = normalized, reason = "" })
                : Results.Ok(new { valid = false, path = normalized, reason = "Папка не найдена" });
        });

        // ===== API: выбрать рабочую директорию через нативный диалог =====
        // Браузер из соображений безопасности не отдаёт абсолютный путь к папке,
        // поэтому открываем современный диалог выбора папки Windows (в стиле
        // Проводника) на стороне сервера — это та же локальная машина. Возвращаем
        // выбранный путь — фронт прогоняет его через обычный applyWorkdir
        // (общий механизм назначения директории не меняется).
        app.MapPost("/api/workdir/pick", () =>
        {
            if (!OperatingSystem.IsWindows())
                return Results.Json(new { error = "Выбор папки доступен только на Windows." }, statusCode: 500);
            try
            {
                var path = FolderPicker.Pick("Выберите рабочую директорию проекта");
                if (string.IsNullOrWhiteSpace(path))
                    return Results.Ok(new { cancelled = true, path = "" }); // нажали «Отмена»
                return Results.Ok(new { cancelled = false, path });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = "Ошибка выбора папки: " + ex.Message }, statusCode: 500);
            }
        });
    }
}
