using System.Net;
using System.Net.Sockets;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicPunchTests.Fixtures;

internal sealed class NativeBridgePair : IAsyncDisposable
{
    public QuicConnection Client { get; }
    public QuicConnection Server { get; }
    private readonly PqIdentity _serverIdentity;
    private readonly PqIdentity _clientIdentity;
    private NativeBridgePair(QuicConnection client, QuicConnection server, PqIdentity serverIdentity, PqIdentity clientIdentity)
    {
        Client = client;
        Server = server;
        _serverIdentity = serverIdentity;
        _clientIdentity = clientIdentity;
    }

    public static async Task<NativeBridgePair> CreateAsync(CancellationToken token, Func<IPEndPoint, IPEndPoint>? route = null)
    {
        var serverIdentity = PqIdentity.Ephemeral();
        PqIdentity? clientIdentity = null;
        MsQuicBridgeTransport? server = null, client = null;
        try
        {
            clientIdentity = PqIdentity.Ephemeral();
            using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            ushort port = (ushort)((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
            reservation.Dispose();
            server = MsQuicBridgeTransport.Create(serverIdentity, clientIdentity.Pin);
            var target = new IPEndPoint(IPAddress.Loopback, port);
            target = route?.Invoke(target) ?? target;
            client = MsQuicBridgeTransport.Create(clientIdentity, serverIdentity.Pin, target);
            server.Listen(port);
            client.Connect(target, 0);
            await Task.WhenAll(server.WaitConnectedAsync(token), client.WaitConnectedAsync(token));
            return new NativeBridgePair(QuicConnection.FromTransport(client), QuicConnection.FromTransport(server), serverIdentity, clientIdentity);
        }
        catch
        {
            if (client != null) await client.DisposeAsync();
            if (server != null) await server.DisposeAsync();
            clientIdentity?.Dispose();
            serverIdentity.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await Client.DisposeAsync(); await Server.DisposeAsync(); }
        finally { _clientIdentity.Dispose(); _serverIdentity.Dispose(); }
    }
}
