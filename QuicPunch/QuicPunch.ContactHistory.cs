namespace QuicPunch;

public partial class QuicPunch
{
    internal void RefreshSavedConnectionEndpoint(PeerInfo peer)
    {
        if (peer.ActiveTransport == TransportType.Tor || peer.QuicEndPoint?.Address is not { } address ||
            !Helpers.EndpointAddressCodec.CanAdvertise(address)) return;
        try
        {
            if (peer.TryGetCertificateHash(out var hash) && PeerStore?.TryGet(hash, out var saved) == true &&
                saved is { LockEndpoints: false } && saved.LastKnownIp != address.ToString())
                PeerStore.RecordConnection(hash, address);
        }
        catch (Exception ex) { QuicPunchLog.Info($"[CONTACT HISTORY] Could not save migrated endpoint: {ex.Message}"); }
    }

    /// <summary>Find the invited device without granting application trust before identity review.</summary>
    public Task FindPeerFromInvitationAsync(string token, CancellationToken cancellationToken = default)
    {
        if (IsLocalInvitation(token.Trim())) return FindPeerFromLocalInvitationAsync(token.Trim(), cancellationToken);
        var peer = Helpers.Utilities.DecodeEndpointToken(token);
        return PeerInterrogationCore(peer, cancellationToken, ownsPeer: peer.Addresses is { Length: > 0 }, useDiscoveryBudget: false);
    }

    // The WebUI needs the outcome, while background callers only need to start discovery.
    internal async Task<byte[]> FindVerifiedInvitationAsync(string token, CancellationToken cancellationToken)
    {
        if (IsLocalInvitation(token)) return await FindPeerFromLocalInvitationAsync(token, cancellationToken).ConfigureAwait(false);
        using var target = Helpers.Utilities.DecodeEndpointToken(token);
        if (!target.TryGetCertificateHash(out var pin) || pin.Length != 32)
            throw new InvalidDataException("Usa el código completo de invitación con la identidad del contacto.");
        var hash = pin.ToArray();
        bool tor = target.NetworkType == NetworkType.Tor || !string.IsNullOrEmpty(target.OnionAddress);
        var transport = tor ? TransportType.Tor : TransportType.Wan;
        if (target.Id == GetCurrentPeer(transport).Id) throw new InvalidDataException("Este código pertenece a este dispositivo.");
        if (IsConnectionPaused(target.Id)) throw new InvalidDataException("Reanuda la conexión con este contacto antes de buscarlo.");

        bool Matches(PeerInfo peer) => peer.HasCertificate && peer.IsSessionReady && peer.ActiveTransport == transport &&
            peer.IsAvailableAndResponsive() && peer.CertHash.AsSpan().SequenceEqual(hash) &&
            (!tor || peer.TorChannel is { IsClosed: false });
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnAvailable(PeerInfo peer) { if (Matches(peer)) found.TrySetResult(); }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, TransportLifetime(transport));
        deadline.CancelAfter(TimeSpan.FromSeconds(tor ? 60 : 45));
        OnPeerAvailable += OnAvailable;
        try
        {
            if (TryGetPeerByCertHash(hash, out var existing) && existing != null && Matches(existing)) return hash;
            await FindPeerFromInvitationAsync(token, deadline.Token).ConfigureAwait(false);
            // A refreshed Hello for an existing entry does not raise OnPeerAvailable.
            while (!found.Task.IsCompleted)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (TryGetPeerByCertHash(hash, out var peer) && peer != null && Matches(peer)) break;
                if (!tor && !ActiveInterrogations.Values.Any(x => PeerTargetsMatch(x.Peer, target)))
                {
                    if (found.Task.IsCompleted || TryGetPeerByCertHash(hash, out peer) && peer != null && Matches(peer)) break;
                    throw new TimeoutException("La búsqueda terminó sin respuesta UDP autenticada.");
                }
                await Task.WhenAny(found.Task, Task.Delay(200, deadline.Token)).ConfigureAwait(false);
            }
            return hash;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(tor ? "El contacto no respondió por Tor." : "La ruta directa no recibió respuesta UDP autenticada.");
        }
        finally { OnPeerAvailable -= OnAvailable; }
    }

    public void RecordPeerUsage(Guid peerId)
    {
        try
        {
            if (AvailablePeers.TryGetValue(peerId, out var peer) && peer.TryGetCertificateHash(out var hash))
                PeerStore?.RecordUsage(hash);
            else
            {
                // Saved peers have deterministic IDs, including while messaging through the offline mailbox.
                var saved = PeerStore?.SavedPeers.FirstOrDefault(p => new Guid(System.IO.Hashing.XxHash128.Hash(p.CertHash)) == peerId);
                if (saved != null) PeerStore?.RecordUsage(saved.CertHash);
            }
        }
        catch (Exception ex) { QuicPunchLog.Info($"[CONTACT HISTORY] Could not save activity: {ex.Message}"); }
    }
}
