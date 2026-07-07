namespace DeepSeekChat.Models;

// Тела запросов для minimal API эндпоинтов. Все поля nullable — endpoint'ы сами
// проверяют наличие и валидируют.

public record RenameChatRequest(string? Title);

public record WorkdirRequest(string? Path);

public record ContextRequest(string? ProtectedPaths, string? CompactMode = null, int? CompactTailCount = null);

public record PowershellSettingsRequest(bool? Enabled);

public record ConfirmRequest(string? Id, bool Approved);

public record AnswerRequest(string? Id, List<string?>? Answers);

public record TavilySettingsRequest(bool? Enabled, string? ApiKey, bool? Advanced);
