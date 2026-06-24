namespace DeepSeekChat.Services;

/// <summary>
/// Централизованный доступ к настраиваемым лимитам/таймаутам приложения.
/// Все значения хранятся в ChatStore.app_settings; здесь — кэш в памяти
/// (читаем все ключи разом на первом обращении или после Invalidate).
/// Каждое поле возвращает дефолт, если в БД ничего не лежит или значение битое.
/// </summary>
public class LimitsProvider
{
    private readonly ChatStore _store;
    private readonly object _lock = new();
    private Dictionary<string, string?>? _cache;

    public LimitsProvider(ChatStore store) { _store = store; }

    // POST настроек должен вызвать Invalidate — иначе кэш отдаст устаревшее значение.
    public void Invalidate()
    {
        lock (_lock) _cache = null;
    }

    private string? Get(string key)
    {
        lock (_lock)
        {
            if (_cache == null) _cache = _store.GetAllSettings();
            return _cache.TryGetValue(key, out var v) ? v : null;
        }
    }

    private int GetInt(string key, int @default)
    {
        var raw = Get(key);
        return int.TryParse(raw, out var v) && v > 0 ? v : @default;
    }

    private long GetLong(string key, long @default)
    {
        var raw = Get(key);
        return long.TryParse(raw, out var v) && v > 0 ? v : @default;
    }

    // ===== Запрос к модели =====
    public int MaxRequestChars            => GetInt ("max_request_chars",              1_000_000);
    public int HistoryToolResultLimit     => GetInt ("history_tool_result_limit",       1_200);
    public int HistoryBulkArgLimit        => GetInt ("history_bulk_arg_limit",            200);
    public int MaxRounds                  => GetInt ("max_rounds",                         80);

    // ===== Файловые инструменты =====
    public int  FileMaxOutputChars        => GetInt ("file_max_output_chars",         100_000);
    public long FileMaxReadBytes          => GetLong("file_max_read_bytes",            256L * 1024);
    public long FileMaxEditBytes          => GetLong("file_max_edit_bytes",            1024L * 1024);

    // ===== Поиск по проекту =====
    public long SearchMaxFileBytes        => GetLong("search_max_file_bytes",          1024L * 1024);
    public int  SearchMaxMatches          => GetInt ("search_max_matches",                200);
    public int  FindMaxResults            => GetInt ("find_max_results",                  200);

    // ===== Веб (fetch_url + Tavily) =====
    public long WebMaxBytes               => GetLong("web_max_bytes",                  3L * 1024 * 1024);
    public int  WebMaxOutputChars         => GetInt ("web_max_output_chars",          100_000);
    public int  WebTimeoutSeconds         => GetInt ("web_timeout_seconds",                20);
    public int  TavilyMaxOutputChars      => GetInt ("tavily_max_output_chars",       100_000);
    public int  TavilyPerResultChars      => GetInt ("tavily_per_result_chars",            600);
    public int  TavilyTimeoutSeconds      => GetInt ("tavily_timeout_seconds",              30);

    // ===== Прикреплённые файлы =====
    public long ContextMaxReadBytes       => GetLong("context_max_read_bytes",         512L * 1024);
    public int  ContextMaxOutputChars     => GetInt ("context_max_output_chars",      100_000);
    public long AttachmentMaxBytes        => GetLong("attachment_max_bytes",           1024L * 1024);

    // ===== Health-ping (клиентский) =====
    public int  HealthPingIntervalMs      => GetInt ("health_ping_interval_ms",         10_000);
    public int  HealthPingTimeoutMs       => GetInt ("health_ping_timeout_ms",           4_000);

    // ===== PowerShell =====
    public int  PowerShellMaxOutputChars         => GetInt("powershell_max_output_chars",         100_000);
    public int  PowerShellTimeoutSeconds         => GetInt("powershell_timeout_seconds",               120);
    public int  PowerShellConfirmTimeoutSeconds  => GetInt("powershell_confirm_timeout_seconds",       300);
}
