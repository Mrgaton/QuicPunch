// Pide al router por UPnP que mande su puerto público a este equipo. Mira antes si ya es de otro, para no quitárselo, y lo
// devuelve al terminar. Es aparte del de QuicNet porque aquel depende de su red segura y solo gestiona UDP.
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace QuicNet.Relay;

internal sealed class RouterPort : IDisposable
{
    private const string Description = "QuicNet relay";
    private readonly HttpClient _http;
    private readonly Uri _control;
    private readonly string _service;

    private RouterPort(HttpClient http, Uri control, string service, IPAddress router, IPAddress local) => (_http, _control, _service, Router, Local) = (http, control, service, router, local);

    internal IPAddress Router { get; }
    internal IPAddress Local { get; }

    /// <summary>Busca un router que admita UPnP. Nulo si ninguno contesta en unos segundos.</summary>
    internal static async Task<RouterPort?> FindAsync(IPAddress local, CancellationToken token, IPEndPoint? multicast = null)
    {
        multicast ??= new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(3000);
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 512 * 1024 };
        try
        {
            using var socket = new UdpClient(new IPEndPoint(local, 0));
            string[] targets = ["urn:schemas-upnp-org:device:InternetGatewayDevice:1", "urn:schemas-upnp-org:device:InternetGatewayDevice:2", "urn:schemas-upnp-org:service:WANIPConnection:1", "urn:schemas-upnp-org:service:WANPPPConnection:1"];
            foreach (string target in targets)
                await socket.SendAsync(Encoding.ASCII.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {target}\r\n\r\n"), multicast, stop.Token).ConfigureAwait(false);
            var seen = new HashSet<string>();
            while (true)
            {
                var answer = await socket.ReceiveAsync(stop.Token).ConfigureAwait(false);
                string? location = Encoding.ASCII.GetString(answer.Buffer).Split('\n').FirstOrDefault(line => line.StartsWith("location:", StringComparison.OrdinalIgnoreCase))?[9..].Trim();
                if (location == null || !seen.Add(location)) continue;
                try
                {
                    if (!Uri.TryCreate(location, UriKind.Absolute, out var page) || !Belongs(page, answer.RemoteEndPoint.Address)) continue;
                    var description = Parse(await http.GetStringAsync(page, stop.Token).ConfigureAwait(false));
                    foreach (var service in description.Descendants().Where(item => item.Name.LocalName == "service"))
                    {
                        string type = Value(service, "serviceType") ?? "";
                        if (!type.Contains(":WANIPConnection:") && !type.Contains(":WANPPPConnection:")) continue;
                        var control = new Uri(page, Value(service, "controlURL"));
                        if (Belongs(control, answer.RemoteEndPoint.Address)) return new(http, control, type, answer.RemoteEndPoint.Address, local);
                    }
                }
                catch (Exception e) when (e is HttpRequestException or XmlException or UriFormatException) { } // Otro aparato de la red.
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException && !token.IsCancellationRequested) { }
        http.Dispose();
        return null;
    }

    // Solo se habla con quien contestó: una respuesta no puede mandarnos a otra dirección.
    private static bool Belongs(Uri uri, IPAddress router) => uri.Scheme == "http" && IPAddress.TryParse(uri.IdnHost, out var host) && host.Equals(router);

    private static XElement Parse(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XElement.Load(reader);
    }

    private static string? Value(XElement element, string name) => element.Descendants().FirstOrDefault(item => item.Name.LocalName == name)?.Value.Trim();

    private async Task<(XElement? Answer, int Error, string Reason)> CallAsync(string action, CancellationToken token, params (string Name, object Value)[] arguments)
    {
        XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/", service = _service;
        var body = new XElement(soap + "Envelope", new XAttribute(XNamespace.Xmlns + "s", soap), new XAttribute(soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
            new XElement(soap + "Body", new XElement(service + action, new XAttribute(XNamespace.Xmlns + "u", service), arguments.Select(item => new XElement(item.Name, item.Value)))));
        using var request = new HttpRequestMessage(HttpMethod.Post, _control) { Content = new StringContent("<?xml version=\"1.0\"?>\n" + body, Encoding.UTF8, "text/xml") };
        request.Headers.Add("SOAPAction", $"\"{_service}#{action}\"");
        try
        {
            using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
            string text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return (Parse(text), 0, "");
            var fault = Parse(text);
            return (null, int.TryParse(Value(fault, "errorCode"), out int code) ? code : (int)response.StatusCode, Value(fault, "errorDescription") ?? "");
        }
        catch (XmlException) { return (null, -1, "unexpected answer"); }
        catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !token.IsCancellationRequested) { return (null, -1, "no answer"); }
    }

    internal async Task<IPAddress?> ExternalAddressAsync(CancellationToken token) =>
        (await CallAsync("GetExternalIPAddress", token).ConfigureAwait(false)).Answer is { } answer && IPAddress.TryParse(Value(answer, "NewExternalIPAddress"), out var address) ? address : null;

    /// <summary>Abre el puerto o renueva el permiso. Devuelve el motivo si no se pudo.</summary>
    internal async Task<string?> OpenAsync(int external, int local, CancellationToken token)
    {
        var (current, _, _) = await CallAsync("GetSpecificPortMappingEntry", token, ("NewRemoteHost", ""), ("NewExternalPort", external), ("NewProtocol", "TCP")).ConfigureAwait(false);
        if (current != null && Value(current, "NewInternalClient") is { Length: > 0 } owner && owner != Local.ToString() && Value(current, "NewEnabled") != "0")
            return $"it already sends it to another device ({owner})";
        (string, object)[] Request(int seconds) => [("NewRemoteHost", ""), ("NewExternalPort", external), ("NewProtocol", "TCP"), ("NewInternalPort", local), ("NewInternalClient", Local),
            ("NewEnabled", 1), ("NewPortMappingDescription", Description), ("NewLeaseDuration", seconds)];
        var (_, error, reason) = await CallAsync("AddPortMapping", token, Request(7200)).ConfigureAwait(false);
        if (error == 725) (_, error, reason) = await CallAsync("AddPortMapping", token, Request(0)).ConfigureAwait(false); // Solo admite permisos sin caducidad.
        return error == 0 ? null : $"error {error} {reason}".Trim();
    }

    internal async Task CloseAsync(int external)
    {
        using var stop = new CancellationTokenSource(3000);
        try { await CallAsync("DeletePortMapping", stop.Token, ("NewRemoteHost", ""), ("NewExternalPort", external), ("NewProtocol", "TCP")).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    public void Dispose() => _http.Dispose();
}
