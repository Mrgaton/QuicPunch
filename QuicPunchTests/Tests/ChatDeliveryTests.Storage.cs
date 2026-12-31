// SQLite migration, stable pagination and rollback of message, action and attachment changes.
using Microsoft.Data.Sqlite;
using QuicNet.WebUi;

namespace QuicPunchTests.Tests;

internal static partial class ChatDeliveryTests
{
    private static void HistoryQueries(string root)
    {
        string path = Path.Combine(root, "queries.db");
        var store = new ChatHistoryStore(path);
        var now = DateTime.UtcNow;
        string[] ids = ["A", "a", "ñ", "\uE000", "😀"];
        foreach (var id in ids.Reverse()) store.Save(new("a", id, "sender", id, now, false, true));
        store.Save(new("b", "😀", "me", "second", now, true, true));
        store.Save(new("a", "expired", "sender", "", now.AddSeconds(1), false, true, now.AddMinutes(-1)));
        using var db = new SqliteConnection($"Data Source={path}");
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = """
            DROP INDEX ix_messages_recent;
            DROP INDEX ix_messages_page;
            CREATE INDEX ix_messages_conversation_time ON messages(peer_id,timestamp_ms DESC);
            """;
        sql.ExecuteNonQuery();
        store = new ChatHistoryStore(path);
        sql.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='ix_messages_conversation_time'";
        Check(sql.ExecuteScalar() is 0L, "the old page index is retired after migrating existing rows");
        var rows = new List<string>();
        string? cursor = null;
        do
        {
            var page = store.LoadPage("a", 2, cursor);
            rows.InsertRange(0, page.Messages.Select(m => m.MsgId));
            cursor = page.NextBefore;
        } while (cursor != null && rows.Count <= ids.Length);
        Check(rows.SequenceEqual(ids) && cursor == null, "cursor pages preserve binary order across Unicode ties");
        Check(store.LoadRecent(2).Select(m => m.PeerId).SequenceEqual(["a", "b"]), "global ties include the peer and exclude expired messages");
        var previews = store.LoadPreviews(["a", "b", "empty"], text => text).ToDictionary(x => x.Last.PeerId);
        Check(previews.Count == 2 && previews["a"].Last.MsgId == "😀" && previews["a"].Unread == 5 && previews["b"].Unread == 0,
            "one visible preview per contact with incoming unread counts");
        try { store.LoadPage("a", 1, "123:%%%"); throw new Exception("Invalid cursor accepted"); }
        catch (InvalidDataException) { }
        sql.CommandText = """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < $count)
            INSERT INTO messages(peer_id,message_id,sender,content,timestamp_ms,is_me,is_confirmed,expires_at_ms)
            SELECT 'batch', CAST(i AS TEXT), 's', 'text', 1, 0, 1, 1 FROM n;
            INSERT INTO message_actions SELECT peer_id,message_id,0,'pin','',1,1 FROM messages WHERE peer_id='batch';
            """;
        sql.Parameters.AddWithValue("$count", ChatHistoryStore.ExpiryBatchSize + 1);
        sql.ExecuteNonQuery();
        var first = store.DeleteExpiredBatch(now);
        sql.CommandText = "SELECT COUNT(*) FROM message_actions";
        Check(first.Count == ChatHistoryStore.ExpiryBatchSize && sql.ExecuteScalar() is 1L, "a bounded batch removes only its own actions");
        store = new ChatHistoryStore(path);
        Check(store.DeleteExpired(now) == 2 && store.DeleteExpired(now) == 0 && sql.ExecuteScalar() is 0L &&
            store.LoadRecent(1000).Count == 6, "expiry resumes on reopen and preserves non-expiring contacts");
    }

    private static void AtomicDeletes(string root, bool expire)
    {
        string path = Path.Combine(root, $"atomic-{expire}.db");
        string peer = Guid.NewGuid().ToString();
        var store = new ChatHistoryStore(path);
        var now = DateTime.UtcNow;
        string offer = $$"""{"type":"file_offer","fileId":"{{Guid.NewGuid()}}","sha256":"{{new string('a',64)}}"}""";
        store.Save(new(peer, "id", "me", offer, now, true, true, now.AddMinutes(1)));
        using var db = new SqliteConnection($"Data Source={path}");
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "INSERT INTO message_actions VALUES ($peer,'id',1,'pin','',1,1)";
        sql.Parameters.AddWithValue("$peer", peer);
        sql.ExecuteNonQuery();
        void Delete()
        {
            if (expire) store.DeleteExpired(now.AddMinutes(2));
            else store.DeletePeer(peer);
        }
        foreach (string step in new[] { "INSERT ON hidden_messages", "DELETE ON message_actions", "DELETE ON messages", "UPDATE ON attachment_refs" })
        {
            sql.CommandText = $"CREATE TRIGGER fail AFTER {step} BEGIN SELECT RAISE(ABORT,'abort deletion'); END";
            sql.ExecuteNonQuery();
            try { Delete(); throw new Exception("Fault injection did not fire"); }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 1811) { }
            sql.CommandText = "DROP TRIGGER fail";
            sql.ExecuteNonQuery();
            store = new ChatHistoryStore(path);
            Check(!store.IsHidden(peer, "id") && store.GetMessage(peer, "id") != null &&
                store.GetActions(peer).Length == 1 && store.RetiredAttachments().Count == 0,
                $"rollback after {step} survives reopening (expiry={expire})");
        }
        Delete();
        Delete();
        store = new ChatHistoryStore(path);
        sql.CommandText = "SELECT COUNT(*) FROM message_actions";
        Check(store.IsHidden(peer, "id") && store.GetMessage(peer, "id") == null &&
            sql.ExecuteScalar() is 0L && store.RetiredAttachments().Count == 1, "retry commits exactly one complete deletion");
    }
}
