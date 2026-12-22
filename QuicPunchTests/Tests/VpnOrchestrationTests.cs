using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using QuicNet.Protocols;
using QuicNet.Vpn;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Vpn;
using QuicPunch.Vpn.Broker;
using QuicPunch.Vpn.Routing;
using static QuicPunch.QuicPunchStructures;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static class VpnOrchestrationTests
{
    private sealed class Session : IVpnSession
    {
        private readonly ConcurrentQueue<byte[]> _capture = new();
        public readonly ConcurrentQueue<byte[]> Received = new();
        public string[] Routes = [];
        public string[] InboundDestinations = [];
        public bool Forwarding, Broadcast;
        public int Mtu;
        public IPAddress? Address;
        public volatile bool FailCapture;
        public long LastReceivedAt;
        public bool IsHealthy { get; private set; } = true;
        public void Capture(byte[] bytes) => _capture.Enqueue(bytes);
        public bool WaitForPacket(int timeoutMilliseconds, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); if (FailCapture) throw new IOException("Simulated adapter failure."); if (_capture.IsEmpty) Thread.Sleep(Math.Min(10, timeoutMilliseconds)); return !_capture.IsEmpty; }
        public int ReceivePacket(Span<byte> destination)
        { if (!_capture.TryDequeue(out var bytes)) return 0; bytes.CopyTo(destination); return bytes.Length; }
        public void SendPacket(ReadOnlySpan<byte> packet)
        {
            Volatile.Write(ref LastReceivedAt, Stopwatch.GetTimestamp());
            Received.Enqueue(packet.ToArray());
        }
        public void Close() => Dispose();
        public void Dispose() => IsHealthy = false;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
    private sealed class Adapter(Action<Session> started, Func<int, bool>? mtuDenied = null) : IVpnAdapter, IVpnRouteAdapter
    {
        private Session? _session;
        private string[] _routes = [];
        private string[] _inbound = [];
        private bool _forwarding, _broadcast;
        public string Name => "test";
        public bool IsActive => _session?.IsHealthy == true;
        public IPAddress? LocalIp { get; private set; }
        public string? SubnetMask { get; private set; }
        public int Mtu { get; private set; }
        public void SetIpAddress(IPAddress ip, string subnetMask) { LocalIp = ip; SubnetMask = subnetMask; }
        public void SetMtu(int mtu)
        {
            if (mtuDenied?.Invoke(mtu) == true) throw new IOException("Simulated rejected MTU");
            Mtu = mtu;
            if (_session != null) _session.Mtu = mtu;
        }
        public void SetRoutes(string[] prefixes) => _routes = prefixes;
        public void SetForwarding(bool enabled) => _forwarding = enabled;
        public void SetAccess(string[] inboundDestinations, bool broadcast) { _inbound = inboundDestinations; _broadcast = broadcast; }
        public IVpnSession StartSession(uint bufferCapacity = 0x400000 * 4) { _session = new() { Routes = _routes, InboundDestinations = _inbound, Forwarding = _forwarding, Broadcast = _broadcast, Mtu = Mtu, Address = LocalIp }; started(_session); return _session; }
        public void Close() => Dispose();
        public void Dispose() => _session?.Dispose();
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
    private static void Check(bool condition, string label) { if (!condition) throw new Exception(label); Console.WriteLine("[PASS] " + label); }
    private static async Task Wait(Func<bool> condition, string label, int seconds = 15)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { while (!condition()) await Task.Delay(20, timeout.Token); }
        catch (OperationCanceledException) { throw new Exception("Timed out: " + label); }
        Check(true, label);
    }
    private static async Task<QP> Node(string path)
    {
        var node = new QP(appDataPath: path) { EnableUpnp = false };
        node.Discovery.NostrRelays = ["ws://127.0.0.1:9"];
        node.Discovery.WanNostrDiscoveryEnabled = false; node.Discovery.TorNostrDiscoveryEnabled = false;
        node.Discovery.LanDiscoveryPort = 0;
        node.ReputationFilter?.Dispose(); node.ReputationFilter = null;
        await node.StartAsync(); await node.Mailbox.StopAsync();
        node.CurrentPeer.Addresses = [IPAddress.Loopback]; node.CurrentPeer.PortArray = [(ushort)node.LocalBoundPort];
        return node;
    }
    public static async Task RunAsync()
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        string root = Path.Combine(Path.GetTempPath(), "quicnet-vpn-orchestrator-" + Guid.NewGuid().ToString("N"));
        try { await ExerciseZoneWorkspaceAsync(root); await ExerciseMixedModesAsync(Path.Combine(root, "mixed")); await ExerciseDeferredStartupAsync(Path.Combine(root, "deferred")); await ExerciseAsync(root); }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static async Task ExerciseZoneWorkspaceAsync(string root)
    {
        await using var owner = await Node(Path.Combine(root, "zones-owner"));
        await using var invitee = await Node(Path.Combine(root, "zones-member"));
        await using var third = await Node(Path.Combine(root, "zones-third"));
        owner.PeerStore!.AddOrUpdate(invitee.CurrentPeer, autoConnect: false, save: true);
        owner.TrustPeer(invitee.CurrentPeer.CertHash);
        invitee.TrustPeer(owner.CurrentPeer.CertHash);
        owner.PeerStore.AddOrUpdate(third.CurrentPeer, autoConnect: false, save: true);
        owner.TrustPeer(third.CurrentPeer.CertHash);
        string identity = Convert.ToHexString(invitee.CurrentPeer.CertHash);
        VpnConfiguration Legacy() => new();
        var workspace = new VpnZoneWorkspace(owner, Legacy);
        var otherWorkspace = new VpnZoneWorkspace(invitee, Legacy);
        var routed = new VpnZoneWorkspace(owner, Legacy, systemRoutes: () => [("172.21.177.128/25", "other-vpn")]);
        try
        {
            routed.Execute(new("create", Guid.Empty, 0, "Solapada", 1, "172.21.177.0/24", null, null, null, false, 0));
            throw new Exception("A zone must not override the smaller route of another VPN.");
        }
        catch (InvalidDataException ex) { Check(ex.Message.Contains("172.21.177.128/25"), "zone creation rejects overlapping routes even when no interface has an IP in the range"); }
        var subnet = workspace.GetView().Suggestions[1];
        var created = workspace.Execute(new("create", Guid.Empty, 0, "Servicios de prueba", 1, subnet, null, null, null, false, 0));
        var invitation = workspace.Execute(new("invite", created.Id, 1, null, 0, null, null, identity, null, false, 0));
        try
        {
            workspace.Execute(new("join", Guid.Empty, 0, null, 0, null, null, null, invitation.Code, false, 0));
            throw new Exception("An invitation must be rejected by the wrong device.");
        }
        catch (InvalidDataException ex) { Check(ex.Message.Contains("otro dispositivo"), "zone invitations are scoped to the named member"); }
        var joined = otherWorkspace.Execute(new("join", Guid.Empty, 0, null, 0, null, null, null, invitation.Code, false, 0));
        var saved = new VpnZoneWorkspace(invitee, Legacy).GetView().Zones.Single();
        Check(joined.Id == created.Id && !saved.Owned && saved.Zone.GetProperty("members").GetArrayLength() == 2,
            "device joins a signed zone and preserves it across workspace instances");
        var paused = otherWorkspace.Execute(new("preferences", joined.Id, 2, null, 0, null, null, null, null, false, 1420));
        Check(paused.Workspace.Zones.Single().State == "paused" && workspace.GetView().Zones.Single().Enabled,
            "pausing a zone changes only the local device");

        otherWorkspace.Execute(new("preferences", joined.Id, 2, null, 0, null, null, null, null, true, 1372));
        var thirdWorkspace = new VpnZoneWorkspace(third, Legacy);
        var thirdInvitation = workspace.Execute(new("invite", created.Id, 2, null, 0, null, null,
            Convert.ToHexString(third.CurrentPeer.CertHash), null, false, 0));
        thirdWorkspace.Execute(new("join", Guid.Empty, 0, null, 0, null, null, null, thirdInvitation.Code, false, 0));
        Check(!third.IsTrustedPeer(owner.CurrentPeer.CertHash), "accepting a signed zone invitation grants no general contact trust to its owner");
        thirdWorkspace.Execute(new("preferences", created.Id, 3, null, 0, null, null, null, null, true, 1307));
        string gamesSubnet = workspace.GetView().Suggestions[0];
        var games = workspace.Execute(new("create", Guid.Empty, 0, "Juegos de prueba", 0, gamesSubnet, null, null, null, false, 0));
        var gamesInvitation = workspace.Execute(new("invite", games.Id, 1, null, 0, null, null, identity, null, false, 0));
        otherWorkspace.Execute(new("join", Guid.Empty, 0, null, 0, null, null, null, gamesInvitation.Code, false, 0));

        using var stop = new CancellationTokenSource();
        var primaryAdapters = new ConcurrentDictionary<Guid, Session>();
        var secondaryAdapters = new ConcurrentDictionary<Guid, Session>();
        var thirdAdapters = new ConcurrentDictionary<Guid, Session>();
        await using var ownerProtocol = new VpnZoneProtocol(owner, workspace, stop.Token, id => new Adapter(session => primaryAdapters[id] = session,
            mtu => id == created.Id && mtu == 1301), () => true);
        await using var memberProtocol = new VpnZoneProtocol(invitee, otherWorkspace, stop.Token, id => new Adapter(session => secondaryAdapters[id] = session), () => true);
        await using var thirdProtocol = new VpnZoneProtocol(third, thirdWorkspace, stop.Token, id => new Adapter(session => thirdAdapters[id] = session), () => true);
        await owner.ProcessIncomingPacketAsync(invitee.GenerateHelloPayload(MessageType.Interrogation, true), new IPEndPoint(IPAddress.Loopback, invitee.LocalBoundPort), QP.TransportType.Wan);
        await invitee.ProcessIncomingPacketAsync(owner.GenerateHelloPayload(MessageType.Interrogation, true), new IPEndPoint(IPAddress.Loopback, owner.LocalBoundPort), QP.TransportType.Wan);
        await owner.ProcessIncomingPacketAsync(third.GenerateHelloPayload(MessageType.Interrogation, true), new IPEndPoint(IPAddress.Loopback, third.LocalBoundPort), QP.TransportType.Wan);
        await third.ProcessIncomingPacketAsync(owner.GenerateHelloPayload(MessageType.Interrogation, true), new IPEndPoint(IPAddress.Loopback, owner.LocalBoundPort), QP.TransportType.Wan);
        await Wait(() => new[] { created.Id, games.Id }.All(id => ownerProtocol.HasConnectedPeer(id, invitee.CurrentPeer.Id) &&
            memberProtocol.HasConnectedPeer(id, owner.CurrentPeer.Id)), "two zones share one native QUIC application session between the same peers");
        await Wait(() => ownerProtocol.HasConnectedPeer(created.Id, third.CurrentPeer.Id) && thirdProtocol.HasConnectedPeer(created.Id, owner.CurrentPeer.Id) &&
            otherWorkspace.Snapshot().Single(item => item.Zone.Id == created.Id).Zone.Revision == 3, "both MTU paths are connected and the owner revision is synchronized");
        var certificate = third.CertManager;
        string announcement = Utilities.EncodeEndpointToken(third.CurrentPeer);
        invitee.Discovery.ProcessWanNostrEndpointToken(announcement, certPubKey: certificate.ExportPublicDevice(), signature: Utilities.SignToken(announcement, certificate));
        await Wait(() => memberProtocol.HasConnectedPeer(created.Id, third.CurrentPeer.Id) && thirdProtocol.HasConnectedPeer(created.Id, invitee.CurrentPeer.Id),
            "a verified announcement connects two zone members who are not contacts");
        Check(!invitee.IsTrustedPeer(third.CurrentPeer.CertHash) && !third.IsTrustedPeer(invitee.CurrentPeer.CertHash),
            "a signed membership never promotes a zone member into the address book");
        var thirdAsSeenByInvitee = invitee.AvailablePeers[third.CurrentPeer.Id];
        var chat = new ChatHandler();
        invitee.RegisterProtocol(chat);
        Check(!invitee.CanAccessApplicationProtocol(thirdAsSeenByInvitee, chat.ProtocolId, QP.TransportType.Wan) &&
            invitee.CanAccessApplicationProtocol(thirdAsSeenByInvitee, memberProtocol.ProtocolId, QP.TransportType.Wan) &&
            !invitee.CanAccessApplicationProtocol(thirdAsSeenByInvitee, memberProtocol.ProtocolId, QP.TransportType.Tor),
            "zone authorization grants only the WAN zone protocol and grants no access to chat");
        third.RegisterProtocol(new ChatHandler());
        third.TrustPeer(invitee.CurrentPeer.CertHash);
        try
        {
            await third.InitQuicConnection(chat.ProtocolId, third.AvailablePeers[invitee.CurrentPeer.Id]).WaitAsync(TimeSpan.FromSeconds(5));
            throw new Exception("Chat authorization must be independent of a VPN membership.");
        }
        catch (SessionRejectedException) { Check(true, "the receiver rejects a real chat request on a scope-only connection"); }
        var measured = await ownerProtocol.OptimizeMtuAsync(created.Id, 3).WaitAsync(TimeSpan.FromSeconds(45));
        Check(measured.Mtu == 1307 && measured.MeasuredPeers == 2 && primaryAdapters[created.Id].Mtu == 1307 && primaryAdapters[games.Id].Mtu == 1420 &&
            new VpnZoneWorkspace(owner, Legacy).Snapshot().Single(item => item.Zone.Id == created.Id).Mtu == 1307,
            "real QUIC probes measure two limits, apply the smaller to the live adapter and preserve it after reopening");
        thirdWorkspace.Execute(new("preferences", created.Id, 3, null, 0, null, null, null, null, true, 1301));
        await Wait(() => thirdAdapters[created.Id].Mtu == 1301 && ownerProtocol.HasConnectedPeer(created.Id, third.CurrentPeer.Id), "remote path changes its receive limit");
        try
        {
            await ownerProtocol.OptimizeMtuAsync(created.Id, 3);
            throw new Exception("A rejected native MTU must not be persisted.");
        }
        catch (InvalidDataException ex)
        {
            Check(ex.InnerException is IOException && primaryAdapters[created.Id].Mtu == 1307 &&
                workspace.Snapshot().Single(item => item.Zone.Id == created.Id).Mtu == 1307,
                "a failed live MTU apply preserves the previous adapter and saved settings");
        }

        invitee.UntrustPeer(third.CurrentPeer.CertHash);
        await Wait(() => !memberProtocol.HasConnectedPeer(created.Id, third.CurrentPeer.Id) && memberProtocol.HasConnectedPeer(created.Id, owner.CurrentPeer.Id),
            "locally blocking a zone member keeps the other zones and members available");
        Check(!invitee.CanAccessApplicationProtocol(thirdAsSeenByInvitee, memberProtocol.ProtocolId, QP.TransportType.Wan),
            "an explicit local block overrides signed membership");

        string chosenAddress = Ipv4Prefix.Format(Ipv4Prefix.Parse(gamesSubnet).Network + 200);
        var reserved = await memberProtocol.RequestAddressAsync(games.Id, 2, chosenAddress);
        Check(reserved.Success && workspace.Snapshot().Single(item => item.Zone.Id == games.Id).Zone.Members.Any(member =>
            member.Identity == identity && member.Address == chosenAddress && member.Reserved), "member requests its own IP and receives the owner's signed reservation over QUIC");
        await Wait(() => memberProtocol.HasConnectedPeer(games.Id, owner.CurrentPeer.Id) &&
            secondaryAdapters[games.Id].IsHealthy && secondaryAdapters[games.Id].Address?.ToString() == chosenAddress, "reserved IP is applied to the games adapter and keeps the zone connected");

        byte[] PacketFor(Guid id, ushort port)
        {
            var zone = workspace.Snapshot().Single(item => item.Zone.Id == id).Zone;
            return VpnPolicyTests.Packet(zone.Members.Single(member => member.Identity == zone.Owner).Address,
                zone.Members.Single(member => member.Identity == identity).Address, port);
        }

        byte[] servicePacket = PacketFor(created.Id, 22001);
        byte[] gamePacket = PacketFor(games.Id, 22002);
        primaryAdapters[created.Id].Capture(servicePacket);
        primaryAdapters[games.Id].Capture(gamePacket);
        await Wait(() => secondaryAdapters[created.Id].Received.Any(packet => packet.SequenceEqual(servicePacket)) &&
            secondaryAdapters[games.Id].Received.Any(packet => packet.SequenceEqual(gamePacket)), "both zone interfaces deliver IPv4 over native QUIC");
        primaryAdapters[created.Id].Capture(gamePacket);
        primaryAdapters[games.Id].Capture(servicePacket);
        byte[] secondGame = PacketFor(games.Id, 22003);
        primaryAdapters[games.Id].Capture(secondGame);
        await Wait(() => secondaryAdapters[games.Id].Received.Any(packet => packet.SequenceEqual(secondGame)), "capture remains live after rejected packets");
        Check(!secondaryAdapters[created.Id].Received.Any(packet => packet.SequenceEqual(gamePacket)) &&
            !secondaryAdapters[games.Id].Received.Any(packet => packet.SequenceEqual(servicePacket)), "traffic from the other zone never enters the wrong adapter");

        var zones = workspace.Snapshot().ToDictionary(item => item.Zone.Id, item => item.Zone);
        byte[] gamesBroadcast = VpnPolicyTests.Packet(zones[games.Id].Members.Single(member => member.Identity == zones[games.Id].Owner).Address, "255.255.255.255", 22004);
        byte[] servicesBroadcast = VpnPolicyTests.Packet(zones[created.Id].Members.Single(member => member.Identity == zones[created.Id].Owner).Address, "255.255.255.255", 22005);
        primaryAdapters[games.Id].Capture(gamesBroadcast);
        primaryAdapters[created.Id].Capture(servicesBroadcast);
        await Wait(() => secondaryAdapters[games.Id].Received.Any(packet => packet.SequenceEqual(gamesBroadcast)), "games receive broadcast over their own session channel");
        Check(!secondaryAdapters[created.Id].Received.Any(packet => packet.SequenceEqual(gamesBroadcast) || packet.SequenceEqual(servicesBroadcast)),
            "services cannot participate in games discovery or broadcast in their own zone");

        if (!owner.TryGetPeerMultiplexer(invitee.CurrentPeer.Id, out var oldTransport) || oldTransport == null)
            throw new Exception("Zone transport disappeared before the reconnection test.");
        await oldTransport.DisposeAsync();
        await Wait(() => owner.TryGetPeerMultiplexer(invitee.CurrentPeer.Id, out var currentTransport) && currentTransport is { IsDisposed: false } &&
            !ReferenceEquals(oldTransport, currentTransport) && ownerProtocol.HasConnectedPeer(created.Id, invitee.CurrentPeer.Id) &&
            ownerProtocol.HasConnectedPeer(games.Id, invitee.CurrentPeer.Id), "both zones reconnect automatically after losing the shared physical QUIC transport", seconds: 25);

        const string external = "198.51.100.20";
        string ownerHash = workspace.LocalIdentity;
        workspace.Execute(new("routing", games.Id, 3, null, 0, null, null, null, null, true, 0, "198.51.100.0/24"));
        otherWorkspace.Execute(new("routing", games.Id, 3, null, 0, null, null, ownerHash, null, false, 0, "198.51.100.0/24"));
        await Wait(() => primaryAdapters[games.Id].Forwarding && secondaryAdapters[games.Id].Routes.Contains("198.51.100.0/24") &&
            ownerProtocol.HasConnectedPeer(games.Id, invitee.CurrentPeer.Id) && memberProtocol.HasConnectedPeer(games.Id, owner.CurrentPeer.Id),
            "both ends stay connected with the explicit route and forwarding at the selected gateway");
        var outbound = VpnPolicyTests.Packet(chosenAddress, external, 22301);
        secondaryAdapters[games.Id].Capture(outbound);
        await Wait(() => primaryAdapters[games.Id].Received.Any(packet => packet.SequenceEqual(outbound)), "routed IPv4 reaches the gateway adapter over QUIC");
        var inbound = VpnPolicyTests.Packet(external, chosenAddress, 22302);
        primaryAdapters[games.Id].Capture(inbound);
        await Wait(() => secondaryAdapters[games.Id].Received.Any(packet => packet.SequenceEqual(inbound)), "the selected gateway can return traffic from that prefix");
        Check(!secondaryAdapters[created.Id].Routes.Contains("198.51.100.0/24") &&
            new VpnZoneWorkspace(invitee, Legacy).Snapshot().Single(item => item.Zone.Id == games.Id).Routing?.Gateway == ownerHash,
            "custom routing persists independently of other zones");

        otherWorkspace.Execute(new("preferences", created.Id, 3, null, 0, null, null, null, null, false, 1372));
        await Wait(() => !ownerProtocol.HasConnectedPeer(created.Id, invitee.CurrentPeer.Id) && ownerProtocol.HasConnectedPeer(games.Id, invitee.CurrentPeer.Id),
            "pausing one zone withdraws its manifest entry without disconnecting the other");
        workspace.Execute(new("remove", games.Id, 3, null, 0, null, null, identity, null, false, 0));
        await Wait(() => otherWorkspace.Snapshot().Single(item => item.Zone.Id == games.Id).Zone.Revision == 4 &&
            !ownerProtocol.HasConnectedPeer(games.Id, invitee.CurrentPeer.Id), "owner revocation travels over QUIC and withdraws the connected zone");
        var revoked = otherWorkspace.GetView().Zones.Single(item => item.Zone.GetProperty("id").GetGuid() == games.Id);
        Check(revoked.State == "revoked", "the remote workspace exposes the withdrawn membership");
        try
        {
            await ownerProtocol.OptimizeMtuAsync(games.Id, 4);
            throw new Exception("An isolated zone cannot advertise a measured MTU.");
        }
        catch (InvalidDataException)
        {
            Check(primaryAdapters[games.Id].Mtu == 1420 && workspace.Snapshot().Single(item => item.Zone.Id == games.Id).Mtu == 1420,
                "a zone without a verified peer path retains the original adapter setting");
        }

        var oldSettings = new VpnConfiguration { Enabled = true, Revision = 11, AutoAssign = false,
            LocalAddress = "10.201.214.1", Mtu = 1380, Peers = [new() { CertHash = identity, VirtualAddress = "10.201.214.2", Mode = "advanced", Routes = ["192.168.55.0/24"] }] };
        VpnPolicy OldPolicy(VpnConfiguration old)
        {
            uint local = Ipv4Prefix.Address(old.LocalAddress);
            return new(local, old.Peers.Select(peer => new VpnPeerPolicy(peer, peer.VirtualAddress, local, false)));
        }
        var migrating = new VpnZoneWorkspace(owner, () => oldSettings, OldPolicy);
        var preview = migrating.PreviewMigration();
        Check(preview.Error == null && preview.Members.Single().Routes.SequenceEqual(["192.168.55.0/24"]), "migration preview lists the routes and devices being reviewed");
        oldSettings.Peers[0].VirtualAddress = "10.201.214.3";
        try { migrating.PrepareMigration(preview.Revision, preview.Fingerprint); throw new Exception("A stale preview cannot add changed membership."); }
        catch (InvalidDataException) { }
        oldSettings.Peers[0].VirtualAddress = "10.201.214.2";
        var migrated = migrating.PrepareMigration(preview.Revision, preview.Fingerprint);
        var imported = migrating.Snapshot().Single(item => item.Zone.Id == migrated.Id);
        Check(!imported.Enabled && imported.Mtu == 1380 && imported.Zone.Members.Any(member => member.Address == "10.201.214.2") && oldSettings.Enabled,
            "migration preserves the reviewed IPs and MTU in a paused zone, leaving the old VPN available for rollback");
    }

    public static async Task RunWintunAsync()
    {
        if (!OperatingSystem.IsWindows() || !QuicNet.WebUi.Modules.LanApiModule.IsRunningAsAdmin())
            throw new InvalidOperationException("The Wintun smoke test requires an isolated, elevated Windows instance.");
        const string adapterName = "QuicPunchAdapter";
        if (NetworkInterface.GetAllNetworkInterfaces().Any(adapter => adapter.Name.Equals(adapterName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The Wintun smoke test needs its own adapter. A QuicPunchAdapter already exists.");
        await ExerciseWintunZonesAsync();

        string root = Path.Combine(Path.GetTempPath(), "quicnet-wintun-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var a = await Node(Path.Combine(root, "a"));
            await using var b = await Node(Path.Combine(root, "b"));
            a.TrustPeer(b.CurrentPeer.CertHash);
            b.TrustPeer(a.CurrentPeer.CertHash);
            using var aHandler = new VirtualLanHandler(() => VpnAdapterFactory.Create(adapterName, "QuicPunchTunnel"));
            Session? bSession = null;
            using var bHandler = new VirtualLanHandler(() => new Adapter(session => bSession = session));
            a.RegisterProtocol(aHandler);
            b.RegisterProtocol(bHandler);
            var aIp = IPAddress.Parse("10.203.17.1");
            var bIp = IPAddress.Parse("10.203.17.2");
            using var aStore = new VpnConfigurationStore(Path.Combine(root, "a-vpn.json"), Configuration(aIp, bIp, b.CurrentPeer));
            using var bStore = new VpnConfigurationStore(Path.Combine(root, "b-vpn.json"), Configuration(bIp, aIp, a.CurrentPeer));
            using var stop = new CancellationTokenSource();
            await using var aController = new VpnController(a, aHandler, aStore, stop.Token);
            await using var bController = new VpnController(b, bHandler, bStore, stop.Token);
            await a.ProcessIncomingPacketAsync(b.GenerateHelloPayload(MessageType.Interrogation, true), new IPEndPoint(IPAddress.Loopback, b.LocalBoundPort), QP.TransportType.Wan);
            await b.ProcessIncomingPacketAsync(a.GenerateHelloPayload(MessageType.Interrogation, true), new IPEndPoint(IPAddress.Loopback, a.LocalBoundPort), QP.TransportType.Wan);
            await Wait(() => aHandler.IsActive || aHandler.LastError != null, "Wintun finished adapter setup");
            if (!aHandler.IsActive) throw new InvalidOperationException(aHandler.LastError ?? "Wintun adapter did not start.");
            await Wait(() => aHandler.HasActivePeer(b.CurrentPeer.Id) && bHandler.HasActivePeer(a.CurrentPeer.Id), "Wintun tunnel and test peer are ready over native QUIC");
            Check(NetworkInterface.GetAllNetworkInterfaces().Any(adapter => adapter.Name == adapterName &&
                adapter.GetIPProperties().UnicastAddresses.Any(address => address.Address.Equals(aIp) &&
                    address.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)), "Windows can use the Wintun IPv4 address when the tunnel is ready");

            using var udp = new UdpClient(new IPEndPoint(aIp, 0));
            int clientPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            const ushort peerPort = 42017;
            var peerEndpoint = new IPEndPoint(bIp, peerPort);
            byte[] payload = Guid.NewGuid().ToByteArray();
            var aTunnel = aHandler.ActivePeers.Values.Single();
            var bTunnel = bHandler.ActivePeers.Values.Single();
            await Wait(() => aTunnel.SupportsFragmentedDatagrams && aTunnel.Connection.DatagramChannel?.IsSendEnabled == true,
                "Wintun and the peer negotiated native datagrams");
            // The fake peer shares this Windows stack, so its policy correctly rejects
            // the Wintun address as a local source. Observe the packet on its QUIC channel.
            var channel = bTunnel.Connection.DatagramChannel ?? throw new InvalidOperationException("The peer has no datagram channel.");
            var outbound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(byte[] packet) { if (packet.AsSpan().EndsWith(payload)) outbound.TrySetResult(); }
            channel.OnDatagramReceived += Observe;
            try
            {
                await udp.SendAsync(payload, peerEndpoint);
                await outbound.Task.WaitAsync(TimeSpan.FromSeconds(8));
            }
            finally { channel.OnDatagramReceived -= Observe; }
            Check(true, "OS UDP crosses Wintun and reaches the peer's QUIC channel");
            bSession!.Capture(VpnPolicyTests.Packet(bIp.ToString(), aIp.ToString(), peerPort, (ushort)clientPort));
            using var receiveDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var reply = await udp.ReceiveAsync(receiveDeadline.Token);
            Check(reply.RemoteEndPoint.Equals(peerEndpoint) && reply.Buffer.Length == 0, "peer UDP returns through Wintun to the OS socket");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

        static VpnConfiguration Configuration(IPAddress local, IPAddress remote, PeerInfo peer) => new()
        {
            Enabled = true, AutoAssign = false, LocalAddress = local.ToString(), Mode = "advanced",
            Peers = [new() { CertHash = Convert.ToHexString(peer.CertHash), VirtualAddress = remote.ToString(),
                AutoConnect = true, AutoAccept = true, AccessibleDestinations = [local + "/32"] }]
        };
    }

    public static async Task ExerciseWintunZonesAsync()
    {
        if (!OperatingSystem.IsWindows() || !QuicNet.WebUi.Modules.LanApiModule.IsRunningAsAdmin())
            throw new InvalidOperationException("The Wintun zone test requires elevated Windows.");
        Guid gamesId = Guid.NewGuid(), servicesId = Guid.NewGuid();
        string gamesName = VpnAdapterFactory.ZoneAdapterName(gamesId), servicesName = VpnAdapterFactory.ZoneAdapterName(servicesId);
        var routes = VpnRouteManager.ReadSystemPrefixes().Select(route => Ipv4Prefix.Parse(route.Prefix)).ToArray();
        string gamesNetwork = SelectFreePrefix("10.203.");
        string servicesNetwork = SelectFreePrefix("192.168.");
        var gamesIp = IPAddress.Parse(gamesNetwork + ".1");
        var servicesIp = IPAddress.Parse(servicesNetwork + ".1");
        using (var services = VpnAdapterFactory.Create(servicesName, requestedGuid: servicesId, isolated: true))
        {
            services.SetIpAddress(servicesIp, "255.255.255.0");
            services.SetMtu(1420);
            using var servicesForwarding = new VpnForwardingManager(servicesName, enabled: false, isolated: true);
            using var servicesSession = services.StartSession();
            using var serviceUdp = new UdpClient(new IPEndPoint(servicesIp, 0));
            using (var games = VpnAdapterFactory.Create(gamesName, requestedGuid: gamesId, isolated: true))
            {
                games.SetIpAddress(gamesIp, "255.255.255.0");
                using var gamesForwarding = new VpnForwardingManager(gamesName, enabled: false, isolated: true);
                using var gamesSession = games.StartSession();
                using var gameUdp = new UdpClient(new IPEndPoint(gamesIp, 0)) { EnableBroadcast = true };
                await ObserveUdpAsync(gameUdp, gamesNetwork + ".2", gamesSession);
                await ObserveUdpAsync(gameUdp, gamesNetwork + ".255", gamesSession);
                await ObserveUdpAsync(gameUdp, "255.255.255.255", gamesSession);
                gameUdp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, gamesIp.GetAddressBytes());
                await ObserveUdpAsync(gameUdp, "239.201.20.2", gamesSession);
                Check(true, "Wintun captures unicast, directed and limited broadcast, and interface-selected multicast");
                await ObserveUdpAsync(serviceUdp, servicesNetwork + ".2", servicesSession);
                Check(FirewallRuleAppliesTo(gamesName) && FirewallRuleAppliesTo(servicesName), "each Wintun zone has an interface-scoped firewall rule");
            }
            services.SetMtu(1307);
            string activeMtu = VpnCommand.Run("powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                $"(Get-NetIPInterface -AddressFamily IPv4 -InterfaceAlias '{servicesName}').NlMtu").Trim();
            Check(activeMtu == "1307", $"Wintun applied 1307 bytes to the active IPv4 interface (reported {activeMtu})");
            Check(FirewallRuleAppliesTo(servicesName), "closing one Wintun zone preserves the other firewall rule");
            await ObserveUdpAsync(serviceUdp, servicesNetwork + ".2", servicesSession);
        }
        await Wait(() => !NetworkInterface.GetAllNetworkInterfaces().Any(adapter => adapter.Name == gamesName || adapter.Name == servicesName),
            "closing both Wintun zones removes their interfaces", seconds: 10);
        Check(!FirewallRuleAppliesTo(gamesName) && !FirewallRuleAppliesTo(servicesName), "closing both Wintun zones removes their firewall rules");

        string SelectFreePrefix(string range) => Enumerable.Range(150, 100).Select(part => range + part)
            .FirstOrDefault(subnet => !routes.Any(route => VpnZone.Overlaps(route, Ipv4Prefix.Parse(subnet + ".0/24"))))
            ?? throw new InvalidOperationException("No non-overlapping test subnet is available in " + range + "0/16.");

        static bool FirewallRuleAppliesTo(string name) => VpnCommand.Run("powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
            $"(Get-NetFirewallRule -Name 'QuicNet.VPN.{name}' -ErrorAction SilentlyContinue | Get-NetFirewallInterfaceFilter).InterfaceAlias").Trim() == name;

        static async Task ObserveUdpAsync(UdpClient udp, string destination, IVpnSession session)
        {
            byte[] marker = Guid.NewGuid().ToByteArray();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await udp.SendAsync(marker, new IPEndPoint(IPAddress.Parse(destination), 35089), timeout.Token);
            byte[] packet = new byte[9000];
            while (!timeout.IsCancellationRequested)
            {
                int used = session.ReceivePacket(packet);
                if (used == 0) { session.WaitForPacket(100, timeout.Token); continue; }
                if (packet.AsSpan(0, used).EndsWith(marker)) return;
            }
            var route = VpnRouteManager.InspectWindowsRoute(IPAddress.Parse(destination));
            throw new InvalidOperationException($"Wintun did not capture UDP for {destination}. Route interface: {route.InterfaceName}.");
        }
    }
    private static async Task ExerciseMixedModesAsync(string root)
    {
        using var node = new QP(appDataPath: Path.Combine(root, "node"));
        byte[] a = Enumerable.Repeat((byte)21, 32).ToArray(), b = Enumerable.Repeat((byte)22, 32).ToArray();
        node.TrustPeer(a); node.TrustPeer(b);
        using var store = new VpnConfigurationStore(Path.Combine(root, "vpn.json"), new() {
            AutoAssign = false, AutoConnect = false, LocalAddress = "10.203.0.1", Peers = [
                new() { CertHash = Convert.ToHexString(a), Mode = "advanced", VirtualAddress = "10.203.0.2", AutoConnect = true,
                    AllowedSources = ["192.168.50.0/24"], AccessibleDestinations = ["192.168.1.0/24"], Routes = ["192.168.50.0/24"], AllowForwarding = true },
                new() { CertHash = Convert.ToHexString(b), Mode = "simple", VirtualAddress = "10.203.0.2", AutoConnect = false,
                    AllowedSources = ["192.168.50.0/24"], AccessibleDestinations = ["192.168.1.0/24"], Routes = ["192.168.50.0/24"], AllowForwarding = true }
            ] });
        Session? session = null;
        using var handler = new VirtualLanHandler(() => new Adapter(s => session = s));
        await using var controller = new VpnController(node, handler, store, CancellationToken.None);
        var config = controller.Configuration;
        var policy = controller.Compile(config);
        var advanced = policy.Peer(Convert.ToHexString(a))!;
        var simple = policy.Peer(Convert.ToHexString(b))!;
        Check(advanced.Forwarding && advanced.Routes.Any(r => r.ToString() == "192.168.50.0/24") && advanced.AutoConnect,
            "advanced peer retains routes and startup choice even with legacy global mode simple and autoconnect disabled");
        Check(simple.Broadcast && !simple.Forwarding && !simple.AutoConnect && simple.Routes.Length == 1 && simple.Sources.Length == 1 &&
            simple.Destinations.Single().ToString() == "10.203.0.1/32" && simple.Address != advanced.Address,
            "automatic peer uses its automatic address and ignores dormant advanced ACLs and routes");
        config.Mode = "advanced"; config.Enabled = true;
        controller.SaveConfiguration(config, config.Revision);
        Check(session is { Forwarding: true, Broadcast: true } && session.InboundDestinations.Contains("192.168.1.0/24") && session.Routes.Contains("192.168.50.0/24"),
            "adapter receives the effective forwarding, broadcast, access and routes of mixed peer policies");
        Check(controller.Compile(controller.Configuration).Peer(Convert.ToHexString(b))!.Broadcast,
            "explicit peer mode overrides either legacy global mode");
        using var reload = new VpnConfigurationStore(store.Path, new());
        Check(reload.Snapshot().Peers[0] is { Mode: "advanced", AutoConnect: true } && reload.Snapshot().Peers[1] is { Mode: "simple", AutoConnect: false },
            "mixed peer modes and startup choices survive saving and reopening");
        config = controller.Configuration; config.Peers[1].Mode = null;
        // Remove inactive fields so the old global-mode semantics can be exercised independently.
        config.Peers[1].VirtualAddress = ""; config.Peers[1].Routes = []; config.Peers[1].AllowedSources = [];
        Check(!controller.Compile(config).Peer(Convert.ToHexString(b))!.Broadcast,
            "legacy peers with no mode inherit their existing global advanced behavior");
        config.Peers[0].Mode = null;
        Check(!controller.Compile(config).Peer(Convert.ToHexString(a))!.AutoConnect,
            "legacy peers still respect the old global startup opt-out until explicitly configured");
        config = controller.Configuration; config.Peers[0].Enabled = false;
        controller.SaveConfiguration(config, config.Revision);
        Check(session is { Forwarding: false, Broadcast: true } && !session.InboundDestinations.Contains("192.168.1.0/24") && !session.Routes.Contains("192.168.50.0/24"),
            "removing the advanced peer revokes its adapter permissions while keeping automatic LAN available");
    }
    private static async Task ExerciseDeferredStartupAsync(string root)
    {
        using var node = new QP(appDataPath: Path.Combine(root, "node"));
        using var peer = new PeerInfo().SetCertificateHash(Enumerable.Repeat((byte)7, 32).ToArray());
        node.TrustPeer(peer.CertHash);
        string path = Path.Combine(root, "vpn.json");
        using (var store = new VpnConfigurationStore(path, new()))
        using (var unavailable = new VirtualLanHandler(() => throw new UnauthorizedAccessException("Test: administrator privileges unavailable")))
        {
            await using var controller = new VpnController(node, unavailable, store, CancellationToken.None);
            var desired = controller.Configuration;
            desired.Enabled = true; desired.AutoConnect = true;
            desired.Peers.Add(new() { CertHash = Convert.ToHexString(peer.CertHash), VirtualAddress = "10.0.0.253", AutoConnect = true, AutoAccept = true });
            controller.SaveConfiguration(desired, desired.Revision);
            Check(!unavailable.IsActive && controller.Configuration.Enabled && controller.ConfigurationError != null,
                "automatic VPN settings are saved even when adapter privileges are unavailable");
        }
        using (var restored = new VpnConfigurationStore(path, new()))
        using (var available = new VirtualLanHandler(() => new Adapter(_ => { })))
        {
            await using var restarted = new VpnController(node, available, restored, CancellationToken.None);
            await Wait(() => available.IsActive, "next startup activates the saved VPN when adapter privileges become available");
            Check(restarted.Configuration.Peers.Single() is { AutoConnect: true, AutoAccept: true } &&
                available.IncomingSessionPolicy(peer) == true, "saved peer reconnect and automatic acceptance survive restart");
            using var unrelated = new PeerInfo().SetCertificateHash(Enumerable.Repeat((byte)8, 32).ToArray());
            Check(available.IncomingSessionPolicy(unrelated) == false, "automatic acceptance remains limited to the configured identity");
        }
    }
    private static async Task ExerciseAsync(string root)
    {
        await using var a = await Node(Path.Combine(root, "a"));
        await using var b = await Node(Path.Combine(root, "b"));
        a.TrustPeer(b.CurrentPeer.CertHash); b.TrustPeer(a.CurrentPeer.CertHash);
        a.PeerStore!.AddOrUpdate(b.CurrentPeer, autoConnect: false, save: true);
        Session? aSession = null, bSession = null;
        using var aHandler = new VirtualLanHandler(() => new Adapter(s => aSession = s));
        using var bHandler = new VirtualLanHandler(() => new Adapter(s => bSession = s));
        a.RegisterProtocol(aHandler); b.RegisterProtocol(bHandler);
        using var aStore = new VpnConfigurationStore(Path.Combine(root, "a-vpn.json"), new() { Enabled = true });
        using var bStore = new VpnConfigurationStore(Path.Combine(root, "b-vpn.json"), new() { Enabled = true, Mtu = 1307, Peers = [new() {
            CertHash = Convert.ToHexString(a.CurrentPeer.CertHash), AutoConnect = true, AutoAccept = true }] });
        using var stop = new CancellationTokenSource();
        await using var aController = new VpnController(a, aHandler, aStore, stop.Token);
        await using var bController = new VpnController(b, bHandler, bStore, stop.Token);
        aController.EditPrimaryZone(new("primary-add", VpnZoneWorkspace.PrimaryId, aController.Configuration.Revision, null, 0, null,
            null, Convert.ToHexString(b.CurrentPeer.CertHash), null, false, 0));
        Check(aController.Configuration.Peers.Single() is { Mode: "simple", AutoAccept: true, AutoConnect: true },
            "adding a trusted contact uses automatic addressing and enables only its VPN connection");
        long acceptedAt = 0;
        bool? advertisedBeforeReady = null;
        b.OnSessionStateChanged += change =>
        {
            if (change.PeerId != a.CurrentPeer.Id || change.ProtocolId != bHandler.ProtocolId || change.State != SessionState.Connected) return;
            advertisedBeforeReady = bHandler.GetActivePeerSummaries().Any();
            Volatile.Write(ref acceptedAt, Stopwatch.GetTimestamp());
        };
        int petitions = 0;
        b.Manager.HandshakeRequested += (_, _) => { Interlocked.Increment(ref petitions); return Task.FromResult(new HandshakeDecision(false, null, CancellationToken.None)); };
        await a.ProcessIncomingPacketAsync(b.GenerateHelloPayload(MessageType.Interrogation, true), new IPEndPoint(IPAddress.Loopback, b.LocalBoundPort), QP.TransportType.Wan);
        await b.ProcessIncomingPacketAsync(a.GenerateHelloPayload(MessageType.Interrogation, true), new IPEndPoint(IPAddress.Loopback, a.LocalBoundPort), QP.TransportType.Wan);
        await Wait(() => aHandler.HasActivePeer(b.CurrentPeer.Id) && bHandler.HasActivePeer(a.CurrentPeer.Id), "VPN opens automatically over real QUIC without a local petition");
        await Wait(() => aHandler.ActivePeers.Values.Any(peer => peer.RemoteMtu == 1307), "primary LAN receives and applies the peer's MTU over the compatible handshake");
        var primary = aController.GetPrimaryZone();
        Check(primary.IsPrimary && primary.Enabled && primary.Zone.GetProperty("id").GetGuid() == VpnZoneWorkspace.PrimaryId &&
            primary.Zone.GetProperty("subnet").GetString() == "10.0.0.0/24" && primary.ConnectedPeers == 1,
            "the permanent primary LAN wraps the existing automatic VPN and its live sessions");
        try
        {
            aController.EditPrimaryZone(new("delete", VpnZoneWorkspace.PrimaryId, aController.Configuration.Revision, null, 0, null, null, null, null, false, 0));
            throw new Exception("The primary LAN may not be deleted.");
        }
        catch (InvalidDataException) { }
        Check(advertisedBeforeReady == false, "accepted VPN is omitted from the active peers sent to the UI until ready");
        var readyPeer = (JsonElement)bHandler.GetActivePeerSummaries().Single();
        Check(readyPeer.GetProperty("status").GetString() == "Connected" &&
            readyPeer.GetProperty("peerId").GetString() == a.CurrentPeer.Id.ToString(), "ready VPN appears as connected in the UI status");
        byte[] packet = VpnPolicyTests.Packet(aHandler.LocalIp.ToString(), bHandler.LocalIp.ToString());
        aSession!.Capture(packet);
        await Wait(() => bSession!.Received.Any(p => p.SequenceEqual(packet)), "IPv4 crosses the automatic VPN as soon as both adapters are ready");
        LogFirstIpv4("Initial connection");
        Check(petitions == 0, "explicit VPN permission bypasses the petition without granting other applications");
        b.PeerStore!.AddOrUpdate([IPAddress.Loopback], [(ushort)a.LocalBoundPort], a.CurrentPeer.CertHash, save: true);
        b.PeerStore.SetAutomaticPermission(a.CurrentPeer.CertHash, "vpn", true);
        var consent = bController.Configuration; consent.Peers[0].AutoAccept = false;
        bController.SaveConfiguration(consent, consent.Revision);
        Check(!b.HasAutomaticProtocolPermission(a.CurrentPeer, bHandler.ProtocolId), "explicit VPN consent overrides an older saved automatic grant");
        consent = bController.Configuration; consent.Peers[0].AutoAccept = true; bController.SaveConfiguration(consent, consent.Revision);
        byte[] streamPacket = VpnPolicyTests.Packet(aHandler.LocalIp.ToString(), bHandler.LocalIp.ToString(), 1235);
        byte[] streamFrame = new byte[streamPacket.Length + 2];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(streamFrame, (ushort)streamPacket.Length);
        streamPacket.CopyTo(streamFrame, 2);
        await aHandler.ActivePeers.Values.Single().Stream.WriteAsync(streamFrame);
        await aHandler.ActivePeers.Values.Single().Stream.FlushAsync();
        await Wait(() => bSession!.Received.Any(p => p.SequenceEqual(streamPacket)), "stream fallback uses the same IPv4 policy");
        var remote = bHandler.ActivePeers.Values.Single();
        int received = bSession!.Received.Count;
        bHandler.ProcessIncomingPacket(remote, VpnPolicyTests.Packet("10.203.99.99", bHandler.LocalIp.ToString()));
        Check(bSession.Received.Count == received && remote.DroppedPackets > 0, "authenticated peer cannot spoof an unauthorized source");
        bHandler.ProcessIncomingPacket(remote, VpnPolicyTests.Packet(aHandler.LocalIp.ToString(), "192.168.1.10"));
        Check(bSession.Received.Count == received, "simple LAN does not expose the physical network");
        aController.PausePeer(b.CurrentPeer.Id); aHandler.DisconnectPeer(b.CurrentPeer.Id);
        await Wait(() => !aHandler.HasActivePeer(b.CurrentPeer.Id) && !bHandler.HasActivePeer(a.CurrentPeer.Id), "manual disconnect closes both VPN sessions");
        await Task.Delay(4500);
        Check(!aHandler.HasActivePeer(b.CurrentPeer.Id), "paused VPN does not immediately reconnect");
        Check(aHandler.IncomingSessionPolicy(b.CurrentPeer) == false, "paused VPN rejects the other side's automatic attempts too");
        Volatile.Write(ref acceptedAt, 0);
        aController.ResumePeer(b.CurrentPeer.Id);
        await Wait(() => aHandler.HasActivePeer(b.CurrentPeer.Id) && bHandler.HasActivePeer(a.CurrentPeer.Id), "resuming restores the VPN automatically");
        byte[] resumedPacket = VpnPolicyTests.Packet(aHandler.LocalIp.ToString(), bHandler.LocalIp.ToString(), 1236);
        aSession!.Capture(resumedPacket);
        await Wait(() => bSession!.Received.Any(p => p.SequenceEqual(resumedPacket)), "the first IPv4 packet arrives after reconnecting");
        LogFirstIpv4("Reconnect");
        var advanced = bController.Configuration; advanced.Mode = "advanced";
        advanced.AutoAssign = false; advanced.LocalAddress = bHandler.LocalIp.ToString(); advanced.SubnetMask = "255.255.255.255";
        advanced.Peers[0].AccessibleDestinations = [];
        bController.SaveConfiguration(advanced, advanced.Revision);
        await Wait(() => aHandler.HasActivePeer(b.CurrentPeer.Id) && bHandler.HasActivePeer(a.CurrentPeer.Id), "advanced policy applies and reconnects after configuration change");
        Check(bSession!.Routes.Contains(aHandler.LocalIp + "/32"), "manual /32 interface installs a route to the peer's authorized virtual address");
        int beforeUnsolicited = bSession!.Received.Count;
        bHandler.ProcessIncomingPacket(bHandler.ActivePeers.Values.Single(), packet);
        Check(bSession.Received.Count == beforeUnsolicited, "advanced empty destination ACL blocks unsolicited local access");
        byte[] request = VpnPolicyTests.Packet(bHandler.LocalIp.ToString(), aHandler.LocalIp.ToString(), 2345, 8080);
        bSession.Capture(request);
        await Wait(() => aSession!.Received.Any(p => p.SequenceEqual(request)), "advanced peer can initiate a permitted outgoing flow");
        await Task.Delay(1200);
        byte[] response = VpnPolicyTests.Packet(aHandler.LocalIp.ToString(), bHandler.LocalIp.ToString(), 8080, 2345);
        aSession!.Capture(response);
        await Wait(() => bSession!.Received.Any(p => p.SequenceEqual(response)), "authenticated flow replies return without granting unsolicited local access");
        var failedSession = bSession; failedSession!.FailCapture = true;
        await Wait(() => !ReferenceEquals(bSession, failedSession) && bHandler.IsActive, "orchestrator recreates an adapter whose capture loop failed");
        await Wait(() => aHandler.HasActivePeer(b.CurrentPeer.Id) && bHandler.HasActivePeer(a.CurrentPeer.Id), "VPN reconnects after adapter recovery");
        var disabled = bController.Configuration; disabled.Enabled = false; bController.SaveConfiguration(disabled, disabled.Revision);
        await Wait(() => !bHandler.IsActive && !aHandler.HasActivePeer(b.CurrentPeer.Id), "disabling the receiver revokes the live VPN");
        Check(bHandler.IncomingSessionPolicy(a.CurrentPeer) == false, "disabled VPN cannot be resurrected by an incoming session");

        void LogFirstIpv4(string phase)
        {
            long accepted = Volatile.Read(ref acceptedAt);
            long receivedAt = Volatile.Read(ref bSession!.LastReceivedAt);
            Check(accepted > 0 && receivedAt >= accepted, "receiving adapter observes IPv4 after VPN acceptance");
            Console.WriteLine($"[VPN] {phase}, acceptance to first IPv4: {Stopwatch.GetElapsedTime(accepted, receivedAt).TotalMilliseconds:F1} ms.");
        }
    }
}
