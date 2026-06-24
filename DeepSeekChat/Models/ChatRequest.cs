namespace DeepSeekChat.Models;

public class ChatRequest
{
    public long? ChatId { get; set; }
    public string Model { get; set; } = "deepseek-v4-flash";
    public string Mode { get; set; } = "chat";
    public string Message { get; set; } = "";

    // Рабочая директория проекта (абсолютный путь). Подставляется в системное
    // сообщение, чтобы модель по умолчанию работала с этой папкой.
    public string? WorkingDir { get; set; }

    // Режим размышлений (чекбокс Thinking) и уровень усилий (high/max).
    public bool Thinking { get; set; }
    public string? ReasoningEffort { get; set; }

    // Custom-параметры (только для mode=custom)
    public double? Temperature { get; set; }
    public double? TopP { get; set; }
    public int? MaxTokens { get; set; }
    public double? PresencePenalty { get; set; }
    public double? FrequencyPenalty { get; set; }

    // Прикреплённые файлы (перетащенные на панель ввода) — сохраняются в папку контекста чата.
    public List<Attachment>? Attachments { get; set; }
}

public class Attachment
{
    public string Name { get; set; } = "";
    public string Content { get; set; } = "";
}
