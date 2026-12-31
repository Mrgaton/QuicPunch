using System.Buffers;
using System.Collections.Concurrent;
using System.Text;

namespace QuicPunch
{
    // Offline messages: one channel per protocol over the Nostr mailbox.
    public partial class QuicPunch
    {
        private readonly ConcurrentDictionary<Guid, MailboxChannel> _mailboxChannels = new();

        /// <summary>
        /// Retrieves or creates a dedicated Nostr Mailbox channel for the specified protocol.
        /// </summary>
        public IMailboxChannel GetMailboxChannel(Guid protocolId) =>
            _mailboxChannels.GetOrAdd(protocolId, pid => new MailboxChannel(this, pid));

        private async Task MailboxOutboxLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await MailboxStore.InitializeAsync(cancellationToken).ConfigureAwait(false);
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
                do
                {
                    foreach (MailboxChannel channel in _mailboxChannels.Values)
                    {
                        if (ProtocolHandlers.TryGetValue(channel.ProtocolId, out var registered) && !registered.SupportsMailbox) continue;
                        try
                        {
                            await channel.RetryPendingAsync(cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            QuicPunchLog.Info($"[NOSTR-MAILBOX] Outbox retry warning for protocol {channel.ProtocolId}: {ex.Message}");
                        }
                    }
                }
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                QuicPunchLog.Error("[NOSTR-MAILBOX] Durable outbox worker stopped unexpectedly.", ex);
            }
        }

        public bool RemoveProtocol(IProtocolHandler handler) => ProtocolHandlers.TryRemove(handler.ProtocolId, out _);

        private void HandleMailboxDirectMessage(string senderPubKey, string senderName, Guid protocolId, ReadOnlyMemory<byte> payload, string contentType, string message, DateTimeOffset timestamp, string msgId)
        {
            if (ProtocolHandlers.TryGetValue(protocolId, out var registered) && !registered.SupportsMailbox) return;
            if (IsRevokedSavedNostrContact(senderPubKey) || DeniesOfflineMessage(senderPubKey, registered, protocolId)) return;
            var peer = ResolveOrCreatePeerByNostrPubKey(senderPubKey, senderName);
            var channel = (MailboxChannel)GetMailboxChannel(protocolId);
            _ = Task.Run(async () =>
            {
                try
                {
                    if (!await channel.RecordIncomingAsync(peer, senderPubKey, senderName, payload, contentType, timestamp, msgId, isGlobal: false).ConfigureAwait(false)) return;
                    if (ProtocolHandlers.TryGetValue(protocolId, out var handler))
                        await handler.OnOfflineMessageReceivedAsync(peer, payload, timestamp, msgId).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    QuicPunchLog.Info($"[QUICPUNCH] Error dispatching offline message for protocol {protocolId}: {ex.Message}");
                }
            });
        }

        // No se registra como recibido: si se vuelve a permitir mientras siga en los relés, llegará entonces.
        private bool DeniesOfflineMessage(string publicKey, IProtocolHandler? handler, Guid protocolId) =>
            PeerStore?.TryGetByNostrPubKey(publicKey, out var saved) == true &&
            PeerStore.Permission(saved!.CertHash, CapabilityOf(handler, protocolId)).Blocked;

        private bool IsRevokedSavedNostrContact(string publicKey) =>
            PeerStore?.TryGetByNostrPubKey(publicKey, out var saved) == true && saved != null && !IsTrustedPeer(saved.CertHash);

        private void HandleMailboxGlobalMessage(string senderPubKey, string senderName, Guid protocolId, ReadOnlyMemory<byte> payload, string message, DateTimeOffset timestamp, string eventId)
        {
            if (ProtocolHandlers.TryGetValue(protocolId, out var registered) && !registered.SupportsMailbox) return;
            var peer = ResolveOrCreatePeerByNostrPubKey(senderPubKey, senderName);
            var channel = (MailboxChannel)GetMailboxChannel(protocolId);
            _ = Task.Run(async () =>
            {
                try
                {
                    if (!await channel.RecordIncomingAsync(peer, senderPubKey, senderName, payload, "text/plain; charset=utf-8", timestamp, eventId, isGlobal: true).ConfigureAwait(false)) return;
                    if (ProtocolHandlers.TryGetValue(protocolId, out var handler))
                        await handler.OnGlobalMessageReceivedAsync(senderPubKey, senderName, payload, timestamp, eventId).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    QuicPunchLog.Info($"[QUICPUNCH] Error dispatching global mailbox message for protocol {protocolId}: {ex.Message}");
                }
            });
        }

        public PeerInfo ResolveOrCreatePeerByNostrPubKey(string senderPubKey, string? senderName = null) =>
            _availablePeerRegistry.ResolveOrCreatePeerByNostrPubKey(PeerStore, senderPubKey, senderName);

        private sealed class MailboxChannel : IMailboxChannel
        {
            private readonly QuicPunch _quicPunch;
            private readonly ConcurrentDictionary<string, byte> _publishing = new(StringComparer.Ordinal);

            public Guid ProtocolId { get; }
            public IMailboxStore Store => _quicPunch.MailboxStore;
            private SqliteMailboxStore Outbox => (SqliteMailboxStore)Store;

            public event Action<PeerInfo, ReadOnlyMemory<byte>, DateTimeOffset, string>? OnMessageReceived;
            public event Action<string, string, ReadOnlyMemory<byte>, DateTimeOffset, string>? OnGlobalMessageReceived;

            public MailboxChannel(QuicPunch quicPunch, Guid protocolId)
            {
                _quicPunch = quicPunch;
                ProtocolId = protocolId;
            }

            public async Task<string> SendOfflineAsync(Guid peerId, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
            {
                string? nostrPubKey = null;

                if (_quicPunch.AvailablePeers.TryGetValue(peerId, out var peer) && !string.IsNullOrWhiteSpace(peer.NostrPubKey))
                {
                    nostrPubKey = peer.NostrPubKey;
                }

                if (string.IsNullOrWhiteSpace(nostrPubKey) && _quicPunch.PeerStore != null)
                {
                    var sp = _quicPunch.PeerStore.SavedPeers.FirstOrDefault(x =>
                    {
                        if (x.CertHash != null && x.CertHash.Length > 0)
                        {
                            var hashId = new Guid(System.IO.Hashing.XxHash128.Hash(x.CertHash));
                            if (hashId == peerId) return true;
                        }
                        if (!string.IsNullOrWhiteSpace(x.NostrPubKey))
                        {
                            var nostrId = new Guid(System.IO.Hashing.XxHash128.Hash(Encoding.UTF8.GetBytes(x.NostrPubKey.ToLowerInvariant())));
                            if (nostrId == peerId) return true;
                        }
                        return false;
                    });

                    if (sp != null && !string.IsNullOrWhiteSpace(sp.NostrPubKey))
                    {
                        nostrPubKey = sp.NostrPubKey;
                        if (peer != null && string.IsNullOrWhiteSpace(peer.NostrPubKey))
                        {
                            peer.NostrPubKey = sp.NostrPubKey;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(nostrPubKey))
                {
                    throw new InvalidOperationException($"Cannot send offline message to peer {peerId}: no Nostr public key is known or registered.");
                }

                return await SendOfflineAsync(nostrPubKey, payload, ct).ConfigureAwait(false);
            }

            public Task<string> SendOfflineAsync(Guid peerId, string text, CancellationToken ct = default)
                => SendOfflineAsync(peerId, Encoding.UTF8.GetBytes(text), ct);

            public async Task<string> SendOfflineAsync(PeerInfo peer, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
            {
                ArgumentNullException.ThrowIfNull(peer);
                EnsureWanMailboxPeer(peer);
                if (!string.IsNullOrWhiteSpace(peer.NostrPubKey))
                {
                    return await SendOfflineAsync(peer.NostrPubKey, payload, ct).ConfigureAwait(false);
                }
                return await SendOfflineAsync(peer.Id, payload, ct).ConfigureAwait(false);
            }

            private void EnsureWanMailboxRecipient(string publicKey, PeerInfo? knownPeer = null)
            {
                knownPeer ??= _quicPunch.AvailablePeers.Values.FirstOrDefault(p => string.Equals(p.NostrPubKey, publicKey, StringComparison.OrdinalIgnoreCase));
                if (knownPeer != null) EnsureWanMailboxPeer(knownPeer);
                if (_quicPunch.PeerStore?.TryGetByNostrPubKey(publicKey, out var saved) == true && saved != null &&
                    (saved.NetworkType == NetworkType.Tor || !string.IsNullOrWhiteSpace(saved.OnionAddress)))
                    throw new InvalidOperationException("Los contactos Tor no pueden usar el buzÃƒÂ³n de identidad WAN.");
            }

            private static void EnsureWanMailboxPeer(PeerInfo peer)
            {
                if (peer.ActiveTransport == TransportType.Tor || peer.NetworkType == NetworkType.Tor || !string.IsNullOrWhiteSpace(peer.OnionAddress))
                    throw new InvalidOperationException("Los contactos Tor requieren un buzÃƒÂ³n Tor independiente; no se usarÃƒÂ¡ la identidad WAN como alternativa.");
            }

            public Task<string> SendOfflineAsync(PeerInfo peer, string text, CancellationToken ct = default)
                => SendOfflineAsync(peer, Encoding.UTF8.GetBytes(text), ct);

            public Task<string> SendOfflineAsync(string recipientPubKeyHex, ReadOnlyMemory<byte> payload, CancellationToken ct = default) =>
                QueueOfflineAsync(recipientPubKeyHex, payload, null, ct);

            public async Task<string> QueueOfflineAsync(string recipientPubKeyHex, ReadOnlyMemory<byte> payload, MailboxSendOptions? options = null, CancellationToken ct = default)
            {
                if (_quicPunch.Mailbox == null)
                    throw new InvalidOperationException("Nostr Mailbox is not initialized on this QuicPunch instance.");
                if (string.IsNullOrWhiteSpace(recipientPubKeyHex) || recipientPubKeyHex.Length != 64 || !recipientPubKeyHex.All(Uri.IsHexDigit))
                    throw new ArgumentException("Recipient Nostr public key must contain 64 hexadecimal characters.", nameof(recipientPubKeyHex));
                if (payload.Length is 0 or > NostrMailbox.MaxApplicationPayloadBytes)
                    throw new ArgumentOutOfRangeException(nameof(payload), $"Offline payload must contain 1 to {NostrMailbox.MaxApplicationPayloadBytes} bytes.");

                options ??= new MailboxSendOptions();
                if (string.IsNullOrWhiteSpace(options.ContentType) || options.ContentType.Length > 128)
                    throw new ArgumentException("Mailbox content type must contain 1 to 128 characters.", nameof(options));
                if (options.TimeToLive is { } ttl && ttl <= TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(nameof(options), "Mailbox time-to-live must be positive.");
                if (options.CorrelationId?.Length > 256)
                    throw new ArgumentException("Mailbox correlation id cannot exceed 256 characters.", nameof(options));
                string messageId = Guid.CreateVersion7().ToString("D");
                DateTimeOffset now = DateTimeOffset.UtcNow;
                PeerInfo? peer = _quicPunch.AvailablePeers.Values.FirstOrDefault(candidate =>
                    string.Equals(candidate.NostrPubKey, recipientPubKeyHex, StringComparison.OrdinalIgnoreCase));
                EnsureWanMailboxRecipient(recipientPubKeyHex, peer);
                string senderName = _quicPunch.CurrentPeer?.Name ?? "";
                var stored = new MailboxStoredMessage(
                    messageId,
                    ProtocolId,
                    MailboxMessageDirection.Outgoing,
                    MailboxDeliveryState.Queued,
                    peer?.Id,
                    _quicPunch.Mailbox.PublicKeyHex,
                    recipientPubKeyHex.ToLowerInvariant(),
                    senderName,
                    payload.ToArray(),
                    options.ContentType,
                    now,
                    now,
                    options.TimeToLive.HasValue ? now + options.TimeToLive.Value : null,
                    IsGlobal: false,
                    AttemptCount: 0,
                    LastAttemptAt: null,
                    LastError: null,
                    RelayEventId: null,
                    CorrelationId: options.CorrelationId);

                bool added = await Store.TryAddAsync(stored, ct).ConfigureAwait(false);
                if (!added)
                {
                    if (options.CorrelationId != null &&
                        await Outbox.FindCorrelationAsync(ProtocolId, options.CorrelationId, ct).ConfigureAwait(false) is { } existing)
                        return existing;
                    throw new IOException("Unable to confirm the stored mailbox message.");
                }

                await TryPublishAsync(stored.MessageId, ct).ConfigureAwait(false);
                return messageId;
            }

            public Task<string> SendOfflineAsync(string recipientPubKeyHex, string text, CancellationToken ct = default)
                => SendOfflineAsync(recipientPubKeyHex, Encoding.UTF8.GetBytes(text), ct);

            public async Task<string> SendGlobalAsync(string senderName, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
            {
                if (_quicPunch.Mailbox == null)
                    throw new InvalidOperationException("Nostr Mailbox is not initialized on this QuicPunch instance.");

                return await _quicPunch.Mailbox.SendGlobalMessageAsync(
                    senderName,
                    payload,
                    ProtocolId,
                    ct).ConfigureAwait(false);
            }

            public Task<string> SendGlobalAsync(string senderName, string text, CancellationToken ct = default)
                => SendGlobalAsync(senderName, Encoding.UTF8.GetBytes(text), ct);

            public IReadOnlyList<OfflineMailboxMessage> GetInbox(Guid? peerId = null)
            {
                var history = GetHistoryAsync(new MailboxHistoryQuery(
                    ProtocolId,
                    peerId,
                    MailboxMessageDirection.Incoming,
                    Limit: 500)).GetAwaiter().GetResult();
                return history.Select(item => new OfflineMailboxMessage(
                    item.ProtocolId,
                    item.SenderPubKeyHex,
                    item.SenderName,
                    item.PeerId.HasValue && _quicPunch.AvailablePeers.TryGetValue(item.PeerId.Value, out var peer) ? peer : null,
                    item.Payload,
                    item.CreatedAt,
                    item.MessageId,
                    item.IsGlobal)).ToArray();
            }

            public Task<IReadOnlyList<MailboxStoredMessage>> GetHistoryAsync(MailboxHistoryQuery? query = null, CancellationToken ct = default)
            {
                query ??= new MailboxHistoryQuery(ProtocolId);
                if (query.ProtocolId != ProtocolId) throw new ArgumentException("The history query protocol does not match this channel.", nameof(query));
                return Store.QueryAsync(query, ct);
            }

            private readonly SemaphoreSlim _retryGate = new(1, 1);
            internal TimeProvider RetryClock { get; set; } = TimeProvider.System;

            public async Task<int> RetryPendingAsync(CancellationToken ct = default)
            {
                if (!await _retryGate.WaitAsync(0, ct).ConfigureAwait(false)) return 0;
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(5));
                    var due = await Outbox.DueAsync(ProtocolId, RetryClock.GetUtcNow(), 32,
                        _quicPunch.IsRevokedSavedNostrContact, budget.Token).ConfigureAwait(false);
                    int published = 0;
                    foreach (string id in due)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (budget.IsCancellationRequested) break;
                        if (await TryPublishAsync(id, budget.Token, ct).ConfigureAwait(false)) published++;
                    }
                    return published;
                }
                finally { _retryGate.Release(); }
            }

            private async Task<bool> TryPublishAsync(string id, CancellationToken ct, CancellationToken? owner = null)
            {
                if (!_publishing.TryAdd(id, 0)) return false;
                try
                {
                    var message = await Outbox.ReadDueAsync(ProtocolId, id, RetryClock.GetUtcNow(), ct).ConfigureAwait(false);
                    if (message == null) return false;
                    try { return await PublishReservedAsync(message, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (owner is { IsCancellationRequested: false } && ct.IsCancellationRequested)
                    {
                        // Back off a slow recipient so the next round starts with other due messages.
                        await Store.UpdateDeliveryAsync(id, MailboxDeliveryState.Failed, error: "Relay timeout",
                            cancellationToken: CancellationToken.None).ConfigureAwait(false);
                        return false;
                    }
                }
                finally { _publishing.TryRemove(id, out _); }
            }

            private async Task<bool> PublishReservedAsync(MailboxStoredMessage message, CancellationToken ct)
            {
                if (_quicPunch.IsRevokedSavedNostrContact(message.RecipientPubKeyHex)) return false;
                string relayEventId;
                try
                {
                    EnsureWanMailboxRecipient(message.RecipientPubKeyHex);
                    relayEventId = await _quicPunch.Mailbox.SendMessageAsync(
                        message.RecipientPubKeyHex,
                        message.Payload,
                        ProtocolId,
                        message.SenderName,
                        message.MessageId,
                        contentType: message.ContentType,
                        expiresAt: message.ExpiresAt,
                        cancellationToken: ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    await Store.UpdateDeliveryAsync(message.MessageId, ex is MailPendingException ? MailboxDeliveryState.Queued : MailboxDeliveryState.Failed, error: ex.Message, cancellationToken: CancellationToken.None).ConfigureAwait(false);
                    return false;
                }
                // Once the relay has accepted the message, finish the local commit even at the budget boundary.
                await Store.UpdateDeliveryAsync(message.MessageId, MailboxDeliveryState.RelayAccepted, relayEventId, cancellationToken: CancellationToken.None).ConfigureAwait(false);
                return true;
            }

            internal async Task<bool> RecordIncomingAsync(PeerInfo peer, string senderPubKey, string senderName, ReadOnlyMemory<byte> payload, string contentType, DateTimeOffset timestamp, string msgId, bool isGlobal)
            {
                var stored = new MailboxStoredMessage(
                    msgId,
                    ProtocolId,
                    MailboxMessageDirection.Incoming,
                    MailboxDeliveryState.Delivered,
                    peer.Id,
                    senderPubKey,
                    _quicPunch.Mailbox.PublicKeyHex,
                    senderName,
                    payload.ToArray(),
                    contentType,
                    timestamp,
                    DateTimeOffset.UtcNow,
                    null,
                    isGlobal,
                    0,
                    null,
                    null,
                    null,
                    null);
                if (!await Store.TryAddAsync(stored).ConfigureAwait(false)) return false;

                if (isGlobal)
                {
                    OnGlobalMessageReceived?.Invoke(senderPubKey, senderName, payload, timestamp, msgId);
                }
                else
                {
                    OnMessageReceived?.Invoke(peer, payload, timestamp, msgId);
                }
                return true;
            }
        }
    }
}
