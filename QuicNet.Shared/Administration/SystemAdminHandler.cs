// Administración de este equipo para los contactos que tengan el permiso. Cada petición usa su propia sesión y se comprueba
// en el momento: un pase caducado o un permiso retirado valen desde la siguiente.
using QuicPunch;
using QuicPunch.Multiplexer;
using QuicPunch.Permissions;
using QuicConnection = QuicPunch.QuicConnection;
using QuicStreamType = QuicPunch.QuicStreamType;

namespace QuicNet.Administration;

internal sealed class SystemAdminHandler : QuicPunch.QuicPunch.IProtocolHandler, IDisposable
{
    internal static readonly Guid Id = new("00000000-0000-0000-0000-00000000000e");
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15), ViewTimeout = TimeSpan.FromSeconds(25), ManageTimeout = TimeSpan.FromSeconds(110);

    private readonly QuicPunch.QuicPunch _node;
    private readonly SystemInspector _inspector;
    private readonly Func<SystemRequest, CancellationToken, Task<SystemReply?>> _helper;
    private readonly SemaphoreSlim _slots = new(4, 4), _changes = new(1, 1);

    /// <summary>Un contacto ha cambiado algo en este equipo, o lo ha intentado.</summary>
    internal event Action<PeerInfo, SystemRequest, SystemReply>? Changed;

    internal SystemAdminHandler(QuicPunch.QuicPunch node, SystemInspector? inspector = null, Func<SystemRequest, CancellationToken, Task<SystemReply?>>? helper = null)
    {
        _node = node;
        _inspector = inspector ?? new();
        _helper = helper ?? SystemHelper.RequestAsync;
        node.RegisterProtocol(this);
    }

    public Guid ProtocolId => Id;
    public string ProtocolName => "System administration";
    public bool SupportsMailbox => false;
    // La sesión solo transporta la petición; cada operación mira su propio permiso.
    public bool UsesOwnSessionPermissions => true;
    public bool? IncomingSessionPolicy(PeerInfo peer) => _node.IsTrustedPeer(peer);
    public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;

    public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
    {
        SystemRequest request;
        using (var reading = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            reading.CancelAfter(ReadTimeout);
            request = await SystemWire.ReadRequestAsync(stream, reading.Token).ConfigureAwait(false);
        }
        var reply = await AnswerAsync(peer, request, ct).ConfigureAwait(false);
        await stream.WriteAsync(SystemWire.Encode(reply), ct).ConfigureAwait(false);
        // La sesión virtual sigue viva hasta que el otro extremo lee la respuesta.
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        closing.CancelAfter(ReadTimeout);
        await stream.ReadAsync(new byte[1], closing.Token).ConfigureAwait(false);
    }

    internal async Task<SystemReply> AnswerAsync(PeerInfo peer, SystemRequest request, CancellationToken ct)
    {
        if (!SystemOperation.TryGetCapability(request.Operation, out string? capability))
            return new(SystemReply.Unsupported, "Este equipo no conoce esa operación.");
        if (!_node.IsTrustedPeer(peer)) return new(SystemReply.Denied);
        string? service = null;
        if (SystemOperation.NeedsService(request.Operation) && (service = SystemWire.NormalizeService(request.Target)) == null)
            return new(SystemReply.Failed, "Escribe el nombre completo de un servicio.");
        // Nada de lo que llega se usa ni se apunta sin pasar por aquí.
        request = new(request.Operation, service, request.Count);

        bool manage = capability == PermissionCatalog.SystemManage;
        SystemReply reply;
        if (capability != null && Effect(peer, capability) is var effect && effect != "allow")
            reply = new(effect == "code" ? SystemReply.Code : SystemReply.Denied);
        else if (!await _slots.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
            return new(SystemReply.Failed, "El equipo está atendiendo otras peticiones. Inténtalo en un momento.");
        else
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(manage ? ManageTimeout : ViewTimeout);
            try { reply = await ExecuteAsync(peer, request, manage, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { reply = new(SystemReply.Failed, "El equipo ha tardado demasiado en contestar."); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException)
            { reply = new(SystemReply.Failed, ex.Message); }
            finally { _slots.Release(); }
        }
        if (capability != null) QuicPunchLog.Info($"[ADMIN] {Describe(peer)}: {request.Operation} {service} → {reply.Result}");
        if (manage) try { Changed?.Invoke(peer, request, reply); } catch (Exception ex) { QuicPunchLog.Recovered("Administration notice failed", ex); }
        return reply;
    }

    private async Task<SystemReply> ExecuteAsync(PeerInfo peer, SystemRequest request, bool manage, CancellationToken token)
    {
        if (manage)
        {
            // De uno en uno: parar e iniciar a la vez el mismo servicio dejaría un resultado al azar.
            await _changes.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return Effect(peer, PermissionCatalog.SystemManage) != "allow" ? new(SystemReply.Denied)
                    : await _helper(request, token).ConfigureAwait(false) ??
                        new(SystemReply.Unsupported, "Este equipo no tiene instalada la administración de servicios.");
            }
            finally { _changes.Release(); }
        }
        switch (request.Operation)
        {
            case SystemOperation.Access:
                SystemReply? helper = null;
                // Un ayudante estropeado no impide consultar lo demás.
                try { helper = await _helper(request, token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidDataException) { QuicPunchLog.Info("[ADMIN] The privileged helper failed: " + ex.Message); }
                string[] watch = _inspector.HasServices ? [SystemOperation.Services, SystemOperation.Service, SystemOperation.Logs] : [];
                return new(SystemReply.Ok) { Access = new(Effect(peer, PermissionCatalog.SystemView), Effect(peer, PermissionCatalog.SystemManage),
                    [SystemOperation.Status, .. watch, .. helper?.Access?.Operations ?? []], helper?.Access?.Services ?? []) };
            case SystemOperation.Status: return new(SystemReply.Ok) { Status = SystemInspector.Status(_node.GetHealth()) };
        }
        if (!_inspector.HasServices) return new(SystemReply.Unsupported, "Este equipo no usa systemd.");
        if (request.Operation == SystemOperation.Services) return new(SystemReply.Ok) { Services = await _inspector.ServicesAsync(token).ConfigureAwait(false) };
        if (await _inspector.ServiceAsync(request.Target!, token).ConfigureAwait(false) is not { } found)
            return new(SystemReply.Failed, $"{request.Target} no existe en ese equipo.");
        return request.Operation == SystemOperation.Service ? new(SystemReply.Ok) { Services = [found] }
            : new(SystemReply.Ok) { Lines = await _inspector.LogsAsync(request.Target!, request.Count, token).ConfigureAwait(false) };
    }

    private string Effect(PeerInfo peer, string capability)
    {
        if (_node.Allows(peer, capability)) return "allow";
        return peer.TryGetCertificateHash(out var pin) && _node.PeerStore?.NeedsCode(pin, capability) == true ? "code" : "deny";
    }

    private static string Describe(PeerInfo peer) =>
        new string((peer.Name ?? "?").Where(c => !char.IsControl(c)).Take(64).ToArray()) +
        (peer.TryGetCertificateHash(out var pin) ? $" ({Convert.ToHexString(pin)[..12]})" : "");

    /// <summary>Pide una operación a un contacto conectado. Nulo si su versión no tiene administración.</summary>
    internal async Task<SystemReply?> SendAsync(Guid peerId, SystemRequest request, CancellationToken ct)
    {
        if (!_node.TryGetPeerMultiplexer(peerId, out var mux) || mux is null or { IsDisposed: true } || !_node.IsTrustedPeer(mux.Peer))
            throw new InvalidOperationException("El contacto no está conectado.");
        if (mux.GetRemoteProtocolAvailability(Id) == false) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ManageTimeout + TimeSpan.FromSeconds(10));
        ct = timeout.Token;
        try
        {
            await using var session = await mux.OpenVirtualSessionAsync(Id, ct).ConfigureAwait(false);
            await using var stream = await session.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct).ConfigureAwait(false);
            await stream.WriteAsync(SystemWire.Encode(request), ct).ConfigureAwait(false);
            var reply = await SystemWire.ReadReplyAsync(stream, ct).ConfigureAwait(false);
            stream.CompleteWrites();
            return reply;
        }
        catch (SessionRejectedException)
        {
            await mux.RefreshRemoteProtocolAvailabilityAsync(Id).ConfigureAwait(false);
            return null;
        }
    }

    public void Dispose() => _node.RemoveProtocol(this);
}
