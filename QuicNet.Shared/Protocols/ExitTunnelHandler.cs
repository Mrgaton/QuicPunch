// Salida a Internet a través de un contacto: este lado la presta, solo a quien se haya autorizado.
using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Text;
using QuicNet.Routing;
using QuicPunch;
using QuicConnection = QuicPunch.QuicConnection;

namespace QuicNet.Protocols;

/// <summary>Who may use this device as their exit, and toward what. Nothing is allowed unless it says so.</summary>
public sealed record ExitPolicy
{
    /// <summary>The explicit consent: the contacts that may use this connection. There is no prompt and no default.</summary>
    public required Func<PeerInfo, bool> Allowed { get; init; }

    /// <summary>Also lets them reach this device and its local network. Off by default.</summary>
    public bool AllowLocalNetwork { get; init; }

    public int MaxConnections { get; init; } = 128;
}

/// <summary>
/// Opens TCP connections for an authorized contact. Between both devices they travel inside the encrypted QUIC
/// connection of QuicNet; from here to the destination they are whatever the application sends.
/// </summary>
public sealed class ExitTunnelHandler(ExitPolicy policy) : QuicPunch.QuicPunch.IProtocolHandler
{
    public static readonly Guid Id = new("00000000-0000-0000-0000-00000000000b");

    internal const byte Version = 1, Opened = 0, Refused = 1, Failed = 2;

    private int active;
    private long served;

    public Guid ProtocolId => Id;
    public string ProtocolName => "Internet exit";
    public bool SupportsMailbox => false;
    public bool UsesOwnSessionPermissions => true;

    /// <summary>Connections opened since the start.</summary>
    public long Served => Interlocked.Read(ref served);

    public bool? IncomingSessionPolicy(PeerInfo peer) => policy.Allowed(peer);
    public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;

    public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
    {
        byte[] hello = new byte[1];
        await stream.ReadExactlyAsync(hello, ct).ConfigureAwait(false);
        if (hello[0] != Version || !policy.Allowed(peer)) return;
        await stream.WriteAsync(hello, ct).ConfigureAwait(false);

        // El primer flujo marca la vida de la sesión; cada conexión llega en un flujo más.
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connections = new List<Task>();
        var accepting = AcceptAsync();
        try
        {
            while (await stream.ReadAsync(hello, session.Token).ConfigureAwait(false) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or System.Net.Quic.QuicException) { }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            await accepting.ConfigureAwait(false);
            await Task.WhenAll(connections).ConfigureAwait(false);
        }

        async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var next = await connection.AcceptInboundStreamAsync(session.Token).ConfigureAwait(false);
                    connections.RemoveAll(task => task.IsCompleted);
                    connections.Add(ServeAsync(next, peer, session.Token));
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
                                        or System.Threading.Channels.ChannelClosedException or System.Net.Quic.QuicException) { }
        }
    }

    private async Task ServeAsync(QuicStream stream, PeerInfo peer, CancellationToken ct)
    {
        await using var owned = stream;
        bool counted = false;
        try
        {
            string host;
            int port;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(30));
                byte[] head = new byte[1];
                await stream.ReadExactlyAsync(head, limit.Token).ConfigureAwait(false);
                byte[] body = new byte[head[0] + 2];
                await stream.ReadExactlyAsync(body, limit.Token).ConfigureAwait(false);
                host = Encoding.UTF8.GetString(body, 0, head[0]);
                port = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(head[0]));
            }

            counted = true;
            // Se vuelve a preguntar en cada conexión: retirar el permiso corta las siguientes.
            if (Interlocked.Increment(ref active) > policy.MaxConnections || !policy.Allowed(peer) || port == 0 || host.Length == 0 ||
                !policy.AllowLocalNetwork && RouteProfile.IsThisDevice(host))
            {
                await stream.WriteAsync(new[] { Refused }, ct).ConfigureAwait(false);
                return;
            }

            TunnelConnection remote;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                remote = await CreateOutput().ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                await stream.WriteAsync(new[] { ex is TunnelRefusedException or DirectTrafficBlockedException ? Refused : Failed }, ct).ConfigureAwait(false);
                return;
            }

            await using (remote)
            {
                await stream.WriteAsync(new[] { Opened }, ct).ConfigureAwait(false);
                Interlocked.Increment(ref served);
                using var broken = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await Task.WhenAll(
                    PumpAsync(stream, remote.Stream, remote.CompleteWrites),
                    PumpAsync(remote.Stream, stream, stream.CompleteWrites)).ConfigureAwait(false);

                async Task PumpAsync(Stream from, Stream to, Action finished)
                {
                    try
                    {
                        await from.CopyToAsync(to, broken.Token).ConfigureAwait(false);
                        finished();
                    }
                    catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException
                                                or ObjectDisposedException or InvalidOperationException or System.Net.Quic.QuicException)
                    {
                        await broken.CancelAsync().ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException
                                    or ObjectDisposedException or System.Net.Quic.QuicException) { }
        finally
        {
            if (counted) Interlocked.Decrement(ref active);
        }
    }

    // La salida respeta el modo solo Tor del equipo y, salvo permiso, no llega a él ni a su red local.
    private DirectTunnel CreateOutput()
    {
        var local = policy.AllowLocalNetwork ? [] : LocalNetworks();
        return new DirectTunnel
        {
            Allowed = static () => SecureNetwork.DirectDatagramsAllowed,
            Opened = static socket => SecureNetwork.GuardDirect(socket, static item => item.Dispose()),
            Destination = policy.AllowLocalNetwork ? null : address => DirectTunnel.IsInternet(address) && !local.Any(network => network.Contains(address))
        };
    }

    // Las redes de las tarjetas propias, también las que usan direcciones públicas, como muchas IPv6 de casa.
    private static List<System.Net.IPNetwork> LocalNetworks()
    {
        var networks = new List<System.Net.IPNetwork>();
        foreach (var card in NetworkInterface.GetAllNetworkInterfaces())
            foreach (var unicast in card.GetIPProperties().UnicastAddresses)
            {
                var address = unicast.Address;
                int length = unicast.PrefixLength;
                if (length <= 0 || length > address.GetAddressBytes().Length * 8) continue;
                byte[] bytes = address.GetAddressBytes();
                for (int bit = length; bit < bytes.Length * 8; bit++) bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
                networks.Add(new System.Net.IPNetwork(new System.Net.IPAddress(bytes), length));
            }
        return networks;
    }
}
