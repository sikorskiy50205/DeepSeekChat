using System.Text;
using System.Text.Json;
using DeepSeekChat.Models;

namespace DeepSeekChat.Services;

/// <summary>
/// Инструменты режима планирования. Пока один: ask_user — задать пользователю
/// уточняющие вопросы с вариантами ответов и дождаться выбора. Собственно
/// ожидание живёт в QuestionRegistry, а SSE-цикл в DeepSeekHost связывает
/// вызов инструмента с UI-плашкой.
/// </summary>
public static class PlanTools
{
    // Определения инструментов, отправляемые в DeepSeek (поле "tools").
    // Добавляются в тело запроса только когда режим = "plan" (см. DeepSeekService).
    public static List<ToolDefinition> Definitions => new()
    {
        new ToolDefinition
        {
            Function = new ToolFunctionDef
            {
                Name = "ask_user",
                Description =
                    "Задаёт пользователю один или несколько уточняющих вопросов и дожидается ответов. " +
                    "Используй ЛЮБОЙ раз, когда в задаче есть неоднозначность или недостающие входные данные " +
                    "(выбор технологии, файла, места создания, формата и т.п.). Не угадывай — спрашивай. " +
                    "Для каждого вопроса указывай 2–5 конкретных вариантов ответа в options[]; " +
                    "не используй бессодержательные варианты вроде [\"да\",\"нет\"]. " +
                    "Если ответ может быть произвольным — ставь allow_free_text=true. " +
                    "Связанные вопросы отправляй одним вызовом в поле questions[], а не по одному подряд. " +
                    "Возвращает текст с ответами пользователя (по одному на вопрос).",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        questions = new
                        {
                            type = "array",
                            description = "Список вопросов (обычно 1–4). Все будут показаны пользователю одной плашкой.",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    question = new
                                    {
                                        type = "string",
                                        description = "Текст вопроса, обращённый к пользователю."
                                    },
                                    options = new
                                    {
                                        type = "array",
                                        description = "Варианты ответа (2–5 штук), из которых пользователь выберет один.",
                                        items = new { type = "string" }
                                    },
                                    allow_free_text = new
                                    {
                                        type = "boolean",
                                        description = "Если true — пользователь может ввести свой ответ, а не только выбрать из options."
                                    }
                                },
                                required = new[] { "question", "options" }
                            }
                        }
                    },
                    required = new[] { "questions" }
                }
            }
        }
    };

    // Разбирает JSON-аргументы вызова ask_user в список вопросов.
    // Толерантен к отсутствию/битому JSON — вернёт пустой список, а обработчик
    // в SSE-цикле превратит это в ошибочное tool-сообщение модели.
    public static List<AskQuestion> ParseQuestions(string? argumentsJson)
    {
        var result = new List<AskQuestion>();
        if (string.IsNullOrWhiteSpace(argumentsJson)) return result;

        JsonDocument doc;
        try { doc = JsonDocument.Parse(argumentsJson); }
        catch { return result; }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("questions", out var arr) ||
                arr.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var q in arr.EnumerateArray())
            {
                if (q.ValueKind != JsonValueKind.Object) continue;
                var text = q.TryGetProperty("question", out var qt) ? (qt.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(text)) continue;

                var opts = new List<string>();
                if (q.TryGetProperty("options", out var optArr) && optArr.ValueKind == JsonValueKind.Array)
                    foreach (var o in optArr.EnumerateArray())
                        if (o.ValueKind == JsonValueKind.String)
                        {
                            var s = o.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) opts.Add(s!);
                        }

                var allowFree = false;
                if (q.TryGetProperty("allow_free_text", out var af) &&
                    (af.ValueKind == JsonValueKind.True || af.ValueKind == JsonValueKind.False))
                    allowFree = af.GetBoolean();

                result.Add(new AskQuestion
                {
                    Question = text,
                    Options = opts,
                    AllowFreeText = allowFree
                });
            }
        }

        return result;
    }

    // Собирает результат для модели: текст с парами «вопрос → ответ».
    // Именно в таком виде уходит role=tool в следующий раунд.
    public static string FormatAnswers(IReadOnlyList<AskQuestion> questions, IReadOnlyList<string?> answers)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Ответы пользователя:");
        for (int i = 0; i < questions.Count; i++)
        {
            var a = i < answers.Count ? answers[i] : null;
            var shown = string.IsNullOrWhiteSpace(a) ? "(нет ответа)" : a!.Trim();
            sb.AppendLine($"{i + 1}. \"{questions[i].Question}\" → {shown}");
        }
        return sb.ToString().TrimEnd();
    }

    // Плейсхолдер, когда пользователь закрыл плашку или истёк таймаут.
    public static string TimeoutMessage() =>
        "Пользователь не ответил на вопросы (таймаут или отмена). " +
        "Не продолжай выполнение — сформулируй план на основе разумных дефолтов и " +
        "явно перечисли предположения, которые ты сделал вместо ответов.";
}

// Один разобранный вопрос из аргументов ask_user.
public class AskQuestion
{
    public string Question { get; set; } = "";
    public List<string> Options { get; set; } = new();
    public bool AllowFreeText { get; set; }
}
