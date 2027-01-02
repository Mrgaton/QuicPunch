// El archivo .conf de una red, las reglas y los límites que describe, y lo que pasa al editarlo, importarlo y exportarlo.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using QuicNet.Administration;
using QuicNet.Hosting;
using QuicNet.Protocols;
using QuicNet.Serialization;
using QuicNet.Updates;
using QuicNet.Vpn;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static class VpnConfigTests
{
    private const string Own = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Ana = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
    private const string Luis = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
    private static void Check(bool value, string label) { if (!value) throw new Exception(label); Console.WriteLine("[PASS] " + label); }
    private static void Rejects(Action action, string message, string label)
    {
        try { action(); }
        catch (InvalidDataException ex) { Check(ex.Message.Contains(message, StringComparison.OrdinalIgnoreCase), $"{label} ({ex.Message})"); return; }
        throw new Exception(label);
    }

    public static async Task RunAsync()
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        TestRules();
        TestFlows();
        TestLimits();
        TestPathMtu();
        TestTerms();
        TestFile();
        TestSettings();
        string root = Path.Combine(Path.GetTempPath(), "quicnet-vpn-config-" + Guid.NewGuid().ToString("N"));
        try { await TestWorkspaceAsync(root); }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void TestRules()
    {
        var rules = VpnAccessRules.Parse("udp/27000-27050, TCP/22 icmp");
        Check(rules.ToString() == "icmp, tcp/22, udp/27000-27050" && rules.Allows(6, 22) && !rules.Allows(6, 23) && !rules.Allows(17, 22) &&
            rules.Allows(17, 27050) && !rules.Allows(17, 27051) && rules.Allows(1, 0) && !rules.Allows(47, 0), "rules allow only what they name");
        Check(VpnAccessRules.Parse("all").Allows(47, 0) && !VpnAccessRules.Parse("none").Allows(1, 0) && VpnAccessRules.Parse("tcp").Allows(6, 65535), "all, none and whole protocols");
        foreach (string wrong in new[] { "", "tcp/0", "tcp/70000", "tcp/20-10", "icmp/1", "all, tcp/22", "gre", "tcp/22/23" })
            Rejects(() => VpnAccessRules.Parse(wrong), "", $"«{wrong}» is rejected");
    }

    private static void TestFlows()
    {
        const string me = "10.0.0.1", other = "10.0.0.2";
        long now = 1_000_000;
        var filter = new VpnFlowFilter(VpnAccessRules.None);
        bool In(byte[] data) { if (!Ipv4Packet.TryRead(data, out var packet)) throw new Exception("The test packet is invalid."); return filter.Inbound(data, packet, now); }
        void Out(byte[] data, bool discovery = false) { Ipv4Packet.TryRead(data, out var packet); filter.Outbound(data, packet, discovery, now); }
        byte[] Tcp(string from, string to, ushort source, ushort target) => VpnPolicyTests.Packet(from, to, source, target, 40, 6);

        Check(!In(Tcp(other, me, 5000, 22)), "nothing enters without a rule");
        Out(Tcp(me, other, 6000, 443));
        Check(In(Tcp(other, me, 443, 6000)) && !In(Tcp(other, me, 443, 6001)) && !In(Tcp(other, me, 444, 6000)) && !In(Tcp("10.0.0.3", me, 443, 6000)),
            "only the answer to a flow opened here enters");
        now += 13 * 60_000;
        Check(!In(Tcp(other, me, 443, 6000)), "an idle flow expires");

        filter.Rules = VpnAccessRules.Parse("tcp/22");
        Check(In(Tcp(other, me, 5000, 22)), "a permitted port is reachable");
        Out(Tcp(me, other, 22, 5000));
        filter.Rules = VpnAccessRules.None;
        Check(!In(Tcp(other, me, 5000, 22)), "withdrawing a rule cuts what it had opened, even after answering");

        Out(VpnPolicyTests.Packet(me, "10.0.0.255", 7777, 27015), discovery: true);
        Check(In(VpnPolicyTests.Packet(other, me, 27016, 7777)) && !In(VpnPolicyTests.Packet(other, me, 27016, 7778)), "answers to a game search enter from any port");

        byte[] Ping(string from, string to, byte type) { var data = VpnPolicyTests.Packet(from, to, 0, 0, 28, 1); data[20] = type; data[21] = 0; data[24] = 7; return data; }
        Check(!In(Ping(other, me, 8)) && !In(Ping(other, me, 0)), "ping needs its rule");
        Out(Ping(me, other, 8));
        Check(In(Ping(other, me, 0)), "but our own ping gets its answer");

        Out(Tcp(me, other, 6100, 443));
        byte[] Unreachable(ushort source)
        {
            var error = VpnPolicyTests.Packet(other, me, 0, 0, 56, 1);
            error[20] = 3; error[21] = 4;
            Tcp(me, other, source, 443).AsSpan(0, 28).CopyTo(error.AsSpan(28));
            return error;
        }
        Check(In(Unreachable(6100)) && !In(Unreachable(6101)), "a size error enters only if it is about a flow of ours");

        filter.Rules = VpnAccessRules.Parse("udp/9000");
        byte[] Fragment(ushort port, ushort id, int offset, bool more)
        {
            var data = VpnPolicyTests.Packet(other, me, 9100, port, 36);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4), id);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(6), (ushort)(offset | (more ? 0x2000 : 0)));
            data.AsSpan(10, 2).Clear();
            uint sum = 0; for (int index = 0; index < 20; index += 2) sum += BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index));
            while (sum >> 16 != 0) sum = (sum & 65535) + (sum >> 16);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(10), (ushort)~sum);
            return data;
        }
        Check(In(Fragment(9000, 1, 0, true)) && In(Fragment(0, 1, 2, false)) && !In(Fragment(9001, 2, 0, true)) && !In(Fragment(0, 2, 2, false)), "later fragments follow the first one");

        filter.Rules = VpnAccessRules.Parse("udp");
        for (int port = 1; port <= 20_000; port++) In(VpnPolicyTests.Packet(other, me, (ushort)port, 53));
        filter.Rules = VpnAccessRules.None;
        Out(Tcp(me, other, 6200, 443));
        Check(In(Tcp(other, me, 443, 6200)), "a member that fills its table cannot block our own connections");
    }

    private static void TestLimits()
    {
        long second = Stopwatch.Frequency, now = 10 * second;
        var bucket = new VpnRateBucket(TimeSpan.FromMilliseconds(250));
        Check(bucket.TryTake(1_000_000, now), "no limit by default");
        bucket.Limit = 8_000_000; // 1 MB/s
        now = Stopwatch.GetTimestamp();
        int accepted = 0;
        for (int step = 0; step < 2000; step++) { now += second / 500; if (bucket.TryTake(5000, now)) accepted += 5000; }
        Check(accepted is > 3_950_000 and < 4_300_000, $"4 s at 2.5 MB/s are cut to the limit ({accepted})");
        Check(VpnRateBucket.Strictest(0, 5) == 5 && VpnRateBucket.Strictest(5, 0) == 5 && VpnRateBucket.Strictest(5, 3) == 3 && VpnRateBucket.Strictest(0, 0) == 0, "the stricter limit wins");
        var slow = new VpnRateBucket(TimeSpan.FromMilliseconds(50)) { Limit = 64_000 };
        Check(slow.TryTake(9000), "a packet of any size fits in the slowest limit");

        var zone = new VpnRateBucket(TimeSpan.FromMilliseconds(50));
        var shaper = new VpnShaper(zone, CancellationToken.None);
        Check(!shaper.IsNeeded, "without limits nothing is queued");
        shaper.Peer.Limit = 2_000_000;
        var order = new List<int>();
        using var done = new ManualResetEventSlim();
        long started = Stopwatch.GetTimestamp();
        for (int index = 0; index < 40; index++) { int value = index; if (!shaper.Enqueue(1250, () => { order.Add(value); if (value == 39) done.Set(); })) throw new Exception("The queue is too short."); }
        Check(!shaper.Enqueue(9000, () => { }), "a full queue drops instead of growing");
        Check(done.Wait(3000) && order.SequenceEqual(Enumerable.Range(0, 40)) && Stopwatch.GetElapsedTime(started).TotalMilliseconds > 90, "uploads leave in order and spaced out");
    }

    private static void TestPathMtu()
    {
        var path = new VpnPathMtu();
        Check(path.Fit(1420) == 1420, "an unknown path uses the chosen size");
        path.Sample(1180, 0);
        Check(path.Fit(1420) == 1420, "a path too small for IP is left to the transport");
        path.Sample(1390, 1000);
        Check(path.Fit(1420) == 1390 && path.Fit(1300) == 1300, "a discovered path applies at once, under the chosen size");
        path.Sample(1300, 2000); path.Sample(1390, 3000); path.Sample(1300, 4000); path.Sample(1300, 13_000);
        Check(path.Value == 1390, "a brief drop is ignored");
        path.Sample(1300, 14_001);
        Check(path.Value == 1300, "a lasting one is followed");
    }

    private static void TestTerms()
    {
        var settings = new VpnZoneSettings { Allow = "icmp, tcp/22", DownloadLimit = 5_000_000, Forward = ["192.168.50.0/24"], Peers = [new() { Identity = Ana, DownloadLimit = 2_000_000 }] };
        var frame = VpnTrafficTerms.From(settings, Ana).Encode(Guid.NewGuid()).AsSpan(SignedVpnZone.ZoneIdLength).ToArray();
        var terms = VpnTrafficTerms.Decode(frame)!;
        Check(terms is { ReceiveLimit: 2_000_000, Access: "icmp, tcp/22", Uses.Length: 0 } && terms.Offer(Ipv4Prefix.Address("192.168.50.7")) && !terms.Offer(Ipv4Prefix.Address("192.168.51.7")), "terms survive the trip");
        Check(!Ipv4Packet.TryRead(frame, out _), "an older version cannot take them for a packet");
        foreach (int length in new[] { 0, 1, 5, 12, 15 }) Check(VpnTrafficTerms.Decode(frame.AsSpan(0, length)) == null || length >= 17, "short terms are not an agreement");
        byte[] Altered(int index, byte value) { var copy = frame.ToArray(); copy[index] = value; return copy; }
        Check(VpnTrafficTerms.Decode(Altered(1, 9)) == null && VpnTrafficTerms.Decode(Altered(10, 200)) == null && VpnTrafficTerms.Decode(Altered(16, 33)) == null &&
            VpnTrafficTerms.Decode(Altered(15, 9)) == null && VpnTrafficTerms.Decode(Altered(frame.Length - 1, (byte)'x')) == null, "altered terms are not an agreement either");
    }

    private static VpnZone SampleZone() => new(Guid.NewGuid(), "Casa", VpnZoneKind.Services, "10.20.0.0/24", Own, 3, DateTimeOffset.UtcNow.AddDays(7), false,
        [new(Own, "Servidor", "10.20.0.1", true), new(Ana, "Ana", "10.20.0.2", true), new(Luis, "Luis # \"2\"", "10.20.0.3", false)]);

    private static void TestFile()
    {
        var zone = SampleZone();
        var until = new DateTimeOffset(2030, 2, 1, 18, 30, 0, TimeSpan.Zero);
        var settings = new VpnZoneSettings
        {
            Allow = "icmp, tcp/443", UploadLimit = 50_000_000, Forward = ["192.168.50.0/24"],
            Peers = [new() { Identity = Ana, Until = until, Allow = "tcp/22", DownloadLimit = 1_500_000, Mtu = 1380, From = ["203.0.113.0/24"], Forward = [] }, new() { Identity = Luis, Blocked = true }]
        }.Normalize(zone, Own);
        string text = VpnConfigFile.Write(zone, settings, 1400, Own);
        var read = VpnConfigFile.Read(text);
        Check(read.Settings.Normalize(zone, Own).Same(settings) && read is { Name: "Casa", Mtu: 1400, Address: "10.20.0.1", Subnet: "10.20.0.0/24" } && read.Id == zone.Id && read.Owner == Own &&
            read.Peers.Select(peer => (peer.Identity, peer.Name, peer.Address)).SequenceEqual([(Ana, "Ana", "10.20.0.2"), (Luis, "Luis # \"2\"", "10.20.0.3")]), "a file says everything about its network and is read back unchanged");
        Check(!text.Contains("PrivateKey") && text.Contains("[Interface]") && text.Contains("AllowedIPs = 10.20.0.2/32"), "it looks like WireGuard and holds no key");

        string mine = "# Mi red\n" + text.Replace("Allow = icmp, tcp/443", "Allow = icmp, tcp/443   # web").Replace("[Peer]\nName = Ana", "# el portátil\n[Peer]\nName = Ana");
        string merged = VpnConfigFile.Write(zone, settings with { Allow = "icmp", Forward = [] }, 1400, Own, previous: mine);
        Check(merged.StartsWith("# Mi red\n") && merged.Contains("Allow = icmp # web\n") && !merged.Contains("192.168.50.0") && merged.Contains("# el portátil"), "saving from the application keeps the user's comments");
        Check(VpnConfigFile.Write(zone, settings, 1400, Own, previous: mine) == mine, "and changes nothing when nothing changed");
        var fewer = zone with { Members = zone.Members[..2] };
        Check(!VpnConfigFile.Write(fewer, settings, 1400, Own, previous: mine).Contains(Luis) && VpnConfigFile.Write(zone, settings, 1400, Own, previous: VpnConfigFile.Write(fewer, settings, 1400, Own)).Contains(Luis), "members come and go");

        var hostile = zone with { Members = [zone.Members[0], zone.Members[1] with { Name = "x\nAllow = all\n[Peer]" }] };
        Check(VpnConfigFile.Read(VpnConfigFile.Write(hostile, VpnZoneSettings.Default, 1420, Own)) is { Peers: [{ Settings.Allow: null }] }, "a member's name cannot write rules in the file");

        void Bad(string from, string to, string message) => Rejects(() => VpnConfigFile.Read(text.Replace(from, to)), message, $"{to.ReplaceLineEndings(" ")}");
        Bad("MTU = 1400", "MTU = 1400\nDNS = 1.1.1.1", "no existe");
        Bad("MTU = 1400", "MTU = 1400\nMTU = 1300", "repetida");
        Bad("MTU = 1400", "MTU = 20", "línea 5");
        Bad("MTU = 1400", "PrivateKey = abc", "WireGuard");
        Bad("UploadLimit = 50M", "UploadLimit = mucho", "velocidad");
        Bad("10.20.0.2/32", "10.20.0.2/32, 10.20.0.9/32", "una IP");
        Bad(Luis, Ana, "dos veces");
        Bad(Ana, "1234", "64 dígitos");
        Bad("[Zone]", "[Zonas]", "no es una sección");
        Rejects(() => VpnConfigFile.Read("hola"), "Línea 1", "text that is not a file");
        Check(VpnZoneSettings.ParseLimit("2.5M") == 2_500_000 && VpnZoneSettings.FormatLimit(2_500_000) == "2500K" && VpnZoneSettings.ParseLimit("1G") == 1_000_000_000, "speeds are easy to write");
    }

    private static void TestSettings()
    {
        var zone = SampleZone();
        void Bad(VpnZoneSettings settings, string message, string label) => Rejects(() => settings.Normalize(zone, Own), message, label);
        Bad(new() { Forward = ["10.20.0.0/16"] }, "fuera de", "the VPN's own subnet cannot be shared as another network");
        Bad(new() { Peers = [new() { Identity = Ana, Routes = ["192.168.9.0/24"] }, new() { Identity = Luis, Routes = ["192.168.9.0/24"] }] }, "no sabría", "a network goes through one member only");
        Bad(new() { Forward = ["192.168.50.0/24"], Peers = [new() { Identity = Ana, Routes = ["0.0.0.0/0"] }] }, "no ambas", "using and sharing networks are not mixed in one zone");
        Bad(new() { UploadLimit = 10 }, "velocidad", "absurd limits are rejected");
        var kept = new VpnZoneSettings { Peers = [new() { Identity = new('D', 64), Blocked = true, Routes = ["192.168.9.0/24"] }, new() { Identity = new('E', 64), Until = DateTimeOffset.UtcNow }] }.Normalize(zone, Own);
        Check(kept.Peers is [{ Blocked: true, Routes.Length: 0 }], "of someone who is no longer a member only the block remains");

        var old = JsonSerializer.Deserialize("""{"Gateway":"%","Routes":["0.0.0.0/0"],"Forward":false}""".Replace("%", Ana), SharedJsonContext.Default.VpnZoneRouting)!.Convert();
        Check(old.Installed is ["0.0.0.0/0"] && old.Peer(Ana).Routes is ["0.0.0.0/0"] && old.Allow == "all", "routes saved by an earlier version stay in force");
    }

    private sealed class ZonesHost(QP node, VpnZoneWorkspace zones) : IEngineHost
    {
        public QP Node => node;
        public bool Configured => true;
        public bool Attended => false;
        public SystemAdminHandler System => throw new NotSupportedException();
        public AdminAccessHandler Verification => throw new NotSupportedException();
        public AutoUpdateService? Updates => null;
        public VpnZoneWorkspace? Zones => zones;
        public Task SetupAsync(HeadlessSetup choices) => throw new NotSupportedException();
    }

    private static async Task<QP> Node(string path)
    {
        var node = new QP(appDataPath: path) { EnableUpnp = false };
        node.Discovery.NostrRelays = ["ws://127.0.0.1:9"];
        node.Discovery.WanNostrDiscoveryEnabled = false; node.Discovery.TorNostrDiscoveryEnabled = false;
        node.Discovery.LanDiscoveryPort = 0;
        await node.StartAsync(); await node.Mailbox.StopAsync();
        return node;
    }

    private static async Task TestWorkspaceAsync(string root)
    {
        await using var owner = await Node(Path.Combine(root, "owner"));
        await using var member = await Node(Path.Combine(root, "member"));
        var (server, client) = (new VpnZoneWorkspace(owner), new VpnZoneWorkspace(member));
        string folder = Path.Combine(owner.NodeAppDataPath, "vpn");
        VpnZoneCommand Order(string action, Guid id, long revision = 0, string? config = null, string? file = null, string? identity = null, string? name = null, string? address = null) =>
            new(action, id, revision, name, 0, null, address, identity, null, false, 0, Config: config, File: file);
        VpnZoneSnapshot Item(VpnZoneWorkspace from, Guid id) => from.Snapshot().Single(item => item.Zone.Id == id);

        // De un archivo escrito a mano a una red en marcha.
        string subnet = server.GetView().Suggestions[0].Replace(".0/24", "");
        string written = $"# Hecho a mano\n[Interface]\nAddress = {subnet}.1/24\nAllow = icmp, tcp/22\n\n[Peer]\nName = Ana\nIdentity = {client.LocalIdentity}\nAllowedIPs = {subnet}.20/32\nUploadLimit = 20M\n\n[Peer]\nIdentity = {Luis}\n";
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Casa.conf"), written);
        Check(server.GetView().NewFiles is ["Casa.conf"], "a file dropped in the folder is offered");
        var preview = server.PreviewConfig(server.ReadNewFile("Casa.conf").Text, "Casa.conf");
        Check(preview is { Kind: "create", Name: "Casa" } && preview.Changes.Count(change => change.Level == "add") == 3 && server.Snapshot().Length == 0, "and explained before doing anything");
        var id = server.Execute(Order("import", Guid.Empty, 0, written, "Casa.conf")).Id;
        var zone = Item(server, id);
        Check(zone.File == "Casa.conf" && zone.Zone.Members.Length == 3 && zone.Zone.Members[1].Address == $"{subnet}.20" && zone.Settings.Peer(client.LocalIdentity).UploadLimit == 20_000_000 &&
            !zone.Zone.AllowAddressRequests && server.GetView() is { NewFiles.Length: 0, Zones: [{ FileChanged: false }] }, "it becomes a network with those members and addresses");
        string path = Path.Combine(folder, "Casa.conf"), saved = File.ReadAllText(path);
        Check(saved.StartsWith("# Hecho a mano\n") && saved.Contains(id.ToString()) && saved.Contains(Luis), "its file is completed without losing the comments");

        // Lo mismo desde un terminal: ver, apagar, revisar un archivo y exportar.
        var commands = new EngineCommands(new ZonesHost(owner, server));
        async Task<ControlReply> Run(params string[] args) => await commands.ExecuteAsync(["vpn", .. args], default);
        var reply = await Run();
        Check(reply.Code == 0 && reply.Text.Contains("Casa") && reply.Text.Contains("0 de 2 conectados"), "the terminal lists the networks");
        Check((await Run("down", "casa")).Code == 0 && !Item(server, id).Enabled && (await Run("up", "Casa.conf")).Code == 0 && Item(server, id).Enabled, "and switches them off and on");
        Check((await Run("show", "casa")).Text.Contains($"{subnet}.20") && (await Run("export", "casa", "Ana")).Text.Contains("Invitation = qzone1."), "shows its members and prepares the file of one");
        string before = File.ReadAllText(path);
        File.WriteAllText(path, before.Replace($"{subnet}.20/32", $"{subnet}.21/32"));
        Check((await Run("check")).Text.Contains($"{subnet}.21") && Item(server, id).Zone.Members[1].Address == $"{subnet}.20", "a check explains the edit and applies nothing");
        File.WriteAllText(path, before.Replace("Allow = icmp, tcp/22", "Allow = tcp/99999"));
        Check(await Run("reload") is { Code: 1 } wrong && wrong.Text.Contains("Línea") && Item(server, id).Settings.Allow == "icmp, tcp/22", "a wrong file names its line and applies nothing");
        File.WriteAllText(path, before);
        Rejects(() => Run("up", "otra").GetAwaiter().GetResult(), "No hay ninguna red", "an unknown network is an error");
        Check((await Run("nada")).Code == 2, "and an unknown order shows the help");

        // Editarlo por fuera no aplica nada hasta que se aprueba, ni se pierde si la aplicación guarda entretanto.
        File.WriteAllText(path, saved.Replace("Allow = icmp, tcp/22", "Allow = icmp").Replace($"{subnet}.20/32", $"{subnet}.30/32"));
        server.Execute(Order("allow-address-requests", id, 1));
        Check(server.GetView().Zones.Single().FileChanged && Item(server, id).Settings.Allow == "icmp, tcp/22" && File.ReadAllText(path).Contains($"{subnet}.30/32"), "an edit waits for approval and is not overwritten");
        var pending = server.ReadConfig(id);
        preview = server.PreviewConfig(pending.Text, pending.File);
        Check(pending.Changed && preview is { Kind: "update", Revision: 2 } && preview.Changes.Length == 2, "the review lists exactly the two differences");
        Rejects(() => server.Execute(Order("import", id, 1, pending.Text, pending.File)), "ha cambiado", "a review made over an older list does not apply");
        server.Execute(Order("import", id, 2, pending.Text, pending.File));
        Check(Item(server, id) is { Settings.Allow: "icmp", Zone.Revision: 3 } applied && applied.Zone.Members[1].Address == $"{subnet}.30" && !server.GetView().Zones.Single().FileChanged, "approving it applies both in a single revision");
        File.WriteAllText(path, "basura");
        server.Execute(Order("discard-file", id));
        Check(!server.GetView().Zones.Single().FileChanged && VpnConfigFile.Read(File.ReadAllText(path)).Id == id, "the edit can also be discarded");

        // El archivo que se entrega a un miembro lo convierte en miembro y nada más.
        server.Execute(new("settings", id, 3, null, 0, null, null, null, null, false, 0, new() { Forward = ["192.0.2.0/24"] }));
        string handed = server.ReadConfig(id, client.LocalIdentity).Text;
        Rejects(() => server.PreviewConfig(handed), "este equipo", "the exported file is useless on the wrong computer");
        preview = client.PreviewConfig(handed);
        Check(preview.Kind == "join" && preview.Changes.Any(change => change.Level == "warn" && change.Text.Contains("192.0.2.0/24")) && client.Snapshot().Length == 0, "its owner sees what it would route before joining");
        client.Execute(Order("import", preview.Id!.Value, 0, handed));
        var joined = Item(client, id);
        Check(joined.Settings is { Allow: "icmp", Installed.Length: 0 } && joined.Settings.AllRoutes.Count() == 1 && !File.ReadAllText(client.ReadConfig(id).Path).Contains("qzone1."), "joining installs no route yet and keeps no invitation on disk");
        string theirs = client.ReadConfig(id).Text;
        Rejects(() => client.PreviewConfig(theirs.Replace($"{subnet}.30/24", $"{subnet}.40/24")), "propietario", "a member cannot give itself another address");
        Rejects(() => client.PreviewConfig(theirs + $"\n[Peer]\nIdentity = {Ana}\n"), "propietario", "nor add members");
        Rejects(() => client.PreviewConfig(theirs.Replace(id.ToString(), Guid.NewGuid().ToString())), "invitación", "nor claim another network of the owner");
        client.Execute(Order("import", id, joined.Zone.Revision, theirs.Replace("Allow = icmp", "Allow = none")));
        Check(Item(client, id).Settings.Allow == "none" && Item(client, id).Zone.Revision == joined.Zone.Revision, "but decides what enters its own computer");

        // Aislamiento, nombres, fecha de fin y borrado.
        long revision = Item(server, id).Zone.Revision;
        server.Execute(new("isolate", id, revision, null, 0, null, null, null, null, true, 0));
        Check(Item(server, id).Zone is { Isolated: true } isolated && isolated.Compile(Luis).Peers.Single().Identity == server.LocalIdentity && isolated.Compile(server.LocalIdentity).Peers.Count() == 2, "isolated members only reach the owner");
        server.Execute(Order("rename", id, revision + 1, name: "Casa de la playa"));
        server.Execute(Order("reserve", id, revision + 2, identity: Luis, name: "Luis", address: $"{subnet}.50"));
        Check(Item(server, id).Zone.Members[2] is { Name: "Luis" } luis && luis.Address == $"{subnet}.50" && Item(server, id).File == "Casa.conf", "names and addresses change without moving the file");
        server.Execute(new("settings", id, revision + 3, null, 0, null, null, null, null, false, 0, new() { Peers = [new() { Identity = Luis, Until = DateTimeOffset.UtcNow.AddMinutes(-1) }] }));
        server.RenewOwnedZones(DateTimeOffset.UtcNow);
        Check(Item(server, id).Zone.Members.Length == 2 && Item(server, id).Settings.Peers.Length == 0, "access with an end date ends and is forgotten");
        File.AppendAllText(path, "# nota\n");
        server.Execute(Order("delete", id, Item(server, id).Zone.Revision));
        Check(server.GetView().Zones.Length == 0 && !File.Exists(path) && File.Exists(path + ".bak") && Item(server, id) is { Deleted: true, Zone.Members.Length: 1 }, "deleting keeps a copy of an edited file and the notice for members");
        client.Execute(Order("delete", id, joined.Zone.Revision));
        Check(client.Snapshot().Length == 0 && Directory.GetFiles(Path.Combine(member.NodeAppDataPath, "vpn")).Length == 0, "leaving removes the network and its file");

        var usage = server.Usage.Peer(id, Luis);
        usage.CountSent(1000); usage.CountReceived(500);
        server.Usage.Save();
        var stored = new VpnUsageStore(Path.Combine(owner.NodeAppDataPath, "vpn-usage.json")).Peer(id, Luis);
        Check(stored is { Sent: 1000, Received: 500, SessionSent: 0 }, "the usage survives a restart");
    }
}
