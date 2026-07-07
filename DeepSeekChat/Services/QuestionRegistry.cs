using System.Collections.Concurrent;

namespace DeepSeekChat.Services;

/// <summary>
/// Реестр ожидающих ответов пользователя на вопросы модели (инструмент ask_user
/// в режиме Plan). SSE-эндпоинт создаёт ожидание и уходит в await, а отдельный
/// эндпоинт /api/chat/answer резолвит его массивом ответов (в том же порядке,
/// что и вопросы в questions[]).
/// </summary>
public class QuestionRegistry
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<string?>>> _pending = new();

    // Создаёт ожидание и возвращает id + задачу с массивом ответов.
    // Массив может содержать null для «пропущенных» вопросов.
    public (string Id, Task<IReadOnlyList<string?>> Task) Create()
    {
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<IReadOnlyList<string?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        return (id, tcs.Task);
    }

    // Разрешает ожидание ответами пользователя. true, если такое ожидание было.
    public bool Resolve(string id, IReadOnlyList<string?> answers)
    {
        if (_pending.TryRemove(id, out var tcs))
            return tcs.TrySetResult(answers);
        return false;
    }

    // Снимает зависшее ожидание (таймаут / закрытая вкладка) как пустой ответ.
    public void Cancel(string id)
    {
        if (_pending.TryRemove(id, out var tcs))
            tcs.TrySetResult(Array.Empty<string?>());
    }
}
