// Búsqueda del router UPnP: M-SEARCH SSDP y, si calla, la descripción en las direcciones habituales de la puerta de enlace.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using QuicPunch.Discovery.PortMapping;

namespace QuicPunch.Discovery;

public sealed partial class UpnpPortMapper
{
    private const string SsdpMulticastAddress = "239.255.255.250";
    private const int SsdpPort = 1900;

    private static readonly string[] SearchTargets =
    {
        "urn:schemas-upnp-org:service:WANIPConnection:1",
        "urn:schemas-upnp-org:service:WANIPConnection:2",
        "urn:schemas-upnp-org:service:WANPPPConnection:1",
        "urn:schemas-upnp-org:device:InternetGatewayDevice:1"
    };

    // A local firewall that drops what it did not ask for (ufw by default) also drops the answers to a multicast
    // search: they come back from the router's own address and a random port. An outgoing HTTP request does get
    // through, and many routers publish their description at a fixed port and path.
    private static readonly (int Port, string Path)[] UsualDescriptions =
    [
        (52869, "/gatedesc.xml"), // Realtek SDK: ZTE and many ISP routers
        (49152, "/gatedesc.xml"), // libupnp / linux-igd
        (49153, "/gatedesc.xml"),
        (5000, "/rootDesc.xml"),  // miniupnpd
        (1900, "/igd.xml"),       // TP-Link
        (49000, "/igddesc.xml")   // FRITZ!Box
    ];

    private sealed record IgdService(IPAddress Gateway, Uri ControlUrl, string ServiceType, string Location);

    // Replaced by the tests, which must not depend on the network of the machine.
    internal IPEndPoint SearchEndpoint { get; set; } = new(IPAddress.Parse(SsdpMulticastAddress), SsdpPort);
    internal Func<(IPAddress Gateway, Uri Location)[]> GatewayDescriptions { get; set; } = UsualGatewayDescriptions;

    private static (IPAddress Gateway, Uri Location)[] UsualGatewayDescriptions()
    {
        // Only a gateway of the local network: never guess addresses on a public one.
        if (NatPmpPortMapper.GetDefaultGateway() is not { } gateway || !SimpleStunClient.IsBogonOrLocalhost(gateway)) return [];
        return [.. UsualDescriptions.Select(known => (gateway, new Uri($"http://{gateway}:{known.Port}{known.Path}")))];
    }

    /// <summary>
    /// Searches for an active UPnP IGD router on the local network.
    /// </summary>
    public async Task<bool> DiscoverAsync(CancellationToken ct = default)
    {
        if (IsAvailable)
            return true;

        LastError = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2.5));

        List<Task<IgdService?>> searches = [SearchSsdpAsync(timeout.Token), ProbeGatewayAsync(timeout.Token)];
        IgdService? found = await FirstFoundAsync(searches).ConfigureAwait(false);
        timeout.Cancel();
        await Task.WhenAll(searches).ConfigureAwait(false);

        if (found != null)
        {
            Adopt(found);
            QuicPunchLog.Info($"[UPnP] Discovered IGD at {found.Location} (Gateway: {GatewayAddress}, Local: {LocalAddress})");
            return true;
        }

        LastError ??= "No UPnP IGD responded to SSDP discovery on the active network.";
        return false;
    }

    // The searches never fail: each one answers null when it finds nothing.
    private static async Task<IgdService?> FirstFoundAsync(List<Task<IgdService?>> searches)
    {
        List<Task<IgdService?>> pending = [.. searches];
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            if (await done.ConfigureAwait(false) is { } found) return found;
        }
        return null;
    }

    private async Task<IgdService?> SearchSsdpAsync(CancellationToken ct)
    {
        try
        {
            using var udp = SecureNetwork.OpenUdp(AddressFamily.InterNetwork);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

            // Send SSDP M-SEARCH for each target
            foreach (var st in SearchTargets)
            {
                string searchMessage =
                    "M-SEARCH * HTTP/1.1\r\n" +
                    $"HOST: {SsdpMulticastAddress}:{SsdpPort}\r\n" +
                    $"ST: {st}\r\n" +
                    "MAN: \"ssdp:discover\"\r\n" +
                    "MX: 2\r\n\r\n";

                byte[] searchBytes = Encoding.ASCII.GetBytes(searchMessage);
                await udp.SendAsync(searchBytes, SearchEndpoint, ct).ConfigureAwait(false);
            }

            // Listen for unicast responses from the router
            while (!ct.IsCancellationRequested)
            {
                var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                string? location = ParseHeader(Encoding.ASCII.GetString(result.Buffer), "LOCATION");
                if (!Uri.TryCreate(location, UriKind.Absolute, out var uri))
                    continue;

                if (await ReadDescriptionAsync(uri, result.RemoteEndPoint.Address, quiet: false, ct).ConfigureAwait(false) is { } found)
                    return found;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            QuicPunchLog.Info($"[UPnP] Discovery notice: {ex.Message}");
        }

        return null;
    }

    private async Task<IgdService?> ProbeGatewayAsync(CancellationToken ct)
    {
        try
        {
            // A router that can be heard answers the search well within this.
            await Task.Delay(500, ct).ConfigureAwait(false);
            List<Task<IgdService?>> probes = [.. GatewayDescriptions()
                .Select(known => ReadDescriptionAsync(known.Location, known.Gateway, quiet: true, ct))];
            return await FirstFoundAsync(probes).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            QuicPunchLog.Info($"[UPnP] Discovery notice: {ex.Message}");
        }

        return null;
    }

    private static bool IsGatewayUri(Uri uri, IPAddress gateway) =>
        uri.Scheme is "http" or "https" && IPAddress.TryParse(uri.IdnHost, out var address) &&
        address.Equals(gateway);

    /// <summary>
    /// Downloads and parses the IGD device XML description to extract the control URL and service type.
    /// </summary>
    internal async Task<bool> TryParseDeviceDescriptionAsync(string locationUrl, IPAddress gatewayIp, CancellationToken ct)
    {
        if (!Uri.TryCreate(locationUrl, UriKind.Absolute, out var location) ||
            await ReadDescriptionAsync(location, gatewayIp, quiet: false, ct).ConfigureAwait(false) is not { } found)
            return false;
        ServiceType = found.ServiceType;
        ControlUrl = found.ControlUrl;
        return true;
    }

    private async Task<IgdService?> ReadDescriptionAsync(Uri location, IPAddress gateway, bool quiet, CancellationToken ct)
    {
        try
        {
            if (!IsGatewayUri(location, gateway)) return null;
            string xml = await _http.GetStringAsync(location, ct).ConfigureAwait(false);

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };

            using var reader = XmlReader.Create(new StringReader(xml), settings);
            var doc = new XmlDocument { XmlResolver = null };
            doc.Load(reader);

            var nsmgr = new XmlNamespaceManager(doc.NameTable);
            nsmgr.AddNamespace("u", "urn:schemas-upnp-org:device-1-0");

            var serviceNodes = doc.SelectNodes("//u:service", nsmgr) ?? doc.SelectNodes("//*[local-name()='service']");
            if (serviceNodes == null) return null;

            foreach (XmlNode service in serviceNodes)
            {
                string serviceType = service.SelectSingleNode("*[local-name()='serviceType']")?.InnerText ?? "";
                string controlUrl = service.SelectSingleNode("*[local-name()='controlURL']")?.InnerText ?? "";

                if ((serviceType.Contains("WANIPConnection", StringComparison.OrdinalIgnoreCase) ||
                     serviceType.Contains("WANPPPConnection", StringComparison.OrdinalIgnoreCase)) &&
                    !string.IsNullOrEmpty(controlUrl))
                {
                    var control = new Uri(location, controlUrl.Trim());
                    return IsGatewayUri(control, gateway)
                        ? new IgdService(gateway, control, serviceType.Trim(), location.AbsoluteUri) : null;
                }
            }
        }
        catch (Exception ex)
        {
            // A guessed address that refuses the connection is expected.
            if (!quiet && !ct.IsCancellationRequested)
                QuicPunchLog.Info($"[UPnP] Could not parse description from {location}: {ex.Message}");
        }

        return null;
    }

    private void Adopt(IgdService found)
    {
        ServiceType = found.ServiceType;
        GatewayAddress = found.Gateway;
        LocalAddress = DetectLocalIpForGateway(found.Gateway);
        ControlUrl = found.ControlUrl;
    }

    private static string? ParseHeader(string response, string headerName)
    {
        var lines = response.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            int idx = line.IndexOf(':');
            if (idx > 0)
            {
                string name = line.Substring(0, idx).Trim();
                if (string.Equals(name, headerName, StringComparison.OrdinalIgnoreCase))
                {
                    return line.Substring(idx + 1).Trim();
                }
            }
        }
        return null;
    }
}
