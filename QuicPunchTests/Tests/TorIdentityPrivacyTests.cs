using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using QuicPunch;
using QuicPunch.Helpers;
using QuicNet.Protocols;
using QuicNet.Watch.Domain;
using QuicNet.Watch.Protocols;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static class TorIdentityPrivacyTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    public static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "qp-tor-privacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            TestTorProxyBoundary();
            foreach (bool bundle in new[] { false, true }) TestMigration(Path.Combine(root, bundle ? "bundle" : "legacy"), bundle);
            await TestTransportMetadataAsync(Path.Combine(root, "node"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestTorProxyBoundary()
    {
        var relay = new Uri("wss://example.invalid");
        foreach (System.Net.IWebProxy? proxy in new System.Net.IWebProxy?[] { null, new System.Net.WebProxy() })
        {
            bool blocked = false;
            try { using var transport = QuicPunch.NostrDiscovery.CreateRelayTransport("tor", proxy, relay); }
            catch (InvalidOperationException) { blocked = true; }
            Check(blocked, "Tor discovery refuses a missing or bypassed proxy before connecting");
        }
        var socks = new System.Net.WebProxy("socks5://127.0.0.1:9050");
        using var accepted = QuicPunch.NostrDiscovery.CreateRelayTransport("tor", socks, relay);
        Check(accepted != null, "Tor relay accepts an explicit SOCKS proxy");
    }

    private static void TestMigration(string path, bool bundle)
    {
        Directory.CreateDirectory(path);
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] pfx, key;
        using (var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var request = new CertificateRequest("CN=PRIVATE-DESKTOP-8231", signing, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509Extension(new Oid("1.3.6.1.4.1.99999.1"), ecdh.ExportSubjectPublicKeyInfo(), false));
            using var original = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
            pfx = original.Export(X509ContentType.Pfx);
            key = ecdh.ExportPkcs8PrivateKey();
        }
        byte[] nostr = NostrSchnorr.DerivePrivateKey(key, "QuicPunch:NostrIdentity"u8.ToArray());
        byte[] untouchedWan = RandomNumberGenerator.GetBytes(200);
        File.WriteAllBytes(Path.Combine(path, "wan_identity.bin"), untouchedWan);
        string[] files = bundle ? ["tor_identity.bin"] : ["tor_peerCert.pfx", "tor_ecdhKey.key"];
        if (bundle)
        {
            using var file = File.Create(Path.Combine(path, files[0]));
            using var writer = new BinaryWriter(file);
            writer.Write("QPID"u8); writer.Write((byte)2);
            writer.Write(pfx.Length); writer.Write(pfx); writer.Write(key.Length); writer.Write(key);
        }
        else
        {
            File.WriteAllBytes(Path.Combine(path, files[0]), pfx);
            File.WriteAllBytes(Path.Combine(path, files[1]), key);
        }
        byte[][] before = files.Select(name => File.ReadAllBytes(Path.Combine(path, name))).ToArray();
        string pseudonym;
        using (var manager = new CertManager(path, "tor"))
        {
            pseudonym = manager.PeerName;
            string[] words = pseudonym.Split(' ');
            Check(words.Length == 3 && words[0].All(char.IsAsciiLetter) && words[1].All(char.IsAsciiLetter) &&
                words[2].Length == 3 && words[2].All(char.IsAsciiDigit), "Tor displays two words and a number instead of the certificate subject");
            Check(PqIdentity.Validate(manager.ExportPublicDevice(), 2, manager.CertPublicHash, out _) &&
                !PqIdentity.Validate(manager.ExportPublicDevice(), 1, manager.CertPublicHash, out _) &&
                manager.NostrPrivateKey.SequenceEqual(nostr), "A previous profile keeps its Nostr identity with an independent v2 pin");
        }
        using (var reloaded = new CertManager(path, "tor")) Check(reloaded.PeerName == pseudonym, "Tor pseudonym persists across reloads");
        Check(files.Select((name, i) => File.ReadAllBytes(Path.Combine(path, name)).SequenceEqual(before[i])).All(same => same) &&
            (bundle || !File.Exists(Path.Combine(path, "tor_identity.bin"))), "The previous identity files are read without being rewritten");
        Check(untouchedWan.SequenceEqual(File.ReadAllBytes(Path.Combine(path, "wan_identity.bin"))), "Reading the Tor profile leaves the WAN identity unchanged");
        using (var fresh = new CertManager(Path.Combine(path, "fresh"), "tor"))
        {
            string created = fresh.PeerName;
            byte[] bytes = File.ReadAllBytes(fresh.IdentityPath);
            Check(bytes[4] == 3 && bytes.Length < 100 && created.Split(' ').Length == 3, "A new profile stores only a seed and its name");
        }
        CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(pfx); CryptographicOperations.ZeroMemory(nostr);
    }

    private static async Task TestTransportMetadataAsync(string path)
    {
        await using var node = new QP(appDataPath: path) { WanEnabled = false, EnableUpnp = false };
        const string realName = "real-wan-user@real-desktop-8291";
        node.CurrentPeer.Name = realName;
        Check(node.TorCurrentPeer.Name != realName && node.CertManager.CertPublicHash.AsSpan().SequenceEqual(node.TorCertManager.CertPublicHash) == false &&
            node.WanNostrPublicKeyHex != node.TorNostrPublicKeyHex, "Tor and WAN have independent names, signing keys and Nostr keys");
        node.TorCurrentPeer.OnionAddress = new string('a', 56) + ".onion";
        node.TorCurrentPeer.PortArray = [443];
        node.TorCurrentPeer.ConnectionFlags.IsTor = true;
        const string privateTorName = "private Tor profile name";
        node.TorCurrentPeer.Name = privateTorName;
        node.TorCurrentPeer.Addresses = [System.Net.IPAddress.Parse("192.0.2.25")];
        foreach (var type in new[] { QuicPunchStructures.MessageType.Interrogation, QuicPunchStructures.MessageType.Hello })
        {
            byte[] hello = node.GenerateHelloPayload(type, true, challengeNonce: new byte[24], transport: QP.TransportType.Tor);
            using var reader = new BinaryReader(new MemoryStream(hello));
            reader.BaseStream.Position = QP.MagicHeader.Length + 1 + node.TorCurrentPeer.CertHash.Length;
            var flags = new ConnectionFlags(reader.ReadByte());
            Check(EndpointAddressCodec.ReadList(reader).Length == 0, $"Tor {type} does not transmit IP addresses");
            _ = PortAdvertisementCodec.ReadDiscovery(reader, flags, "test");
            _ = PortAdvertisementCodec.ReadHostPort(reader, flags);
            Check(reader.ReadByte() == 0 && hello.AsSpan().IndexOf(node.CertManager.ExportPublicDevice()) < 0,
                $"Tor {type} contains no profile name or WAN signing key");
        }
        var payloadMethod = typeof(QuicPunch.Discovery.PeerDiscoveryManager).GetMethod("GetTorNostrDiscoveryPayload", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        string announcement = (string)payloadMethod.Invoke(node.Discovery, null)!;
        using (var payload = JsonDocument.Parse(announcement))
        {
            Check(payload.RootElement.GetProperty("name").GetString() == node.TorCertManager.PeerName &&
                !announcement.Contains(realName) && !announcement.Contains(privateTorName), "Tor discovery announces only the certificate pseudonym");
            Check(!payload.RootElement.TryGetProperty("wan", out _), "Tor discovery does not attach a WAN invitation");
        }
        node.TorCurrentPeer.Name = node.TorCertManager.PeerName;
        var chat = new ChatHandler { NostrMessagingEnabled = true };
        node.RegisterProtocol(chat);
        using var torPeer = new PeerInfo { NetworkType = QP.NetworkType.Tor, ActiveTransport = QP.TransportType.Tor, NostrPubKey = new string('b', 64) };
        torPeer.SetCertificateHash(RandomNumberGenerator.GetBytes(32));
        node.AvailablePeers[torPeer.Id] = torPeer;
        Check(ReferenceEquals(node.GetLocalIdentityForPeer(torPeer), node.TorCurrentPeer), "Application protocols select the Tor local identity");
        chat.OnGetHistoryForPeer += _ => new() { ("history1", realName, "old message", DateTime.UtcNow, null), ("history2", "Me", "local message", DateTime.UtcNow, null) };
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var chatStream = new CaptureStream("{\"type\":\"chat_sync_req\"}");
        await using var connection = QuicPunch.QuicConnection.CreateDummy(new MemoryStream(), QuicConnectionRole.Client);
        Task chatTask = chat.HandleAsync(connection, chatStream, torPeer, lifetime.Token);
        await chatStream.Waiting.Task.WaitAsync(lifetime.Token);
        Check((await chat.SendMessageAsync(torPeer.Id, realName, "hello")).Success, "Tor chat sends a message");
        Check((await ChatHandler.SendFileOfferAsync(torPeer.Id, realName, Guid.NewGuid(), "sample.txt", 0, "text/plain", new string('a', 64))).Success, "Tor chat sends a file offer");
        var frames = chatStream.Frames();
        Check(frames.Where(p => p.TryGetProperty("sender", out _)).All(p => p.GetProperty("sender").GetString() != realName), "Tor chat messages, file offers and synchronized history do not emit WAN names");
        Check(frames.Where(p => p.GetProperty("type").GetString() is "chat_msg" or "chat_file_offer").All(p => p.GetProperty("sender").GetString() == node.TorCurrentPeer.Name), "Outgoing Tor messages use the local Tor pseudonym");
        var mailbox = node.GetMailboxChannel(chat.ProtocolId);
        bool blocked = false;
        try { await mailbox.SendOfflineAsync(torPeer, "must not fall back to WAN"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Tor")) { blocked = true; }
        Check(blocked, "Tor contacts cannot fall back to the WAN mailbox identity");
        await mailbox.Store.InitializeAsync();
        Check((await mailbox.Store.QueryAsync(new MailboxHistoryQuery(chat.ProtocolId))).Count == 0, "Blocked Tor fallback queues no WAN messages");
        string queuedId = Guid.NewGuid().ToString();
        await mailbox.Store.TryAddAsync(new MailboxStoredMessage(queuedId, chat.ProtocolId, MailboxMessageDirection.Outgoing,
            MailboxDeliveryState.Queued, torPeer.Id, node.WanNostrPublicKeyHex!, torPeer.NostrPubKey!, realName, "old pending message"u8.ToArray(),
            "text/plain", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, false, 0, null, null, null, null));
        Check(await mailbox.RetryPendingAsync() == 0, "Old pending Tor messages are not retried through WAN");
        var stopped = (await mailbox.Store.QueryAsync(new MailboxHistoryQuery(chat.ProtocolId))).Single();
        Check(stopped.State == MailboxDeliveryState.Failed && stopped.LastError?.Contains("Tor") == true, "Blocked legacy retry records an explicit Tor isolation error");
        using var watch = new WatchControlHandler(); node.RegisterProtocol(watch);
        using var watchStream = new CaptureStream();
        Task watchTask = watch.HandleAsync(connection, watchStream, torPeer, lifetime.Token);
        await watchStream.Waiting.Task.WaitAsync(lifetime.Token);
        Check(await watch.SendAsync(torPeer.Id, new WatchWireMessage("clock_ping", Guid.Empty, node.CurrentPeer.Id, TargetPeerId: node.CurrentPeer.Id)), "Watch sends a control message over Tor");
        var control = watchStream.Frames().Single();
        Check(control.GetProperty("SenderPeerId").GetGuid() == node.TorCurrentPeer.Id && control.GetProperty("TargetPeerId").GetGuid() == node.TorCurrentPeer.Id, "Watch uses Tor identity IDs instead of WAN IDs on the wire");
        lifetime.Cancel();
        await Task.WhenAll(chatTask, watchTask);
        using var directPeer = new PeerInfo();
        Check(ReferenceEquals(node.GetLocalIdentityForPeer(directPeer), node.CurrentPeer), "Direct peers retain the WAN identity");
    }

    private sealed class CaptureStream : MemoryStream
    {
        private readonly MemoryStream _incoming = new();
        public readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CaptureStream(string? incoming = null)
        {
            if (incoming != null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(incoming);
                var length = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
                _incoming.Write(length); _incoming.Write(bytes); _incoming.Position = 0;
            }
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_incoming.Position < _incoming.Length) return await _incoming.ReadAsync(buffer, ct);
            Waiting.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return 0;
        }
        public List<JsonElement> Frames()
        {
            var result = new List<JsonElement>(); var bytes = ToArray(); int offset = 0;
            while (offset < bytes.Length)
            {
                int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4)); offset += 4;
                using var doc = JsonDocument.Parse(bytes.AsMemory(offset, length)); result.Add(doc.RootElement.Clone()); offset += length;
            }
            return result;
        }
    }
}
