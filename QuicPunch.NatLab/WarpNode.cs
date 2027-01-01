// Un extremo del laboratorio: un túnel IP de WARP con su identidad, donde cada «socket» es solo un puerto de origen.
using System.Net;
using QuicNet.Warp;

namespace QuicPunch.NatLab;

internal sealed class WarpNode : LabNode
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuicNet", "warp");

    private readonly WarpClient client;
    private readonly IPAddress inside;
    private Http2Tunnel tunnel = null!;

    private readonly InterfaceRelay? relay;

    private WarpNode(string name, WarpAccount account, string? device) : base(name)
    {
        if (device != null) relay = new InterfaceRelay(new IPEndPoint(account.Endpoints.Select(IPAddress.Parse).First(a => a.GetAddressBytes().Length == 4), 443), device);
        client = new WarpClient(account, new WarpOptions { TunnelEndpoints = relay == null ? null : [relay.Local] });
        inside = account.Addresses.Select(IPAddress.Parse).FirstOrDefault(a => a.GetAddressBytes().Length == 4) ?? IPAddress.Parse("172.16.0.2");
    }

    internal Action<ReadOnlySpan<byte>>? OnIcmp { get; set; }
    internal IPAddress Inside => inside;

    /// <summary>A packet with its own TTL, to die on the way.</summary>
    internal byte[] Build(int localPort, IPEndPoint target, ReadOnlySpan<byte> data, byte ttl)
    {
        byte[] packet = IpPackets.BuildUdp(new IPEndPoint(inside, localPort), target, data);
        packet[8] = ttl;
        packet[10] = packet[11] = 0;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), IpPackets.Checksum(packet.AsSpan(0, 20)));
        return packet;
    }

    internal ValueTask SendRawAsync(byte[] packet)
    {
        Count();
        return tunnel.SendAsync(packet, CancellationToken.None);
    }

    /// <summary>Opens the saved identity. With <paramref name="register"/>, creates it first, which accepts Cloudflare's terms.</summary>
    internal static async Task<WarpNode> OpenWarpAsync(string name, bool register = false)
    {
        // "a@wlp8s0": la identidad a, con su túnel por esa interfaz.
        string? device = name.Contains('@') ? name[(name.IndexOf('@') + 1)..] : null;
        name = name.Split('@')[0];
        string path = Path.Combine(Folder, $"lab-{name}.json");
        if (!File.Exists(path))
        {
            if (!register) throw new InvalidOperationException($"No identity '{name}'. Run: natlab register");
            using var http = new HttpClient();
            var created = await WarpRegistration.RegisterAsync(http, acceptTermsOfService: true);
            Directory.CreateDirectory(Folder);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var writer = new StreamWriter(path, options);
            await writer.WriteAsync(created.ToJson());
        }
        var node = new WarpNode(name, WarpAccount.FromJson(await File.ReadAllTextAsync(path)), device);
        node.tunnel = await node.client.OpenIpAsync(node.Receive, CancellationToken.None);
        return node;
    }

    internal override ValueTask SendAsync(int localPort, IPEndPoint target, ReadOnlyMemory<byte> data)
    {
        Count();
        return tunnel.SendAsync(IpPackets.BuildUdp(new IPEndPoint(inside, localPort), target, data.Span), CancellationToken.None);
    }

    private void Receive(ReadOnlySpan<byte> packet)
    {
        if (packet.Length >= 28 && packet[0] >> 4 == 4 && packet[9] == 1) { OnIcmp?.Invoke(packet); return; }
        if (!IpPackets.TryReadUdp(packet, out var source, out int port, out var data)) return;
        Deliver(port, source, data);
    }

    public override async ValueTask DisposeAsync()
    {
        await tunnel.DisposeAsync();
        await client.DisposeAsync();
        relay?.Dispose();
    }
}
