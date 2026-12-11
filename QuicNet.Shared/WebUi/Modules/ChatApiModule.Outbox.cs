using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using QuicNet.Protocols;
using QuicNet.Serialization;

namespace QuicNet.WebUi.Modules;

internal sealed partial class ChatApiModule
{
    private readonly SemaphoreSlim _outboxGate = new(1, 1);
    private readonly SemaphoreSlim _outboxDeliverySlots = new(4, 4);
    private readonly SemaphoreSlim _outboxConnectionSlots = new(4, 4);
    private readonly ConcurrentDictionary<Guid, byte> _outboxWorkers = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _outboxConnections = new();
    private readonly HashSet<(string Peer, string Message)> _outboxSending = [];

    private bool IsTrustedConversation(Guid peerId) =>
        _qcc.AvailablePeers.TryGetValue(peerId, out var peer) ? _qcc.IsTrustedPeer(peer) :
        _qcc.PeerStore?.SavedPeers.Any(saved => new Guid(System.IO.Hashing.XxHash128.Hash(saved.CertHash)) == peerId && _qcc.IsTrustedPeer(saved.CertHash)) == true;

    private static ChatApiModuleMessage16 ToWebMessage(WebUiServer.ChatMessage message) => new(
        message.PeerId, message.MsgId, message.Sender, message.Message, new DateTimeOffset(message.Timestamp).ToUnixTimeMilliseconds(),
        message.Timestamp.ToString("HH:mm:ss"), message.IsMe, message.IsConfirmed, message.PeerId == "global", ToUnixMs(message.ExpiresAtUtc))
        { deliveryState = message.DeliveryState, isRead = message.IsRead };

    private void PublishStoredMessage(WebUiServer.ChatMessage message)
    {
        lock (_chatQueueLock)
        {
            var current = _history.GetMessage(message.PeerId, message.MsgId);
            if (current == null) return;
            var items = ChatMessages.ToArray();
            while (ChatMessages.TryDequeue(out _)) { }
            foreach (var item in items) ChatMessages.Enqueue(item.PeerId == current.PeerId && item.MsgId == current.MsgId ? current : item);
            _hub.Broadcast("chat_msg", ToWebMessage(current));
        }
    }

    private void RemoveStoredMessage(string peerId, string messageId)
    {
        lock (_chatQueueLock)
        {
            var remaining = ChatMessages.Where(message => message.PeerId != peerId || message.MsgId != messageId).ToArray();
            while (ChatMessages.TryDequeue(out _)) { }
            _chatHistoryBytes = 0;
            foreach (var message in remaining) { ChatMessages.Enqueue(message); _chatHistoryBytes += Encoding.UTF8.GetByteCount(message.Message); }
        }
    }

    private async Task<bool> HandleOutboxRequestAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (req.HttpMethod != "POST" || path is not ("/api/chat/outbox" or "/api/chat/message/delete")) return false;
        using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
        string peerId = doc.RootElement.GetProperty("peerId").GetString() ?? "";
        if (peerId != "global") peerId = Guid.Parse(peerId).ToString();
        string messageId = doc.RootElement.GetProperty("msgId").GetString() ?? "";
        if (messageId.Length is < 1 or > 256) throw new InvalidDataException("Identificador de mensaje inválido.");
        object result;
        int statusCode = 200;
        bool enqueue = !path.EndsWith("/delete", StringComparison.Ordinal);
        await _outboxGate.WaitAsync(_fileLifetime.Token).ConfigureAwait(false);
        try
        {
            if (!enqueue)
            {
                if (doc.RootElement.TryGetProperty("pendingOnly", out var onlyPending) && onlyPending.GetBoolean() &&
                    (_outboxSending.Contains((peerId, messageId)) || _history.GetMessage(peerId, messageId) is { DeliveryState: "sent" }))
                {
                    statusCode = 409;
                    result = new ChatApiModuleMessage18(false, "El envío ya está en curso o ha terminado. Puedes eliminar su copia local.");
                }
                else
                {
                    var removed = _history.DeleteMessage(peerId, messageId);
                    RemoveStoredMessage(peerId, messageId);
                    if (removed != null) ForgetAttachment(removed);
                    _hub.Broadcast("chat_message_deleted", new ChatMessageDeleted(peerId, messageId));
                    WebUiServer.BroadcastStatusUpdate();
                    result = new ChatApiModuleMessage25(true);
                }
            }
            else if (peerId == "global" || !IsTrustedConversation(Guid.Parse(peerId)))
            {
                statusCode = 403;
                result = new ChatApiModuleMessage18(false, "Elige un contacto de confianza para enviar mensajes.");
            }
            else
            {
                if (!Guid.TryParse(messageId, out _)) throw new InvalidDataException("Identificador de mensaje inválido.");
                string text = doc.RootElement.GetProperty("message").GetString() ?? "";
                if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > 64 * 1024) throw new InvalidDataException("El mensaje debe contener texto y ocupar como máximo 64 KB.");
                if (_history.IsHidden(peerId, messageId)) throw new InvalidDataException("Este mensaje ya se ha eliminado.");
                var message = _history.GetMessage(peerId, messageId);
                if (message != null && (!message.IsMe || message.Message != text)) throw new InvalidDataException("El identificador ya pertenece a otro mensaje.");
                if (message == null)
                {
                    if (_history.IsOutboxFull()) throw new InvalidDataException("Hay demasiados mensajes pendientes. Envía o cancela algunos antes de continuar.");
                    message = EnqueueChat(new WebUiServer.ChatMessage(peerId, messageId, "Me", text, DateTime.Now, true, false) { DeliveryState = "pending" });
                }
                _hub.Broadcast("chat_msg", ToWebMessage(message));
                result = new ChatOutboxResponse(true, ToWebMessage(message));
            }
        }
        finally { _outboxGate.Release(); }
        try { await WebUiContext.WriteJsonAsync(resp, result, statusCode).ConfigureAwait(false); }
        finally { if (enqueue && statusCode == 200) _ = FlushOutboxAsync(); }
        return true;
    }

    private async Task ConnectOutboxAsync(Guid peerId)
    {
        try
        {
            if (!_qcc.AvailablePeers.TryGetValue(peerId, out var peer) || !_qcc.IsTrustedPeer(peer) || _qcc.IsConnectionInFlight(peerId, _chatHandler.ProtocolId)) return;
            if (_outboxConnections.TryGetValue(peerId, out var retry) && retry > DateTime.UtcNow) return;
            _outboxConnections[peerId] = DateTime.UtcNow.AddSeconds(30);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_fileLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            await _qcc.InitQuicConnection(_chatHandler.ProtocolId, peer, 0, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { WebUiServer.LogEvent($"[CHAT] Pending connection: {ex.Message}"); }
    }

    private async Task FlushOutboxAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _outboxGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            foreach (string conversation in _history.LoadPendingPeerIds())
            {
                if (!Guid.TryParse(conversation, out var peerId) || !IsTrustedConversation(peerId) ||
                    !_outboxWorkers.TryAdd(peerId, 0)) continue;
                bool connected = ChatHandler.ActiveChats.ContainsKey(peerId);
                var slots = connected ? _outboxDeliverySlots : _outboxConnectionSlots;
                if (slots.Wait(0))
                {
                    _ = Task.Run(() => ProcessOutboxPeerAsync(peerId, conversation, connected, slots));
                }
                else _outboxWorkers.TryRemove(peerId, out _);
            }
        }
        catch (Exception ex) { if (Volatile.Read(ref _disposed) == 0) WebUiServer.LogEvent($"[CHAT] Outbox: {ex.Message}"); }
        finally { _outboxGate.Release(); }
    }

    private async Task ProcessOutboxPeerAsync(Guid peerId, string conversation, bool connected, SemaphoreSlim slots)
    {
        bool continueDelivery = false;
        try
        {
            if (connected) continueDelivery = await DeliverOutboxAsync(peerId, conversation).ConfigureAwait(false);
            else
            {
                await ConnectOutboxAsync(peerId).ConfigureAwait(false);
                continueDelivery = ChatHandler.ActiveChats.ContainsKey(peerId);
            }
        }
        catch (OperationCanceledException) when (_fileLifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (Volatile.Read(ref _disposed) == 0) WebUiServer.LogEvent($"[CHAT] Outbox: {ex.Message}"); }
        finally
        {
            slots.Release();
            _outboxWorkers.TryRemove(peerId, out _);
        }
        if (continueDelivery) await FlushOutboxAsync().ConfigureAwait(false);
    }

    private async Task<bool> DeliverOutboxAsync(Guid peerId, string conversation)
    {
        const int batchSize = 16;
        var batch = _history.LoadPending(conversation).Take(batchSize).ToArray();
        foreach (var pending in batch)
        {
            var key = (conversation, pending.MsgId);
            await _outboxGate.WaitAsync(_fileLifetime.Token).ConfigureAwait(false);
            try
            {
                if (!IsTrustedConversation(peerId)) return false;
                var sending = _history.BeginPendingSend(conversation, pending.MsgId);
                if (sending == null) continue;
                PublishStoredMessage(sending);
                _outboxSending.Add(key);
            }
            finally { _outboxGate.Release(); }

            bool sent = false;
            int seconds = GetDisappearingSeconds(conversation);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_fileLifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var result = await _chatHandler.SendMessageAsync(peerId, LocalSenderName(peerId), pending.Message, timeout.Token,
                    seconds, messageId: pending.MsgId, directOnly: true).ConfigureAwait(false);
                sent = result.Success;
            }
            finally
            {
                await _outboxGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    _outboxSending.Remove(key);
                    var updated = _history.SetDeliveryState(conversation, pending.MsgId, sent ? "sent" : "pending",
                        sent && seconds > 0 ? DateTime.UtcNow.AddSeconds(seconds) : null);
                    if (updated != null) PublishStoredMessage(updated);
                }
                finally { _outboxGate.Release(); }
            }
            if (!sent) return false;
        }
        return batch.Length > 0;
    }
}
