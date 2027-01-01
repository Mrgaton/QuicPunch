// Un extremo del laboratorio. Puede salir por WARP o por una interfaz de red del equipo.
using System.Collections.Concurrent;
using System.Net;

namespace QuicPunch.NatLab;

internal delegate void Received(int localPort, IPEndPoint source, ReadOnlySpan<byte> data);

internal abstract class LabNode(string name) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<IPEndPoint>> queries = new();
    private long sent;

    internal string Name => name;
    internal long Sent => Interlocked.Read(ref sent);
    internal Received? OnData { get; set; }

    /// <summary>"a" and "b" are the WARP identities, "a@wlan0" chooses how the tunnel leaves; anything else is the name of a network interface.</summary>
    internal static async Task<LabNode> OpenAsync(string name) =>
        name.Split('@')[0] is "a" or "b" ? await WarpNode.OpenWarpAsync(name) : new InterfaceNode(name);

    internal abstract ValueTask SendAsync(int localPort, IPEndPoint target, ReadOnlyMemory<byte> data);

    protected void Count() => Interlocked.Increment(ref sent);

    /// <summary>Public address of a source port towards one server, or null when nobody answers.</summary>
    internal async Task<IPEndPoint?> MapAsync(int localPort, IPEndPoint server, int timeout = 1200)
    {
        byte[] request = Stun.Request(out ulong id);
        var answer = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        queries[id] = answer;
        try
        {
            await SendAsync(localPort, server, request);
            return await answer.Task.WaitAsync(TimeSpan.FromMilliseconds(timeout));
        }
        catch (TimeoutException) { return null; }
        finally { queries.TryRemove(id, out _); }
    }

    protected void Deliver(int port, IPEndPoint source, ReadOnlySpan<byte> data)
    {
        if (Stun.TryRead(data, out ulong id, out var mapped))
        {
            if (queries.TryGetValue(id, out var waiting)) waiting.TrySetResult(mapped);
            return;
        }
        OnData?.Invoke(port, source, data);
    }

    public abstract ValueTask DisposeAsync();
}
