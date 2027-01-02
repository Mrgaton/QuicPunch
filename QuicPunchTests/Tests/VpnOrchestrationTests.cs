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
        var joined = otherWorkspace.Execute(new("join", Guid.Empty, 0, null, 0, null, null, null, invitation.Code, false, 0, Access: "all"));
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
        thirdWorkspace.Execute(new("join", Guid.Empty, 0, null, 0, null, null, null, thirdInvitation.Code, false, 0, Access: "all"));
        Check(!third.IsTrustedPeer(owner.CurrentPeer.CertHash), "accepting a signed zone invitation grants no general contact trust to its owner");
        thirdWorkspace.Execute(new("preferences", created.Id, 3, null, 0, null, null, null, null, true, 1307));
        string gamesSubnet = workspace.GetView().Suggestions[0];
        var games = workspace.Execute(new("create", Guid.Empty, 0, "Juegos de prueba", 0, gamesSubnet, null, null, null, false, 0));
        var gamesInvitation = workspace.Execute(new("invite", games.Id, 1, null, 0, null, null, identity, null, false, 0));
        otherWorkspace.Execute(new("join", Guid.Empty, 0, null, 0, null, null, null, gamesInvitation.Code, false, 0));
        Check(otherWorkspace.Snapshot().Single(item => item.Zone.Id == games.Id).Settings.Allow == "all" && VpnZoneWorkspace.DefaultAccess(VpnZoneKind.Services) == "icmp",
            "joining somebody else's services opens nothing here beyond ping unless it is chosen");

        using var stop = new CancellationTokenSource();
        var primaryAdapters = new ConcurrentDictionary<Guid, Session>();
        var secondaryAdapters = new ConcurrentDictionary<Guid, Session>();
        var thirdAdapters = new ConcurrentDictionary<Guid, Session>();
        await using var ownerProtocol = new VpnZoneProtocol(owner, workspace, stop.Token, id => new Adapter(session => primaryAdapters[id] = session), () => true);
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
        string thirdIdentity = Convert.ToHexString(third.CurrentPeer.CertHash);
        VpnZoneStats Stats(VpnZoneWorkspace source, Guid id) => source.GetStats().Zones.Single(zone => zone.Id == id);
        VpnPeerStats Peer(VpnZoneWorkspace source, Guid id, string who) => Stats(source, id).Peers.Single(peer => peer.Identity == who);
        await Wait(() => Peer(workspace, created.Id, thirdIdentity) is { Negotiated: true, RemoteMtu: <= 1307 } narrow && narrow.Mtu == Math.Min(narrow.LocalMtu, narrow.RemoteMtu) &&
            Peer(workspace, created.Id, identity) is { Negotiated: true, RemoteMtu: <= 1372 and > 1307 } wide && wide.Mtu == Math.Min(wide.LocalMtu, wide.RemoteMtu),
            "each pair uses the smaller of its two limits and one narrow member does not slow the others down");
        Check(primaryAdapters[created.Id].Mtu == 1420 && Stats(workspace, created.Id).Connected == 2, "the adapter keeps its own size and the view counts who is connected");
        thirdWorkspace.Execute(new("settings", created.Id, 3, null, 0, null, null, null, null, false, 0,
            new VpnZoneSettings { Peers = [new() { Identity = workspace.LocalIdentity, Mtu = 1290 }] }));
        await Wait(() => Peer(workspace, created.Id, thirdIdentity).Mtu == 1290 && thirdAdapters[created.Id].Mtu == 1307, "a limit chosen for one member reaches it without restarting the adapter");

        invitee.UntrustPeer(third.CurrentPeer.CertHash);
        await Wait(() => !memberProtocol.HasConnectedPeer(created.Id, third.CurrentPeer.Id) && memberProtocol.HasConnectedPeer(created.Id, owner.CurrentPeer.Id),
            "locally blocking a zone member keeps the other zones and members available");
        Check(!invitee.CanAccessApplicationProtocol(thirdAsSeenByInvitee, memberProtocol.ProtocolId, QP.TransportType.Wan),
            "an explicit local block overrides signed membership");

        string chosenAddress = Ipv4Prefix.Format(Ipv4Prefix.Parse(gamesSubnet).Network + 200);
        try { await memberProtocol.RequestAddressAsync(games.Id, 2, chosenAddress); throw new Exception("An address must not change without the owner."); }
        catch (InvalidDataException) { Check(true, "members cannot change their address in a new zone"); }
        workspace.Execute(new("allow-address-requests", games.Id, 2, null, 0, null, null, null, null, true, 0));
        await Wait(() => otherWorkspace.Snapshot().Single(item => item.Zone.Id == games.Id).Zone.AllowAddressRequests, "the owner can allow it");
        await Task.Delay(1500); // El adaptador la aplica en su siguiente vuelta.
        var reserved = await memberProtocol.RequestAddressAsync(games.Id, 3, chosenAddress);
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

        long delivered = Peer(workspace, created.Id, identity).TotalSent;
        Check(delivered >= servicePacket.Length && Peer(otherWorkspace, created.Id, workspace.LocalIdentity).TotalReceived >= servicePacket.Length &&
            Stats(workspace, created.Id).TotalSent >= delivered, "both ends count what each member sent and received");

        // Lo que se permite abrir se decide en cada equipo y se puede retirar con la sesión abierta.
        void Settings(VpnZoneWorkspace target, Guid id, VpnZoneSettings settings) =>
            target.Execute(new("settings", id, target.Snapshot().Single(item => item.Zone.Id == id).Zone.Revision, null, 0, null, null, null, null, false, 0, settings));
        async Task<bool> Arrives(Session from, Session to, byte[] packet)
        {
            from.Capture(packet);
            for (int attempt = 0; attempt < 40; attempt++)
            {
                if (to.Received.Any(item => item.SequenceEqual(packet))) return true;
                await Task.Delay(20);
            }
            return false;
        }
        string ownerAddress = zones[created.Id].Members.Single(member => member.Identity == workspace.LocalIdentity).Address;
        string memberAddress = zones[created.Id].Members.Single(member => member.Identity == identity).Address;
        Settings(otherWorkspace, created.Id, new() { Allow = "udp/9001" });
        await Wait(() => Peer(workspace, created.Id, identity).Access == "udp/9001", "the other side knows what it may open");
        Check(!await Arrives(primaryAdapters[created.Id], secondaryAdapters[created.Id], VpnPolicyTests.Packet(ownerAddress, memberAddress, 22100, 9000)) &&
            await Arrives(primaryAdapters[created.Id], secondaryAdapters[created.Id], VpnPolicyTests.Packet(ownerAddress, memberAddress, 22100, 9001)) &&
            Peer(otherWorkspace, created.Id, workspace.LocalIdentity).BlockedPackets > 0, "only the permitted port is reachable and the rest is counted");
        Check(await Arrives(secondaryAdapters[created.Id], primaryAdapters[created.Id], VpnPolicyTests.Packet(memberAddress, ownerAddress, 22101, 9000)) &&
            await Arrives(primaryAdapters[created.Id], secondaryAdapters[created.Id], VpnPolicyTests.Packet(ownerAddress, memberAddress, 9000, 22101)), "answers come back without opening a port");
        Settings(workspace, created.Id, new() { Peers = [new() { Identity = identity, Blocked = true }] });
        await Wait(() => !ownerProtocol.HasConnectedPeer(created.Id, invitee.CurrentPeer.Id) && !memberProtocol.HasConnectedPeer(created.Id, owner.CurrentPeer.Id) &&
            ownerProtocol.HasConnectedPeer(games.Id, invitee.CurrentPeer.Id), "blocking a member in one zone leaves the others alone");
        Settings(workspace, created.Id, new() { Peers = [new() { Identity = identity, From = ["203.0.113.0/24"] }] });
        await Task.Delay(1500);
        Check(!ownerProtocol.HasConnectedPeer(created.Id, invitee.CurrentPeer.Id), "a member is refused outside its permitted networks");
        Settings(workspace, created.Id, new() { Peers = [new() { Identity = identity, From = ["127.0.0.0/8", "::1"] }] });
        await Wait(() => ownerProtocol.HasConnectedPeer(created.Id, invitee.CurrentPeer.Id) && memberProtocol.HasConnectedPeer(created.Id, owner.CurrentPeer.Id), "and accepted inside them");
        Settings(otherWorkspace, created.Id, new() { Allow = "all", DownloadLimit = 400_000 });
        await Wait(() => Peer(workspace, created.Id, identity) is { RemoteLimit: 400_000 }, "the sender learns the receiver's speed limit");
        long before = Peer(otherWorkspace, created.Id, workspace.LocalIdentity).TotalReceived, started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started).TotalSeconds < 3)
        {
            for (int index = 0; index < 20; index++) primaryAdapters[created.Id].Capture(VpnPolicyTests.Packet(ownerAddress, memberAddress, 22102, 9000, 1000));
            await Task.Delay(50);
        }
        double rate = (Peer(otherWorkspace, created.Id, workspace.LocalIdentity).TotalReceived - before) * 8 / Stopwatch.GetElapsedTime(started).TotalSeconds;
        Check(rate is > 200_000 and < 520_000 && Peer(workspace, created.Id, identity).LimitedPackets > 0, $"3.2 Mbit/s are held near the 0.4 agreed ({rate / 1e6:0.00})");
        Settings(otherWorkspace, created.Id, new());

        const string external = "198.51.100.20";
        string ownerHash = workspace.LocalIdentity;
        Settings(otherWorkspace, games.Id, new() { Peers = [new() { Identity = ownerHash, Routes = ["198.51.100.0/24"] }] });
        await Wait(() => Peer(workspace, games.Id, identity).Uses.Contains("198.51.100.0/24"), "the gateway knows which network the member wants");
        Check(!await Arrives(secondaryAdapters[games.Id], primaryAdapters[games.Id], VpnPolicyTests.Packet(chosenAddress, external, 22300)) &&
            !secondaryAdapters[games.Id].Routes.Contains("198.51.100.0/24"), "a route the other end does not share is neither installed nor used");
        Settings(workspace, games.Id, new() { Forward = ["198.51.100.0/24"] });
        await Wait(() => primaryAdapters[games.Id].Forwarding && secondaryAdapters[games.Id].Routes.Contains("198.51.100.0/24") &&
            ownerProtocol.HasConnectedPeer(games.Id, invitee.CurrentPeer.Id) && memberProtocol.HasConnectedPeer(games.Id, owner.CurrentPeer.Id) &&
            Peer(otherWorkspace, games.Id, ownerHash).Offers.Contains("198.51.100.0/24") && Peer(workspace, games.Id, identity).Uses.Contains("198.51.100.0/24"),
            "the route is installed once both ends agree");
        var outbound = VpnPolicyTests.Packet(chosenAddress, external, 22301);
        secondaryAdapters[games.Id].Capture(outbound);
        await Wait(() => primaryAdapters[games.Id].Received.Any(packet => packet.SequenceEqual(outbound)), "routed IPv4 reaches the gateway adapter over QUIC");
        var inbound = VpnPolicyTests.Packet(external, chosenAddress, 22302);
        primaryAdapters[games.Id].Capture(inbound);
        await Wait(() => secondaryAdapters[games.Id].Received.Any(packet => packet.SequenceEqual(inbound)), "the selected gateway can return traffic from that prefix");
        Check(!secondaryAdapters[created.Id].Routes.Contains("198.51.100.0/24") &&
            new VpnZoneWorkspace(invitee).Snapshot().Single(item => item.Zone.Id == games.Id).Settings.Peer(ownerHash).Agreed.Contains("198.51.100.0/24"),
            "the agreed route persists independently of other zones");
        Settings(workspace, games.Id, new());
        await Wait(() => ownerProtocol.HasConnectedPeer(games.Id, invitee.CurrentPeer.Id) && Peer(otherWorkspace, games.Id, ownerHash) is { Connected: true, Negotiated: true, Offers.Length: 0 }, "the gateway stops sharing it");
        Check(!await Arrives(secondaryAdapters[games.Id], primaryAdapters[games.Id], VpnPolicyTests.Packet(chosenAddress, external, 22303)) &&
            secondaryAdapters[games.Id].Routes.Contains("198.51.100.0/24"), "traffic then stops instead of leaving outside the VPN");

        otherWorkspace.Execute(new("preferences", created.Id, 3, null, 0, null, null, null, null, false, 1372));
        await Wait(() => !ownerProtocol.HasConnectedPeer(created.Id, invitee.CurrentPeer.Id) && ownerProtocol.HasConnectedPeer(games.Id, invitee.CurrentPeer.Id),
            "pausing one zone withdraws its manifest entry without disconnecting the other");
        workspace.Execute(new("remove", games.Id, 4, null, 0, null, null, identity, null, false, 0));
        await Wait(() => otherWorkspace.Snapshot().Single(item => item.Zone.Id == games.Id).Zone.Revision == 5 &&
            !ownerProtocol.HasConnectedPeer(games.Id, invitee.CurrentPeer.Id), "owner revocation travels over QUIC and withdraws the connected zone");
        var revoked = otherWorkspace.GetView().Zones.Single(item => item.Zone.GetProperty("id").GetGuid() == games.Id);
        Check(revoked.State == "revoked", "the remote workspace exposes the withdrawn membership");

        otherWorkspace.Execute(new("delete", games.Id, 5, null, 0, null, null, null, null, false, 0));
        Check(otherWorkspace.GetView().Zones.Single().Zone.GetProperty("id").GetGuid() == created.Id, "a member can leave a zone for good");
        workspace.Execute(new("delete", created.Id, 3, null, 0, null, null, null, null, false, 0));
        Check(workspace.GetView().Zones.Single().Zone.GetProperty("id").GetGuid() == games.Id && Directory.GetFiles(Path.Combine(owner.NodeAppDataPath, "vpn"), "*.conf").Length == 1, "the owner deletes a zone and its file");
        await Wait(() => thirdWorkspace.GetView().Zones.Single().State == "revoked", "connected members learn that the zone is gone");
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
