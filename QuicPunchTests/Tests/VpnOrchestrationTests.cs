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
using QuicPunch.Permissions;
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
        await node.StartAsync(); await node.Mailbox.StopAsync();
        node.CurrentPeer.Addresses = [IPAddress.Loopback]; node.CurrentPeer.PortArray = [(ushort)node.LocalBoundPort];
        return node;
    }
    public static async Task RunAsync()
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        string root = Path.Combine(Path.GetTempPath(), "quicnet-vpn-orchestrator-" + Guid.NewGuid().ToString("N"));
        try { await ExerciseInvitationsAsync(root); await ExerciseZoneWorkspaceAsync(root); }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // La invitación llega sola y quien decide es el permiso «Redes privadas» del invitado.
    private static async Task ExerciseInvitationsAsync(string root)
    {
        await using var owner = await Node(Path.Combine(root, "invite-owner"));
        await using var guest = await Node(Path.Combine(root, "invite-guest"));
        foreach (var (node, other) in new[] { (owner, guest), (guest, owner) })
        {
            node.PeerStore!.AddOrUpdate(other.CurrentPeer, autoConnect: false, save: true);
            node.TrustPeer(other.CurrentPeer.CertHash);
        }
        string identity = Convert.ToHexString(guest.CurrentPeer.CertHash);
        byte[] ownerPin = owner.CurrentPeer.CertHash.ToArray();
        var zones = new VpnZoneWorkspace(owner);
        var guestZones = new VpnZoneWorkspace(guest);
        using var sender = new VpnInvitationHandler(owner, zones, CancellationToken.None);
        using var receiver = new VpnInvitationHandler(guest, guestZones, CancellationToken.None);
        var answers = new ConcurrentQueue<VpnInvitationAnswer?>();
        var automatic = new ConcurrentQueue<string?>();
        sender.Answered += (_, _, answer) => answers.Enqueue(answer);
        receiver.JoinedAutomatically += (_, _, error) => automatic.Enqueue(error);
        var asked = new ConcurrentQueue<HandshakeRequest>();
        bool accept = false;
        guest.Manager.HandshakeRequested += (request, _) => { asked.Enqueue(request); return Task.FromResult(new HandshakeDecision(accept, null, null)); };

        (Guid Id, string Code) Invite(string name)
        {
            var id = zones.Execute(new("create", Guid.Empty, 0, name, 1, zones.GetView().Suggestions[1], null, null, null, false, 0)).Id;
            return (id, zones.Execute(new("invite", id, 1, null, 0, null, null, identity, null, false, 0)).Code!);
        }
        var first = Invite("Primera");
        Check(!sender.Offer(identity, "Primera", first.Code), "an invitation is not offered to a disconnected contact");
        await owner.ProcessIncomingPacketAsync(guest.GenerateHelloPayload(MessageType.Interrogation, true), new IPEndPoint(IPAddress.Loopback, guest.LocalBoundPort), QP.TransportType.Wan);
        await guest.ProcessIncomingPacketAsync(owner.GenerateHelloPayload(MessageType.Interrogation, true), new IPEndPoint(IPAddress.Loopback, owner.LocalBoundPort), QP.TransportType.Wan);
        await owner.EnsureMultiplexerConnectedAsync(owner.AvailablePeers[guest.CurrentPeer.Id]).WaitAsync(TimeSpan.FromSeconds(15));
        async Task<VpnInvitationAnswer?> Send((Guid Id, string Code) invitation)
        {
            answers.Clear();
            Check(sender.Offer(identity, "Red", invitation.Code), "an invitation is offered to a connected contact");
            await Wait(() => !answers.IsEmpty, "the invitation is answered");
            return answers.Single();
        }

        var permissions = guest.PeerStore!.Permissions;
        permissions.SetContactRule(ownerPin, PermissionCatalog.Vpn, PermissionEffect.Deny);
        Check(await Send(first) == null && asked.IsEmpty && !guestZones.IsMember(first.Id), "a denied contact cannot invite nor disturb");
        permissions.SetContactRule(ownerPin, PermissionCatalog.Vpn, null);
        Check(await Send(first) == VpnInvitationAnswer.Declined && asked.Single() is { Capability: PermissionCatalog.Vpn } request &&
            request.Detail!.Contains("Primera") && !guestZones.IsMember(first.Id), "by default the invitation names the network and can be declined");
        accept = true;
        Check(await Send(first) == VpnInvitationAnswer.Joined && asked.Count == 2 && guestZones.IsMember(first.Id) && automatic.IsEmpty, "an accepted invitation joins the network");
        permissions.SetContactRule(ownerPin, PermissionCatalog.Vpn, PermissionEffect.Allow);
        var second = Invite("Segunda");
        Check(await Send(second) == VpnInvitationAnswer.Joined && asked.Count == 2 && guestZones.IsMember(second.Id) && automatic.Single() == null,
            "an allowed contact adds this computer without asking and it is announced");
        Check(!guest.PeerStore.Allows(ownerPin, PermissionCatalog.Input) && !guest.PeerStore.Allows(ownerPin, PermissionCatalog.DiskExplore) &&
            !guest.PeerStore.Allows(ownerPin, PermissionCatalog.SpeedTest), "adding to networks grants nothing else");
        // Un código dirigido a otro equipo no sirve aunque lo mande un contacto con permiso.
        string stranger = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Check(await receiver.DecideAsync(guest.AvailablePeers[owner.CurrentPeer.Id], "qzone1." + stranger, () => Task.CompletedTask, CancellationToken.None) == VpnInvitationAnswer.Failed,
            "a forged invitation is ignored");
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
        var workspace = new VpnZoneWorkspace(owner);
        var otherWorkspace = new VpnZoneWorkspace(invitee);
        var routed = new VpnZoneWorkspace(owner, systemRoutes: () => [("172.21.177.128/25", "other-vpn")]);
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
        var saved = new VpnZoneWorkspace(invitee).GetView().Zones.Single();
        Check(joined.Id == created.Id && !saved.Owned && saved.Zone.GetProperty("members").GetArrayLength() == 2,
            "device joins a signed zone and preserves it across workspace instances");
        var paused = otherWorkspace.Execute(new("preferences", joined.Id, 2, null, 0, null, null, null, null, false, 1420));
        Check(paused.Workspace.Zones.Single().State == "paused" && workspace.GetView().Zones.Single().Enabled,
            "pausing a zone changes only the local device");

        otherWorkspace.Execute(new("preferences", joined.Id, 2, null, 0, null, null, null, null, true, 1372));
        var thirdWorkspace = new VpnZoneWorkspace(third);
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
            new VpnZoneWorkspace(owner).Snapshot().Single(item => item.Zone.Id == created.Id).Mtu == 1307,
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
            new VpnZoneWorkspace(invitee).Snapshot().Single(item => item.Zone.Id == games.Id).Routing?.Gateway == ownerHash,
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
}
