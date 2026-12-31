// El equipo que quiere entrar pregunta por su acceso y entrega el código de dos pasos por la conexión ya
// autenticada. Quien comprueba el código y concede el pase es siempre el equipo protegido.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Quic;
using System.Text;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Multiplexer;
using QuicPunch.Permissions;
using QuicConnection = QuicPunch.QuicConnection;
using QuicStreamType = QuicPunch.QuicStreamType;

namespace QuicNet.Protocols;

/// <summary>«Require» pregunta si un permiso concreto pide código; su nombre viaja en el sitio del código. Una versión
/// anterior lo trata como «Status» y contesta por el conjunto.</summary>
internal enum AdminAccessAction : byte { Status = 1, Unlock = 2, Lock = 3, Require = 4 }

/// <summary>Qué es este equipo para el contacto: nada especial, administrador sin código o alguien a quien se le pide un código.</summary>
internal enum AdminAccessLevel : byte { None = 0, Administrator = 1, Protected = 2 }

internal sealed record AdminAccessReply(AdminAccessLevel Level, AdminUnlockResult? Result, int ActiveSeconds,
    int RetrySeconds, int AttemptsLeft, int DurationMinutes, bool UsedRecoveryCode);

internal sealed class AdminAccessHandler : QuicPunch.QuicPunch.IProtocolHandler, IDisposable
{
    internal static readonly Guid Id = new("00000000-0000-0000-0000-00000000000c");
    private const byte Version = 1, NoResult = 255;
    private const int MaxCodeBytes = 16, ReplyBytes = 17;
    private static readonly TimeSpan DisconnectGrace = TimeSpan.FromMinutes(2);

    private readonly QuicPunch.QuicPunch _node;
    // Contactos con pase abierto y la última vez que se les vio conectados.
    private readonly ConcurrentDictionary<string, (byte[] Pin, Guid Peer, long Seen)> _open = new(StringComparer.Ordinal);
    private readonly Timer _watch;

    /// <summary>Se ha abierto un pase o se ha bloqueado por intentos fallidos.</summary>
    internal event Action<PeerInfo, AdminUnlock, int>? Attempted;

    internal AdminAccessHandler(QuicPunch.QuicPunch node)
    {
        _node = node;
        _watch = new Timer(_ => CloseAbandoned(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    public Guid ProtocolId => Id;
    public string ProtocolName => "Admin verification";
    public bool SupportsMailbox => false;
    public bool UsesOwnSessionPermissions => true;
    public bool? IncomingSessionPolicy(PeerInfo peer) => _node.IsTrustedPeer(peer);
    public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;

    public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        ct = timeout.Token;
        byte[] head = new byte[3];
        await stream.ReadExactlyAsync(head, ct).ConfigureAwait(false);
        if (head[0] != Version || head[2] > MaxCodeBytes) return;
        byte[] code = new byte[head[2]];
        await stream.ReadExactlyAsync(code, ct).ConfigureAwait(false);
        if (!_node.IsTrustedPeer(peer) || !peer.TryGetCertificateHash(out var pin)) return;
        var reply = Answer(peer, pin, (AdminAccessAction)head[1], Encoding.ASCII.GetString(code));
        await stream.WriteAsync(Encode(reply), ct).ConfigureAwait(false);
        // La sesión virtual sigue viva hasta que el otro extremo lee la respuesta.
        await stream.ReadAsync(head.AsMemory(0, 1), ct).ConfigureAwait(false);
    }

    internal AdminAccessReply Answer(PeerInfo peer, byte[] pin, AdminAccessAction action, string code)
    {
        if (_node.PeerStore is not { } store || !store.TryGet(pin, out var saved) || saved is not { Trusted: true } ||
            !saved.CertHash.AsSpan().SequenceEqual(pin))
            return new(AdminAccessLevel.None, null, 0, 0, 0, 0, false);
        // Con el pase abierto o cerrado, lo que importa es si algo de lo que puede usar pide código.
        bool needsCode = action == AdminAccessAction.Require ? store.NeedsCode(pin, code) : store.NeedsCode(pin);
        if (!needsCode)
            return new(store.Permissions.State.Contact(PermissionPolicy.Key(pin)).Profile == PermissionProfile.AdministratorId
                ? AdminAccessLevel.Administrator : AdminAccessLevel.None, null, 0, 0, 0, 0, false);

        AdminUnlock? unlock = null;
        if (action == AdminAccessAction.Unlock)
        {
            unlock = store.Verification.Unlock(pin, code);
            if (unlock.Ok) _open[Convert.ToHexString(pin)] = (pin.ToArray(), peer.Id, Environment.TickCount64);
        }
        else if (action == AdminAccessAction.Lock) store.Verification.Lock(pin);

        var status = store.Verification.Status(pin);
        if (unlock is { Result: AdminUnlockResult.Unlocked or AdminUnlockResult.Locked })
            Attempted?.Invoke(peer, unlock, status.DurationMinutes);
        return new(AdminAccessLevel.Protected, unlock?.Result, (int)Math.Ceiling(status.ActiveFor.TotalSeconds),
            (int)Math.Ceiling(status.LockedFor.TotalSeconds), unlock?.AttemptsLeft ?? 0, status.DurationMinutes,
            unlock?.UsedRecoveryCode == true);
    }

    /// <summary>Consulta o abre nuestro acceso con código en el equipo de un contacto.</summary>
    internal async Task<AdminAccessReply?> SendAsync(Guid peerId, AdminAccessAction action, string code, CancellationToken ct)
    {
        if (!_node.TryGetPeerMultiplexer(peerId, out var mux) || mux is null or { IsDisposed: true } ||
            !_node.IsTrustedPeer(mux.Peer))
            throw new InvalidOperationException("El contacto no está conectado.");
        if (mux.GetRemoteProtocolAvailability(Id) == false) return null;
        byte[] text = Encoding.ASCII.GetBytes(code);
        if (text.Length > MaxCodeBytes) throw new ArgumentException("El código es demasiado largo.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        ct = timeout.Token;
        try
        {
            await using var session = await mux.OpenVirtualSessionAsync(Id, ct).ConfigureAwait(false);
            await using var stream = await session.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct).ConfigureAwait(false);
            await stream.WriteAsync(new byte[] { Version, (byte)action, (byte)text.Length }.Concat(text).ToArray(), ct).ConfigureAwait(false);
            byte[] reply = new byte[ReplyBytes];
            await stream.ReadExactlyAsync(reply, ct).ConfigureAwait(false);
            stream.CompleteWrites();
            return Decode(reply);
        }
        catch (SessionRejectedException)
        {
            // Una versión sin esta función rechaza el protocolo.
            await mux.RefreshRemoteProtocolAvailabilityAsync(Id).ConfigureAwait(false);
            return null;
        }
    }

    internal static byte[] Encode(AdminAccessReply reply)
    {
        byte[] data = new byte[ReplyBytes];
        data[0] = Version;
        data[1] = (byte)reply.Level;
        data[2] = reply.Result is { } result ? (byte)result : NoResult;
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(3), reply.ActiveSeconds);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(7), reply.RetrySeconds);
        data[11] = (byte)Math.Clamp(reply.AttemptsLeft, 0, 255);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(12), reply.DurationMinutes);
        data[16] = reply.UsedRecoveryCode ? (byte)1 : (byte)0;
        return data;
    }

    internal static AdminAccessReply Decode(byte[] data)
    {
        if (data.Length != ReplyBytes || data[0] != Version || data[1] > (byte)AdminAccessLevel.Protected ||
            data[2] != NoResult && data[2] > (byte)AdminUnlockResult.NotConfigured)
            throw new InvalidDataException("Invalid admin verification reply.");
        return new((AdminAccessLevel)data[1], data[2] == NoResult ? null : (AdminUnlockResult)data[2],
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(3)), BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(7)),
            data[11], BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(12)), data[16] == 1);
    }

    // Un pase abandonado se cierra: quien lo abrió ya no está al otro lado.
    private void CloseAbandoned()
    {
        foreach (var (key, grant) in _open)
        {
            try
            {
                if (_node.PeerStore is not { } store || !store.Verification.HasPass(grant.Pin)) _open.TryRemove(key, out _);
                else if (_node.IsPeerMultiplexerActiveOrConnecting(grant.Peer))
                    _open[key] = grant with { Seen = Environment.TickCount64 };
                else if (Environment.TickCount64 - grant.Seen >= (long)DisconnectGrace.TotalMilliseconds)
                {
                    _open.TryRemove(key, out _);
                    store.Verification.Lock(grant.Pin);
                }
            }
            catch (Exception ex) { QuicPunchLog.Info("[2FA] Could not review an open pass: " + ex.Message); }
        }
    }

    public void Dispose()
    {
        _watch.Dispose();
        _node.RemoveProtocol(this);
    }
}
