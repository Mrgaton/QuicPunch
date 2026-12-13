using Microsoft.Data.Sqlite;

namespace QuicNet.WebUi;

internal sealed partial class ChatHistoryStore
{
    // Keep only identifiers and the content digest. DELETE and cleanup intent commit together,
    // including deletes performed by an older client after a rollback.
    private static void InitializeAttachments(SqliteConnection db)
    {
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='attachment_refs'";
        bool firstOpen = command.ExecuteScalar() == null;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS attachment_refs (
                peer TEXT NOT NULL, message TEXT NOT NULL, file TEXT NOT NULL, upload INTEGER NOT NULL,
                digest TEXT NOT NULL, pending INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(peer, message)
            );
            CREATE INDEX IF NOT EXISTS ix_attachment_transfer ON attachment_refs(peer,file,upload,pending);
            CREATE INDEX IF NOT EXISTS ix_attachment_pending ON attachment_refs(pending) WHERE pending=1;
            CREATE TRIGGER IF NOT EXISTS attachment_added AFTER INSERT ON messages
            WHEN CASE WHEN length(NEW.peer_id)=36 AND substr(NEW.content,1,1)='{' AND json_valid(NEW.content)
                      THEN json_extract(NEW.content,'$.type')='file_offer'
                        AND length(json_extract(NEW.content,'$.fileId'))=36
                        AND length(json_extract(NEW.content,'$.sha256'))=64 ELSE 0 END
            BEGIN
                INSERT INTO attachment_refs(peer,message,file,upload,digest)
                VALUES(NEW.peer_id,NEW.message_id,lower(json_extract(NEW.content,'$.fileId')),NEW.is_me,
                    upper(json_extract(NEW.content,'$.sha256')))
                ON CONFLICT(peer,message) DO UPDATE SET pending=0,file=excluded.file,upload=excluded.upload,digest=excluded.digest;
            END;
            CREATE TRIGGER IF NOT EXISTS attachment_removed AFTER DELETE ON messages
            BEGIN
                UPDATE attachment_refs SET pending=1 WHERE peer=OLD.peer_id AND message=OLD.message_id;
            END;
            """;
        command.ExecuteNonQuery();
        if (firstOpen)
        {
            // Index existing offers once. This does not confer ownership of legacy files.
            command.CommandText = """
                INSERT OR IGNORE INTO attachment_refs(peer,message,file,upload,digest)
                SELECT peer_id,message_id,lower(json_extract(content,'$.fileId')),is_me,upper(json_extract(content,'$.sha256'))
                FROM messages WHERE CASE WHEN length(peer_id)=36 AND substr(content,1,1)='{' AND json_valid(content)
                    THEN json_extract(content,'$.type')='file_offer' AND length(json_extract(content,'$.fileId'))=36
                    AND length(json_extract(content,'$.sha256'))=64 ELSE 0 END
                """;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal sealed record Attachment(long Id, Guid Peer, Guid File, bool Upload, string Digest);

    // The following message INSERT activates this offer. Until that transaction commits,
    // a restart must treat the sender's private staging copy as unclaimed.
    internal void ReserveUpload(Guid peer, string message, Guid file, string sha256)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "INSERT INTO attachment_refs(peer,message,file,upload,digest,pending) VALUES($peer,$id,$file,1,$hash,1)";
            command.Parameters.AddWithValue("$peer", peer.ToString());
            command.Parameters.AddWithValue("$id", message);
            command.Parameters.AddWithValue("$file", file.ToString());
            command.Parameters.AddWithValue("$hash", sha256);
            command.ExecuteNonQuery();
        }
    }

    internal HashSet<(Guid Peer, Guid File, bool Upload)> RetiredAttachments(Guid? peer = null)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT DISTINCT a.peer,a.file,a.upload FROM attachment_refs a
                WHERE a.pending=1 AND ($peer IS NULL OR a.peer=$peer) AND NOT EXISTS (
                    SELECT 1 FROM attachment_refs b WHERE b.peer=a.peer AND b.file=a.file AND b.upload=a.upload AND b.pending=0)
                """;
            command.Parameters.AddWithValue("$peer", (object?)peer?.ToString() ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            var result = new HashSet<(Guid, Guid, bool)>();
            while (reader.Read())
                if (Guid.TryParse(reader.GetString(0), out var p) && Guid.TryParse(reader.GetString(1), out var f))
                    result.Add((p, f, reader.GetBoolean(2)));
            return result;
        }
    }

    internal bool IsRetired(Guid peer, Guid file, bool upload)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT MIN(pending) FROM attachment_refs WHERE peer=$peer AND file=$file AND upload=$upload";
            command.Parameters.AddWithValue("$peer", peer.ToString());
            command.Parameters.AddWithValue("$file", file.ToString());
            command.Parameters.AddWithValue("$upload", upload);
            return command.ExecuteScalar() is long value && value == 1;
        }
    }

    internal WebUiServer.ChatMessage? ReceivedOffer(Guid peer, Guid file)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT m.peer_id,m.message_id,m.sender,m.content,m.timestamp_ms,m.is_me,m.is_confirmed,
                       m.expires_at_ms,m.delivery_state,m.is_read
                FROM attachment_refs a JOIN messages m ON m.peer_id=a.peer AND m.message_id=a.message
                WHERE a.peer=$peer AND a.file=$file AND a.upload=0 AND a.pending=0
                  AND (m.expires_at_ms IS NULL OR m.expires_at_ms>$now)
                ORDER BY m.timestamp_ms DESC,m.message_id DESC LIMIT 1
                """;
            command.Parameters.AddWithValue("$peer", peer.ToString());
            command.Parameters.AddWithValue("$file", file.ToString());
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadMessage(reader) : null;
        }
    }

    internal List<Attachment> PendingAttachments(ref long after, int limit)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT a.rowid,a.peer,a.file,a.upload,a.digest FROM attachment_refs a
                WHERE a.pending=1 AND a.rowid>$after AND NOT EXISTS (
                    SELECT 1 FROM attachment_refs b WHERE b.peer=a.peer AND b.file=a.file AND b.upload=a.upload AND b.pending=0)
                ORDER BY a.rowid LIMIT $limit
                """;
            command.Parameters.AddWithValue("$after", after);
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            var items = new List<Attachment>();
            int rows = 0;
            while (reader.Read())
            {
                rows++;
                after = reader.GetInt64(0);
                if (Guid.TryParse(reader.GetString(1), out var peer) && Guid.TryParse(reader.GetString(2), out var file))
                    items.Add(new(after, peer, file, reader.GetBoolean(3), reader.GetString(4)));
            }
            if (rows < limit) after = 0;
            return items;
        }
    }

    internal void CompleteAttachment(long id)
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "DELETE FROM attachment_refs WHERE rowid=$id AND pending=1";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }
}
