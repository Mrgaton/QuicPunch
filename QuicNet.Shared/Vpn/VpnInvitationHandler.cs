// Entrega una invitación a una red privada al contacto invitado, sin copiar el código a mano. Quien decide es el
// invitado con su permiso «Redes privadas»: se une solo, pregunta o la rechaza.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using System.Text;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Multiplexer;
using QuicPunch.Permissions;
using QuicConnection = QuicPunch.QuicConnection;
using QuicStreamType = QuicPunch.QuicStreamType;

namespace QuicNet.Vpn;

internal enum VpnInvitationAnswer : byte { Asking = 1, Joined = 2, Declined = 3, Failed = 4 }

internal sealed class VpnInvitationHandler : QuicPunch.QuicPunch.IProtocolHandler, IDisposable
{
    internal static readonly Guid Id = new("00000000-0000-0000-0000-00000000000d");
    private const byte Version = 1;
    private const int MaxCodeBytes = 125_000;
    private static readonly TimeSpan TransferTime = TimeSpan.FromSeconds(20);

    private readonly QuicPunch.QuicPunch _node;
    private readonly VpnZoneWorkspace _workspace;
    private readonly CancellationTokenSource _stop;
    // Una pregunta pendiente por contacto: repetirla no llena la pantalla de avisos.
    private readonly ConcurrentDictionary<Guid, byte> _answering = new();

    /// <summary>El contacto ha contestado a una invitación enviada desde aquí. Sin respuesta: no se pudo entregar.</summary>
    internal event Action<PeerInfo, string, VpnInvitationAnswer?>? Answered;
    /// <summary>Este equipo ha entrado en la red de un contacto porque se lo tiene permitido, o no ha podido.</summary>
    internal event Action<PeerInfo, string, string?>? JoinedAutomatically;

    internal VpnInvitationHandler(QuicPunch.QuicPunch node, VpnZoneWorkspace workspace, CancellationToken lifetime)
    {
        _node = node;
        _workspace = workspace;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        node.RegisterProtocol(this);
    }

    public Guid ProtocolId => Id;
    public string ProtocolName => "VPN invitation";
    public string Capability => PermissionCatalog.Vpn;
    public bool SupportsMailbox => false;
    // Se pregunta después de leer la invitación, para poder decir a qué red es.
    public bool UsesOwnSessionPermissions => true;
    public bool? IncomingSessionPolicy(PeerInfo peer) => !_node.Permission(peer, PermissionCatalog.Vpn).Denied;
    public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;

    public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
    {
        if (!connection.IsIncomingSession || !_answering.TryAdd(peer.Id, 0)) return;
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            string code;
            using (var reading = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                reading.CancelAfter(TransferTime);
                byte[] head = new byte[5];
                await stream.ReadExactlyAsync(head, reading.Token).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(1));
                if (head[0] != Version || length is <= 0 or > MaxCodeBytes) return;
                byte[] text = new byte[length];
                await stream.ReadExactlyAsync(text, reading.Token).ConfigureAwait(false);
                code = Encoding.ASCII.GetString(text);
            }
            var answer = await DecideAsync(peer, code, () => stream.WriteAsync(new[] { (byte)VpnInvitationAnswer.Asking }, lifetime.Token).AsTask(), lifetime.Token).ConfigureAwait(false);
            await stream.WriteAsync(new[] { (byte)answer }, lifetime.Token).ConfigureAwait(false);
            // La sesión virtual sigue viva hasta que el otro extremo lee la respuesta.
            lifetime.CancelAfter(TransferTime);
            await stream.ReadAsync(new byte[1], lifetime.Token).ConfigureAwait(false);
        }
        finally { _answering.TryRemove(peer.Id, out _); }
    }

    internal async Task<VpnInvitationAnswer> DecideAsync(PeerInfo peer, string code, Func<Task> asking, CancellationToken ct)
    {
        if (!peer.TryGetCertificateHash(out var pin)) return VpnInvitationAnswer.Declined;
        VpnZoneInvitationPreview preview;
        try { preview = _workspace.PreviewInvitation(code, Convert.ToHexString(pin)); }
        catch (InvalidDataException ex)
        {
            QuicPunchLog.Info($"[VPN] Invitation from {peer.Name} ignored: {ex.Message}");
            return VpnInvitationAnswer.Failed;
        }
        if (_workspace.IsMember(preview.Id)) return VpnInvitationAnswer.Joined;

        bool automatic = _node.Allows(peer, PermissionCatalog.Vpn);
        if (!automatic)
        {
            if (_node.Permission(peer, PermissionCatalog.Vpn).Denied) return VpnInvitationAnswer.Declined;
            await asking().ConfigureAwait(false);
            var request = new HandshakeRequest(Guid.NewGuid(), Id, peer.ActiveEndPoint ?? new IPEndPoint(IPAddress.Loopback, 0), peer.Id, pin, peer.ActiveTransport)
            { Capability = PermissionCatalog.Vpn, Detail = $"Unirte a «{preview.Name}» ({preview.Subnet}). Tu IP sería {preview.Address}." };
            var decision = await _node.Manager.WaitForDecisionAsync(request, QuicPunch.QuicPunch.SessionConsentTimeout, true, ct).ConfigureAwait(false);
            if (!decision.Accepted || _node.Permission(peer, PermissionCatalog.Vpn).Denied) return VpnInvitationAnswer.Declined;
        }
        try
        {
            _workspace.Execute(new VpnZoneCommand("join", Guid.Empty, 0, null, 0, null, null, null, code, true, 0));
            QuicPunchLog.Info($"[VPN] Joined {preview.Name} from {peer.Name}{(automatic ? " automatically" : "")}.");
            if (automatic) JoinedAutomatically?.Invoke(peer, preview.Name, null);
            return VpnInvitationAnswer.Joined;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // El motivo puede describir las redes de este equipo: se queda aquí.
            QuicPunchLog.Info($"[VPN] Could not join {preview.Name}: {ex.Message}");
            JoinedAutomatically?.Invoke(peer, preview.Name, ex.Message);
            return VpnInvitationAnswer.Failed;
        }
    }

    /// <summary>Envía la invitación si el contacto está conectado. No espera su respuesta.</summary>
    internal bool Offer(string identity, string zone, string code)
    {
        var id = new Guid(System.IO.Hashing.XxHash128.Hash(Convert.FromHexString(identity)));
        if (!_node.TryGetPeerMultiplexer(id, out var mux) || mux is not { IsDisposed: false } || !_node.IsTrustedPeer(mux.Peer)) return false;
        _ = SendAsync(mux, zone, code);
        return true;
    }

    private async Task SendAsync(QuicPeerMultiplexer mux, string zone, string code)
    {
        VpnInvitationAnswer? answer = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TransferTime);
            await using var session = await mux.OpenVirtualSessionAsync(Id, timeout.Token).ConfigureAwait(false);
            await using var stream = await session.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, timeout.Token).ConfigureAwait(false);
            byte[] text = Encoding.ASCII.GetBytes(code);
            byte[] head = new byte[5];
            head[0] = Version;
            BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(1), text.Length);
            await stream.WriteAsync(head, timeout.Token).ConfigureAwait(false);
            await stream.WriteAsync(text, timeout.Token).ConfigureAwait(false);
            byte[] reply = new byte[1];
            await stream.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
            if (reply[0] == (byte)VpnInvitationAnswer.Asking)
            {
                timeout.CancelAfter(QuicPunch.QuicPunch.SessionConsentTimeout + TransferTime);
                await stream.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
            }
            stream.CompleteWrites();
            if (reply[0] is >= (byte)VpnInvitationAnswer.Joined and <= (byte)VpnInvitationAnswer.Failed) answer = (VpnInvitationAnswer)reply[0];
        }
        catch (SessionRejectedException)
        {
            // Lo tiene denegado o su versión no conoce esta función. No se distingue, y así tampoco se delata lo primero.
            QuicPunchLog.Info($"[VPN] {mux.Peer.Name} does not take invitations from here.");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or QuicException or ObjectDisposedException or InvalidOperationException)
        { QuicPunchLog.Info($"[VPN] Invitation to {mux.Peer.Name} not delivered: {ex.Message}"); }
        if (!_stop.IsCancellationRequested) Answered?.Invoke(mux.Peer, zone, answer);
    }

    public void Dispose()
    {
        _node.RemoveProtocol(this);
        _stop.Cancel();
        _stop.Dispose();
    }
}
