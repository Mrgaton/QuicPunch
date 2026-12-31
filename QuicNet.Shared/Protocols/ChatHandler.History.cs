using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QuicPunch;

namespace QuicNet.Protocols;

// History recovery after a reconnection: each side says what it already has and receives only the rest.
public sealed partial class ChatHandler
{
    internal const int MaxKnownHistoryIds = 8192;
    internal sealed record HistoryItem(string MsgId, string Sender, string Content, DateTime Timestamp, DateTime? ExpiresAtUtc, bool FromContact);
    internal event Action<PeerInfo, HistoryItem>? OnHistoryItemReceived;
    internal event Action<PeerInfo>? OnHistoryCompleted;
    internal event Func<Guid, IReadOnlyList<string>>? OnGetKnownMessageIds;

    /// <summary>Removes where a shared file is stored on its owner's computer. Older versions kept it inside the message.</summary>
    internal static string WithoutLocalPath(string content)
    {
        if (!content.StartsWith('{') || !content.Contains("\"file_offer\"", StringComparison.Ordinal)) return content;
        try
        {
            if (JsonNode.Parse(content) is not JsonObject offer || offer["type"] is not JsonValue type ||
                !type.TryGetValue(out string? name) || name != "file_offer") return content;
            bool changed = offer.Remove("path");
            changed |= offer.Remove("isMe");
            return changed ? offer.ToJsonString() : content;
        }
        catch (JsonException) { return content; }
    }

    private static ulong HistoryKey(string messageId) => XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(messageId));

    internal static string PackKnownIds(IReadOnlyList<string> ids)
    {
        int count = Math.Min(ids.Count, MaxKnownHistoryIds);
        byte[] packed = new byte[count * 8];
        for (int i = 0; i < count; i++) BinaryPrimitives.WriteUInt64LittleEndian(packed.AsSpan(i * 8), HistoryKey(ids[i]));
        return Convert.ToBase64String(packed);
    }

    internal static HashSet<ulong> UnpackKnownIds(string? packed)
    {
        var known = new HashSet<ulong>();
        if (string.IsNullOrEmpty(packed) || packed.Length > MaxKnownHistoryIds * 11) return known;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(packed); } catch (FormatException) { return known; }
        for (int i = 0; i + 8 <= bytes.Length; i += 8) known.Add(BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i)));
        return known;
    }

    private Task RequestHistoryAsync(ChatSession session, CancellationToken ct) =>
        session.SendJsonAsync(new global::QuicNet.Serialization.ChatSyncRequest("chat_sync_req", LocalCapabilities,
            PackKnownIds(OnGetKnownMessageIds?.Invoke(session.Peer.Id) ?? [])), ct);

    private async Task OpenConversationAsync(ChatSession session, CancellationToken ct)
    {
        try { await RequestHistoryAsync(session, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) { QuicPunchLog.Recovered("Chat history request not sent", ex); }
        if (!ct.IsCancellationRequested) await SynchronizeAvatarAsync(session, ct).ConfigureAwait(false);
    }

    private async Task SendHistoryAsync(ChatSession session, HashSet<ulong> known, CancellationToken ct)
    {
        var peer = session.Peer;
        int sent = 0;
        foreach (var item in OnGetHistoryForPeer?.Invoke(peer.Id) ?? [])
        {
            if (known.Contains(HistoryKey(item.MsgId))) continue;
            ct.ThrowIfCancellationRequested();
            if (++sent % 8 == 0) await Task.Yield();
            await session.Replies.SendReceiptsAsync(session, ct).ConfigureAwait(false);
            bool mine = item.Sender == "Me";
            string sender = session.IsTor ? (mine ? session.SenderNameForTransport("Tor") : "Tor") : item.Sender;
            await session.SendJsonAsync(new global::QuicNet.Serialization.ChatHandlerMessage3("chat_sync_item", item.MsgId, sender,
                WithoutLocalPath(item.Content), item.Timestamp.ToString("o"), item.ExpiresAtUtc.HasValue
                    ? new DateTimeOffset(item.ExpiresAtUtc.Value.ToUniversalTime()).ToUnixTimeMilliseconds() : null) { mine = mine }, ct).ConfigureAwait(false);
        }
        var actions = OnGetActionsForPeer?.Invoke(peer.Id) ?? [];
        if (actions.Length > 0) await session.SendJsonAsync(new global::QuicNet.Serialization.ChatActionFrame("chat_actions", actions), ct).ConfigureAwait(false);
        var readIds = OnGetReadMessagesForPeer?.Invoke(peer.Id) ?? [];
        foreach (var batch in readIds.Chunk(ReadReceiptBatchSize))
            await session.SendJsonAsync(new global::QuicNet.Serialization.ChatReadFrame("chat_read", batch), ct).ConfigureAwait(false);
        await session.SendJsonAsync(new global::QuicNet.Serialization.ChatHandlerMessage1("chat_sync_done"), ct).ConfigureAwait(false);
    }

    private void ReceiveHistoryItem(PeerInfo peer, string msgId, JsonElement root)
    {
        if (msgId.Length is 0 or > 256 || string.IsNullOrWhiteSpace(msgId)) return;
        string sender = root.TryGetProperty("sender", out var sEl) ? sEl.GetString() ?? "" : "";
        string content = root.TryGetProperty("content", out var cEl) ? cEl.GetString() ?? "" : "";
        // The sender's clock never places a message in the future, where it would stay last forever.
        DateTime now = DateTime.Now;
        DateTime timestamp = root.TryGetProperty("timestamp", out var tsEl) && DateTime.TryParse(tsEl.GetString(), out var parsed) && parsed < now ? parsed : now;
        DateTime? expiresAtUtc = root.TryGetProperty("expiresAtUnixMs", out var expiryEl) && expiryEl.ValueKind == JsonValueKind.Number && expiryEl.TryGetInt64(out long expiryMs) &&
            expiryMs >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() && expiryMs <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(expiryMs).UtcDateTime : null;
        // Earlier versions only sent a name: "Me" and the contact's own name are theirs, anything else was ours.
        bool fromContact = root.TryGetProperty("mine", out var mineEl) && mineEl.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? mineEl.ValueKind == JsonValueKind.True : sender is "" or "Me" or "Tor" || sender == peer.Name;
        OnHistoryItemReceived?.Invoke(peer, new HistoryItem(msgId, sender, WithoutLocalPath(content), timestamp, expiresAtUtc, fromContact));
    }
}
