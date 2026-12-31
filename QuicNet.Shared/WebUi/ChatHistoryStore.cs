using Microsoft.Data.Sqlite;

namespace QuicNet.WebUi;

internal sealed partial class ChatHistoryStore
{
    private const int OutboxLimit = 512;
    private const string PendingFilter = "is_me = 1 AND is_confirmed = 0 AND delivery_state IN ('pending', 'sending')";
    private readonly string _connectionString;
    private readonly object _sync = new();
    private IReadOnlyDictionary<string, long>? _activityCache;
    private DateTime _activityValidUntil;

    public ChatHistoryStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        lock (_sync)
        {
            using var db = Open();
            UseWriteAheadLog(db);
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS messages (
                    peer_id TEXT NOT NULL,
                    message_id TEXT NOT NULL,
                    sender TEXT NOT NULL,
                    content TEXT NOT NULL,
                    timestamp_ms INTEGER NOT NULL,
                    is_me INTEGER NOT NULL,
                    is_confirmed INTEGER NOT NULL,
                    expires_at_ms INTEGER NULL,
                    is_read INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (peer_id, message_id)
                );
                CREATE INDEX IF NOT EXISTS ix_messages_expiry ON messages(expires_at_ms);
                CREATE TABLE IF NOT EXISTS conversation_settings (
                    peer_id TEXT PRIMARY KEY,
                    disappear_after_seconds INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS conversation_drafts (
                    peer_id TEXT PRIMARY KEY,
                    content TEXT NOT NULL,
                    revision TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS hidden_messages (
                    peer_id TEXT NOT NULL,
                    message_id TEXT NOT NULL,
                    hidden_at_ms INTEGER NOT NULL,
                    PRIMARY KEY (peer_id, message_id)
                );
                """;
            command.ExecuteNonQuery();
            using var columns = db.CreateCommand();
            columns.CommandText = "PRAGMA table_info(messages)";
            bool hasDeliveryState = false;
            bool hasIsRead = false;
            using (var reader = columns.ExecuteReader())
                while (reader.Read())
                {
                    hasDeliveryState |= reader.GetString(1) == "delivery_state";
                    hasIsRead |= reader.GetString(1) == "is_read";
                }
            if (!hasDeliveryState)
            {
                columns.CommandText = "ALTER TABLE messages ADD COLUMN delivery_state TEXT NOT NULL DEFAULT 'sent'";
                columns.ExecuteNonQuery();
            }
            if (!hasIsRead)
            {
                columns.CommandText = "ALTER TABLE messages ADD COLUMN is_read INTEGER NOT NULL DEFAULT 0";
                columns.ExecuteNonQuery();
            }
            columns.CommandText = "UPDATE messages SET delivery_state = 'pending' WHERE delivery_state = 'sending' AND is_confirmed = 0";
            columns.ExecuteNonQuery();
            columns.CommandText = "CREATE INDEX IF NOT EXISTS ix_messages_outbox ON messages(delivery_state, timestamp_ms) WHERE is_me = 1 AND is_confirmed = 0";
            columns.ExecuteNonQuery();
            InitializeSocial(db);
            InitializeAttachments(db);
            UpgradeFormat(db);
            UpgradeHistoryIndexes(db);
        }
    }

    internal (string Text, string? Revision) ReadDraft(string peerId)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT content, revision FROM conversation_drafts WHERE peer_id = $peer";
            command.Parameters.AddWithValue("$peer", peerId);
            using var reader = command.ExecuteReader();
            return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : ("", null);
        }
    }

    internal bool SaveDraft(string peerId, string text, string? expectedRevision, string revision)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            // An empty row retains the revision so a delayed save cannot resurrect deleted text.
            command.CommandText = expectedRevision == null
                ? "INSERT INTO conversation_drafts VALUES ($peer, $text, $revision) ON CONFLICT DO NOTHING"
                : "UPDATE conversation_drafts SET content = $text, revision = $revision WHERE peer_id = $peer AND revision = $expected";
            command.Parameters.AddWithValue("$peer", peerId);
            command.Parameters.AddWithValue("$text", text);
            command.Parameters.AddWithValue("$revision", revision);
            if (expectedRevision != null) command.Parameters.AddWithValue("$expected", expectedRevision);
            return command.ExecuteNonQuery() != 0;
        }
    }

    public IReadOnlyList<WebUiServer.ChatMessage> LoadRecent(int limit)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT peer_id, message_id, sender, content, timestamp_ms, is_me, is_confirmed, expires_at_ms, delivery_state, is_read
                FROM messages
                WHERE expires_at_ms IS NULL OR expires_at_ms > $now
                ORDER BY timestamp_ms DESC, message_id DESC, peer_id DESC LIMIT $limit
                """;
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            var messages = new List<WebUiServer.ChatMessage>();
            while (reader.Read()) messages.Add(ReadMessage(reader));
            messages.Reverse();
            return messages;
        }
    }

    public sealed record MessagePage(IReadOnlyList<WebUiServer.ChatMessage> Messages, string? NextBefore);

    public IReadOnlyDictionary<string, long> GetConversationActivity()
    {
        lock (_sync)
        {
            if (_activityCache != null && DateTime.UtcNow < _activityValidUntil) return _activityCache;
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT peer_id, MAX(timestamp_ms) FROM messages WHERE expires_at_ms IS NULL OR expires_at_ms > $now GROUP BY peer_id";
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var reader = command.ExecuteReader();
            var activity = new Dictionary<string, long>(StringComparer.Ordinal);
            while (reader.Read()) activity[reader.GetString(0)] = reader.GetInt64(1);
            _activityValidUntil = DateTime.UtcNow.AddSeconds(10);
            return _activityCache = activity;
        }
    }

    public MessagePage LoadPage(string peerId, int limit, string? before)
    {
        long beforeTimestamp = 0;
        string beforeId = "";
        if (!string.IsNullOrEmpty(before))
        {
            string[] parts = before.Split(':', 2);
            if (parts.Length != 2 || !long.TryParse(parts[0], out beforeTimestamp) || beforeTimestamp < 0)
                throw new InvalidDataException("Invalid message cursor.");
            try { beforeId = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])); }
            catch (FormatException) { throw new InvalidDataException("Invalid message cursor."); }
            if (beforeId.Length is < 1 or > 256) throw new InvalidDataException("Invalid message cursor.");
        }

        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            var cursor = beforeId.Length == 0 ? "" : "AND (timestamp_ms, message_id) < ($before_time, $before_id)";
            command.CommandText = $"""
                SELECT peer_id, message_id, sender, content, timestamp_ms, is_me, is_confirmed, expires_at_ms, delivery_state, is_read
                FROM messages
                WHERE peer_id = $peer
                  AND (expires_at_ms IS NULL OR expires_at_ms > $now)
                  {cursor}
                ORDER BY timestamp_ms DESC, message_id DESC
                LIMIT $limit
                """;
            command.Parameters.AddWithValue("$peer", peerId);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (beforeId.Length > 0)
            {
                command.Parameters.AddWithValue("$before_time", beforeTimestamp);
                command.Parameters.AddWithValue("$before_id", beforeId);
            }
            command.Parameters.AddWithValue("$limit", limit + 1);

            using var reader = command.ExecuteReader();
            var rows = new List<(WebUiServer.ChatMessage Message, long Timestamp)>();
            while (reader.Read()) rows.Add((ReadMessage(reader), reader.GetInt64(4)));

            bool hasMore = rows.Count > limit;
            if (hasMore) rows.RemoveAt(rows.Count - 1);
            string? nextBefore = hasMore && rows.Count > 0
                ? $"{rows[^1].Timestamp}:{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(rows[^1].Message.MsgId))}"
                : null;
            rows.Reverse();
            return new MessagePage(rows.Select(row => row.Message).ToArray(), nextBefore);
        }
    }

    public void Save(WebUiServer.ChatMessage message)
    {
        lock (_sync)
        {
            _activityCache = null;
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                INSERT INTO messages(peer_id, message_id, sender, content, timestamp_ms, is_me, is_confirmed, expires_at_ms, delivery_state, is_read)
                VALUES($peer, $id, $sender, $content, $timestamp, $me, $confirmed, $expires, $state, $read)
                ON CONFLICT(peer_id, message_id) DO UPDATE SET is_confirmed = MAX(messages.is_confirmed, excluded.is_confirmed)
                """;
            command.Parameters.AddWithValue("$peer", message.PeerId);
            command.Parameters.AddWithValue("$id", message.MsgId);
            command.Parameters.AddWithValue("$sender", message.Sender);
            command.Parameters.AddWithValue("$content", message.Message);
            command.Parameters.AddWithValue("$timestamp", new DateTimeOffset(message.Timestamp).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$me", message.IsMe ? 1 : 0);
            command.Parameters.AddWithValue("$confirmed", message.IsConfirmed ? 1 : 0);
            command.Parameters.AddWithValue("$state", message.DeliveryState);
            command.Parameters.AddWithValue("$read", message.IsRead ? 1 : 0);
            command.Parameters.AddWithValue("$expires", message.ExpiresAtUtc.HasValue
                ? new DateTimeOffset(message.ExpiresAtUtc.Value.ToUniversalTime()).ToUnixTimeMilliseconds()
                : DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    public string[] RecordReceipt(string peerId, IReadOnlyList<string> messageIds, bool outgoing, bool read)
    {
        lock (_sync)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE messages SET is_confirmed = 1, delivery_state = 'sent', is_read = MAX(is_read, $read)
                WHERE peer_id = $peer AND message_id = $id AND is_me = $outgoing
                  AND (is_confirmed = 0 OR is_read < $read)
                  AND (expires_at_ms IS NULL OR expires_at_ms > $now)
                """;
            command.Parameters.AddWithValue("$peer", peerId);
            command.Parameters.AddWithValue("$outgoing", outgoing ? 1 : 0);
            command.Parameters.AddWithValue("$read", read ? 1 : 0);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var id = command.Parameters.Add("$id", SqliteType.Text);
            var changed = new List<string>();
            foreach (string messageId in messageIds)
            {
                id.Value = messageId;
                if (command.ExecuteNonQuery() != 0) changed.Add(messageId);
            }
            transaction.Commit();
            return changed.ToArray();
        }
    }

    public string[] GetRecentReadIds(string peerId)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT message_id FROM messages WHERE peer_id = $peer AND is_me = 0 AND is_read = 1
                  AND (expires_at_ms IS NULL OR expires_at_ms > $now)
                ORDER BY timestamp_ms DESC LIMIT 1000
                """;
            command.Parameters.AddWithValue("$peer", peerId);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var reader = command.ExecuteReader();
            var ids = new List<string>();
            while (reader.Read()) ids.Add(reader.GetString(0));
            return ids.ToArray();
        }
    }

    private static WebUiServer.ChatMessage ReadMessage(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)).LocalDateTime,
        reader.GetInt64(5) != 0, reader.GetInt64(6) != 0,
        reader.IsDBNull(7) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)).UtcDateTime)
        { DeliveryState = reader.GetString(8), IsRead = reader.GetInt64(9) != 0 };

    public WebUiServer.ChatMessage? GetMessage(string peerId, string messageId)
    {
        lock (_sync)
        {
            using var db = Open(); using var command = db.CreateCommand();
            command.CommandText = "SELECT peer_id, message_id, sender, content, timestamp_ms, is_me, is_confirmed, expires_at_ms, delivery_state, is_read FROM messages WHERE peer_id = $peer AND message_id = $id";
            command.Parameters.AddWithValue("$peer", peerId); command.Parameters.AddWithValue("$id", messageId);
            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadMessage(reader) : null;
        }
    }

    public bool IsOutboxFull()
    {
        lock (_sync)
        {
            using var db = Open(); using var command = db.CreateCommand();
            command.CommandText = $"SELECT 1 FROM messages WHERE {PendingFilter} LIMIT 1 OFFSET $offset";
            command.Parameters.AddWithValue("$offset", OutboxLimit - 1);
            return command.ExecuteScalar() != null;
        }
    }

    public IReadOnlyList<string> LoadPendingPeerIds()
    {
        lock (_sync)
        {
            using var db = Open(); using var command = db.CreateCommand();
            command.CommandText = $"SELECT peer_id FROM messages WHERE {PendingFilter} ORDER BY timestamp_ms, message_id LIMIT $limit";
            command.Parameters.AddWithValue("$limit", OutboxLimit);
            using var reader = command.ExecuteReader();
            var peers = new List<string>();
            var seen = new HashSet<string>();
            while (reader.Read())
            {
                string peerId = reader.GetString(0);
                if (seen.Add(peerId)) peers.Add(peerId);
            }
            return peers;
        }
    }

    public IReadOnlyList<WebUiServer.ChatMessage> LoadPending(string? peerId = null, int limit = OutboxLimit)
    {
        lock (_sync)
        {
            using var db = Open(); using var command = db.CreateCommand();
            command.CommandText = $"""
                SELECT peer_id, message_id, sender, content, timestamp_ms, is_me, is_confirmed, expires_at_ms, delivery_state, is_read
                FROM messages WHERE {PendingFilter} AND ($peer IS NULL OR peer_id = $peer)
                ORDER BY timestamp_ms, message_id LIMIT $limit
                """;
            command.Parameters.AddWithValue("$peer", (object?)peerId ?? DBNull.Value);
            command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 0, OutboxLimit));
            using var reader = command.ExecuteReader();
            var messages = new List<WebUiServer.ChatMessage>();
            while (reader.Read()) messages.Add(ReadMessage(reader));
            return messages;
        }
    }

    public WebUiServer.ChatMessage? SetDeliveryState(string peerId, string messageId, string state, DateTime? expiresAtUtc = null)
    {
        lock (_sync)
        {
            using var db = Open(); using var command = db.CreateCommand();
            command.CommandText = "UPDATE messages SET delivery_state = $state, expires_at_ms = COALESCE(expires_at_ms, $expiry) WHERE peer_id = $peer AND message_id = $id AND is_me = 1 AND (is_confirmed = 0 OR $state = 'sent')";
            command.Parameters.AddWithValue("$peer", peerId); command.Parameters.AddWithValue("$id", messageId);
            command.Parameters.AddWithValue("$state", state);
            command.Parameters.AddWithValue("$expiry", expiresAtUtc.HasValue ? new DateTimeOffset(expiresAtUtc.Value).ToUnixTimeMilliseconds() : DBNull.Value);
            command.ExecuteNonQuery();
            return GetMessage(peerId, messageId);
        }
    }

    public WebUiServer.ChatMessage? BeginPendingSend(string peerId, string messageId)
    {
        lock (_sync)
        {
            using var db = Open(); using var command = db.CreateCommand();
            command.CommandText = $"UPDATE messages SET delivery_state = 'sending' WHERE peer_id = $peer AND message_id = $id AND {PendingFilter}";
            command.Parameters.AddWithValue("$peer", peerId);
            command.Parameters.AddWithValue("$id", messageId);
            return command.ExecuteNonQuery() == 1 ? GetMessage(peerId, messageId) : null;
        }
    }

    public WebUiServer.ChatMessage? DeleteMessage(string peerId, string messageId)
    {
        lock (_sync)
        {
            var message = GetMessage(peerId, messageId);
            using var db = Open(); using var transaction = db.BeginTransaction(); using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO hidden_messages(peer_id, message_id, hidden_at_ms)
                SELECT peer_id, message_id, $now FROM messages WHERE peer_id = $peer AND message_id = $id;
                DELETE FROM messages WHERE peer_id = $peer AND message_id = $id;
                DELETE FROM message_actions WHERE peer_id = $peer AND message_id = $id;
                """;
            command.Parameters.AddWithValue("$peer", peerId); command.Parameters.AddWithValue("$id", messageId);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery(); transaction.Commit(); _activityCache = null;
            CheckpointAfterDelete(db);
            return message;
        }
    }

    public void DeletePeer(string peerId)
    {
        lock (_sync)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO hidden_messages(peer_id, message_id, hidden_at_ms)
                SELECT peer_id, message_id, $now FROM messages WHERE peer_id = $peer;
                DELETE FROM messages WHERE peer_id = $peer;
                DELETE FROM message_actions WHERE peer_id = $peer;
                """;
            command.Parameters.AddWithValue("$peer", peerId);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
            transaction.Commit();
            _activityCache = null;
            CheckpointAfterDelete(db);
        }
    }

    public int DeleteExpired(DateTime nowUtc)
    {
        int total = 0, count;
        do
        {
            count = DeleteExpiredBatch(nowUtc).Count;
            total += count;
        } while (count == ExpiryBatchSize);
        return total;
    }

    internal const int ExpiryBatchSize = 512;

    internal HashSet<(string Peer, string Id)> DeleteExpiredBatch(DateTime nowUtc)
    {
        lock (_sync)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            // Same indexed range and tie-break in each statement. No message changes until
            // the final DELETE. CROSS JOIN keeps the small expiry batch on the outside
            // of the loop, even when SQLite estimates a table scan is cheaper for LIMIT.
            const string range = "WHERE expires_at_ms IS NOT NULL AND expires_at_ms <= $now ORDER BY expires_at_ms, rowid LIMIT $batch";
            command.CommandText = $"""
                INSERT OR IGNORE INTO hidden_messages(peer_id, message_id, hidden_at_ms)
                SELECT peer_id, message_id, $now FROM messages {range};
                DELETE FROM message_actions WHERE rowid IN (
                    SELECT a.rowid FROM (SELECT peer_id, message_id FROM messages {range}) AS expired
                    CROSS JOIN message_actions AS a
                    WHERE a.peer_id = expired.peer_id AND a.message_id = expired.message_id
                );
                DELETE FROM messages WHERE rowid IN (SELECT rowid FROM messages {range}) RETURNING peer_id, message_id;
                """;
            command.Parameters.AddWithValue("$now", new DateTimeOffset(nowUtc).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$batch", ExpiryBatchSize);
            var deleted = new HashSet<(string, string)>();
            using (var reader = command.ExecuteReader())
                while (reader.Read()) deleted.Add((reader.GetString(0), reader.GetString(1)));
            transaction.Commit();
            if (deleted.Count > 0) _activityCache = null;
            if (deleted.Count > 0 || _checkpointPending) CheckpointAfterDelete(db);
            return deleted;
        }
    }

    public bool IsHidden(string peerId, string messageId)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT 1 FROM hidden_messages WHERE peer_id = $peer AND message_id = $id LIMIT 1";
            command.Parameters.AddWithValue("$peer", peerId);
            command.Parameters.AddWithValue("$id", messageId);
            return command.ExecuteScalar() != null;
        }
    }

    public IReadOnlyDictionary<string, int> GetDurations()
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT peer_id, disappear_after_seconds FROM conversation_settings";
            using var reader = command.ExecuteReader();
            var values = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read()) values[reader.GetString(0)] = reader.GetInt32(1);
            return values;
        }
    }

    public void SetDuration(string peerId, int seconds)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                INSERT INTO conversation_settings(peer_id, disappear_after_seconds) VALUES($peer, $seconds)
                ON CONFLICT(peer_id) DO UPDATE SET disappear_after_seconds = excluded.disappear_after_seconds
                """;
            command.Parameters.AddWithValue("$peer", peerId);
            command.Parameters.AddWithValue("$seconds", seconds);
            command.ExecuteNonQuery();
        }
    }
}
