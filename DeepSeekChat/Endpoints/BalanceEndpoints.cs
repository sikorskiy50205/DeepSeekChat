using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeepSeekChat.Endpoints;

public static class BalanceEndpoints
{
    public static void MapBalanceEndpoints(this WebApplication app)
    {
        // ===== API: баланс =====

        // Последний сохранённый баланс из БД (без обращения к DeepSeek).
        app.MapGet("/api/balance", (ChatStore store) =>
        {
            var last = store.GetLastBalance();
            if (last == null) return Results.Ok((object?)null);
            return Results.Ok(new
            {
                id = last.Id,
                balance = last.Balance,
                currency = last.Currency,
                checkedAt = last.CheckedAt
            });
        });

        // Запросить актуальный баланс у DeepSeek и сохранить новую запись в историю.
        app.MapPost("/api/balance/refresh", async (DeepSeekService service, ChatStore store) =>
        {
            try
            {
                var (balance, currency) = await service.GetBalanceAsync();
                var rec = store.AddBalance(balance, currency);
                return Results.Ok(new
                {
                    id = rec.Id,
                    balance = rec.Balance,
                    currency = rec.Currency,
                    checkedAt = rec.CheckedAt
                });
            }
            catch (HttpRequestException ex)
            {
                return Results.Json(new { error = $"Ошибка API DeepSeek: {ex.Message}" }, statusCode: 502);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = $"Ошибка: {ex.Message}" }, statusCode: 500);
            }
        });

        // История балансов (последние 100 записей, новые сверху).
        app.MapGet("/api/balance/history", (ChatStore store) =>
        {
            var list = store.GetBalanceHistory(100).Select(b => new
            {
                id = b.Id,
                balance = b.Balance,
                currency = b.Currency,
                checkedAt = b.CheckedAt
            });
            return Results.Ok(list);
        });

        // Очистить таблицу истории.
        app.MapDelete("/api/balance/history", (ChatStore store) =>
        {
            store.ClearBalanceHistory();
            return Results.Ok(new { success = true });
        });
    }
}
