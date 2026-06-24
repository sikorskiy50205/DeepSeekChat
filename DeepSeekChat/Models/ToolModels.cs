using System.Text.Json.Serialization;

namespace DeepSeekChat.Models;

// ===== Определение инструмента (отправляется в запросе, поле "tools") =====

public class ToolDefinition
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "function";

    [JsonPropertyName("function")]
    public ToolFunctionDef Function { get; set; } = new();
}

public class ToolFunctionDef
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    // JSON Schema параметров (анонимный объект).
    [JsonPropertyName("parameters")]
    public object Parameters { get; set; } = new { type = "object", properties = new { } };
}

// ===== Вызов инструмента (в ответе модели и при отправке обратно) =====

public class ToolCall
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = "function";

    [JsonPropertyName("function")]
    public ToolCallFunction Function { get; set; } = new();
}

public class ToolCallFunction
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    // Аргументы приходят строкой JSON.
    [JsonPropertyName("arguments")]
    public string? Arguments { get; set; }
}
