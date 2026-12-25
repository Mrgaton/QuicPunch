// El contrato de un túnel: por dónde salen las conexiones de una aplicación. Cada transporte lo implementa.
using System.Net;

namespace QuicNet.Routing;

/// <summary>A way out to the Internet. An application is bound to one by its <see cref="RouteProfile"/>.</summary>
public interface IAppTunnel
{
    string Name { get; }

    /// <summary>Whether what travels between this device and the exit is encrypted, whatever the application sends.</summary>
    bool EncryptsTransport { get; }

    /// <summary>Opens a TCP connection from the exit. Host names are resolved there whenever the tunnel can.</summary>
    ValueTask<TunnelConnection> ConnectAsync(string host, int port, CancellationToken token);

    /// <summary>A UDP socket at the exit, or null when the tunnel only carries TCP.</summary>
    ValueTask<ITunnelDatagrams?> OpenDatagramsAsync(CancellationToken token) => default;
}

public readonly record struct TunnelDatagram(ReadOnlyMemory<byte> Data, IPEndPoint Source);

public interface ITunnelDatagrams : IAsyncDisposable
{
    ValueTask SendAsync(ReadOnlyMemory<byte> data, IPEndPoint destination, CancellationToken token);
    ValueTask<TunnelDatagram> ReceiveAsync(CancellationToken token);
}

/// <summary>A tunnel that carries whole IP packets, for adapters that capture below the sockets.</summary>
public interface IPacketTunnel
{
    /// <summary>The addresses the captured interface must use: the tunnel only accepts packets from them.</summary>
    IReadOnlyList<IPAddress> Addresses { get; }

    int Mtu { get; }

    /// <summary>Opens the link. <paramref name="receive"/> gets every packet that arrives and must not keep it.</summary>
    Task<IPacketLink> OpenAsync(Action<ReadOnlyMemory<byte>> receive, CancellationToken token);
}

public interface IPacketLink : IAsyncDisposable
{
    bool IsOpen { get; }
    ValueTask SendAsync(ReadOnlyMemory<byte> packet, CancellationToken token);
}

/// <summary>One open connection through a tunnel.</summary>
public sealed class TunnelConnection(Stream stream, Action completeWrites, IAsyncDisposable? owner = null) : IAsyncDisposable
{
    public Stream Stream { get; } = stream;

    /// <summary>Tells the far end that nothing else will be sent, keeping the other direction open.</summary>
    public void CompleteWrites() => completeWrites();

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync().ConfigureAwait(false);
        if (owner != null) await owner.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>The exit, or the policy, refused the destination. It is not a network failure.</summary>
public sealed class TunnelRefusedException(string message) : IOException(message);
