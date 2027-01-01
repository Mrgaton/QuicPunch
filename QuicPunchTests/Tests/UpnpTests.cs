using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuicPunch.Discovery;
using QuicPunch.Discovery.PortMapping;

namespace QuicPunchTests.Tests;

public static class UpnpTests
{
    public static async Task RunAsync()
    {
        Console.WriteLine("==================================================");
        Console.WriteLine("          UPnP IGD PORT MAPPING TESTS             ");
        Console.WriteLine("==================================================");

        await TestXmlDeviceDescriptionParsingAsync();
        await TestMockIgdServerSoapOperationsAsync();
        await TestRejectedMappingAsync();
        await TestSilentSsdpAsync();
        await TestMovedControlAddressAsync();
        await TestLiveSsdpDiscoveryAsync();

        Console.WriteLine("==================================================");
        Console.WriteLine("          ALL UPnP TESTS PASSED!                  ");
        Console.WriteLine("==================================================");
    }

    private static async Task TestXmlDeviceDescriptionParsingAsync()
    {
        Console.Write("[TEST 1] XML Device description parsing... ");

        using var mapper = new UpnpPortMapper();

        // Sample IGD XML snippet
        string mockXml =
            "<?xml version=\"1.0\"?>\r\n" +
            "<root xmlns=\"urn:schemas-upnp-org:device-1-0\">\r\n" +
            "  <device>\r\n" +
            "    <deviceType>urn:schemas-upnp-org:device:InternetGatewayDevice:1</deviceType>\r\n" +
            "    <deviceList>\r\n" +
            "      <device>\r\n" +
            "        <deviceType>urn:schemas-upnp-org:device:WANDevice:1</deviceType>\r\n" +
            "        <deviceList>\r\n" +
            "          <device>\r\n" +
            "            <deviceType>urn:schemas-upnp-org:device:WANConnectionDevice:1</deviceType>\r\n" +
            "            <serviceList>\r\n" +
            "              <service>\r\n" +
            "                <serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType>\r\n" +
            "                <controlURL>/ctl/IPConn</controlURL>\r\n" +
            "                <eventSubURL>/evt/IPConn</eventSubURL>\r\n" +
            "                <SCPDURL>/WANIPCn.xml</SCPDURL>\r\n" +
            "              </service>\r\n" +
            "            </serviceList>\r\n" +
            "          </device>\r\n" +
            "        </deviceList>\r\n" +
            "      </device>\r\n" +
            "    </deviceList>\r\n" +
            "  </device>\r\n" +
            "</root>";

        // Spin up temporary HTTP server to serve the XML description
        using var listener = new HttpListener();
        int port = GetRandomPort();
        string prefix = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(prefix);
        listener.Start();

        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            byte[] bytes = Encoding.UTF8.GetBytes(mockXml);
            ctx.Response.ContentType = "text/xml";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        });

        bool parsed = await mapper.TryParseDeviceDescriptionAsync($"{prefix}rootDesc.xml", IPAddress.Loopback, CancellationToken.None);
        await serverTask;
        listener.Stop();

        if (!parsed)
            throw new Exception("Failed to parse valid IGD XML description");

        if (mapper.ServiceType != "urn:schemas-upnp-org:service:WANIPConnection:1")
            throw new Exception($"Unexpected serviceType: {mapper.ServiceType}");

        if (mapper.ControlUrl != new Uri($"http://127.0.0.1:{port}/ctl/IPConn"))
            throw new Exception($"Unexpected controlUrl: {mapper.ControlUrl}");

        Console.WriteLine("PASSED");
    }

    private static async Task TestMockIgdServerSoapOperationsAsync()
    {
        Console.Write("[TEST 2] Mock IGD SOAP operations (Add/Delete/GetIP)... ");

        using var coordinator = new PortMappingCoordinator(RouterPortMappingMode.Upnp, IPAddress.Loopback);
        var mapper = coordinator.UpnpMapper;
        using var listener = new HttpListener();
        int port = GetRandomPort();
        string prefix = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(prefix);
        listener.Start();

        bool addCalled = false;
        bool deleteCalled = false;
        bool getIpCalled = false;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                string soapAction = ctx.Request.Headers["SOAPAction"] ?? "";
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                string body = await reader.ReadToEndAsync();

                string responseSoap = "";

                if (soapAction.Contains("AddPortMapping"))
                {
                    addCalled = true;
                    responseSoap =
                        "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
                        "  <s:Body><u:AddPortMappingResponse xmlns:u=\"urn:schemas-upnp-org:service:WANIPConnection:1\"/></s:Body>" +
                        "</s:Envelope>";
                }
                else if (soapAction.Contains("GetExternalIPAddress"))
                {
                    getIpCalled = true;
                    responseSoap =
                        "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
                        "  <s:Body>" +
                        "    <u:GetExternalIPAddressResponse xmlns:u=\"urn:schemas-upnp-org:service:WANIPConnection:1\">" +
                        "      <NewExternalIPAddress>203.0.113.42</NewExternalIPAddress>" +
                        "    </u:GetExternalIPAddressResponse>" +
                        "  </s:Body>" +
                        "</s:Envelope>";
                }
                else if (soapAction.Contains("DeletePortMapping"))
                {
                    deleteCalled = true;
                    responseSoap =
                        "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
                        "  <s:Body><u:DeletePortMappingResponse xmlns:u=\"urn:schemas-upnp-org:service:WANIPConnection:1\"/></s:Body>" +
                        "</s:Envelope>";
                }

                byte[] bytes = Encoding.UTF8.GetBytes(responseSoap);
                ctx.Response.ContentType = "text/xml; charset=\"utf-8\"";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        // Setup mapper to point to our mock server
        string mockDescXml =
            "<root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device><serviceList><service>" +
            "<serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType>" +
            "<controlURL>/control</controlURL>" +
            "</service></serviceList></device></root>";

        using var descListener = new HttpListener();
        int descPort = GetRandomPort();
        descListener.Prefixes.Add($"http://127.0.0.1:{descPort}/");
        descListener.Start();
        var descTask = Task.Run(async () =>
        {
            var ctx = await descListener.GetContextAsync();
            byte[] bytes = Encoding.UTF8.GetBytes(mockDescXml);
            ctx.Response.ContentType = "text/xml";
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        });

        await mapper.TryParseDeviceDescriptionAsync($"http://127.0.0.1:{descPort}/desc.xml", IPAddress.Loopback, CancellationToken.None);
        await descTask;
        descListener.Stop();

        // Fix ControlUrl to point to mock SOAP listener
        var type = typeof(UpnpPortMapper);
        type.GetProperty("ControlUrl")!.SetValue(mapper, new Uri(prefix + "control"));

        var grant = await coordinator.TryMapPortAsync(45678, 45680, lifetime: TimeSpan.FromMinutes(2), ct: cts.Token);
        if (!grant.Success || !addCalled || !getIpCalled || grant.InternalPort != 45678 || grant.ExternalPort != 45680 ||
            !Equals(grant.ExternalIp, IPAddress.Parse("203.0.113.42")) || grant.Lifetime != TimeSpan.FromMinutes(2))
            throw new Exception("The UPnP-only policy did not report the mock router's UDP grant.");

        var attempt = coordinator.GetAttempts().Single();
        if (attempt.Protocol != mapper.ProtocolName || attempt.Outcome != "mapped")
            throw new Exception("The UPnP-only policy must record its grant without trying other protocols.");

        bool deleted = await coordinator.TryUnmapPortAsync(grant.ExternalPort, ct: cts.Token);
        if (!deleted || !deleteCalled)
            throw new Exception("DeletePortMapping failed or was not received by mock IGD");

        cts.Cancel();
        listener.Stop();
        Console.WriteLine("PASSED");
    }

    private static async Task TestRejectedMappingAsync()
    {
        using var mapper = new UpnpPortMapper();
        using var server = new HttpListener();
        string prefix = $"http://127.0.0.1:{GetRandomPort()}/";
        server.Prefixes.Add(prefix);
        server.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serving = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                var request = await server.GetContextAsync().WaitAsync(deadline.Token);
                string xml = i == 0
                    ? "<root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device><serviceList><service><serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType><controlURL>/control</controlURL></service></serviceList></device></root>"
                    : "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><s:Fault><detail><UPnPError><errorCode>718</errorCode><errorDescription>ConflictInMappingEntry</errorDescription></UPnPError></detail></s:Fault></s:Body></s:Envelope>";
                request.Response.StatusCode = i == 0 ? 200 : 500;
                byte[] body = Encoding.UTF8.GetBytes(xml);
                await request.Response.OutputStream.WriteAsync(body, deadline.Token);
                request.Response.Close();
            }
        });
        await mapper.TryParseDeviceDescriptionAsync(prefix + "root.xml", IPAddress.Loopback, deadline.Token);
        var result = await mapper.TryMapPortAsync(45678, 45678, ct: deadline.Token);
        await serving;
        if (result.Success || !result.ErrorMessage!.Contains("718 ConflictInMappingEntry") || !result.ErrorMessage.Contains("HTTP 500"))
            throw new Exception("The router's SOAP rejection was lost from the mapping diagnostic.");
        Console.WriteLine("PASSED: UPnP preserves HTTP status and the router's SOAP error code/reason.");
    }

    // A firewall that drops the SSDP answers: the description is asked for at the usual addresses of the gateway.
    private static async Task TestSilentSsdpAsync()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var router = MockRouter.Start();
        using var mapper = new UpnpPortMapper
        {
            SearchEndpoint = (IPEndPoint)silent.Client.LocalEndPoint!,
            GatewayDescriptions = () =>
            [
                (IPAddress.Loopback, new Uri($"http://127.0.0.1:{GetRandomPort()}/gatedesc.xml")),
                (IPAddress.Loopback, new Uri(router.Prefix + "gatedesc.xml"))
            ]
        };

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await mapper.TryMapPortAsync(45678, 45678, lifetime: TimeSpan.FromMinutes(2));
        if (!result.Success || mapper.ControlUrl != new Uri(router.Prefix + "control") || watch.ElapsedMilliseconds >= 2000)
            throw new Exception($"A router that cannot be heard was not reached directly: {result.ErrorMessage} ({watch.ElapsedMilliseconds} ms)");

        using var lost = new UpnpPortMapper { SearchEndpoint = mapper.SearchEndpoint, GatewayDescriptions = () => [] };
        var none = await lost.TryMapPortAsync(45678, 45678);
        if (none.Success || !none.ErrorMessage!.StartsWith("No UPnP IGD responded", StringComparison.Ordinal))
            throw new Exception("A network without router must keep its diagnostic.");
        Console.WriteLine("PASSED: UPnP reaches the gateway directly when SSDP stays silent.");
    }

    private static async Task TestMovedControlAddressAsync()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var router = MockRouter.Start();
        bool reachable = false;
        using var mapper = new UpnpPortMapper
        {
            SearchEndpoint = (IPEndPoint)silent.Client.LocalEndPoint!,
            GatewayDescriptions = () => reachable ? [(IPAddress.Loopback, new Uri(router.Prefix + "gatedesc.xml"))] : []
        };
        var stale = new Uri($"http://127.0.0.1:{GetRandomPort()}/control");
        typeof(UpnpPortMapper).GetProperty("ServiceType")!.SetValue(mapper, "urn:schemas-upnp-org:service:WANIPConnection:1");
        typeof(UpnpPortMapper).GetProperty("ControlUrl")!.SetValue(mapper, stale);

        if ((await mapper.TryMapPortAsync(45678, 45678)).Success || mapper.ControlUrl != stale)
            throw new Exception("An unreachable router must keep the address its grants are deleted from.");
        reachable = true;
        var result = await mapper.TryMapPortAsync(45678, 45678);
        if (!result.Success || mapper.ControlUrl != new Uri(router.Prefix + "control"))
            throw new Exception($"A restarted router was not searched again: {result.ErrorMessage}");
        Console.WriteLine("PASSED: UPnP searches again when the control address stops answering.");
    }

    // Serves a description and accepts every SOAP request.
    private sealed class MockRouter : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string Prefix { get; } = $"http://127.0.0.1:{GetRandomPort()}/";

        public static MockRouter Start()
        {
            var router = new MockRouter();
            router._listener.Prefixes.Add(router.Prefix);
            router._listener.Start();
            _ = router.ServeAsync();
            return router;
        }

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync();
                    byte[] body = Encoding.UTF8.GetBytes(context.Request.HttpMethod == "GET"
                        ? "<root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device><serviceList><service><serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType><controlURL>/control</controlURL></service></serviceList></device></root>"
                        : "<r><NewExternalIPAddress>93.184.216.34</NewExternalIPAddress></r>");
                    context.Response.ContentLength64 = body.Length;
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }

        public void Dispose() => _listener.Close();
    }

    private static async Task TestLiveSsdpDiscoveryAsync()
    {
        Console.Write("[TEST 3] Local network SSDP discovery scan... ");
        using var mapper = new UpnpPortMapper();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        bool found = await mapper.DiscoverAsync(cts.Token);
        if (found)
        {
            Console.WriteLine($"PASSED (Found local gateway at {mapper.GatewayAddress}, Control: {mapper.ControlUrl})");
        }
        else
        {
            Console.WriteLine("PASSED (No UPnP IGD on local network, graceful non-blocking fallback confirmed)");
        }
    }

    private static int GetRandomPort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
