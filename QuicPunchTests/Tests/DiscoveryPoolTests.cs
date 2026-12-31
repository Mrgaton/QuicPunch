// Pools privados de descubrimiento: claves, archivo, lo que ve un relé, quién encuentra a quién, rotación, Tor y API local.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using QuicNet.Protocols;
using QuicNet.Settings;
using QuicNet.WebUi;
using QuicPunch;
using QuicPunch.Discovery;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static class DiscoveryPoolTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static bool Rejects<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    public static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "qp-pools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Keys();
            Announcements();
            Store(root);
            await RelayAsync(root);
            await TogetherAsync(root);
            await RotationAsync(root);
            await NetworksAsync(root);
            await TorCircuitAsync();
            await ApiAsync(root);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Keys()
    {
        var pool = DiscoveryPool.Create("  Amigos \n de\tMadrid ", tor: false);
        var joined = DiscoveryPool.FromInvitation(" " + pool.Invitation() + "\n");
        Check(joined.Id == pool.Id && joined.Name == "Amigos de Madrid" && !joined.Tor && joined.Secret.SequenceEqual(pool.Secret),
            "An invitation carries the secret, the network and a clean name");
        Check(DiscoveryPool.FromInvitation(pool.Invitation(), "Otro").Name == "Otro" && !DiscoveryPool.Create("Amigos", false).Secret.SequenceEqual(pool.Secret),
            "The name is local and two pools with the same name share nothing");

        string code = pool.Invitation();
        int middle = code.Length / 2;
        string altered = code[..middle] + (code[middle] == 'A' ? 'B' : 'A') + code[(middle + 1)..];
        byte[] future = System.Buffers.Text.Base64Url.DecodeFromChars(code.AsSpan(DiscoveryPool.InvitationPrefix.Length));
        future[0] = 2;
        Check(new[] { "", "qp://pool/", "qp://pool/!!!!", code[..^3], altered, code + "AAAA", "qp://" + code[10..], new string('a', 9000),
                DiscoveryPool.InvitationPrefix + System.Buffers.Text.Base64Url.EncodeToString(future) }
            .All(text => Rejects<ArgumentException>(() => DiscoveryPool.FromInvitation(text))) &&
            new[] { "", " \n", new string('a', 41) }.All(name => Rejects<ArgumentException>(() => DiscoveryPool.Create(name, false))),
            "Damaged, truncated, future or foreign invitations and invalid names are rejected");

        var tor = new DiscoveryPool("Amigos", true, pool.Secret);
        var now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        var (room, ends) = pool.RoomAt(now);
        Check(tor.Id != pool.Id && !tor.RoomAt(now).Room.AsSpan().SequenceEqual(room), "The same secret gives unrelated channels on WAN and Tor");
        Check(ends > now && ends <= now.AddDays(1) && pool.RoomAt(ends.AddSeconds(-1)).Room.AsSpan().SequenceEqual(room) &&
            !pool.RoomAt(ends).Room.AsSpan().SequenceEqual(room) && pool.RoomAt(ends).EndsUtc == ends.AddDays(1) &&
            joined.RoomAt(now).Room.AsSpan().SequenceEqual(room), "Every member changes channel at the same instant, once a day");
        Check(Enumerable.Range(0, 8).Select(_ => DiscoveryPool.Create("x", false).RoomAt(now).EndsUtc).Distinct().Count() > 1,
            "Each pool changes at its own hour");
    }

    private static void Announcements()
    {
        byte[] room = DiscoveryPool.Create("x", false).RoomAt(DateTime.UtcNow).Room;
        var random = new Random(7);
        string Text(int length) => string.Concat(Enumerable.Range(0, length).Select(_ => (char)random.Next(33, 127)));
        string small = Text(40), large = Text(1200);
        string first = DiscoveryGroup.SealText(room, small, "author", 2048), second = DiscoveryGroup.SealText(room, large, "author", 2048);
        Check(first.Length == second.Length && DiscoveryGroup.OpenText(room, first, "author", 32768, padded: true) == small &&
            DiscoveryGroup.OpenText(room, second, "author", 32768, padded: true) == large, "The size of an announcement does not tell members apart");
        Check(DiscoveryPool.Presence(room, "AB") == DiscoveryPool.Presence(room, "ab") && DiscoveryPool.Presence(room, "ab") != DiscoveryPool.Presence(room, "ac") &&
            DiscoveryPool.Presence(room, "ab") != DiscoveryPool.Presence(DiscoveryPool.Create("x", false).RoomAt(DateTime.UtcNow).Room, "ab"),
            "The signed presence belongs to one pool and one channel key");
    }

    private static void Store(string root)
    {
        string path = Path.Combine(root, "store.json");
        var pool = DiscoveryPool.Create("Casa", true);
        new DiscoveryPoolStore(path).Update(pools => pools.Add((pool, true)));
        var again = new DiscoveryPoolStore(path).All.Single();
        Check(again.Paused && again.Pool.Id == pool.Id && again.Pool.Tor && !File.Exists(path + ".tmp"), "Pools survive a restart");
        if (!OperatingSystem.IsWindows())
            Check(File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Only the user can read the secrets");

        foreach (string damaged in new[] { "{", "null", "{\"Version\":9,\"Pools\":[]}", "{\"Version\":1,\"Pools\":[{\"Name\":\"x\",\"Tor\":false,\"Secret\":\"AAAA\",\"Paused\":false}]}" })
        {
            File.WriteAllText(path, damaged);
            var store = new DiscoveryPoolStore(path);
            if (store.All.Length != 0 || store.Fault == null || !Rejects<InvalidOperationException>(() => store.Update(pools => pools.Add((pool, false)))) ||
                File.ReadAllText(path) != damaged) throw new Exception("A damaged file was accepted or overwritten: " + damaged);
        }
        Check(true, "A damaged file is reported and never overwritten");
    }

    private static async Task<QP> NodeAsync(string root, string name, string relay)
    {
        var node = new QP(appDataPath: Path.Combine(root, name)) { WanEnabled = false, RunNostrMailbox = false, EnableUpnp = false,
            PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
        node.CurrentPeer.Name = name;
        node.Discovery.NostrRelays = [relay];
        node.Discovery.PoolStagger = TimeSpan.Zero;
        await node.StartAsync();
        node.CurrentPeer.Addresses = [IPAddress.Parse("198.51.100.40")];
        node.CurrentPeer.PortArray = [(ushort)(45000 + name.Length)];
        return node;
    }

    private static DiscoveryPoolStatus Only(QP node) => node.Discovery.Pools.Single();
    private static bool Sees(QP node, QP other) => node.Discovery.Pools.Any(pool => pool.Members.Any(member => member.CertHash.SequenceEqual(other.CurrentPeer.CertHash)));

    private static async Task Until(Func<bool> condition, string what, int seconds = 25)
    {
        var limit = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > limit) throw new TimeoutException("Not reached: " + what);
            await Task.Delay(50);
        }
    }

    private static async Task RelayAsync(string root)
    {
        await using var relay = new DiscoveryPresenceTests.Relay();
        await using var observer = await Observer.OpenAsync(relay.Url);
        using var running = new CancellationTokenSource();
        await using var alice = await NodeAsync(root, "alice", relay.Url);
        await using var bob = await NodeAsync(root, "bob", relay.Url);
        await using var carol = await NodeAsync(root, "carol", relay.Url);
        var id = await alice.Discovery.CreatePoolAsync("Amigos", tor: false);
        string invitation = alice.Discovery.PoolInvitation(id);
        await bob.Discovery.JoinPoolAsync(invitation);
        await carol.Discovery.CreatePoolAsync("Amigos", tor: false);
        await Task.Delay(300);
        Check(relay.Events == 0 && !Only(alice).Running, "With the direct connection off, a WAN pool publishes nothing");

        foreach (var node in new[] { alice, bob, carol }) await node.Discovery.StartPoolsAsync(tor: false, running.Token);
        await Until(() => Sees(alice, bob) && Sees(bob, alice) && relay.Events >= 3, "both members");
        await Task.Delay(500);
        Check(!alice.Discovery.WanNostrDiscoveryEnabled && !Sees(alice, carol) && !Sees(carol, alice) && Only(carol).Members.Length == 0 &&
            carol.Discovery.DiscoveredPeers.IsEmpty, "Members find each other with public discovery off, and nobody else does");
        var found = alice.Discovery.DiscoveredPeers[Convert.ToHexString(bob.CurrentPeer.CertHash)];
        Check(found.IsCertVerified && found.Name == "bob" && Only(alice).Members.Single().Name == "bob" && !alice.IsTrustedPeer(bob.CurrentPeer) &&
            !alice.PeerStore!.TryGet(bob.CurrentPeer.CertHash, out _), "A member is verified, but it is neither trusted nor saved");

        string[] seen = observer.Events.ToArray();
        string everything = string.Join('\n', seen);
        QP[] nodes = [alice, bob, carol];
        Check(seen.Length >= 3 && !nodes.Any(node => everything.Contains(node.CertManager.NostrPublicKeyHex, StringComparison.OrdinalIgnoreCase) ||
                everything.Contains(Convert.ToBase64String(node.CurrentPeer.CertHash)) || everything.Contains(node.GetWanToken())) &&
            !everything.Contains("alice") && !everything.Contains("Amigos"), "The relay never sees names, addresses or the permanent identities");
        var contents = seen.Select(item => JsonDocument.Parse(item).RootElement).ToArray();
        Check(contents.All(item => Convert.TryFromBase64String(item.GetProperty("content").GetString()!, new byte[65536], out _)) &&
            contents.Select(item => item.GetProperty("content").GetString()!.Length).Distinct().Count() == 1,
            "It only sees sealed announcements of the same size");
        // Un miembro malicioso repite el anuncio de otro cuando este ya no está.
        byte[] room = DiscoveryPool.FromInvitation(invitation).RoomAt(DateTime.UtcNow).Room;
        string clear = relay.Contents.Select(item => DiscoveryGroup.OpenText(room, item.Value, item.Key, 32768, padded: true))
            .First(text => text?.Contains("\"alice\"") == true)!;
        Console.WriteLine($"     announcement: {clear.Length} characters clear, {DiscoveryGroup.SealText(room, clear, "x").Length} sealed, {contents[0].GetProperty("content").GetString()!.Length} padded");
        await alice.Discovery.SetPoolPausedAsync(id, true);
        Check(Only(alice) is { Paused: true, Running: false, Members.Length: 0 }, "Pausing closes the channel");
        await using var dave = await NodeAsync(root, "dave", relay.Url);
        await dave.Discovery.JoinPoolAsync(invitation);
        await dave.Discovery.StartPoolsAsync(tor: false, running.Token);
        await Until(() => Sees(dave, bob), "bob, seen by dave");
        int before = relay.Events;
        await using (var attacker = new NostrDiscovery(room, () => clear, scope: "wan") { SealBlock = 2048 })
        {
            await attacker.StartAsync([relay.Url], running.Token);
            await Until(() => relay.Contents.ContainsKey(attacker.PublicKeyHex), "the replayed announcement");
            await Task.Delay(700);
        }
        Check(relay.Events > before && !Sees(dave, alice) && !dave.Discovery.DiscoveredPeers.ContainsKey(Convert.ToHexString(alice.CurrentPeer.CertHash)),
            "A member cannot publish the announcement of another one");

        await alice.Discovery.SetPoolPausedAsync(id, false);
        await Until(() => Sees(dave, alice) && Sees(alice, dave), "alice after resuming");
        Check(true, "Resuming finds the members again");

        // Expulsar a dave.
        var renewedId = await alice.Discovery.RenewPoolAsync(id);
        string renewed = alice.Discovery.PoolInvitation(renewedId);
        await bob.Discovery.LeavePoolAsync(id);
        await bob.Discovery.JoinPoolAsync(renewed, "Los de siempre");
        await Until(() => Sees(alice, bob) && Sees(bob, alice), "bob in the renewed pool");
        await Task.Delay(700);
        Check(renewedId != id && renewed != invitation && !Sees(alice, dave) && Only(bob).Name == "Los de siempre" &&
            Rejects<KeyNotFoundException>(() => alice.Discovery.PoolInvitation(id)), "Renewing the key leaves out whoever lacks the new invitation");

        await bob.Discovery.LeavePoolAsync(renewedId);
        Check(bob.Discovery.Pools.Length == 0 && !File.ReadAllText(((IPeerDiscoveryContext)bob).DiscoveryPoolsPath!).Contains("siempre"),
            "Leaving erases the secret");
        for (int i = 0; i < PeerDiscoveryManager.MaxPoolsPerNetwork; i++) await bob.Discovery.CreatePoolAsync("p" + i, tor: false);
        bool full = false;
        try { await bob.Discovery.CreatePoolAsync("otro", tor: false); } catch (ArgumentException) { full = true; }
        bool repeated = false;
        try { await alice.Discovery.JoinPoolAsync(renewed); } catch (ArgumentException) { repeated = true; }
        Check(full && repeated && await bob.Discovery.CreatePoolAsync("tor", tor: true) != Guid.Empty, "The limit is per network and a pool cannot be repeated");
        running.Cancel();
    }

    // El descubrimiento público y un pool, activos a la vez en el mismo equipo.
    private static async Task TogetherAsync(string root)
    {
        await using var relay = new DiscoveryPresenceTests.Relay();
        using var running = new CancellationTokenSource();
        await using var both = await NodeAsync(root, "both", relay.Url);
        await using var member = await NodeAsync(root, "member", relay.Url);
        await using var stranger = await NodeAsync(root, "stranger", relay.Url);
        await member.Discovery.JoinPoolAsync(both.Discovery.PoolInvitation(await both.Discovery.CreatePoolAsync("Amigos", tor: false)));
        foreach (var node in new[] { both, member }) await node.Discovery.StartPoolsAsync(tor: false, running.Token);
        await stranger.Discovery.SetWanPeerDiscoveryEnabledAsync(true);
        await both.Discovery.SetWanPeerDiscoveryEnabledAsync(true);
        static bool Discovered(QP node, QP other) => node.Discovery.DiscoveredPeers.ContainsKey(Convert.ToHexString(other.CurrentPeer.CertHash));
        for (int i = 0; i < 20 && !(Sees(both, member) && Sees(member, both) && Discovered(both, stranger) && Discovered(stranger, both)); i++)
        {
            await stranger.Discovery.PublishWanNostrDiscoveryAsync(running.Token);
            await both.Discovery.PublishWanNostrDiscoveryAsync(running.Token);
            await Task.Delay(1100);
        }
        Check(Sees(both, member) && Sees(member, both) && Discovered(both, stranger) && Discovered(stranger, both),
            "Public discovery and a pool work at the same time");
        Check(!Discovered(stranger, member) && !Discovered(member, stranger) && relay.Contents[both.CertManager.NostrPublicKeyHex].StartsWith('{') &&
            !relay.Contents[both.CertManager.NostrPublicKeyHex].Contains("\"author\""), "The public announcement is unchanged and does not reveal the pool");
        await both.Discovery.LeavePoolAsync(Only(both).Id);
        Check(both.Discovery.WanNostrDiscovery is { IsRunning: true }, "Leaving the pool leaves public discovery running");
        running.Cancel();
    }

    private static async Task RotationAsync(string root)
    {
        await using var relay = new DiscoveryPresenceTests.Relay();
        using var running = new CancellationTokenSource();
        await using var a = await NodeAsync(root, "rotate-a", relay.Url);
        await using var b = await NodeAsync(root, "rotate-b", relay.Url);
        string invitation = a.Discovery.PoolInvitation(await a.Discovery.CreatePoolAsync("Diario", tor: false));
        await b.Discovery.JoinPoolAsync(invitation);
        // Faltan ocho segundos para el cambio de día del pool.
        var pool = DiscoveryPool.FromInvitation(invitation);
        var ahead = pool.RoomAt(DateTime.UtcNow).EndsUtc - DateTime.UtcNow - TimeSpan.FromSeconds(8);
        a.Discovery.PoolClock = b.Discovery.PoolClock = () => DateTime.UtcNow + ahead;
        byte[] today = pool.RoomAt(DateTime.UtcNow + ahead).Room, tomorrow = pool.RoomAt(DateTime.UtcNow + ahead + TimeSpan.FromSeconds(20)).Room;
        foreach (var node in new[] { a, b }) await node.Discovery.StartPoolsAsync(tor: false, running.Token);
        await Until(() => Sees(a, b) && Sees(b, a), "both before the change");
        string[] Authors(byte[] room) => relay.Contents.Where(item => DiscoveryGroup.OpenText(room, item.Value, item.Key, 32768, padded: true) != null)
            .Select(item => item.Key).ToArray();
        string[] first = Authors(today);
        Check(first.Length == 2 && Authors(tomorrow).Length == 0, "Before the change both use today's channel");
        await Until(() => Authors(tomorrow).Length == 2, "tomorrow's channel");
        var changed = DateTime.UtcNow;
        Check(!first.Intersect(Authors(tomorrow)).Any(), "The new day uses another channel, another cipher and other Nostr keys");
        await Until(() => new[] { a, b }.All(node => Only(node).Members.Single().LastSeenUtc > changed.AddSeconds(-3) && Only(node).ConnectedRelays == 1), "both after the change");
        Check(true, "Members keep finding each other after the change");
        running.Cancel();
    }

    private static async Task NetworksAsync(string root)
    {
        await using var relay = new DiscoveryPresenceTests.Relay();
        using var running = new CancellationTokenSource();
        await using var node = await NodeAsync(root, "networks", relay.Url);
        await node.Discovery.CreatePoolAsync("Por Tor", tor: true);
        await node.Discovery.StartPoolsAsync(tor: false, running.Token);
        await Task.Delay(300);
        Check(!Only(node).Running && relay.Events == 0, "Starting the direct connection does not start a Tor pool");
        // Red marcada como lista, pero sin Tor: el canal debe fallar cerrado.
        await node.Discovery.StartPoolsAsync(tor: true, running.Token);
        await Task.Delay(1500);
        Check(Only(node) is { Running: true, ConnectedRelays: 0 } && relay.Events == 0, "Without Tor a Tor pool never falls back to a direct connection");
        await node.Discovery.StopPoolsAsync(tor: true);
        Check(!Only(node).Running, "Stopping Tor stops its pools");
        running.Cancel();
    }

    private static async Task TorCircuitAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        try
        {
            var greeting = Task.Run(async () =>
            {
                using var client = await proxy.AcceptTcpClientAsync(deadline.Token);
                var stream = client.GetStream();
                var hello = new byte[3];
                await stream.ReadExactlyAsync(hello, deadline.Token);
                await stream.WriteAsync(new byte[] { 5, 2 }, deadline.Token);
                var auth = new byte[2 + 9 + 1];
                await stream.ReadExactlyAsync(auth, deadline.Token);
                var password = new byte[auth[^1]];
                await stream.ReadExactlyAsync(password, deadline.Token);
                return (Method: hello[2], Password: Encoding.UTF8.GetString(password));
            }, deadline.Token);
            using var http = new HttpClient(SecureNetwork.CreateRelayHandler(
                new WebProxy($"socks5://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}"), "pool:prueba"));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var request = http.GetAsync("https://192.0.2.1/", stop.Token);
            var seen = await greeting;
            // El proxy de prueba no llega a conectar: la petición se abandona.
            stop.Cancel();
            try { using var response = await request; } catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
            Check(seen is { Method: 2, Password: "pool:prueba" }, "A Tor pool asks for circuits of its own");
        }
        finally { proxy.Stop(); }
    }

    private static async Task ApiAsync(string root)
    {
        string directory = Path.Combine(root, "api");
        Directory.CreateDirectory(directory);
        using var stop = new CancellationTokenSource();
        await using var node = new QP(appDataPath: directory) { WanEnabled = false, EnableUpnp = false };
        using var voice = new VoiceCallHandler(node);
        using var speed = new SpeedTestHandler();
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var server = new WebUiServer(node, new ChatHandler(), voice, speed, new AppPreferencesStore(Path.Combine(directory, "ui-settings.json")), stop, port: port);
        server.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new(server.Url) };
            http.SignIn(server);
            async Task<(HttpStatusCode Status, JsonElement Body, string Text)> Send(string? json)
            {
                using var response = json == null ? await http.GetAsync("api/pools")
                    : await http.PostAsync("api/pools", new StringContent(json, Encoding.UTF8, "application/json"));
                string text = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode && response.Headers.CacheControl?.NoStore != true) throw new Exception("Pool responses may be cached");
                return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone(), text);
            }
            Check((await Send("{\"action\":\"create\",\"name\":\"Casa\",\"network\":\"wan\"}")).Status == HttpStatusCode.Forbidden && node.Discovery.Pools.Length == 0,
                "Changes need the CSRF token");
            http.DefaultRequestHeaders.Add("X-QuicPunch-CSRF", server.CsrfToken);
            var created = await Send("{\"action\":\"create\",\"name\":\"Casa <b>\",\"network\":\"wan\"}");
            string invitation = created.Body.GetProperty("invitation").GetString()!, id = created.Body.GetProperty("id").GetString()!;
            var listed = await Send(null);
            var item = listed.Body.GetProperty("pools").EnumerateArray().Single();
            Check(created.Status == HttpStatusCode.OK && item.GetProperty("id").GetString() == id && item.GetProperty("name").GetString() == "Casa <b>" &&
                item.GetProperty("network").GetString() == "wan" && !item.GetProperty("networkActive").GetBoolean() &&
                !listed.Text.Contains(invitation[12..]) && !listed.Text.Contains("invitation"), "The list never includes the secret");
            var preview = await Send($"{{\"action\":\"preview\",\"invitation\":\"{invitation}\"}}");
            Check(preview.Body.GetProperty("member").GetBoolean() && preview.Body.GetProperty("network").GetString() == "wan" &&
                (await Send($"{{\"action\":\"invite\",\"id\":\"{id}\"}}")).Body.GetProperty("invitation").GetString() == invitation,
                "Preview and invite describe the same pool");
            string other = DiscoveryPool.Create("Tor", true).Invitation();
            var joined = await Send($"{{\"action\":\"join\",\"invitation\":\"{other}\"}}");
            Check(joined.Body.GetProperty("pools").GetArrayLength() == 2 && (await Send($"{{\"action\":\"pause\",\"id\":\"{id}\"}}")).Body.GetProperty("pools")
                .EnumerateArray().Single(pool => pool.GetProperty("id").GetString() == id).GetProperty("paused").GetBoolean(), "Joining and pausing return the new state");
            var renewed = await Send($"{{\"action\":\"renew\",\"id\":\"{id}\"}}");
            Check(renewed.Body.GetProperty("id").GetString() != id && renewed.Body.GetProperty("invitation").GetString() != invitation &&
                (await Send($"{{\"action\":\"leave\",\"id\":\"{id}\"}}")).Status == HttpStatusCode.NotFound, "Renewing replaces the pool");
            var bad = new List<HttpStatusCode>();
            foreach (string body in new[] { "{\"action\":\"create\",\"name\":\"x\"}", "{\"action\":\"create\",\"name\":\"\",\"network\":\"tor\"}", "{\"action\":\"join\",\"invitation\":\"qp://pool/AAAA\"}",
                "{\"action\":\"borrar\"}", "[]", "{\"action\":\"leave\",\"id\":\"x\"}", $"{{\"action\":\"join\",\"invitation\":\"{other}\"}}" }) bad.Add((await Send(body)).Status);
            Check(bad.All(status => status == HttpStatusCode.BadRequest), "Invalid changes are explained with a 400");
        }
        finally { stop.Cancel(); server.Stop(); }
    }

    // Alguien ajeno conectado al mismo relé, que lo escucha todo.
    private sealed class Observer : IAsyncDisposable
    {
        private readonly ClientWebSocket _socket = new();
        private Task _reader = Task.CompletedTask;
        internal ConcurrentQueue<string> Events { get; } = new();

        internal static async Task<Observer> OpenAsync(string url)
        {
            var observer = new Observer();
            await observer._socket.ConnectAsync(new Uri(url), default);
            observer._reader = observer.ReadAsync();
            return observer;
        }

        private async Task ReadAsync()
        {
            var buffer = new byte[65536];
            try
            {
                while (true)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult part;
                    do
                    {
                        part = await _socket.ReceiveAsync(buffer, default);
                        message.Write(buffer, 0, part.Count);
                    } while (!part.EndOfMessage);
                    using var json = JsonDocument.Parse(message.ToArray());
                    Events.Enqueue(json.RootElement[2].GetRawText());
                }
            }
            catch (Exception ex) when (ex is WebSocketException or JsonException or OperationCanceledException or ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _socket.Abort();
            await _reader;
            _socket.Dispose();
        }
    }
}
