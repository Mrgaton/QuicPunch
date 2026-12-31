using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using QuicPunch;
using QuicNet.Protocols;
using QuicNet.Serialization;

namespace QuicNet.WebUi.Modules;

internal sealed partial class ChatApiModule : IDisposable
{
    private readonly QuicPunch.QuicPunch _qcc;
    private readonly ChatHandler _chatHandler;
    private readonly WebUiWebSocketHub _hub;
    private readonly object _chatQueueLock = new();
    private readonly Dictionary<(string PeerId, string MsgId), (bool Delivered, bool Read)> _immediateReceipts = new();
    private long _chatHistoryBytes;
    private readonly ChatHistoryStore _history;
    internal List<(string PeerId, int Unread)> LoadUnread() => _history.LoadUnread();
    private readonly ConcurrentDictionary<string, int> _disappearingSeconds = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _retentionLock = new();
    private long _retentionRevision = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private IReadOnlyDictionary<string, int>? _retentionSnapshot;
    private readonly Timer _expiryTimer;

    private readonly string _chatOutboxPath;
    private readonly string _chatDownloadsPath;
    private readonly ChatTransferStore _transferStore;

    public sealed record SharedFileInfo(Guid FileId, string Name, string FullPath, long Size, string Mime, Guid PeerId, string Sha256);
    private sealed class UploadState : IDisposable
    {
        public CancellationTokenSource Cancellation { get; }
        public TaskCompletionSource<bool> Receipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Task { get; set; } = Task.CompletedTask;
        public UploadState(CancellationToken lifetime) => Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public void Cancel() { try { Cancellation.Cancel(); } catch (ObjectDisposedException) { } }
        public void Dispose() => Cancellation.Dispose();
    }

    private readonly object _fileGate = new();
    private readonly CancellationTokenSource _fileLifetime = new();
    private readonly Task _fileMaintenanceTask;
    private int _disposed;
    private const int MaxConcurrentTransfers = 8;
    private readonly ConcurrentDictionary<Guid, SharedFileInfo> _sharedFiles = new();
    private readonly ConcurrentDictionary<(Guid PeerId, Guid FileId), ChatFileDownload> _activeDownloads = new();
    private readonly ConcurrentDictionary<(Guid PeerId, Guid FileId), CancellationTokenSource> _downloadStarts = new();
    private readonly ConcurrentDictionary<(Guid PeerId, Guid FileId), string> _completedDownloads = new();
    private readonly ConcurrentDictionary<(Guid PeerId, Guid FileId), UploadState> _uploads = new();

    public ConcurrentQueue<WebUiServer.ChatMessage> ChatMessages { get; } = new();
    internal IChatFileOpener? FileOpener { get; set; }

    private string LocalSenderName(Guid peerId)
    {
        PeerInfo? peer = ChatHandler.ActiveChats.TryGetValue(peerId, out var session) ? session.Peer :
            _qcc.AvailablePeers.TryGetValue(peerId, out var available) ? available : null;
        return (peer == null ? _qcc.CurrentPeer : _qcc.GetLocalIdentityForPeer(peer)).Name ?? "Me";
    }

    public ChatApiModule(QuicPunch.QuicPunch qcc, ChatHandler chatHandler, WebUiWebSocketHub hub, string? downloadsPath = null, string? outboxPath = null)
    {
        _qcc = qcc;
        _chatHandler = chatHandler;
        _hub = hub;

        _history = new ChatHistoryStore(Path.Combine(_qcc.NodeAppDataPath, "chat-history.db"));
        foreach (var setting in _history.GetDurations()) _disappearingSeconds[setting.Key] = setting.Value;
        foreach (var message in _history.LoadRecent(1000))
        {
            ChatMessages.Enqueue(message);
            _chatHistoryBytes += Encoding.UTF8.GetByteCount(message.Message);
        }
        try { _history.DeleteExpired(DateTime.UtcNow); }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { QuicPunchLog.Recovered("Startup expiry deferred", ex); }

        _chatOutboxPath = outboxPath ?? Path.Combine(_qcc.NodeAppDataPath, "ChatOutbox");
        _chatDownloadsPath = downloadsPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "QuicPunch");

        try { Directory.CreateDirectory(_chatOutboxPath); } catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Chat outbox folder not created", ex); }
        try { Directory.CreateDirectory(_chatDownloadsPath); } catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Chat downloads folder not created", ex); }
        _transferStore = new ChatTransferStore(Path.Combine(_qcc.NodeAppDataPath, "chat-transfers.db"));
        DrainAttachmentCleanup();
        var retired = _history.RetiredAttachments();
        foreach (var saved in _transferStore.Load())
        {
            if (retired.Contains((saved.PeerId, saved.FileId, saved.IsUpload))) continue;
            if (saved.IsUpload && File.Exists(saved.FinalPath))
                _sharedFiles[saved.FileId] = new SharedFileInfo(saved.FileId, saved.Name, saved.FinalPath, saved.Size, saved.Mime, saved.PeerId, saved.Sha256);
            else if (!saved.IsUpload && saved.Completed && File.Exists(saved.FinalPath))
                _completedDownloads[(saved.PeerId, saved.FileId)] = saved.FinalPath;
        }
        _fileMaintenanceTask = MaintainTransfersAsync();
        _expiryTimer = new Timer(_ => PruneExpired(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));

        if (_chatHandler.NostrMessagingEnabled && _qcc.Mailbox != null)
        {
            _qcc.Mailbox.OnGlobalMessageReceived += (senderPubKey, senderName, protocolId, payload, message, timestamp, eventId) =>
            {
                var msg = EnqueueChat(new WebUiServer.ChatMessage("global", eventId, senderName, message, timestamp.LocalDateTime, false, true));
                _hub.Broadcast("chat_msg", new global::QuicNet.Serialization.ChatApiModuleMessage1("global", msg.MsgId, msg.Sender, senderPubKey, msg.Message, msg.Timestamp.ToString("HH:mm:ss"), msg.IsMe, msg.IsConfirmed, true, ToUnixMs(msg.ExpiresAtUtc)) { timestampMs = new DateTimeOffset(msg.Timestamp).ToUnixTimeMilliseconds() });
            };
        }

        _chatHandler.OnMessageReceived += (peer, message, msgId, remoteDisappearSeconds) =>
        {
            if (_history.IsHidden(peer.Id.ToString(), msgId) || _history.GetMessage(peer.Id.ToString(), msgId) != null) return;
            WebUiServer.Instance?.Notifications?.Publish("messages", peer.Name ?? "Mensaje", MessagePreview(message), "/chat.html?peer=" + peer.Id,
                Convert.ToHexString(peer.CertHash), "message:" + peer.Id + ":" + msgId, chatPeerId: peer.Id);
            bool isOffline = _chatHandler.NostrMessagingEnabled && !ChatHandler.ActiveChats.ContainsKey(peer.Id);
            var msg = EnqueueChat(new WebUiServer.ChatMessage(peer.Id.ToString(), msgId, peer.Name ?? "Unknown", message, DateTime.Now, false, true), remoteDisappearSeconds);
            WebUiServer.LogEvent($"[CHAT{(isOffline ? " NOSTR" : "")}] Message received from {peer.Name ?? "Unknown"}.");
            _hub.Broadcast("chat_msg", new global::QuicNet.Serialization.ChatApiModuleMessage2(msg.PeerId, msg.MsgId, msg.Sender, msg.Message, msg.Timestamp.ToString("HH:mm:ss"), msg.IsMe, msg.IsConfirmed, isOffline, ToUnixMs(msg.ExpiresAtUtc)) { timestampMs = new DateTimeOffset(msg.Timestamp).ToUnixTimeMilliseconds() });
        };

        _chatHandler.OnMessageAckReceived += ReceiveDeliveryReceipt;
        _chatHandler.OnMessagesReadReceived += ReceiveReadReceipts;
        _chatHandler.OnGetReadMessagesForPeer += GetReadReceipts;

        _chatHandler.OnTypingReceived += (peer, isTyping) =>
        {
            _hub.BroadcastMetric("chat_typing", peer.Id.ToString(),
                new global::QuicNet.Serialization.ChatApiModuleMessage4(peer.Id.ToString(), peer.Name ?? "Peer", isTyping));
        };
        _chatHandler.OnActionsReceived += ReceiveActions;
        _chatHandler.OnGetActionsForPeer += GetActionsForPeer;

        _chatHandler.OnVerifiedFileOfferReceived += ReceiveFileOffer;

        _chatHandler.OnFileRequestReceived += StartUpload;
        _chatHandler.OnFileChunkReceivedAsync += ReceiveFileChunkAsync;
        _chatHandler.OnFileCancelReceivedAsync += CancelPeerTransferAsync;
        _chatHandler.OnFileCompletedReceived += ConfirmUpload;
        _chatHandler.OnPeerDisconnectedAsync += CancelPeerTransfersAsync;

        _chatHandler.OnGetHistoryForPeer += peerId => ChatMessages
            .Where(m => m.PeerId == peerId.ToString() && m.DeliveryState == "sent" && (m.ExpiresAtUtc == null || m.ExpiresAtUtc > DateTime.UtcNow))
            .Select(m => (m.MsgId, m.Sender, m.Message, m.Timestamp, m.ExpiresAtUtc))
            .ToList();

        _chatHandler.OnGetKnownMessageIds += peerId => _history.GetKnownIds(peerId.ToString(), ChatHandler.MaxKnownHistoryIds);
        _chatHandler.OnHistoryItemReceived += ReceiveHistoryItem;
        _chatHandler.OnHistoryCompleted += HistoryCompleted;

        _chatHandler.OnPeerConnected += peer =>
        {
            // Solo las del chat: una llamada que está sonando se rechazaría sola.
            WebUiServer.ClearPeerPetitions(peer.Id, _chatHandler.ProtocolId);
            _hub.Broadcast("peer_connected", new global::QuicNet.Serialization.ChatApiModuleMessage6(peer.Id.ToString(), "chat"));
            _ = FlushOutboxAsync();
        };

        _chatHandler.OnPeerDisconnected += peer =>
        {
            _hub.Broadcast("peer_disconnected", new global::QuicNet.Serialization.ChatApiModuleMessage6(peer.Id.ToString(), "chat"));
        };
    }

    private void HistoryCompleted(PeerInfo peer) =>
        _hub.Broadcast("chat_sync_done", new ChatApiModuleMessage5(peer.Id.ToString()));

    private static long? ToUnixMs(DateTime? value) => value.HasValue
        ? new DateTimeOffset(value.Value.ToUniversalTime()).ToUnixTimeMilliseconds() : null;

    private static string MessagePreview(string message)
    {
        if (message.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(message);
                if (doc.RootElement.TryGetProperty("type", out var textType) && textType.ValueKind == JsonValueKind.String &&
                    textType.GetString() == "text" && doc.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                {
                    string content = text.GetString() ?? "";
                    return content[..Math.Min(content.Length, 180)].Replace('\r', ' ').Replace('\n', ' ');
                }
                if (textType.ValueKind == JsonValueKind.String) return textType.GetString() switch
                { "image" => "Imagen recibida", "video" => "Vídeo recibido", "audio" => "Nota de voz recibida", "file" or "file_offer" => "Archivo recibido", _ => "Mensaje recibido" };
            }
            catch (JsonException) { }
        }
        return message[..Math.Min(message.Length, 180)].Replace('\r', ' ').Replace('\n', ' ');
    }

    public (IReadOnlyDictionary<string, int> Durations, long Revision) GetRetentionSnapshot()
    {
        lock (_retentionLock)
            return (_retentionSnapshot ??= new Dictionary<string, int>(_disappearingSeconds, StringComparer.OrdinalIgnoreCase), _retentionRevision);
    }
    public IReadOnlyDictionary<string, long> ConversationActivity => _history.GetConversationActivity();

    private int GetDisappearingSeconds(string peerId) =>
        _disappearingSeconds.TryGetValue(peerId, out int seconds) ? seconds : 0;

    public WebUiServer.ChatMessage EnqueueChat(WebUiServer.ChatMessage message, int? remoteSeconds = null)
    {
        lock (_chatQueueLock)
        {
            int localSeconds = GetDisappearingSeconds(message.PeerId);
            int seconds = remoteSeconds is > 0 && localSeconds > 0
                ? Math.Min(remoteSeconds.Value, localSeconds)
                : remoteSeconds is > 0 ? remoteSeconds.Value : localSeconds;
            if (message.DeliveryState == "sent" && message.ExpiresAtUtc == null && seconds > 0)
                message = message with { ExpiresAtUtc = DateTime.UtcNow.AddSeconds(seconds) };
            if (ChatMessages.Any(existing => existing.PeerId == message.PeerId && existing.MsgId == message.MsgId))
                return message;
            _history.Save(message);
            ChatMessages.Enqueue(message);
            _chatHistoryBytes += Encoding.UTF8.GetByteCount(message.Message);
            while ((ChatMessages.Count > 1000 || _chatHistoryBytes > WebUiContext.MaxChatHistoryBytes) && ChatMessages.TryDequeue(out var removed))
                _chatHistoryBytes = Math.Max(0, _chatHistoryBytes - Encoding.UTF8.GetByteCount(removed.Message));
            return message;
        }
    }

    private void PruneExpired()
    {
        try
        {
            DateTime now = DateTime.UtcNow;
            int count;
            do
            {
                HashSet<(string Peer, string Id)> deleted;
                lock (_chatQueueLock)
                {
                    deleted = _history.DeleteExpiredBatch(now);
                    count = deleted.Count;
                    if (count > 0)
                    {
                        var active = ChatMessages.Where(m => !deleted.Contains((m.PeerId, m.MsgId))).ToArray();
                        while (ChatMessages.TryDequeue(out _)) { }
                        _chatHistoryBytes = 0;
                        foreach (var item in active)
                        {
                            ChatMessages.Enqueue(item);
                            _chatHistoryBytes += Encoding.UTF8.GetByteCount(item.Message);
                        }
                    }
                }
                foreach (var group in deleted.GroupBy(message => message.Peer))
                    _hub.Broadcast("chat_expired", new ChatApiModuleMessage7(group.Select(m => m.Id).ToArray(), group.Key));
            } while (count == ChatHistoryStore.ExpiryBatchSize && Volatile.Read(ref _disposed) == 0);
            DrainAttachmentCleanup();
        }
        catch (Exception ex) { WebUiServer.LogEvent($"[CHAT] Expiry cleanup failed: {ex.Message}"); }
        _ = FlushOutboxAsync();
    }

    internal async Task MaintainDownloadsAsync(IEnumerable<KeyValuePair<(Guid PeerId, Guid FileId), ChatFileDownload>> entries)
    {
        foreach (var entry in entries)
        {
            _fileLifetime.Token.ThrowIfCancellationRequested();
            if (!_activeDownloads.TryRemove(entry)) continue;
            try
            {
                await PauseForMaintenanceAsync(entry.Value).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_fileLifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await ChatHandler.CancelFileAsync(entry.Key.PeerId, entry.Key.FileId, timeout.Token).ConfigureAwait(false);
                BroadcastDownloadPaused(entry.Key.PeerId, entry.Key.FileId);
            }
            catch (OperationCanceledException) when (_fileLifetime.IsCancellationRequested) { throw; }
            catch (Exception ex) { WebUiServer.LogEvent($"[CHAT] Download maintenance failed ({ex.GetType().Name})."); }
        }
    }

    private ChatHandler.FileOffer? FindOffer(Guid peerId, Guid fileId)
    {
        if (_history.IsRetired(peerId, fileId, false)) return null;
        if (_history.ReceivedOffer(peerId, fileId) is { } message)
        {
            try
            {
                using var doc = JsonDocument.Parse(message.Message);
                var root = doc.RootElement;
                if (root.GetProperty("type").GetString() != "file_offer" || root.GetProperty("fileId").GetGuid() != fileId) return null;
                string hash = root.GetProperty("sha256").GetString() ?? "";
                long size = root.GetProperty("size").GetInt64();
                if (!ChatHandler.IsValidFileHash(hash) || size < 0) return null;
                return new ChatHandler.FileOffer(fileId, root.GetProperty("name").GetString() ?? "file", size,
                    root.GetProperty("mime").GetString() ?? "application/octet-stream", hash);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
        }
        // A legacy resumable download may predate the attachment index and its message history.
        if (_transferStore.Find(peerId, fileId) is { } saved)
            return new ChatHandler.FileOffer(fileId, saved.Name, saved.Size, saved.Mime, saved.Sha256);
        return null;
    }

    internal async Task<(bool Cached, bool InProgress, string? Path)> BeginDownloadAsync(Guid peerId, Guid fileId, CancellationToken ct = default)
    {
        var key = (peerId, fileId);
        using var start = CancellationTokenSource.CreateLinkedTokenSource(ct, _fileLifetime.Token);
        if (!_downloadStarts.TryAdd(key, start)) return (false, true, null);
        try { return await BeginDownloadCoreAsync(peerId, fileId, start.Token).ConfigureAwait(false); }
        finally { _downloadStarts.TryRemove(new KeyValuePair<(Guid, Guid), CancellationTokenSource>(key, start)); }
    }

    private void CancelDownloadStart(Guid peerId, Guid fileId)
    {
        // Pair cancellation with the reservation lock: once this returns, a
        // cancelled start cannot insert a new writer after the caller removes it.
        lock (_fileGate)
            if (_downloadStarts.TryGetValue((peerId, fileId), out var start))
                try { start.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task<(bool Cached, bool InProgress, string? Path)> BeginDownloadCoreAsync(Guid peerId, Guid fileId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (peerId, fileId);
        var offer = FindOffer(peerId, fileId);
        if (offer == null || !_qcc.IsTrustedPeer(peerId))
            throw new InvalidOperationException("No verified file offer from this trusted peer. Update both peers to the current protocol.");
        if (_completedDownloads.TryGetValue(key, out var existingPath) && File.Exists(existingPath)) return (true, false, existingPath);
        // A crash can occur between the verified rename and the SQLite completion commit.
        if (await RecoverCompletedDownloadAsync(peerId, fileId, ct).ConfigureAwait(false) is { } recoveredPath)
            return (true, false, recoveredPath);
        if (!ChatHandler.ActiveChats.ContainsKey(peerId)) throw new IOException("The sender is disconnected. Saved progress is available when it reconnects.");
        ChatFileDownload? state = null;
        try
        {
            lock (_fileGate)
            {
                ct.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (_activeDownloads.ContainsKey(key)) return (false, true, null);
                if (_activeDownloads.Count >= MaxConcurrentTransfers) throw new InvalidOperationException("Too many active downloads.");
                string name = SanitizeFileName(offer.Name);
                var saved = _transferStore.Find(peerId, fileId);
                if (saved != null && (saved.Size != offer.Size || !string.Equals(saved.Sha256, offer.Sha256, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("The offer changed. Discard the saved download before retrying.");
                if (saved != null && !File.Exists(saved.TempPath))
                {
                    _transferStore.Delete(peerId, fileId);
                    saved = null;
                }
                string finalPath = saved != null && !File.Exists(saved.FinalPath) ? saved.FinalPath : SafeUniquePath(_chatDownloadsPath, name);
                string tempPath = saved?.TempPath ?? Path.Combine(_chatDownloadsPath, $".{peerId:N}.{fileId:N}.{Guid.NewGuid():N}.qp-part");
                var record = saved ?? new ChatTransferRecord(peerId, fileId, name, offer.Size, offer.Mime, offer.Sha256,
                    tempPath, finalPath, 0, Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())), ManagedWorkingFile: true);
                record = record with { FinalPath = finalPath, ExpiresAtUtc = saved?.ExpiresAtUtc ?? _history.ReceivedOffer(peerId, fileId)?.ExpiresAtUtc };
                var stream = new FileStream(tempPath, saved == null ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, FileShare.None,
                    ChatHandler.FileChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
                try
                {
                    _transferStore.Save(record);
                    state = new ChatFileDownload(peerId, fileId, name, offer.Size, offer.Sha256, tempPath, finalPath, stream, _transferStore, record);
                }
                catch
                {
                    stream.Dispose();
                    if (saved == null) File.Delete(tempPath);
                    throw;
                }
                _activeDownloads[key] = state;
            }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _fileLifetime.Token);
            if (state.IsRestoring && _transferStore.Find(peerId, fileId) is { } restoring)
                BroadcastFileState("chat_file_verifying", peerId, fileId, DownloadStatus(restoring));
            await state.RestoreAsync(lifetime.Token).ConfigureAwait(false);
            BroadcastFileProgress(peerId, fileId, false, state.ReceivedBytes, state.TotalSize, emptyPercent: 0);
            if (!await ChatHandler.RequestFileAsync(peerId, fileId, state.ReceivedBytes, lifetime.Token).ConfigureAwait(false))
                throw new IOException("Could not request the file from its sender.");
            return (false, false, null);
        }
        catch (Exception ex)
        {
            if (state != null)
            {
                if (_activeDownloads.TryRemove(new KeyValuePair<(Guid, Guid), ChatFileDownload>(key, state)))
                {
                    if (ex is InvalidDataException) await state.DisposeAsync().ConfigureAwait(false);
                    else await state.PauseAsync().ConfigureAwait(false);
                }
            }
            throw;
        }
    }

    private long _cleanupCursor;

    private void DrainAttachmentCleanup()
    {
        lock (_chatQueueLock)
        {
            const int limit = 64;
            var pending = _history.PendingAttachments(ref _cleanupCursor, limit);
            foreach (var item in pending)
            {
                try
                {
                    if (item.File == Guid.Empty || item.Peer == Guid.Empty || RetireAttachment(item)) _history.CompleteAttachment(item.Id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or JsonException)
                {
                    WebUiServer.LogEvent($"[CHAT] Attachment cleanup pending ({ex.GetType().Name}).");
                }
            }
        }
    }

    private bool RetireAttachment(ChatHistoryStore.Attachment item)
    {
        var key = (item.Peer, item.File);
        var saved = _transferStore.FindRecord(item.Peer, item.File, item.Upload, includeExpired: true);
        if (saved != null && !string.Equals(saved.Sha256, item.Digest, StringComparison.OrdinalIgnoreCase)) return false;
        if (item.Upload)
        {
            lock (_fileGate)
                if (_sharedFiles.TryGetValue(item.File, out var shared) && shared.PeerId == item.Peer)
                    _sharedFiles.TryRemove(new KeyValuePair<Guid, SharedFileInfo>(item.File, shared));
            if (_uploads.TryGetValue(key, out var upload)) { upload.Cancel(); return false; }
        }
        else
        {
            CancelDownloadStart(item.Peer, item.File);
            _completedDownloads.TryRemove(key, out _);
            if (_downloadStarts.ContainsKey(key)) return false;
            if (_activeDownloads.TryRemove(key, out var download))
            {
                download.PauseAsync().GetAwaiter().GetResult();
                return false;
            }
        }
        if (saved == null) return true;
        if (item.Upload || !saved.Completed)
        {
            // Never infer ownership from a path supplied in a chat message or a legacy manifest.
            if (!saved.ManagedWorkingFile) return false;
            string path = item.Upload ? saved.FinalPath : saved.TempPath;
            string name = Path.GetFileName(path);
            string prefix = $".{item.Peer:N}.{item.File:N}.";
            if (item.Upload ? name != $"{item.File:N}_{saved.Name}" :
                !name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".qp-part", StringComparison.Ordinal)
                || name.Length != prefix.Length + 32 + 8 || !Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _))
                return false;
            string folder = item.Upload ? _chatOutboxPath : _chatDownloadsPath;
            if (Path.GetFullPath(path) != Path.GetFullPath(Path.Combine(folder, name)) ||
                new DirectoryInfo(folder).LinkTarget != null || new FileInfo(path).LinkTarget != null) return false;
            File.Delete(path);
        }
        _transferStore.Delete(item.Peer, item.File, item.Upload);
        return true;
    }

    private void ReceiveDeliveryReceipt(PeerInfo peer, string msgId)
    {
        if (msgId.Length is > 0 and <= 256 && _qcc.IsTrustedPeer(peer))
            RecordReceipts(peer.Id.ToString(), [msgId], outgoing: true, read: false);
    }

    private void ReceiveReadReceipts(PeerInfo peer, string[] msgIds)
    {
        if (_qcc.IsTrustedPeer(peer)) RecordReceipts(peer.Id.ToString(), msgIds, outgoing: true, read: true);
    }

    private string[] GetReadReceipts(Guid peerId) =>
        IsTrustedConversation(peerId) ? _history.GetRecentReadIds(peerId.ToString()) : [];

    private string[] RecordReceipts(string peerId, string[] msgIds, bool outgoing, bool read)
    {
        lock (_chatQueueLock)
        {
            if (outgoing)
            {
                foreach (string id in msgIds)
                {
                    var key = (peerId, id);
                    if (_immediateReceipts.TryGetValue(key, out var receipt))
                        _immediateReceipts[key] = (true, receipt.Read || read);
                }
            }
            var updated = _history.RecordReceipt(peerId, msgIds, outgoing, read);
            if (updated.Length == 0) return updated;
            var ids = updated.ToHashSet(StringComparer.Ordinal);
            var items = ChatMessages.ToArray();
            while (ChatMessages.TryDequeue(out _)) { }
            foreach (var item in items)
                ChatMessages.Enqueue(item.PeerId == peerId && item.IsMe == outgoing && ids.Contains(item.MsgId)
                    ? item with { IsConfirmed = true, IsRead = item.IsRead || read, DeliveryState = "sent" } : item);
            if (read) _hub.Broadcast("chat_read", new ChatReadEvent(peerId, updated));
            else _hub.Broadcast("chat_ack", new ChatApiModuleMessage3(peerId, updated[0]));
            return updated;
        }
    }

    private async Task SendReadReceiptsAsync(Guid peerId, string[] ids)
    {
        if (ids.Length == 0 || !ChatHandler.ActiveChats.TryGetValue(peerId, out var session)) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_fileLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await session.SendJsonAsync(new ChatReadFrame("chat_read", ids), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) == 0) WebUiServer.LogEvent($"[CHAT] Read receipts will sync on reconnect: {ex.Message}");
        }
    }

    private static string SanitizeFileName(string name)
    {
        string safe = Path.GetFileName(name);
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (char c in invalid)
            safe = safe.Replace(c, '_');
        return string.IsNullOrWhiteSpace(safe) ? "file" : safe;
    }

    private static string SafeUniquePath(string folder, string filename)
    {
        string destination = Path.Combine(folder, filename);
        if (!File.Exists(destination)) return destination;

        string nameOnly = Path.GetFileNameWithoutExtension(filename);
        string ext = Path.GetExtension(filename);
        for (int i = 1; i < 10000; i++)
        {
            string candidate = Path.Combine(folder, $"{nameOnly} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(folder, $"{nameOnly}_{Guid.NewGuid():N}{ext}");
    }

    public async Task<bool> HandleRequestAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (await HandleDownloadRequestAsync(path, req, resp).ConfigureAwait(false)) return true;
        if (await HandleSocialRequestAsync(path, req, resp).ConfigureAwait(false)) return true;
        if (await HandleOutboxRequestAsync(path, req, resp).ConfigureAwait(false)) return true;
        if (await HandleFilesRouteAsync(path, req, resp).ConfigureAwait(false)) return true;
        if (path == "/api/chat/read" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            if (!IsTrustedConversation(peerId))
            {
                await WebUiContext.WriteJsonAsync(resp, new ChatApiModuleMessage18(false, "Elige un contacto de confianza."), 403).ConfigureAwait(false);
                return true;
            }
            if (!doc.RootElement.TryGetProperty("msgIds", out var array) || array.ValueKind != JsonValueKind.Array ||
                array.GetArrayLength() is not (> 0 and <= ChatHandler.ReadReceiptBatchSize) ||
                array.EnumerateArray().Any(id => id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= 256 }))
                throw new InvalidDataException("Identificadores de lectura no válidos.");
            var ids = array.EnumerateArray().Select(id => id.GetString()!).ToArray();
            _ = SendReadReceiptsAsync(peerId, RecordReceipts(peerId.ToString(), ids, outgoing: false, read: true));
            await WebUiContext.WriteJsonAsync(resp, new ChatApiModuleMessage25(true)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/chat/draft" && req.HttpMethod is "GET" or "POST")
        {
            string peerId = req.QueryString["peerId"] ?? "";
            if (peerId != "global")
            {
                if (!Guid.TryParse(peerId, out var peer) || !IsTrustedConversation(peer))
                    throw new InvalidDataException("Elige una conversación de confianza.");
                peerId = peer.ToString();
            }
            if (req.HttpMethod == "GET")
            {
                var draft = _history.ReadDraft(peerId);
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatDraftResponse(draft.Text, draft.Revision)).ConfigureAwait(false);
                return true;
            }
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string text = doc.RootElement.GetProperty("text").GetString() ?? "";
            string? expected = doc.RootElement.GetProperty("revision").GetString();
            string revision = doc.RootElement.GetProperty("nextRevision").GetString() ?? "";
            if (Encoding.UTF8.GetByteCount(text) > 64 * 1024 || !Guid.TryParseExact(revision, "D", out _) ||
                (expected != null && !Guid.TryParseExact(expected, "D", out _)))
                throw new InvalidDataException("Borrador inválido o superior a 64 KB.");
            if (_history.SaveDraft(peerId, text, expected, revision))
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatDraftResponse(text, revision)).ConfigureAwait(false);
            else
            {
                var current = _history.ReadDraft(peerId);
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatDraftResponse(current.Text, current.Revision)).ConfigureAwait(false);
            }
            return true;
        }
        if (path == "/api/chat/previews" && req.HttpMethod == "GET")
        {
            var ids = (req.QueryString["peers"] ?? "").Split(',');
            if (ids.Length > 50) throw new InvalidDataException("Too many conversations.");
            var peers = new HashSet<string>(StringComparer.Ordinal);
            var offline = new HashSet<Guid>();
            foreach (var id in ids)
            {
                if (id == "global") peers.Add(id);
                else if (!Guid.TryParse(id, out var peer)) throw new InvalidDataException("Invalid conversation.");
                else if (!_qcc.AvailablePeers.TryGetValue(peer, out var contact)) offline.Add(peer);
                else if (_qcc.IsTrustedPeer(contact)) peers.Add(peer.ToString());
            }
            if (offline.Count > 0 && _qcc.PeerStore != null)
            {
                foreach (var saved in _qcc.PeerStore.SavedPeers)
                {
                    var id = new Guid(System.IO.Hashing.XxHash128.Hash(saved.CertHash));
                    if (offline.Contains(id) && _qcc.IsTrustedPeer(saved.CertHash)) peers.Add(id.ToString());
                }
            }
            var previews = _history.LoadPreviews(peers.ToArray(), MessagePreview)
                .Select(row => ToWebMessage(row.Last) with { unreadCount = row.Unread }).ToArray();
            await WebUiContext.WriteJsonAsync(resp, new ChatApiModuleMessage15(previews, null)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/chat/messages" && req.HttpMethod == "GET")
        {
            string peerId = req.QueryString["peerId"] ?? "";
            if (peerId != "global" && !Guid.TryParse(peerId, out _))
                throw new InvalidDataException("Invalid conversation.");
            if (peerId != "global") peerId = Guid.Parse(peerId).ToString();
            string? limitRaw = req.QueryString["limit"];
            if (limitRaw != null && (!int.TryParse(limitRaw, out int parsed) || parsed is < 1 or > 100))
                throw new InvalidDataException("Message limit must be between 1 and 100.");
            int limit = limitRaw == null ? 50 : int.Parse(limitRaw);
            var page = _history.LoadPage(peerId, limit, req.QueryString["before"]);
            var transfers = Guid.TryParse(peerId, out var transferPeer) ? VisibleTransfers(transferPeer).ToArray() : [];
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage15(page.Messages.Select(ToWebMessage), page.NextBefore)
            {
                downloads = transfers.Where(record => !record.IsUpload).Select(DownloadStatus).ToArray(),
                uploads = transfers
                    .Where(record => record.IsUpload && record.Completed)
                    .Select(record => new global::QuicNet.Serialization.ChatApiModuleMessage11(record.PeerId.ToString(), record.FileId.ToString(), record.Size)).ToArray()
            }).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/chat/disappearing" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string peerId = doc.RootElement.GetProperty("peerId").GetString() ?? "";
            if (!Guid.TryParse(peerId, out _) && peerId != "global")
                throw new InvalidDataException("Invalid conversation.");
            int seconds = doc.RootElement.GetProperty("seconds").GetInt32();
            if (seconds is not (0 or 60 or 3600 or 86400 or 604800 or 2592000))
                throw new InvalidDataException("Choose a supported disappearing message duration.");
            long revision;
            lock (_retentionLock)
            {
                _history.SetDuration(peerId, seconds);
                _disappearingSeconds[peerId] = seconds;
                _retentionSnapshot = null;
                revision = ++_retentionRevision;
            }
            WebUiServer.BroadcastStatusUpdate();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage17(true, peerId, seconds, revision)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/chat-send" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string peerIdRaw = doc.RootElement.TryGetProperty("peerId", out var pEl) ? pEl.GetString() ?? "" : "";
            string message = doc.RootElement.GetProperty("message").GetString() ?? "";
            string myName = _qcc.CurrentPeer?.Name ?? "Me";

            // 1. GLOBAL CHAT
            if (string.Equals(peerIdRaw, "global", StringComparison.OrdinalIgnoreCase))
            {
                if (!_chatHandler.NostrMessagingEnabled)
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, "El canal público está temporalmente desactivado. Abre una conversación con un contacto."), 409).ConfigureAwait(false);
                    return true;
                }
                if (_qcc.Mailbox == null)
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, "El buzón de Nostr todavía no está listo."), 503).ConfigureAwait(false);
                    return true;
                }

                string eventId = await _qcc.Mailbox.SendGlobalMessageAsync(myName, message).ConfigureAwait(false);

                var myMsg = EnqueueChat(new WebUiServer.ChatMessage("global", eventId, myName, message, DateTime.Now, true, true));
                _hub.Broadcast("chat_msg", new global::QuicNet.Serialization.ChatApiModuleMessage19("global", myMsg.MsgId, myMsg.Sender, myMsg.Message, myMsg.Timestamp.ToString("HH:mm:ss"), true, true, true, ToUnixMs(myMsg.ExpiresAtUtc)) { timestampMs = new DateTimeOffset(myMsg.Timestamp).ToUnixTimeMilliseconds() });
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage20(true, eventId, true)).ConfigureAwait(false);
                return true;
            }

            // 2. DIRECT PEER MESSAGE
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            myName = LocalSenderName(peerId);
            int disappearAfterSeconds = GetDisappearingSeconds(peerId.ToString());
            var key = (PeerId: peerId.ToString(), MsgId: Guid.NewGuid().ToString());
            lock (_chatQueueLock) _immediateReceipts.Add(key, default);
            try
            {
                var (sent, msgId, isOffline) = await _chatHandler.SendMessageAsync(peerId, myName, message,
                    disappearAfterSeconds: disappearAfterSeconds, messageId: key.MsgId).ConfigureAwait(false);
                if (sent)
                {
                    _qcc.RecordPeerUsage(peerId);
                    lock (_chatQueueLock)
                    {
                        var receipt = msgId == key.MsgId ? _immediateReceipts[key] : default;
                        var myMsg = EnqueueChat(new WebUiServer.ChatMessage(key.PeerId, msgId, "Me", message, DateTime.Now, true, receipt.Delivered)
                        { IsRead = receipt.Read });
                        _hub.Broadcast("chat_msg", ToWebMessage(myMsg) with { viaNostr = isOffline });
                    }
                    await WebUiContext.WriteJsonAsync(resp, new ChatApiModuleMessage21(true, msgId, isOffline)).ConfigureAwait(false);
                    return true;
                }
            }
            finally { lock (_chatQueueLock) _immediateReceipts.Remove(key); }

            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage18(false, "No se pudo enviar el mensaje porque el contacto está desconectado. El borrador se conserva; vuelve a intentarlo cuando se conecte."), 409).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/chat/typing" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            bool isTyping = doc.RootElement.TryGetProperty("isTyping", out var itEl) && itEl.GetBoolean();
            bool sent = _qcc.IsTrustedPeer(peerId) && await ChatHandler.SendTypingAsync(peerId, isTyping).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage25(sent), sent ? 200 : 409).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/chat/clear" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string peerIdStr = doc.RootElement.TryGetProperty("peerId", out var pEl) ? pEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(peerIdStr))
            {
                Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
                peerIdStr = peerId.ToString();
            }

            await _outboxGate.WaitAsync(_fileLifetime.Token).ConfigureAwait(false);
            try
            {
              lock (_chatQueueLock)
              {
                var remaining = ChatMessages.Where(m => m.PeerId != peerIdStr).ToList();
                _history.DeletePeer(peerIdStr);
                while (ChatMessages.TryDequeue(out _)) { }
                _chatHistoryBytes = 0;
                foreach (var item in remaining)
                {
                    ChatMessages.Enqueue(item);
                    _chatHistoryBytes += Encoding.UTF8.GetByteCount(item.Message);
                }
              }
            }
            finally { _outboxGate.Release(); }
            DrainAttachmentCleanup();

            _hub.Broadcast("chat_cleared", new global::QuicNet.Serialization.ChatApiModuleMessage5(peerIdStr));
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ChatApiModuleMessage25(true)).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _expiryTimer.Dispose();
        _chatHandler.OnMessageAckReceived -= ReceiveDeliveryReceipt;
        _chatHandler.OnMessagesReadReceived -= ReceiveReadReceipts;
        _chatHandler.OnGetReadMessagesForPeer -= GetReadReceipts;
        _chatHandler.OnActionsReceived -= ReceiveActions;
        _chatHandler.OnGetActionsForPeer -= GetActionsForPeer;
        _chatHandler.OnHistoryItemReceived -= ReceiveHistoryItem;
        _chatHandler.OnHistoryCompleted -= HistoryCompleted;
        _fileLifetime.Cancel();
        _chatHandler.OnVerifiedFileOfferReceived -= ReceiveFileOffer;
        _chatHandler.OnFileRequestReceived -= StartUpload;
        _chatHandler.OnFileChunkReceivedAsync -= ReceiveFileChunkAsync;
        _chatHandler.OnFileCancelReceivedAsync -= CancelPeerTransferAsync;
        _chatHandler.OnFileCompletedReceived -= ConfirmUpload;
        _chatHandler.OnPeerDisconnectedAsync -= CancelPeerTransfersAsync;
        foreach (var upload in _uploads.Values) upload.Cancel();
        foreach (var download in _activeDownloads.Values) download.Cancel();
        foreach (var entry in _activeDownloads.ToArray())
            if (_activeDownloads.TryRemove(entry)) PauseForMaintenanceAsync(entry.Value).GetAwaiter().GetResult();
        _activeDownloads.Clear();
        Task.WhenAll(_uploads.Values.Select(upload => upload.Task)).GetAwaiter().GetResult();
        _fileMaintenanceTask.GetAwaiter().GetResult();
    }
}
