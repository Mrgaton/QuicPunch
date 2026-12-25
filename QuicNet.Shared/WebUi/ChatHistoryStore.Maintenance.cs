using Microsoft.Data.Sqlite;
using QuicPunch;

namespace QuicNet.WebUi;

// How the history is kept on disk: journal, deletion that leaves no readable text behind, and one-off cleanups.
internal sealed partial class ChatHistoryStore
{
    private const int CurrentFormat = 1;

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
        command.ExecuteNonQuery();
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
