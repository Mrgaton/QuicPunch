// Qué puede hacer cada contacto en este equipo: decisión de las sesiones entrantes, conexión a la que se ata un
// pase de dos pasos y cierre de lo que se acaba de denegar.
using QuicPunch.Helpers;
using QuicPunch.Permissions;
using System.Net;
using System.Net.Sockets;

namespace QuicPunch
{
    public partial class QuicPunch
    {
        // Human consent is independent of transport/heartbeat deadlines.
        public static readonly TimeSpan SessionConsentTimeout = TimeSpan.FromMinutes(3);

        /// <summary>Lo que se aplica a quien no está en la agenda ni en ninguna otra parte: los valores del catálogo.</summary>
        private static PermissionDecision CatalogDecision(string capability)
        {
            var effect = PermissionCatalog.Find(capability)?.Default ?? PermissionEffect.Deny;
            return new(effect, effect, PermissionSource.Catalog);
        }

        /// <summary>Lo que un contacto puede hacer ahora en este equipo. Solo limita lo que él pide, no lo que empieza el usuario.</summary>
        public PermissionDecision Permission(PeerInfo? peer, string capability)
        {
            if (peer == null || !peer.TryGetCertificateHash(out var pin) || !IsTrustedPeer(peer))
                return new(PermissionEffect.Deny, PermissionEffect.Deny, PermissionSource.Untrusted);
            return PeerStore?.Evaluate(pin, capability) ?? CatalogDecision(capability);
        }

        public bool Allows(PeerInfo? peer, string capability) => Permission(peer, capability).Allowed;

        internal static string CapabilityOf(IProtocolHandler? handler, Guid protocolId) =>
            handler?.Capability ?? PermissionCatalog.ForProtocol(protocolId);

        /// <summary>Decisión para una sesión entrante, con las reglas propias del protocolo por delante.</summary>
        internal PermissionEffect IncomingSessionPermission(PeerInfo peer, Guid protocolId)
        {
            if (!CanAccessApplicationProtocol(peer, protocolId, peer.ActiveTransport)) return PermissionEffect.Deny;
            ProtocolHandlers.TryGetValue(protocolId, out var handler);
            if (handler?.IncomingSessionPolicy(peer) is bool own) return own ? PermissionEffect.Allow : PermissionEffect.Deny;
            if (handler?.UsesOwnSessionPermissions == true) return PermissionEffect.Ask;
            return Permission(peer, CapabilityOf(handler, protocolId)).Effect;
        }

        private bool DeniesIncomingSession(PeerInfo peer, IProtocolHandler handler) =>
            IncomingSessionPermission(peer, handler.ProtocolId) == PermissionEffect.Deny;

        public Task<bool> AuthorizeIncomingSessionAsync(PeerInfo peer, Guid protocolId, TransportType transport, CancellationToken ct) =>
            AuthorizeIncomingSessionAsync(peer, protocolId, transport, ct, null);

        private async Task<bool> AuthorizeIncomingSessionAsync(PeerInfo peer, Guid protocolId, TransportType transport, CancellationToken ct, Action? confirmPending)
        {
            if (!CanAccessApplicationProtocol(peer, protocolId, transport) || !peer.TryGetCertificateHash(out var certHash)) return false;
            var permission = IncomingSessionPermission(peer, protocolId);
            if (permission == PermissionEffect.Deny)
            {
                ProtocolHandlers.TryGetValue(protocolId, out var denied);
                QuicPunchLog.Info($"[PERMISSIONS] Denied to {peer.Name}: {CapabilityOf(denied, protocolId)}.");
                return false;
            }
            foreach (Action<PeerInfo, Guid> observer in OnIncomingSessionRequested?.GetInvocationList() ?? [])
                try { observer(peer, protocolId); } catch (Exception ex) { QuicPunchLog.Info("[SESSION] Incoming observer failed: " + ex.Message); }
            if (permission == PermissionEffect.Allow) return true;
            var endpoint = peer.ActiveEndPoint ?? new IPEndPoint(IPAddress.Loopback, 0);
            var request = new HandshakeRequest(Guid.NewGuid(), protocolId, endpoint, peer.Id, certHash, transport) { ConfirmPending = confirmPending };
            var decision = await Manager.WaitForDecisionAsync(request, SessionConsentTimeout, true, ct).ConfigureAwait(false);
            // Mientras se esperaba la respuesta puede haberse denegado.
            return decision.Accepted && IncomingSessionPermission(peer, protocolId) != PermissionEffect.Deny;
        }

        private void AttachPermissions(PeerStore store)
        {
            store.Verification.CurrentOrigin = PassOrigin;
            store.PermissionsUpdated += CloseRevokedSessions;
        }

        private AdminPassOrigin? PassOrigin(byte[] pin) =>
            TryGetPeerMultiplexer(new Guid(System.IO.Hashing.XxHash128.Hash(pin)), out var mux) && mux is { IsDisposed: false } ? PassOrigin(mux) : null;

        private static AdminPassOrigin PassOrigin(Multiplexer.QuicPeerMultiplexer mux) => new(mux.Continuity,
            mux.PhysicalConnection.IsTor || mux.RemoteEndPoint is not IPEndPoint remote ? null : PassAddress(remote.Address));

        // En IPv6 el equipo cambia de dirección cada pocas horas dentro de su misma red, que ocupa los primeros 64 bits.
        internal static string PassAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (address.AddressFamily != AddressFamily.InterNetworkV6 || IPAddress.IsLoopback(address)) return address.ToString();
            byte[] bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            // Las direcciones de enlace local dependen de la interfaz.
            return new IPAddress(bytes) + "/64" + (address.IsIPv6LinkLocal ? "%" + address.ScopeId : "");
        }

        /// <summary>Se llama antes de atender una conexión nueva: con la clave robada, llegar desde otro sitio no hereda el pase abierto.</summary>
        internal void AdmitMultiplexer(PeerInfo peer, Multiplexer.QuicPeerMultiplexer mux)
        {
            if (PeerStore is not { } store || !peer.TryGetCertificateHash(out var pin)) return;
            store.Verification.Admit(pin, PassOrigin(mux));
        }

        private void CloseRevokedSessions(PermissionChange change)
        {
            foreach (var (peerId, protocolId) in _activeProtocolSessions.Keys)
            {
                if (!ProtocolHandlers.TryGetValue(protocolId, out var handler) || handler.UsesOwnSessionPermissions ||
                    !AvailablePeers.TryGetValue(peerId, out var peer) || !peer.TryGetCertificateHash(out var pin) ||
                    change.Pin != null && !change.Pin.AsSpan().SequenceEqual(pin) || !change.Revokes(pin, CapabilityOf(handler, protocolId))) continue;
                QuicPunchLog.Info($"[PERMISSIONS] Closing {handler.ProtocolName} with {peer.Name}: it has just been denied.");
                _ = CloseProtocolSessionAsync(peerId, protocolId);
            }
        }
    }
}
