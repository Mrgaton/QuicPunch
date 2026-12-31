using Microsoft.Data.Sqlite;
using QuicPunch;

namespace QuicNet.WebUi;

// How the history is kept on disk: journal, deletion that leaves no readable text behind, and one-off cleanups.
internal sealed partial class ChatHistoryStore
{
    private const int CurrentFormat = 1;
    private bool _checkpointPending;

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        try
        {
            db.Open();
            using var command = db.CreateCommand();
            // secure_delete overwrites removed messages. NORMAL is durable enough with a write-ahead log:
            // a power cut can lose the last message, never corrupt the file.
            command.CommandText = "PRAGMA secure_delete=ON; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
            command.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static void UseWriteAheadLog(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL";
        command.ExecuteNonQuery();
    }

    /// <summary>The log still holds deleted text until it is written back and emptied.</summary>
    private static void EraseLog(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        if (command.ExecuteScalar() is long busy && busy != 0)
            throw new SqliteException("Chat history checkpoint is busy.", 5);
    }

    // The deletion is committed. A busy reader must not prevent the UI from reflecting it.
    private void CheckpointAfterDelete(SqliteConnection db)
    {
        try { EraseLog(db); _checkpointPending = false; }
        catch (SqliteException ex)
        {
            if (!_checkpointPending) QuicPunchLog.Recovered("Chat history checkpoint deferred", ex);
            _checkpointPending = true;
        }
    }

    private static void UpgradeHistoryIndexes(SqliteConnection db)
    {
        try
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('ix_messages_recent','ix_messages_page','ix_messages_unread')";
            if (command.ExecuteScalar() is 3L) return;
            // Report interrupted legacy deletions without changing either copy of the user's data.
            command.CommandText = "SELECT 1 FROM hidden_messages h CROSS JOIN messages m WHERE m.peer_id=h.peer_id AND m.message_id=h.message_id LIMIT 1";
            if (command.ExecuteScalar() != null)
                QuicPunchLog.Info("Chat history contains visible messages also marked hidden. Back up the database before reconciliation.");
            using var transaction = db.BeginTransaction();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE INDEX IF NOT EXISTS ix_messages_recent ON messages(timestamp_ms DESC, message_id DESC, peer_id DESC);
                CREATE INDEX IF NOT EXISTS ix_messages_page ON messages(peer_id, timestamp_ms DESC, message_id DESC);
                CREATE INDEX IF NOT EXISTS ix_messages_unread ON messages(peer_id, expires_at_ms) WHERE is_me=0 AND is_read=0;
                DROP INDEX IF EXISTS ix_messages_conversation_time;
                """;
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 8 or 13 or 14)
        {
            QuicPunchLog.Recovered("Chat history index upgrade deferred", ex);
        }
    }

    private static void UpgradeFormat(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        if (command.ExecuteScalar() is long version && version >= CurrentFormat) return;
        // Earlier versions stored the full local path inside our own file offers, and did not erase deleted text.
        command.CommandText = """
            UPDATE messages SET content = json_remove(content, '$.path', '$.isMe')
            WHERE CASE WHEN substr(content,1,1)='{' AND instr(content,'"file_offer"') > 0 AND json_valid(content)
                       THEN json_extract(content,'$.type')='file_offer' AND json_type(content,'$.path') IS NOT NULL ELSE 0 END
            """;
        command.ExecuteNonQuery();
        try
        {
            command.CommandText = "VACUUM";
            command.ExecuteNonQuery();
            EraseLog(db);
        }
        // Not enough free space, for example. The paths are already gone; try again on the next start.
        catch (SqliteException ex) { QuicPunchLog.Recovered("Chat history not compacted", ex); return; }
        command.CommandText = $"PRAGMA user_version={CurrentFormat}";
        command.ExecuteNonQuery();
    }

    /// <summary>What the contact does not need to send again. Our own unconfirmed messages are left out: receiving them back confirms them.</summary>
    internal IReadOnlyList<string> GetKnownIds(string peerId, int limit)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT message_id FROM (
                    SELECT message_id, timestamp_ms AS at FROM messages WHERE peer_id = $peer AND NOT (is_me = 1 AND is_confirmed = 0)
                    UNION ALL SELECT message_id, hidden_at_ms FROM hidden_messages WHERE peer_id = $peer)
                ORDER BY at DESC LIMIT $limit
                """;
            command.Parameters.AddWithValue("$peer", peerId);
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            var ids = new List<string>();
            while (reader.Read()) ids.Add(reader.GetString(0));
            return ids;
        }
    }
}
