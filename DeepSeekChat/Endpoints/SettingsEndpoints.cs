using DeepSeekChat.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace DeepSeekChat.Endpoints;

public static class SettingsEndpoints
{
    public static void MapSettingsEndpoints(this WebApplication app)
    {
        // ===== API: получить настройки =====
        app.MapGet("/api/settings", (IConfiguration config, ChatStore store) =>
        {
            var deepSeek = config.GetSection("DeepSeek");
            var appUi = config.GetSection("App");

            // ApiKey хранится в БД, а не в конфиге (чтобы репо можно было шарить без утечки секрета).
            // Fallback на конфиг — только на случай старых установок, миграция в БД делается на старте.
            var apiKeyFromDb = store.GetSetting("deepseek_api_key");
            var effectiveApiKey = !string.IsNullOrWhiteSpace(apiKeyFromDb) ? apiKeyFromDb : (deepSeek["ApiKey"] ?? "");

            return Results.Ok(new
            {
                deepSeek = new
                {
                    apiKey = effectiveApiKey,
                    baseUrl = deepSeek["BaseUrl"] ?? "https://api.deepseek.com",
                    defaultModel = deepSeek["DefaultModel"] ?? "deepseek-v4-flash",
                    models = string.Join(", ", deepSeek.GetSection("Models").Get<List<string>>() ?? new List<string> { "deepseek-v4-flash", "deepseek-v4-pro" }),
                    defaultMode = deepSeek["DefaultMode"] ?? "chat"
                },
                behavior = new
                {
                    common = new { systemPrompt = config["Behavior:Common:SystemPrompt"] ?? "" },
                    chat = ReadBehaviorMode(config, "Chat"),
                    code = ReadBehaviorMode(config, "Code"),
                    plan = ReadBehaviorMode(config, "Plan"),
                    custom = ReadBehaviorMode(config, "Custom")
                },
                app = new
                {
                    theme = appUi["Theme"] ?? "dark",
                    leftPanelWidth = int.TryParse(appUi["LeftPanelWidth"], out var w) ? w : 250
                }
            });
        });

        // ===== API: сохранить настройки =====
        app.MapPost("/api/settings", async (HttpRequest request, ChatStore store, UserDataPaths paths) =>
        {
            try
            {
                var body = await request.ReadFromJsonAsync<Dictionary<string, object>>();
                if (body == null)
                    return Results.BadRequest(new { error = "Пустое тело запроса" });

                // ApiKey — отдельной веткой в БД, не в JSON. Это позволяет коммитить
                // appsettings.Local.json (или удалять его) без утечки секрета.
                if (body.TryGetValue("apiKey", out var apiKeyValRaw))
                {
                    var apiKeyStr = (apiKeyValRaw?.ToString() ?? "").Trim();
                    store.SetSetting("deepseek_api_key", apiKeyStr);
                }

                var localPath = paths.LocalSettingsFile;

                var localJson = "{}";
                if (File.Exists(localPath))
                    localJson = await File.ReadAllTextAsync(localPath);

                using var doc = System.Text.Json.JsonDocument.Parse(localJson);
                using var stream = new MemoryStream();
                using var writer = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions
                {
                    Indented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });

                writer.WriteStartObject();

                var root = doc.RootElement;

                // DeepSeek
                writer.WritePropertyName("DeepSeek");
                writer.WriteStartObject();

                var hasDeepSeek = root.TryGetProperty("DeepSeek", out var existingDeepSeek);

                // ApiKey в JSON больше не пишем — он живёт в БД (см. ветку выше).
                // Если в существующем appsettings.Local.json остался старый ApiKey, его не переносим:
                // на старте приложения сделана миграция этого значения в БД, дальше JSON-копия не нужна.

                if (body.TryGetValue("baseUrl", out var baseUrl))
                    writer.WriteString("BaseUrl", baseUrl.ToString());
                else if (hasDeepSeek && existingDeepSeek.TryGetProperty("BaseUrl", out var existingBaseUrl))
                {
                    writer.WritePropertyName("BaseUrl");
                    existingBaseUrl.WriteTo(writer);
                }

                if (body.TryGetValue("defaultModel", out var defaultModel))
                    writer.WriteString("DefaultModel", defaultModel.ToString());
                else if (hasDeepSeek && existingDeepSeek.TryGetProperty("DefaultModel", out var existingDefaultModel))
                {
                    writer.WritePropertyName("DefaultModel");
                    existingDefaultModel.WriteTo(writer);
                }

                if (body.TryGetValue("models", out var models))
                {
                    writer.WritePropertyName("Models");
                    writer.WriteStartArray();
                    foreach (var m in models.ToString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        writer.WriteStringValue(m);
                    writer.WriteEndArray();
                }
                else if (hasDeepSeek && existingDeepSeek.TryGetProperty("Models", out var existingModels))
                {
                    writer.WritePropertyName("Models");
                    existingModels.WriteTo(writer);
                }

                if (body.TryGetValue("defaultMode", out var defaultMode))
                    writer.WriteString("DefaultMode", defaultMode.ToString());
                else if (hasDeepSeek && existingDeepSeek.TryGetProperty("DefaultMode", out var existingDefaultMode))
                {
                    writer.WritePropertyName("DefaultMode");
                    existingDefaultMode.WriteTo(writer);
                }

                writer.WriteEndObject(); // DeepSeek

                // Behavior
                writer.WritePropertyName("Behavior");
                writer.WriteStartObject();

                var hasBehavior = root.TryGetProperty("Behavior", out var existingBehavior);

                writer.WritePropertyName("Common");
                writer.WriteStartObject();
                if (body.TryGetValue("commonSystemPrompt", out var commonPrompt))
                {
                    writer.WriteString("SystemPrompt", commonPrompt?.ToString() ?? "");
                }
                else if (existingBehavior.ValueKind != System.Text.Json.JsonValueKind.Undefined
                         && existingBehavior.TryGetProperty("Common", out var existingCommon)
                         && existingCommon.TryGetProperty("SystemPrompt", out var existingCommonPrompt))
                {
                    writer.WritePropertyName("SystemPrompt");
                    existingCommonPrompt.WriteTo(writer);
                }
                writer.WriteEndObject();

                WriteBehaviorMode(writer, body, existingBehavior, "Chat");
                WriteBehaviorMode(writer, body, existingBehavior, "Code");
                WriteBehaviorMode(writer, body, existingBehavior, "Plan");
                WriteBehaviorMode(writer, body, existingBehavior, "Custom");

                writer.WriteEndObject(); // Behavior

                // App
                writer.WritePropertyName("App");
                writer.WriteStartObject();

                var hasApp = root.TryGetProperty("App", out var existingApp);

                if (body.TryGetValue("theme", out var theme))
                    writer.WriteString("Theme", theme.ToString());
                else if (hasApp && existingApp.TryGetProperty("Theme", out var existingTheme))
                {
                    writer.WritePropertyName("Theme");
                    existingTheme.WriteTo(writer);
                }

                if (body.TryGetValue("leftPanelWidth", out var leftPanelWidth) && int.TryParse(leftPanelWidth.ToString(), out var w))
                    writer.WriteNumber("LeftPanelWidth", w);
                else if (hasApp && existingApp.TryGetProperty("LeftPanelWidth", out var existingWidth))
                {
                    writer.WritePropertyName("LeftPanelWidth");
                    existingWidth.WriteTo(writer);
                }

                writer.WriteEndObject(); // App

                writer.WriteEndObject();
                writer.Flush();

                stream.Position = 0;
                var newJson = new StreamReader(stream).ReadToEnd();
                await File.WriteAllTextAsync(localPath, newJson);

                return Results.Ok(new { success = true });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = $"Ошибка сохранения: {ex.Message}" }, statusCode: 500);
            }
        });
    }

    private static object ReadBehaviorMode(IConfiguration config, string mode)
    {
        var section = config.GetSection($"Behavior:{mode}");
        return new
        {
            systemPrompt = section["SystemPrompt"] ?? "",
            temperature = section["Temperature"] ?? "1",
            topP = section["TopP"] ?? "1",
            maxTokens = section["MaxTokens"] ?? "8192",
            presencePenalty = section["PresencePenalty"] ?? "0",
            frequencyPenalty = section["FrequencyPenalty"] ?? "0"
        };
    }

    private static void WriteBehaviorMode(System.Text.Json.Utf8JsonWriter writer, Dictionary<string, object> body, System.Text.Json.JsonElement existingBehavior, string mode)
    {
        writer.WritePropertyName(mode);
        writer.WriteStartObject();

        var fields = new[] { "SystemPrompt", "Temperature", "TopP", "MaxTokens", "PresencePenalty", "FrequencyPenalty" };
        var camelFields = new[] { "systemPrompt", "temperature", "topP", "maxTokens", "presencePenalty", "frequencyPenalty" };

        for (int i = 0; i < fields.Length; i++)
        {
            if (body.TryGetValue($"{mode}{fields[i]}", out var val)
                || body.TryGetValue($"{mode.ToLower()}{fields[i]}", out val)
                || body.TryGetValue(camelFields[i], out val))
            {
                writer.WriteString(fields[i], val.ToString());
            }
            else if (existingBehavior.ValueKind != System.Text.Json.JsonValueKind.Undefined
                     && existingBehavior.TryGetProperty(mode, out var existingMode)
                     && existingMode.TryGetProperty(fields[i], out var existingVal))
            {
                writer.WritePropertyName(fields[i]);
                existingVal.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}
