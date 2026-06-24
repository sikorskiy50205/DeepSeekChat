using System.Collections.Concurrent;

namespace DeepSeekChat.Services;

/// <summary>
/// Реестр ожидающих подтверждений (для опасных операций вроде PowerShell).
/// Стрим-эндпоинт создаёт ожидание, а отдельный эндпоинт /api/chat/confirm его разрешает.
/// </summary>
public class ConfirmationRegistry
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pending = new();

    // Создаёт ожидание подтверждения и возвращает id + задачу, которая
    // завершится true (выполнить) или false (отклонить).
    public (string Id, Task<bool> Task) Create()
    {
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        return (id, tcs.Task);
    }

    // Разрешает ожидание (вызывается из /api/chat/confirm). true — выполнить.
    public bool Resolve(string id, bool approved)
    {
        if (_pending.TryRemove(id, out var tcs))
            return tcs.TrySetResult(approved);
        return false;
    }

    // Снимает зависшее ожидание (таймаут / закрытая вкладка) как отклонение.
    public void Cancel(string id)
    {
        if (_pending.TryRemove(id, out var tcs))
            tcs.TrySetResult(false);
    }
}
