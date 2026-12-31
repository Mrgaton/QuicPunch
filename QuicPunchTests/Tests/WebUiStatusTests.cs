using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuicNet.WebUi.Modules;
using QuicNet.Notifications;
using QuicPunch;
using QuicPunch.Discovery.PortMapping;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

internal static class WebUiStatusTests
{
    public static async Task RunAsync()
    {
        await CheckListeningUrlAsync();
        using var fixture = new StatusFixture();
        fixture.SetContacts(0);
        using var client = new HttpClient { BaseAddress = new Uri(fixture.Server.Url) };
        client.SignIn(fixture.Server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await CheckDiagnosticHistoryAsync(client, fixture.Server.CsrfToken, deadline.Token);

        using (JsonDocument empty = await GetAsync(client, "api/status", deadline.Token))
        {
            CheckEnvelope(empty.RootElement, 0, 0, expanded: false);
            var node = empty.RootElement.GetProperty("node");
            Check(node.GetProperty("certHash").GetString() == fixture.WanFingerprint, "The WAN invitation fingerprint must match its certificate.");
            Check(node.GetProperty("torCertHash").GetString() == fixture.TorFingerprint, "The Tor invitation fingerprint must match its certificate.");
            Check(!empty.RootElement.GetProperty("discovery").GetProperty("tor").GetProperty("desiredEnabled").GetBoolean(),
                "Tor discovery is disabled on a fresh installation.");
            Check(empty.RootElement.GetProperty("preferences").GetProperty("SendErrorReports").ValueKind == JsonValueKind.Null,
                "Automatic reporting must wait for a choice.");
        }

        await CheckErrorReportingAsync(fixture, client, deadline.Token);
        await CheckRouterPortsAsync(fixture, client, deadline.Token);
        await CheckSavedEndpointsAsync(fixture, client, deadline.Token);
        await CheckOutboxConcurrencyAsync(fixture, client, deadline.Token);
        fixture.SetContacts(0);
        PeerInfo pendingTor = fixture.SetPendingTorContact();
        using (JsonDocument status = await GetAsync(client, "api/status", deadline.Token))
        {
            var contact = status.RootElement.GetProperty("peers")[0];
            Check(contact.GetProperty("name").GetString() == "Contacto Tor" &&
                contact.GetProperty("peerName").ValueKind == JsonValueKind.Null,
                "Pending Tor contacts must hide the remote profile name.");
            Check(!contact.GetProperty("reviewEligible").GetBoolean(),
                "A new untrusted peer must remain available for manual review without triggering attention.");
        }
        fixture.TrustContact(pendingTor);
        using (JsonDocument status = await GetAsync(client, "api/status", deadline.Token))
        {
            var contact = status.RootElement.GetProperty("peers")[0];
            Check(contact.GetProperty("name").GetString() == pendingTor.Name && contact.GetProperty("isTrusted").GetBoolean(),
                "Accepting the Tor contact must restore its authenticated name.");
        }
        fixture.SetContacts(0);

        var platform = new LocalNetworkPermissionPlatform();
        fixture.Server.AppPlatform = platform;
        using (JsonDocument initial = await GetAsync(client, "api/status", deadline.Token))
            Check(!initial.RootElement.GetProperty("localNetworkPermission").GetProperty("granted").GetBoolean(), "The status must report the platform's denied permission.");

        const string permissionPath = "api/local-network/request-permission";
        using (var unauthorized = await client.PostAsync(permissionPath, null, deadline.Token))
            Check(unauthorized.StatusCode == HttpStatusCode.Forbidden && !platform.Granted, "A request without CSRF protection changed the platform permission.");
        using (var request = new HttpRequestMessage(HttpMethod.Post, permissionPath))
        {
            request.Headers.Add("X-QuicPunch-CSRF", fixture.Server.CsrfToken);
            using var response = await client.SendAsync(request, deadline.Token);
            response.EnsureSuccessStatusCode();
            using JsonDocument result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
            Check(result.RootElement.GetProperty("granted").GetBoolean(), "The request did not report the platform's permission result.");
        }

        // El QR de una invitación sale hacia otra aplicación: solo un PNG y, con Tor activado, tras confirmarlo.
        async Task<(HttpStatusCode Status, string Body)> ShareAsync(byte[] image)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/app/share-image");
            request.Headers.Add("X-QuicPunch-CSRF", fixture.Server.CsrfToken);
            request.Content = new StringContent(JsonSerializer.Serialize(new { image = Convert.ToBase64String(image) }), Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, deadline.Token);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(deadline.Token));
        }
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3];
        Check((await ShareAsync("<html>"u8.ToArray())).Status == HttpStatusCode.BadRequest && platform.Shared == null, "Something that is not a PNG was shared.");
        var preferences = (AppPreferencesStore)typeof(WebUiServer).GetField("_preferences", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Server)!;
        preferences.Update(p => p.TorEnabled = true);
        var refused = await ShareAsync(png);
        Check(refused.Status == HttpStatusCode.Conflict && refused.Body.Contains("\"share\"", StringComparison.Ordinal) && platform.Shared == null,
            "With Tor enabled, the invitation left without the warning.");
        preferences.Update(p => p.TorEnabled = false);
        Check((await ShareAsync(png)).Status == HttpStatusCode.NoContent && platform.Shared!.AsSpan().SequenceEqual(png),
            "The invitation image was not handed to the platform.");

        using (JsonDocument firewall = await GetAsync(client, "api/local-network/firewall", deadline.Token))
            Check(firewall.RootElement[0].GetProperty("defaultInboundAction").GetString() == "Block", "The firewall profile lost its effective inbound policy.");
        QuicNet.Networking.HostFirewallProfile Profile(string enabled, string inbound, string allowRules, string rule) =>
            new("Private", enabled, inbound, allowRules, rule);
        Check(Profile("True", "Block", "True", "None").blocksApp && Profile("True", "Allow", "True", "Block").blocksApp &&
            Profile("True", "Block", "False", "Allow").blocksApp, "A firewall that turns contacts away is not reported.");
        Check(!Profile("True", "Block", "True", "Allow").blocksApp && !Profile("False", "Block", "True", "None").blocksApp &&
            !Profile("True", "Block", "True", "").blocksApp, "A firewall that lets QuicNet in, is off or is unknown is reported as blocking.");

        fixture.SetContacts(3);
        var timestamp = DateTime.UtcNow;
        WebUiServer.ChatMessages.Enqueue(new("peer", "test-message", "Fixture", "hello", timestamp, false, true));
        WebUiServer.ClipboardItems.Enqueue(new("peer", "Fixture", "test clipboard", timestamp, false));

        using (JsonDocument http = await GetAsync(client, "api/status", deadline.Token))
            CheckEnvelope(http.RootElement, 3, 3, expanded: false);
        using (JsonDocument expanded = await GetAsync(client, "api/status?include=CHAT,%20clipboard", deadline.Token))
            CheckEnvelope(expanded.RootElement, 3, 3, expanded: true);

        fixture.SetDualStackStunMappings();
        using var socket = new ClientWebSocket();
        socket.SignIn(fixture.Server);
        var address = new UriBuilder(fixture.Server.Url) { Scheme = "ws", Path = "/ws", Query = "csrf=" + fixture.Server.CsrfToken };
        await socket.ConnectAsync(address.Uri, deadline.Token);
        await socket.SendAsync("""{"type":"request","id":"status-contract","command":"status.get"}"""u8.ToArray(), WebSocketMessageType.Text, true, deadline.Token);
        using (JsonDocument reply = await ReadSocketAsync(socket, "response", deadline.Token))
        {
            var root = reply.RootElement;
            Check(root.GetProperty("id").GetString() == "status-contract" && root.GetProperty("success").GetBoolean(),
                root.TryGetProperty("error", out var error) ? $"status.get failed with {error}." : "Unexpected status.get response.");
            CheckEnvelope(root.GetProperty("data"), 3, 3, expanded: false);
            CheckStunMappings(root.GetProperty("data"));
            Check(root.GetProperty("data").GetProperty("directNetwork").GetProperty("routerPorts").GetProperty("mode").GetString() == "pcp",
                "status.get must report the saved router-port mode.");
            Check(root.GetProperty("data").GetProperty("localNetworkPermission").GetProperty("granted").GetBoolean(), "status.get lost the granted permission.");
        }

        await socket.SendAsync("""{"type":"get_status"}"""u8.ToArray(), WebSocketMessageType.Text, true, deadline.Token);
        using (JsonDocument update = await ReadSocketAsync(socket, "status_updated", deadline.Token))
            CheckEnvelope(update.RootElement.GetProperty("data"), 3, 3, expanded: false);

        WebUiServer.AddNotification("error", "Fixture silent error");
        using (JsonDocument notification = await ReadSocketAsync(socket, "notification", deadline.Token))
            Check(notification.RootElement.GetProperty("data").GetProperty("Message").GetString() == "Fixture silent error",
                "The silent error must still be delivered to the history.");
        WebUiServer.AddNotification("info", "Fixture delivered notice");
        await platform.NoticeDelivered.Task.WaitAsync(deadline.Token);
        Check(!platform.DeliveredError, "The error reached the platform's popup or sound delivery.");
        using (JsonDocument status = await GetAsync(client, "api/status", deadline.Token))
        {
            CheckStunMappings(status.RootElement);
            var error = status.RootElement.GetProperty("notifications").EnumerateArray()
                .Single(item => item.GetProperty("message").GetString() == "Fixture silent error");
            Check(error.GetProperty("type").GetString() == "error" &&
                error.GetProperty("timestamp").GetDateTime().Kind == DateTimeKind.Utc,
                "The status snapshot must preserve error severity and UTC time.");
        }

        Check(QuicNet.Serialization.SharedJsonContext.Default.GetTypeInfo(fixture.ProjectStatus().GetType()) != null,
            "The status DTO is missing from the application's source-generated JSON context.");
        await socket.SendAsync("""{"type":"live_request","id":1,"refresh":true,"statusDeltas":true}"""u8.ToArray(),
            WebSocketMessageType.Text, true, deadline.Token);
        using (JsonDocument initial = await ReadSocketAsync(socket, "live_updates", deadline.Token))
        {
            var snapshot = initial.RootElement.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("type").GetString() == "status_updated");
            CheckStunMappings(snapshot.GetProperty("data"));
        }
        fixture.SetContacts(4);
        fixture.Server.ScheduleStatusBroadcast();
        await socket.SendAsync("""{"type":"live_request","id":2,"statusDeltas":true}"""u8.ToArray(),
            WebSocketMessageType.Text, true, deadline.Token);
        using (JsonDocument update = await ReadSocketAsync(socket, "live_updates", deadline.Token))
        {
            var delta = update.RootElement.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("type").GetString() == "status_delta");
            var changes = delta.GetProperty("data").GetProperty("set");
            Check(changes.GetProperty("peers").GetArrayLength() == 4 && !changes.TryGetProperty("node", out _),
                "A contact change must update the contact list and omit the unchanged node identity.");
        }
        await socket.SendAsync("""{"type":"live_request","id":3,"refresh":true}"""u8.ToArray(),
            WebSocketMessageType.Text, true, deadline.Token);
        using (JsonDocument legacy = await ReadSocketAsync(socket, "live_updates", deadline.Token))
            Check(legacy.RootElement.GetProperty("events").EnumerateArray().Any(e => e.GetProperty("type").GetString() == "status_updated"),
                "Existing live clients must still receive full snapshots.");
        await CheckLargeStatusWithPausedReaderAsync(fixture, client, socket, address.Uri, deadline.Token);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", deadline.Token);
    }

    private static async Task CheckLargeStatusWithPausedReaderAsync(StatusFixture fixture, HttpClient http,
        ClientWebSocket active, Uri address, CancellationToken token)
    {
        fixture.SetContacts(500);
        using var complete = await GetAsync(http, "api/status", token);
        CheckEnvelope(complete.RootElement, 500, 500, expanded: false);
        Check(complete.RootElement.GetProperty("availablePeers").GetArrayLength() == 500,
            "The HTTP status must continue to include its legacy alias.");

        using var paused = new ClientWebSocket();
        paused.SignIn(fixture.Server);
        await paused.ConnectAsync(address, token);
        await paused.SendAsync("""{"type":"live_request","id":1,"refresh":true}"""u8.ToArray(), WebSocketMessageType.Text, true, token);

        using var fast = CancellationTokenSource.CreateLinkedTokenSource(token);
        fast.CancelAfter(TimeSpan.FromSeconds(3));
        long started = Stopwatch.GetTimestamp();
        await active.SendAsync("""{"type":"live_request","id":4,"refresh":true,"statusDeltas":true}"""u8.ToArray(),
            WebSocketMessageType.Text, true, fast.Token);
        using var initial = await ReadSocketAsync(active, "live_updates", fast.Token);
        var compact = initial.RootElement.GetProperty("events").EnumerateArray()
            .Single(e => e.GetProperty("type").GetString() == "status_updated").GetProperty("data");
        Check(compact.GetProperty("peers").GetArrayLength() == 500 && compact.GetProperty("discoveredPeers").GetArrayLength() == 500 &&
            !compact.TryGetProperty("availablePeers", out _) && !compact.TryGetProperty("quicSessions", out _),
            "Live clients should receive the agenda once, without redundant aliases.");

        const string marker = "Status fixture update while another window is paused";
        WebUiServer.LogEvent(marker);
        fixture.Server.ScheduleStatusBroadcast();
        await active.SendAsync("""{"type":"live_request","id":5,"statusDeltas":true}"""u8.ToArray(),
            WebSocketMessageType.Text, true, fast.Token);
        using var update = await ReadSocketAsync(active, "live_updates", fast.Token);
        var delta = update.RootElement.GetProperty("events").EnumerateArray()
            .Single(e => e.GetProperty("type").GetString() == "status_delta");
        Check(delta.GetProperty("data").GetProperty("set").GetProperty("logs").EnumerateArray()
            .Any(e => e.GetString()?.Contains(marker, StringComparison.Ordinal) == true),
            "A reading window must receive new status while another client is paused.");
        Console.WriteLine(FormattableString.Invariant($"LIVE_STATUS full_bytes={Encoding.UTF8.GetByteCount(complete.RootElement.GetRawText())} compact_bytes={Encoding.UTF8.GetByteCount(compact.GetRawText())} delta_bytes={Encoding.UTF8.GetByteCount(delta.GetRawText())} two_updates_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1}"));
    }

    private static async Task CheckDiagnosticHistoryAsync(HttpClient client, string csrf, CancellationToken ct)
    {
        const string endpoint = "api/diagnostics/history";
        using (var denied = await client.PostAsync(endpoint, new StringContent("{}"), ct))
            Check(denied.StatusCode == HttpStatusCode.Forbidden, "History must require the local UI token.");

        async Task<JsonDocument> ReadAsync(string body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body) };
            request.Headers.Add("X-QuicPunch-CSRF", csrf);
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            Check(response.Headers.CacheControl?.NoStore == true, "Log history must not be cached.");
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        }

        var saved = QuicPunchLog.FileLogger;
        bool enabled = QuicPunchLog.EnableFileLogging;
        var dir = Directory.CreateTempSubdirectory("diagnostics-test-");
        try
        {
            await using var logger = new RotatingFileLogger(dir.FullName);
            QuicPunchLog.FileLogger = logger;
            QuicPunchLog.EnableFileLogging = true;
            logger.Write(QuicPunchLog.FormatEntry("[ERROR] [LAN DISCOVERY] fixture"));
            await logger.FlushAsync();
            using var index = await ReadAsync("{}");
            string key = index.RootElement.GetProperty("files")[0].GetString()!;
            using var result = await ReadAsync($$"""{"file":"{{key}}","category":"discovery","level":"error"}""");
            Check(result.RootElement.GetProperty("entries")[0].GetString()!.Contains("fixture"),
                "The local UI must be able to read a filtered page from the current log.");
            QuicPunchLog.EnableFileLogging = false;
            using var unavailable = await ReadAsync("{}");
            Check(unavailable.RootElement.GetProperty("files").GetArrayLength() == 0,
                "Disabling file logging must also disable history.");
        }
        finally
        {
            QuicPunchLog.FileLogger = saved;
            QuicPunchLog.EnableFileLogging = enabled;
            dir.Delete(true);
        }
    }

    private static async Task CheckListeningUrlAsync()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        await CheckFallbackPortAsync(port, 1);
        // More neighbours than the server tries, as when Windows reserves the whole block.
        await CheckFallbackPortAsync(port, 21);
    }

    private static async Task CheckFallbackPortAsync(int port, int occupiedPorts)
    {
        using var occupied = new HttpListener();
        for (int i = 0; i < occupiedPorts; i++)
        {
            using var neighbour = new HttpListener();
            neighbour.Prefixes.Add($"http://127.0.0.1:{port + i}/");
            try { neighbour.Start(); }
            catch (HttpListenerException) { continue; } // Already unavailable, which is what the case needs.
            neighbour.Stop();
            occupied.Prefixes.Add($"http://127.0.0.1:{port + i}/");
        }
        if (occupied.Prefixes.Count > 0) occupied.Start();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = new WebUiServer(capabilities: NodeCapabilities.CreateDesktop(false), cts: lifetime, port: port);
        try
        {
            Check(server.ListeningUrl == null, "An unstarted listener must not publish a URL.");
            server.Start();
            Check(server.ListeningUrl == server.Url && server.Port != port, "Publish the bound fallback port when the requested port is occupied.");
            using var client = new HttpClient { BaseAddress = new Uri(server.ListeningUrl!) };
            client.SignIn(server);
            using var response = await client.GetAsync("", lifetime.Token);
            Check(response.IsSuccessStatusCode, "The published local URL did not serve the application.");
        }
        finally { server.Stop(); }
        Check(server.ListeningUrl == null, "A stopped listener must stop publishing its URL.");
    }

    private static async Task CheckOutboxConcurrencyAsync(StatusFixture fixture, HttpClient client, CancellationToken token)
    {
        var slow = fixture.AddTrustedContact("Slow outbox peer");
        var other = fixture.AddTrustedContact("Other outbox peer");
        using var slowStream = new MemoryStream();
        using var session = new ChatHandler.ChatSession(slow, slowStream);
        await session.WriteLock.WaitAsync(token);
        Check(ChatHandler.ActiveChats.TryAdd(slow.Id, session), "Set up the slow chat session.");
        string first = Guid.NewGuid().ToString(), second = Guid.NewGuid().ToString();
        using var socket = new ClientWebSocket();
        socket.SignIn(fixture.Server);
        var address = new UriBuilder(fixture.Server.Url) { Scheme = "ws", Path = "/ws", Query = "csrf=" + fixture.Server.CsrfToken };
        await socket.ConnectAsync(address.Uri, token);
        using var connected = await ReadSocketAsync(socket, "ws_connected", token);
        try
        {
            Check(await PostAsync("api/chat/outbox", $$"""{"peerId":"{{slow.Id}}","msgId":"{{first}}","message":"held"}""", token) == HttpStatusCode.OK,
                "The first message must queue.");
            while (true)
            {
                using var update = await ReadSocketAsync(socket, "chat_msg", token);
                if (update.RootElement.GetProperty("data").TryGetProperty("deliveryState", out var state) && state.GetString() == "sending") break;
            }

            using var fast = CancellationTokenSource.CreateLinkedTokenSource(token);
            fast.CancelAfter(TimeSpan.FromSeconds(2));
            Check(await PostAsync("api/chat/outbox", $$"""{"peerId":"{{other.Id}}","msgId":"{{second}}","message":"separate"}""", fast.Token) == HttpStatusCode.OK,
                "A slow send must leave the other conversation's queue available.");
            Check(await PostAsync("api/chat/message/delete", $$"""{"peerId":"{{other.Id}}","msgId":"{{second}}","pendingOnly":true}""", fast.Token) == HttpStatusCode.OK,
                "A slow send must leave pending cancellation available for other conversations.");
            Check(await PostAsync("api/chat/message/delete", $$"""{"peerId":"{{slow.Id}}","msgId":"{{first}}","pendingOnly":true}""", fast.Token) == HttpStatusCode.Conflict,
                "A send already in progress must not be reported as cancelled.");
            Check(await PostAsync("api/chat/message/delete", $$"""{"peerId":"{{slow.Id}}","msgId":"{{first}}"}""", fast.Token) == HttpStatusCode.OK,
                "The in-progress message can be deleted locally.");
            Check(await PostAsync("api/chat/outbox", $$"""{"peerId":"{{slow.Id}}","msgId":"{{first}}","message":"held"}""", fast.Token) == HttpStatusCode.BadRequest,
                "The removed identifier must not be allowed back into the retry queue.");
        }
        finally
        {
            ChatHandler.ActiveChats.TryRemove(slow.Id, out _);
            session.WriteLock.Release();
        }
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);

        async Task<HttpStatusCode> PostAsync(string path, string json, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-QuicPunch-CSRF", fixture.Server.CsrfToken);
            using var response = await client.SendAsync(request, cancellationToken);
            return response.StatusCode;
        }
    }

    private static async Task CheckErrorReportingAsync(StatusFixture fixture, HttpClient client, CancellationToken token)
    {
        const string reports = "api/app/error-reporting";

        async Task<HttpStatusCode> SetAsync(string path, string json, bool authorized = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            if (authorized) request.Headers.Add("X-QuicPunch-CSRF", fixture.Server.CsrfToken);
            using var response = await client.SendAsync(request, token);
            return response.StatusCode;
        }

        Check(await SetAsync(reports, """{"enabled":false}""", authorized: false) == HttpStatusCode.Forbidden &&
            await SetAsync(reports, """{"enabled":"false"}""") == HttpStatusCode.BadRequest &&
            fixture.ReloadPreferences().SendErrorReports == null, "Invalid requests must leave the reporting choice pending.");
        Check(await SetAsync(reports, """{"enabled":false}""") == HttpStatusCode.NoContent,
            "The reporting switch must accept an opt-out.");
        using var status = await GetAsync(client, "api/status", token);
        var settings = status.RootElement.GetProperty("preferences");
        Check(!settings.GetProperty("SendErrorReports").GetBoolean(), "The status must reflect the saved choice.");
        var saved = fixture.ReloadPreferences();
        Check(saved.SendErrorReports == false,
            "The opt-out must survive reopening preferences.");
        Check(await SetAsync(reports, """{"enabled":true}""") == HttpStatusCode.BadRequest &&
            fixture.ReloadPreferences().SendErrorReports == false, "A test host without a reporting destination must preserve the opt-out.");
    }

    private static async Task CheckRouterPortsAsync(StatusFixture fixture, HttpClient client, CancellationToken token)
    {
        const string route = "api/wan/router-ports";
        async Task<HttpStatusCode> PostAsync(string path, string json, bool authorized = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            if (authorized) request.Headers.Add("X-QuicPunch-CSRF", fixture.Server.CsrfToken);
            using var response = await client.SendAsync(request, token);
            return response.StatusCode;
        }

        using (var initial = await GetAsync(client, "api/status", token))
        {
            var ports = initial.RootElement.GetProperty("directNetwork").GetProperty("routerPorts");
            Check(ports.GetProperty("mode").GetString() == "automatic" &&
                ports.GetProperty("state").GetString() == "wan-off" &&
                ports.GetProperty("listenerPort").ValueKind == JsonValueKind.Null &&
                ports.GetProperty("leases").GetArrayLength() == 0 && ports.GetProperty("attempts").GetArrayLength() == 0,
                "The default mode must preserve automatic discovery and report an inactive WAN without leases.");
        }

        const string mobile = "api/wan/mobile-data";
        async Task<bool> SharesAsync()
        {
            using var status = await GetAsync(client, "api/status", token);
            return status.RootElement.GetProperty("directNetwork").GetProperty("largeTransfersOverMobileData").GetBoolean();
        }
        Check(!await SharesAsync() && await PostAsync(mobile, """{"largeTransfers":true}""", authorized: false) == HttpStatusCode.Forbidden &&
            await PostAsync(mobile, """{"largeTransfers":"yes"}""") == HttpStatusCode.BadRequest &&
            !fixture.ReloadPreferences().LargeTransfersOverMobileData, "Large files must leave mobile data alone until its owner allows it.");
        Check(await PostAsync(mobile, """{"largeTransfers":true}""") == HttpStatusCode.NoContent && await SharesAsync() &&
            fixture.ReloadPreferences().LargeTransfersOverMobileData, "Allowing mobile data for large files must apply and persist.");
        Check(await PostAsync(mobile, """{"largeTransfers":false}""") == HttpStatusCode.NoContent && !await SharesAsync() &&
            !fixture.ReloadPreferences().LargeTransfersOverMobileData, "Withdrawing mobile data must apply and persist.");

        Check(await PostAsync(route, """{"mode":"pcp"}""", authorized: false) == HttpStatusCode.Forbidden &&
            await PostAsync(route + "/retry", "{}", authorized: false) == HttpStatusCode.Forbidden &&
            await PostAsync(route, """{"mode":"custom"}""") == HttpStatusCode.BadRequest &&
            fixture.ReloadPreferences().RouterPortMappingMode == RouterPortMappingMode.Automatic,
            "Unauthorized or unknown router settings must leave the automatic mode intact.");
        Check(await PostAsync(route, """{"mode":"disabled"}""") == HttpStatusCode.NoContent &&
            fixture.ReloadPreferences().RouterPortMappingMode == RouterPortMappingMode.Disabled,
            "Disabling router mapping must persist.");
        using (var disabled = await GetAsync(client, "api/status", token))
            Check(disabled.RootElement.GetProperty("directNetwork").GetProperty("routerPorts").GetProperty("state").GetString() == "disabled",
                "HTTP status must distinguish the policy from inactive WAN.");
        Check(await PostAsync(route, """{"mode":"pcp"}""") == HttpStatusCode.NoContent &&
            fixture.ReloadPreferences().RouterPortMappingMode == RouterPortMappingMode.Pcp &&
            await PostAsync(route + "/retry", "{}") == HttpStatusCode.NoContent,
            "The selected protocol must persist and retry must be safe while WAN is inactive.");
    }

    public static Task BenchmarkAsync()
    {
        using var fixture = new StatusFixture();
        foreach (int count in new[] { 0, 50, 500 })
        {
            fixture.SetContacts(count);
            Measure(count, "projection", fixture.ProjectStatus);
            Measure(count, "serialize", () => JsonSerializer.SerializeToUtf8Bytes(fixture.ProjectStatus(), WebUiContext.JsonOptions));
        }

        return Task.CompletedTask;
    }

    private static void Measure(int contactsPerList, string operation, Func<object> action)
    {
        const int sampleCount = 35;
        for (int i = 0; i < 10; i++) action();

        var samples = new double[sampleCount];
        object result = null!;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < samples.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            result = action();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Sort(samples);
        Console.WriteLine(FormattableString.Invariant(
            $"STATUS {operation} peers={contactsPerList} discovered={contactsPerList} p50_ms={samples[17]:F3} p95_ms={samples[33]:F3} allocated_bytes={allocated / samples.Length} json_bytes={(result is byte[] json ? json.Length : 0)}"));
    }

    private static async Task<JsonDocument> GetAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(path, cancellationToken);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
    }

    private static async Task<JsonDocument> ReadSocketAsync(ClientWebSocket socket, string type, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                Check(frame.MessageType == WebSocketMessageType.Text, "Expected a text WebSocket message.");
                message.Write(buffer, 0, frame.Count);
            } while (!frame.EndOfMessage);

            var json = JsonDocument.Parse(message.ToArray());
            if (json.RootElement.GetProperty("type").GetString() == type) return json;
            json.Dispose();
        }
    }

    private static void CheckStunMappings(JsonElement status)
    {
        var mappings = status.GetProperty("stun").GetProperty("exactMappings");
        Check(mappings.EnumerateArray().Select(m => m.GetProperty("endpoint").GetString())
            .SequenceEqual(["[2001:db8::1]:40000", "192.0.2.2:45000", "192.0.2.10:45000"]),
            "STUN mappings must preserve IPv6 endpoints and sort by hits, then numeric IPv4 address.");
        Check(mappings[0].GetProperty("hits").GetInt32() == 3 && mappings[0].GetProperty("address").GetString() == "2001:db8::1",
            "The IPv6 mapping must retain its hit count and unbracketed address.");
    }

    private static void CheckEnvelope(JsonElement root, int available, int discovered, bool expanded)
    {
        Check(root.GetProperty("node").GetProperty("id").ValueKind == JsonValueKind.String, "Missing node identity.");
        foreach (var (current, alias) in new[] {
            ("peers", "availablePeers"), ("quicTelemetry", "quicSessions"), ("discovery", "peerDiscovery"),
            ("tor", "torStatus"), ("wan", "wanStatus"), ("token", "wanToken") })
            Check(JsonElement.DeepEquals(root.GetProperty(current), root.GetProperty(alias)), $"Snapshot alias changed: {alias}.");

        var peers = root.GetProperty("peers");
        var discoveredPeers = root.GetProperty("discoveredPeers");
        Check(peers.GetArrayLength() == available && discoveredPeers.GetArrayLength() == discovered, "Contact counts changed.");
        Check(root.GetProperty("connectedPeers").GetArrayLength() == 0, "Available peers were reported as connected.");
        if (available > 0)
        {
            Check(peers[0].GetProperty("activeTransport").ValueKind == JsonValueKind.Null, "Offline peer transport must be null.");
            Check(discoveredPeers[0].GetProperty("savedName").ValueKind == JsonValueKind.Null, "Unsaved discovered peer must have a null savedName.");
        }

        var messages = root.GetProperty("chatMessages");
        var clipboard = root.GetProperty("clipboardItems");
        Check(messages.GetArrayLength() == (expanded ? 1 : 0) && clipboard.GetArrayLength() == (expanded ? 1 : 0),
            "Chat/clipboard inclusion changed.");
        if (expanded)
            Check(messages[0].GetProperty("msgId").GetString() == "test-message" &&
                clipboard[0].GetProperty("text").GetString() == "test clipboard", "Expanded status returned unexpected data.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed class LocalNetworkPermissionPlatform : IAppPlatform
    {
        public TaskCompletionSource NoticeDelivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool DeliveredError { get; private set; }
        public bool Granted { get; private set; }
        public byte[]? Shared { get; private set; }
        public Task ShareImageAsync(byte[] image, string name) { Shared = image; return Task.CompletedTask; }
        public bool SupportsFirewallDiagnostics => true;
        public Task<QuicNet.Networking.HostFirewallProfile[]> ReadFirewallStatusAsync(CancellationToken token) =>
            Task.FromResult<QuicNet.Networking.HostFirewallProfile[]>([new("Private", "True", "Block", "True")]);
        public bool StartupSupported => false;
        public string Description => "Test platform";
        public void SetStartWithSystem(bool enabled) { }
        public Task NotifyAsync(AppNotice notice, bool desktop, CancellationToken ct)
        {
            if (notice.Message == "Fixture silent error") DeliveredError = true;
            if (notice.Message == "Fixture delivered notice") NoticeDelivered.TrySetResult();
            return Task.CompletedTask;
        }
        public Task PlayRingtoneAsync(int volume, CancellationToken ct) => Task.CompletedTask;
        public LocalNetworkPermissionStatus GetLocalNetworkPermissionStatus() => new(Granted, !Granted, true);
        public Task RequestLocalNetworkPermissionAsync()
        {
            Granted = true;
            return Task.CompletedTask;
        }
    }

    private static async Task CheckSavedEndpointsAsync(StatusFixture fixture, HttpClient client, CancellationToken cancellationToken)
    {
        var store = fixture.OpenPeerStore();
        byte[] certificate = SHA256.HashData("Manual saved endpoints"u8);
        string certHash = Convert.ToBase64String(certificate);
        async Task<HttpStatusCode> SaveAsync(string addresses, string addressMode, ushort[] ports, string portMode, bool lockEndpoints)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/saved-peer-update");
            request.Headers.Add("X-QuicPunch-CSRF", fixture.Server.CsrfToken);
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                certHash, name = "Manual", addresses, addressMode, ports, portMode, lockEndpoints, autoConnect = false
            }), Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, cancellationToken);
            return response.StatusCode;
        }

        Check(await SaveAsync("192.0.2.1, invalid", "Multiple", [5000, 5002], "Range", true) == HttpStatusCode.BadRequest &&
            await SaveAsync("192.0.2.1", "Single", [5002, 5000], "Range", true) == HttpStatusCode.BadRequest &&
            !store.TryGet(certificate, out _), "Invalid endpoints must not partially create a contact.");
        Check(await SaveAsync("192.0.2.1, 2001:db8::1", "Multiple", [5000, 5002], "Range", true) == HttpStatusCode.OK,
            "The endpoint editor could not save a short range and two IPs.");
        using (var status = await GetAsync(client, "api/status", cancellationToken))
        {
            var contact = status.RootElement.GetProperty("savedPeers").EnumerateArray().Single(p => p.GetProperty("certHash").GetString() == certHash);
            Check(!contact.GetProperty("isTrusted").GetBoolean() && contact.GetProperty("lockEndpoints").GetBoolean() && contact.GetProperty("portMode").GetString() == "Range" &&
                contact.GetProperty("addresses").GetArrayLength() == 2 && contact.GetProperty("ports").GetArrayLength() == 2,
                "Status must round-trip the saved address count, range and lock.");
        }
        Check(await SaveAsync("192.0.2.2", "Single", [443, 445], "Multiple", true) == HttpStatusCode.OK &&
            store.TryGet(certificate, out var updated) && updated is { LockEndpoints: true, Trusted: false } &&
            !updated.ConnectionFlags.MultipleIps && updated.ConnectionFlags.PortMode == PortMode.Multiple &&
            updated.Addresses.Single().ToString() == "192.0.2.2",
            "A manual edit must apply while locked, without keeping the old address/port modes.");
        store.Remove(certificate);
    }

    private sealed class StatusFixture : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "quicnet-status-" + Guid.NewGuid().ToString("N"));
        private readonly CancellationTokenSource _lifetime = new();
        private readonly QuicPunch.QuicPunch _node;
        private readonly VoiceCallHandler _voice;
        private readonly SpeedTestHandler _speedTest = new();
        private readonly StatusApiModule _status;
        public WebUiServer Server { get; }
        public string WanFingerprint => Convert.ToHexString(_node.LocalWanCertHash!);
        public string TorFingerprint => Convert.ToHexString(_node.LocalTorCertHash!);
        public AppPreferences ReloadPreferences() => new AppPreferencesStore(Path.Combine(_path, "preferences.json")).Snapshot();

        public PeerStore OpenPeerStore()
        {
            var store = new PeerStore(Path.Combine(_path, "peers.db"), watch: false);
            typeof(QuicPunch.QuicPunch).GetProperty(nameof(_node.PeerStore))!.SetValue(_node, store);
            return store;
        }

        public StatusFixture()
        {
            Fixtures.LoopbackOnlyNetwork.Configure();
            _node = new QuicPunch.QuicPunch(_lifetime.Token, appDataPath: _path, listeningPort: 0);
            _voice = new VoiceCallHandler(_node);
            var preferences = new AppPreferencesStore(Path.Combine(_path, "preferences.json"));
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            Server = new WebUiServer(_node, new ChatHandler(), _voice, _speedTest, preferences, _lifetime, port: port);
            Server.Start();
            _status = (StatusApiModule)typeof(WebUiServer).GetField("_statusModule", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Server)!;
        }

        public void SetDualStackStunMappings()
        {
            _node.NatCoordinator.AddManualSample(IPEndPoint.Parse("192.0.2.10:45000"), 2);
            _node.NatCoordinator.AddManualSample(IPEndPoint.Parse("[2001:db8::1]:40000"), 3);
            _node.NatCoordinator.AddManualSample(IPEndPoint.Parse("192.0.2.2:45000"), 2);
        }

        public void SetContacts(int count)
        {
            ClearContacts();
            for (int i = 0; i < count; i++)
            {
                byte[] activeHash = SHA256.HashData(Encoding.UTF8.GetBytes($"active-{i}"));
                var active = new PeerInfo { Name = $"Peer {i:D4}" }.SetCertificateHash(activeHash);
                _node.AvailablePeers[active.Id] = active;
                byte[] discoveredHash = SHA256.HashData(Encoding.UTF8.GetBytes($"discovered-{i}"));
                string hex = Convert.ToHexString(discoveredHash);
                _node.Discovery.DiscoveredPeers[hex] = new DiscoveredPeerInfo
                {
                    Id = hex,
                    Name = "Discovered Peer",
                    CertHash = discoveredHash,
                    CertHashBase64 = Convert.ToBase64String(discoveredHash),
                    Addresses = ["192.0.2.1"],
                    PortArray = [45001]
                };
            }
        }

        public object ProjectStatus() => _status.GetStatusObject();
        public PeerInfo SetPendingTorContact()
        {
            var peer = new PeerInfo
            {
                Name = "Tor test peer",
                ActiveTransport = QuicPunch.QuicPunch.TransportType.Tor,
                NetworkType = QuicPunch.QuicPunch.NetworkType.Tor
            }.SetCertificateHash(SHA256.HashData("pending Tor contact"u8));
            _node.AvailablePeers[peer.Id] = peer;
            return peer;
        }

        public void TrustContact(PeerInfo peer) => _node.TrustPeer(peer.CertHash);

        public PeerInfo AddTrustedContact(string name)
        {
            var peer = new PeerInfo { Name = name }.SetCertificateHash(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
            _node.AvailablePeers[peer.Id] = peer;
            TrustContact(peer);
            return peer;
        }


        private void ClearContacts()
        {
            foreach (var peer in _node.AvailablePeers.Values) peer.Dispose();
            _node.AvailablePeers.Clear();
            _node.Discovery.DiscoveredPeers.Clear();
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            Server.Stop();
            ClearContacts();
            _speedTest.Dispose();
            _voice.Dispose();
            _node.Dispose();
            _lifetime.Dispose();
            if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
        }
    }
}
