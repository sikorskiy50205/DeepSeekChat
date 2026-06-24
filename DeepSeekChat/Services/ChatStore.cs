using Microsoft.Data.Sqlite;

namespace DeepSeekChat.Services;

/// <summary>
/// Хранилище чатов и сообщений в SQLite.
/// Путь к БД определяет UserDataPaths: portable-mode → ./data/chats.db рядом с приложением,
/// installed-mode → %LOCALAPPDATA%\DeepSeekChat\chats.db.
/// </summary>
public class ChatStore
{
    private readonly string _connectionString;

    public ChatStore(UserDataPaths paths)
    {
        _connectionString = $"Data Source={paths.DatabaseFile}";
        InitSchema();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        // Включаем foreign keys (ON DELETE CASCADE для сообщений)
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitSchema()
    {
        using var conn = Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS chats (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    uuid TEXT,
    title TEXT NOT NULL,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS messages (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    chat_id INTEGER NOT NULL REFERENCES chats(id) ON DELETE CASCADE,
    role TEXT NOT NULL,
    content TEXT NOT NULL,
    created_at TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_messages_chat ON messages(chat_id);

CREATE TABLE IF NOT EXISTS balance_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    balance TEXT NOT NULL,
    currency TEXT,
    checked_at TEXT NOT NULL
);

-- Прочие настройки приложения (ключ-значение): защищённые пути и т.п.
CREATE TABLE IF NOT EXISTS app_settings (
    key TEXT PRIMARY KEY,
    value TEXT
);
";
            cmd.ExecuteNonQuery();
        }

        // ===== Миграция: добавляем колонку uuid в chats, если её нет, и
        // бэкфиллим UUID для уже существующих чатов. =====
        bool hasUuid = false;
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(chats);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                // table_info: cid, name, type, notnull, dflt_value, pk
                if (reader.GetString(1) == "uuid") { hasUuid = true; break; }
            }
        }

        if (!hasUuid)
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE chats ADD COLUMN uuid TEXT;";
            alter.ExecuteNonQuery();
        }

        var idsToBackfill = new List<long>();
        using (var sel = conn.CreateCommand())
        {
            sel.CommandText = "SELECT id FROM chats WHERE uuid IS NULL OR uuid = '';";
            using var reader = sel.ExecuteReader();
            while (reader.Read()) idsToBackfill.Add(reader.GetInt64(0));
        }

        foreach (var id in idsToBackfill)
        {
            using var upd = conn.CreateCommand();
            upd.CommandText = "UPDATE chats SET uuid = $uuid WHERE id = $id;";
            upd.Parameters.AddWithValue("$uuid", Guid.NewGuid().ToString());
            upd.Parameters.AddWithValue("$id", id);
            upd.ExecuteNonQuery();
        }

        // ===== Миграция: колонка working_dir (рабочая директория чата) =====
        EnsureColumn(conn, "chats", "working_dir", "TEXT");

        // ===== Миграция: траектория инструментов в истории =====
        EnsureColumn(conn, "messages", "tool_calls", "TEXT");   // JSON tool_calls у assistant
        EnsureColumn(conn, "messages", "tool_call_id", "TEXT"); // id у сообщений role=tool
    }

    // Добавляет колонку в таблицу, если её ещё нет (idempotent-миграция).
    private static void EnsureColumn(SqliteConnection conn, string table, string column, string type)
    {
        bool exists = false;
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = $"PRAGMA table_info({table});";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetString(1) == column) { exists = true; break; }
            }
        }
        if (!exists)
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type};";
            alter.ExecuteNonQuery();
        }
    }

    public long CreateChat(string title = "Новый чат")
    {
        var now = DateTime.UtcNow.ToString("o");
        var uuid = Guid.NewGuid().ToString();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO chats (uuid, title, created_at, updated_at) VALUES ($uuid, $title, $now, $now);
SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$uuid", uuid);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$now", now);
        var id = (long)(cmd.ExecuteScalar() ?? 0L);
        return id;
    }

    public List<ChatSummary> ListChats()
    {
        var list = new List<ChatSummary>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT c.id, c.uuid, c.title, c.created_at, c.updated_at, c.working_dir,
       (SELECT COUNT(*) FROM messages m WHERE m.chat_id = c.id) AS message_count
FROM chats c
ORDER BY c.updated_at DESC;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ChatSummary
            {
                Id = reader.GetInt64(0),
                Uuid = reader.IsDBNull(1) ? "" : reader.GetString(1),
                Title = reader.GetString(2),
                CreatedAt = reader.GetString(3),
                UpdatedAt = reader.GetString(4),
                WorkingDir = reader.IsDBNull(5) ? "" : reader.GetString(5),
                MessageCount = reader.GetInt64(6)
            });
        }
        return list;
    }

    public ChatSummary? GetChat(long chatId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, uuid, title, created_at, updated_at, working_dir FROM chats WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", chatId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new ChatSummary
        {
            Id = reader.GetInt64(0),
            Uuid = reader.IsDBNull(1) ? "" : reader.GetString(1),
            Title = reader.GetString(2),
            CreatedAt = reader.GetString(3),
            UpdatedAt = reader.GetString(4),
            WorkingDir = reader.IsDBNull(5) ? "" : reader.GetString(5)
        };
    }

    public List<ChatMessage> GetMessages(long chatId)
    {
        var list = new List<ChatMessage>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT id, chat_id, role, content, created_at, tool_calls, tool_call_id
FROM messages
WHERE chat_id = $chatId
ORDER BY id ASC;";
        cmd.Parameters.AddWithValue("$chatId", chatId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ChatMessage
            {
                Id = reader.GetInt64(0),
                ChatId = reader.GetInt64(1),
                Role = reader.GetString(2),
                Content = reader.GetString(3),
                CreatedAt = reader.GetString(4),
                ToolCallsJson = reader.IsDBNull(5) ? null : reader.GetString(5),
                ToolCallId = reader.IsDBNull(6) ? null : reader.GetString(6)
            });
        }
        return list;
    }

    public long AddMessage(long chatId, string role, string content, string? toolCallsJson = null, string? toolCallId = null)
    {
        var now = DateTime.UtcNow.ToString("o");
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        long id;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO messages (chat_id, role, content, created_at, tool_calls, tool_call_id)
VALUES ($chatId, $role, $content, $now, $toolCalls, $toolCallId);
SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$chatId", chatId);
            cmd.Parameters.AddWithValue("$role", role);
            cmd.Parameters.AddWithValue("$content", content);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$toolCalls", (object?)toolCallsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$toolCallId", (object?)toolCallId ?? DBNull.Value);
            id = (long)(cmd.ExecuteScalar() ?? 0L);
        }

        using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE chats SET updated_at = $now WHERE id = $chatId;";
            upd.Parameters.AddWithValue("$now", now);
            upd.Parameters.AddWithValue("$chatId", chatId);
            upd.ExecuteNonQuery();
        }

        tx.Commit();
        return id;
    }

    // Удаляет одно сообщение по id. Используется при сжатии истории чата.
    public bool DeleteMessage(long messageId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM messages WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", messageId);
        return cmd.ExecuteNonQuery() > 0;
    }

    // Обнуляет колонку tool_calls (JSON) у assistant-сообщения, оставляя сам
    // текст. Используется при сжатии, чтобы убрать «жирные» аргументы инструментов.
    public bool ClearMessageToolCalls(long messageId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE messages SET tool_calls = NULL WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", messageId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool SetWorkingDir(long chatId, string? workingDir)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE chats SET working_dir = $wd WHERE id = $id;";
        cmd.Parameters.AddWithValue("$wd", (object?)workingDir ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", chatId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool RenameChat(long chatId, string newTitle)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE chats SET title = $title, updated_at = $now WHERE id = $id;";
        cmd.Parameters.AddWithValue("$title", newTitle);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$id", chatId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool DeleteChat(long chatId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM chats WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", chatId);
        return cmd.ExecuteNonQuery() > 0;
    }

    // ===== Баланс =====

    public BalanceRecord AddBalance(string balance, string? currency)
    {
        var now = DateTime.UtcNow.ToString("o");
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO balance_history (balance, currency, checked_at)
VALUES ($balance, $currency, $now);
SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$balance", balance);
        cmd.Parameters.AddWithValue("$currency", (object?)currency ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        var id = (long)(cmd.ExecuteScalar() ?? 0L);
        return new BalanceRecord { Id = id, Balance = balance, Currency = currency ?? "", CheckedAt = now };
    }

    public BalanceRecord? GetLastBalance()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, balance, currency, checked_at FROM balance_history ORDER BY id DESC LIMIT 1;";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new BalanceRecord
        {
            Id = reader.GetInt64(0),
            Balance = reader.GetString(1),
            Currency = reader.IsDBNull(2) ? "" : reader.GetString(2),
            CheckedAt = reader.GetString(3)
        };
    }

    public List<BalanceRecord> GetBalanceHistory(int limit = 100)
    {
        var list = new List<BalanceRecord>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, balance, currency, checked_at FROM balance_history ORDER BY id DESC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new BalanceRecord
            {
                Id = reader.GetInt64(0),
                Balance = reader.GetString(1),
                Currency = reader.IsDBNull(2) ? "" : reader.GetString(2),
                CheckedAt = reader.GetString(3)
            });
        }
        return list;
    }

    public void ClearBalanceHistory()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM balance_history;";
        cmd.ExecuteNonQuery();
    }

    // ===== Прочие настройки (key-value) =====

    public string? GetSetting(string key)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        var v = cmd.ExecuteScalar();
        return v == null || v is DBNull ? null : (string)v;
    }

    public void SetSetting(string key, string? value)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO app_settings (key, value) VALUES ($k, $v)
ON CONFLICT(key) DO UPDATE SET value = $v;";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", (object?)value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    // Удаляет конкретный ключ. Используется при сбросе настроек к дефолтам:
    // после удаления LimitsProvider при следующем чтении вернёт значение по умолчанию.
    public void DeleteSetting(string key)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM app_settings WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.ExecuteNonQuery();
    }

    // Возвращает все ключи из app_settings одним проходом. Используется
    // LimitsProvider для hydrate кэша на старте и после POST настроек.
    public Dictionary<string, string?> GetAllSettings()
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM app_settings;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var k = reader.GetString(0);
            var v = reader.IsDBNull(1) ? null : reader.GetString(1);
            result[k] = v;
        }
        return result;
    }

    // ===== Учёт расхода Tavily (локальный счётчик) =====

    public (int Queries, int Credits) GetTavilyUsage()
    {
        int.TryParse(GetSetting("tavily_queries"), out var q);
        int.TryParse(GetSetting("tavily_credits"), out var c);
        return (q, c);
    }

    public void IncrementTavily(int credits)
    {
        var (q, c) = GetTavilyUsage();
        SetSetting("tavily_queries", (q + 1).ToString());
        SetSetting("tavily_credits", (c + credits).ToString());
    }

    public void ResetTavilyUsage()
    {
        SetSetting("tavily_queries", "0");
        SetSetting("tavily_credits", "0");
    }

    // ===== Набор изменений файлов (для отката последнего хода) =====

    public bool UuidExists(string uuid)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM chats WHERE uuid = $uuid LIMIT 1;";
        cmd.Parameters.AddWithValue("$uuid", uuid);
        return cmd.ExecuteScalar() != null;
    }

    /// <summary>
    /// Создаёт чат и наполняет его сообщениями за одну транзакцию.
    /// Используется для импорта — сохраняются оригинальные uuid и метки времени.
    /// </summary>
    public long ImportChat(string title, string uuid, string createdAt, string updatedAt,
        IEnumerable<(string Role, string Content, string CreatedAt, string? ToolCallsJson, string? ToolCallId)> messages)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        long chatId;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO chats (uuid, title, created_at, updated_at)
VALUES ($uuid, $title, $created, $updated);
SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$uuid", uuid);
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$created", createdAt);
            cmd.Parameters.AddWithValue("$updated", updatedAt);
            chatId = (long)(cmd.ExecuteScalar() ?? 0L);
        }

        foreach (var (role, content, ts, toolCallsJson, toolCallId) in messages)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO messages (chat_id, role, content, created_at, tool_calls, tool_call_id)
VALUES ($chat, $role, $content, $created, $toolCalls, $toolCallId);";
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$role", role);
            cmd.Parameters.AddWithValue("$content", content);
            cmd.Parameters.AddWithValue("$created", string.IsNullOrEmpty(ts) ? DateTime.UtcNow.ToString("o") : ts);
            cmd.Parameters.AddWithValue("$toolCalls", (object?)toolCallsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$toolCallId", (object?)toolCallId ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return chatId;
    }
}

public class ChatSummary
{
    public long Id { get; set; }
    public string Uuid { get; set; } = "";
    public string Title { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public string WorkingDir { get; set; } = "";
    public long MessageCount { get; set; }
}

public class ChatMessage
{
    public long Id { get; set; }
    public long ChatId { get; set; }
    public string Role { get; set; } = "";
    public string Content { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string? ToolCallsJson { get; set; } // JSON tool_calls (для assistant)
    public string? ToolCallId { get; set; }    // id (для role=tool)
}

public class BalanceRecord
{
    public long Id { get; set; }
    public string Balance { get; set; } = "";
    public string Currency { get; set; } = "";
    public string CheckedAt { get; set; } = "";
}

