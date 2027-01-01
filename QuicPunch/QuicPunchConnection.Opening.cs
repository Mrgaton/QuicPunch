// Cómo se abre un camino a través de Internet sin estropearlo: salva inicial, TTL corto y espera antes de contestar.
// Medido con datos móviles reales: doc/discovery/hard-nat-lab.md.
using System.Net;
using System.Net.Sockets;
using QuicPunch.Helpers;

namespace QuicPunch;

internal partial class QuicPunchConnection
{
    /// <summary>Packets that leave together when a path opens. Some carriers cut the uplink of a flow for good when it is
    /// answered after one packet, and not when it is answered after eight.</summary>
    internal const int SalvoSize = 8;

    /// <summary>Hops of the first salvo: past the NAT of this side, carrier included, but short of the router of the peer.
    /// Many routers give a port away when somebody knocks on it before their own device has used it.</summary>
    internal const int SalvoHops = 5;

    /// <summary>How long only the short salvo is out, so that the peer, which may start later, opens its side too.</summary>
    internal static readonly TimeSpan CrossingDelay = TimeSpan.FromMilliseconds(125);

    /// <summary>How long the first answer waits, so that it does not overtake the salvo of the peer.</summary>
    internal static readonly TimeSpan AnswerHold = TimeSpan.FromMilliseconds(50);

    private const int SalvoTargets = 4;

    /// <summary>Whether a path to this address goes through the Internet and through the NATs of both sides.</summary>
    internal static bool CrossesNats(IPEndPoint target)
    {
        var address = EndpointAddressCodec.Normalize(target).Address;
        return address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address) && !Utilities.IsPrivateLanAddress(address);
    }

    /// <summary>Opens the NAT of this side without reaching the other one. False when the system does not allow it.</summary>
    internal static async Task<bool> OpenOwnNatAsync(UdpClient udp, IReadOnlyList<IPEndPoint> targets, byte[] probe, CancellationToken token)
    {
        try
        {
            // También vale para un socket IPv6 que lleva IPv4: esta opción es la de sus paquetes IPv4.
            object usual = udp.Client.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive)!;
            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive, SalvoHops);
            try { foreach (var target in targets) await SendSalvoAsync(udp, target, probe, token).ConfigureAwait(false); }
            finally { udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive, (int)usual); }
            return true;
        }
        catch (SocketException swallowed) { QuicPunchLog.Recovered("UDP hole punch salvo not sent", swallowed); return false; }
    }

    private static async Task SendSalvoAsync(UdpClient udp, IPEndPoint target, byte[] probe, CancellationToken token)
    {
        for (int i = 0; i < SalvoSize; i++) await udp.SendAsync(probe, target, token).ConfigureAwait(false);
    }
}
