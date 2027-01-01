using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using QuicPunch.Helpers;
using QuicPunch.Discovery.PortMapping;

namespace QuicPunch.Discovery;

/// <summary>
/// Universal Plug and Play (UPnP) Internet Gateway Device (IGD) client.
/// Automatically discovers local network gateways and provisions port mappings (port forwarding)
/// for QuicPunch's UDP control and hole punching socket without requiring manual router configuration.
/// </summary>
public sealed partial class UpnpPortMapper : IPortMapper
{
    private readonly HttpClient _http = new(SecureNetwork.CreateRouterHandler())
        { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 256 * 1024 };
    private int _disposed;
    // The router understood the last request and refused it: looking for it again would not help.
    private bool _soapFault;

    public Uri? ControlUrl { get; private set; }
    public string? ServiceType { get; private set; }
    public IPAddress? LocalAddress { get; private set; }
    public IPAddress? GatewayAddress { get; private set; }
    public string? LastError { get; private set; }
    public bool IsAvailable => ControlUrl != null && !string.IsNullOrEmpty(ServiceType);
    public string ProtocolName => "UPnP IGD";

    public async Task<PortMappingResult> TryMapPortAsync(
        int internalPort,
        int requestedExternalPort,
        ProtocolType protocol = ProtocolType.Udp,
        TimeSpan? lifetime = null,
        CancellationToken ct = default)
    {
        try
        {
            string protoStr = protocol == ProtocolType.Tcp ? "TCP" : "UDP";
            int leaseDurationSeconds = (int)(lifetime?.TotalSeconds ?? 0);
            bool mapped = await AddPortMappingAsync(
                requestedExternalPort, internalPort, null, protoStr, "QuicPunch", leaseDurationSeconds, ct).ConfigureAwait(false);
            if (!mapped)
                return PortMappingResult.Failed(ProtocolName, LastError ?? "UPnP port mapping failed or was rejected by IGD.");

            var extIp = await GetExternalIpAddressAsync(ct).ConfigureAwait(false);
            return PortMappingResult.Succeeded(ProtocolName, extIp, requestedExternalPort, internalPort, lifetime ?? TimeSpan.Zero);
        }
        catch (Exception ex)
        {
            return PortMappingResult.Failed(ProtocolName, ex.Message);
        }
    }

    public Task<bool> TryUnmapPortAsync(
        int externalPort,
        ProtocolType protocol = ProtocolType.Udp,
        CancellationToken ct = default)
    {
        string protoStr = protocol == ProtocolType.Tcp ? "TCP" : "UDP";
        return DeletePortMappingAsync(externalPort, protoStr, ct);
    }

    // Every tunnel has its own lease, but the router is the same one that already granted the control port.
    internal void AdoptGateway(UpnpPortMapper known)
    {
        if (IsAvailable || !known.IsAvailable) return;
        ServiceType = known.ServiceType;
        LocalAddress = known.LocalAddress;
        GatewayAddress = known.GatewayAddress;
        ControlUrl = known.ControlUrl;
    }

    /// <summary>
    /// Adds a port mapping rule on the router for the specified external UDP port.
    /// </summary>
    public async Task<bool> AddPortMappingAsync(
        int externalPort,
        int internalPort,
        IPAddress? localIp = null,
        string protocol = "UDP",
        string description = "QuicPunch Control",
        int leaseSeconds = 0,
        CancellationToken ct = default)
    {
        bool known = IsAvailable;
        if (!known && !await DiscoverAsync(ct).ConfigureAwait(false))
            return false;

        bool success = await SendAddPortMappingAsync().ConfigureAwait(false);
        if (!success && known && !_soapFault && !ct.IsCancellationRequested)
        {
            // The router may have restarted with another control address since it was discovered.
            var previous = ControlUrl;
            ControlUrl = null;
            if (await DiscoverAsync(ct).ConfigureAwait(false))
                success = await SendAddPortMappingAsync().ConfigureAwait(false);
            else ControlUrl = previous; // Still the only place to delete an earlier grant from.
        }
        return success;

        async Task<bool> SendAddPortMappingAsync()
        {
            IPAddress targetIp = localIp ?? LocalAddress ?? IPAddress.Loopback;

            string soapBody =
                $"<u:AddPortMapping xmlns:u=\"{ServiceType}\">" +
                "<NewRemoteHost></NewRemoteHost>" +
                $"<NewExternalPort>{externalPort}</NewExternalPort>" +
                $"<NewProtocol>{protocol}</NewProtocol>" +
                $"<NewInternalPort>{internalPort}</NewInternalPort>" +
                $"<NewInternalClient>{targetIp}</NewInternalClient>" +
                "<NewEnabled>1</NewEnabled>" +
                $"<NewPortMappingDescription>{description}</NewPortMappingDescription>" +
                $"<NewLeaseDuration>{leaseSeconds}</NewLeaseDuration>" +
                "</u:AddPortMapping>";

            bool added = await SendSoapRequestAsync("AddPortMapping", soapBody, ct).ConfigureAwait(false);
            if (added)
            {
                QuicPunchLog.Info($"[UPnP] Successfully mapped external {protocol} port {externalPort} -> {targetIp}:{internalPort}");
            }
            else
            {
                QuicPunchLog.Info($"[UPnP] Failed to map external {protocol} port {externalPort} on {ControlUrl}");
            }

            return added;
        }
    }

    /// <summary>
    /// Deletes an existing port mapping rule from the router.
    /// </summary>
    public async Task<bool> DeletePortMappingAsync(
        int externalPort,
        string protocol = "UDP",
        CancellationToken ct = default)
    {
        if (!IsAvailable)
            return false;

        string soapBody =
            $"<u:DeletePortMapping xmlns:u=\"{ServiceType}\">" +
            "<NewRemoteHost></NewRemoteHost>" +
            $"<NewExternalPort>{externalPort}</NewExternalPort>" +
            $"<NewProtocol>{protocol}</NewProtocol>" +
            "</u:DeletePortMapping>";

        bool success = await SendSoapRequestAsync("DeletePortMapping", soapBody, ct).ConfigureAwait(false);
        if (success)
        {
            QuicPunchLog.Info($"[UPnP] Successfully removed port mapping for {protocol} port {externalPort}");
        }
        return success;
    }

    /// <summary>
    /// Queries the router's external public IP address via UPnP.
    /// </summary>
    public async Task<IPAddress?> GetExternalIpAddressAsync(CancellationToken ct = default)
    {
        if (!IsAvailable && !await DiscoverAsync(ct).ConfigureAwait(false))
            return null;

        string soapBody = $"<u:GetExternalIPAddress xmlns:u=\"{ServiceType}\"></u:GetExternalIPAddress>";

        string? responseXml = await SendSoapRequestWithResponseAsync("GetExternalIPAddress", soapBody, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(responseXml))
            return null;

        try
        {
            int start = responseXml.IndexOf("<NewExternalIPAddress>", StringComparison.OrdinalIgnoreCase);
            int end = responseXml.IndexOf("</NewExternalIPAddress>", StringComparison.OrdinalIgnoreCase);
            if (start >= 0 && end > start)
            {
                string ipStr = responseXml.Substring(start + 22, end - (start + 22)).Trim();
                if (IPAddress.TryParse(ipStr, out var ip) && Utilities.IsValidPeerAddress(ip))
                {
                    return ip;
                }
            }
        }
        catch (Exception swallowed) { QuicPunchLog.Recovered("UPnP external address not read", swallowed); }

        return null;
    }

    private async Task<bool> SendSoapRequestAsync(string action, string innerBodyXml, CancellationToken ct)
    {
        string? response = await SendSoapRequestWithResponseAsync(action, innerBodyXml, ct).ConfigureAwait(false);
        return response != null;
    }

    private async Task<string?> SendSoapRequestWithResponseAsync(string action, string innerBodyXml, CancellationToken ct)
    {
        if (ControlUrl == null || string.IsNullOrEmpty(ServiceType))
            return null;

        string soapEnvelope =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">\r\n" +
            "  <s:Body>\r\n" +
            $"    {innerBodyXml}\r\n" +
            "  </s:Body>\r\n" +
            "</s:Envelope>";

        using var request = new HttpRequestMessage(HttpMethod.Post, ControlUrl);
        SecureNetwork.MarkRouterRequest(request);
        request.Headers.Add("SOAPAction", $"\"{ServiceType}#{action}\"");
        request.Content = new StringContent(soapEnvelope, Encoding.UTF8, "text/xml");

        _soapFault = false;
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                LastError = null;
                return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            string fault = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string detail = ReadSoapFault(fault);
            _soapFault = detail.Length > 0;
            LastError = $"{action}: HTTP {(int)response.StatusCode}" + (detail.Length > 0 ? $"; {detail}" : ".");
            QuicPunchLog.Info($"[UPnP] {LastError}");
        }
        catch (OperationCanceledException) { LastError = $"{action}: request timed out or was cancelled."; }
        catch (Exception ex)
        {
            LastError = $"{action}: {ex.Message}";
            QuicPunchLog.Info($"[UPnP] SOAP {action} request failed: {ex.Message}");
        }

        return null;
    }

    private static string ReadSoapFault(string xml)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 });
            var doc = new XmlDocument { XmlResolver = null };
            doc.Load(reader);
            string code = doc.SelectSingleNode("//*[local-name()='errorCode']")?.InnerText ?? "";
            string reason = doc.SelectSingleNode("//*[local-name()='errorDescription']")?.InnerText ?? "";
            string detail = $"{code} {reason}".Trim();
            return detail[..Math.Min(detail.Length, 200)].Replace('\r', ' ').Replace('\n', ' ');
        }
        catch (XmlException) { return ""; }
    }

    private static IPAddress DetectLocalIpForGateway(IPAddress gatewayIp)
    {
        try
        {
            if (SecureNetwork.LocalAddressToward(new IPEndPoint(gatewayIp, 80)) is { } local) return local;
        }
        catch (Exception swallowed) { QuicPunchLog.Recovered("UPnP local address toward the gateway not found", swallowed); }

        return IPAddress.Loopback;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _http.Dispose();
    }
}
