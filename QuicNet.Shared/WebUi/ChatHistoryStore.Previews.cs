// Sidebar summaries. Fetch only one visible row per requested contact, without transfer history.
namespace QuicNet.WebUi;

internal sealed partial class ChatHistoryStore
{
    /// <summary>Unread messages of every conversation that has any, the most recent conversation first.</summary>
    internal List<(string PeerId, int Unread)> LoadUnread()
    {
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.CommandText = """
                SELECT peer_id, COUNT(*) FROM messages
                WHERE is_me=0 AND is_read=0 AND (expires_at_ms IS NULL OR expires_at_ms > $now)
                GROUP BY peer_id ORDER BY MAX(timestamp_ms) DESC
                """;
            using var reader = command.ExecuteReader();
            var result = new List<(string, int)>();
            while (reader.Read()) result.Add((reader.GetString(0), reader.GetInt32(1)));
            return result;
        }
    }

    internal List<(WebUiServer.ChatMessage Last, int Unread)> LoadPreviews(IReadOnlyList<string> peers, Func<string, string> summarize)
    {
        if (peers.Count == 0) return [];
        if (peers.Count > 50) throw new InvalidDataException("Too many conversations.");
        lock (_sync)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            var parameters = new string[peers.Count];
            for (int i = 0; i < peers.Count; i++)
            {
                parameters[i] = $"($p{i})";
                command.Parameters.AddWithValue($"$p{i}", peers[i]);
            }
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.CommandText = $"""
                WITH requested(id) AS (VALUES {string.Join(",", parameters)})
                SELECT m.peer_id, m.message_id, m.sender, m.content, m.timestamp_ms, m.is_me,
                       m.is_confirmed, m.expires_at_ms, m.delivery_state, m.is_read,
                       (SELECT COUNT(*) FROM (SELECT 1 FROM messages WHERE peer_id=r.id AND is_me=0 AND is_read=0
                        AND (expires_at_ms IS NULL OR expires_at_ms > $now) LIMIT 100))
                FROM requested r JOIN messages m ON m.rowid=(
                    SELECT rowid FROM messages WHERE peer_id=r.id AND (expires_at_ms IS NULL OR expires_at_ms > $now)
                    ORDER BY timestamp_ms DESC, message_id DESC LIMIT 1
                )
                """;
            using var reader = command.ExecuteReader();
            var result = new List<(WebUiServer.ChatMessage, int)>();
            while (reader.Read())
            {
                var last = ReadMessage(reader);
                // Don't retain a batch of potentially large inline attachments.
                if (last.Message.Length > 512) last = last with { Message = summarize(last.Message) };
                result.Add((last, reader.GetInt32(10)));
            }
            return result;
        }
    }
}
