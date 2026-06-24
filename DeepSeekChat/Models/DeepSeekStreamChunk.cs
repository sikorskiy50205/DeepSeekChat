using System.Text.Json.Serialization;

namespace DeepSeekChat.Models;

public class DeepSeekStreamChunk
{
    [JsonPropertyName("choices")]
    public List<DeepSeekStreamChoice> Choices { get; set; } = [];
}

public class DeepSeekStreamChoice
{
    [JsonPropertyName("delta")]
    public DeepSeekStreamDelta? Delta { get; set; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; set; }
}

public class DeepSeekStreamDelta
{
    [JsonPropertyName("content")]
    public string? Content { get; set; }

    // Фрагменты вызовов инструментов (собираются по index в течение стрима).
    [JsonPropertyName("tool_calls")]
    public List<StreamToolCall>? ToolCalls { get; set; }
}

public class StreamToolCall
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("function")]
    public StreamToolCallFunction? Function { get; set; }
}

public class StreamToolCallFunction
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("arguments")]
    public string? Arguments { get; set; }
}
