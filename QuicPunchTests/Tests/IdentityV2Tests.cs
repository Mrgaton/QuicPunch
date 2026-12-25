using System.Net;
using System.Security.Cryptography;
using System.Buffers.Text;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Security;
using QuicNet.Updates;
using System.Text;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static class IdentityV2Tests
{
    private static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or ArgumentException or IOException) { return; }
        throw new InvalidOperationException("Accepted an invalid v2 input.");
    }

    public static async Task RunAsync()
    {
        Require(Convert.ToHexString(Sha3Crypto.Hash384("abc"u8)) ==
            "EC01498288516FC926459F58E2C6AD8DF9B473CB0FC08C2596DA7CF0E49BE4B298D88CEA927AC7F539F1EDF228376D25","FIPS 202 SHA3-384");
        foreach (int length in new[] {0,103,104,105,53248,53249})
        {
            byte[] data = RandomNumberGenerator.GetBytes(length);
            using var stream = new MemoryStream(data);
            Require((await Sha3Crypto.Hash384Async(stream)).SequenceEqual(Sha3Crypto.Hash384(data)), "Streaming digest boundary.");
        }
        Reject(() => DiscoveryGroup.Parse(new byte[20]));
        using var a = PqIdentity.Ephemeral();
        using var b = PqIdentity.Ephemeral();
        using var tor = PqIdentity.Ephemeral(2);
        Require(!PqIdentity.Validate(a.TlsCertificate,1,a.Pin,out _) && PqIdentity.Validate(a.TlsCertificate,3,a.Pin,out _) &&
            !PqIdentity.Validate(a.Certificate,3,a.Pin,out _),"TLS and signing keys have distinct purposes");
        Require(PqIdentity.Validate(a.Certificate,1,a.Pin,out int generation) && generation==1,"WAN device");
        Require(!PqIdentity.Validate(a.Certificate,2,a.Pin,out _) && !PqIdentity.Validate(a.Certificate,1,b.Pin,out _) &&
            !PqIdentity.Validate([.. a.Certificate,0],1,a.Pin,out _) && !PqIdentity.Validate(a.Certificate[..^1],1,a.Pin,out _) &&
            !PqIdentity.Validate(new byte[16385],1,a.Pin,out _) && !PqIdentity.Validate(tor.Certificate,1,tor.Pin,out _),"Scope, pin and DER");
        byte[] group = DiscoveryGroup.FromName("á"u8);
        Guid attempt = Guid.NewGuid();
        byte[] exporter = RandomNumberGenerator.GetBytes(32);
        byte[] Proof(bool server,Guid id,byte[] binding) =>
            PeerAuthentication.Transcript(server,1,id,binding,group,a.Certificate,b.Certificate,a.Pin,b.Pin);
        var original = Proof(false,attempt,exporter);
        var signature = a.Sign(original);
        Require(PqIdentity.Verify(a.Certificate,original,signature) &&
            !PqIdentity.Verify(b.Certificate,original,signature) &&
            !PqIdentity.Verify(a.Certificate,Proof(true,attempt,exporter),signature) &&
            !PqIdentity.Verify(a.Certificate,Proof(false,Guid.NewGuid(),exporter),signature) &&
            !PqIdentity.Verify(a.Certificate,Proof(false,attempt,new byte[32]),signature),"Stale or reflected channel proof");
        Reject(() => Proof(true,attempt,[]));
        using var client = new PeerInfo { Addresses=[IPAddress.Parse("192.0.2.1")],PortArray=[443] };
        client.SetDevice(a.Certificate,a.Pin,1);
        using var server = new PeerInfo();
        server.SetDevice(b.Certificate,b.Pin,1);
        Require(QuicPunchConnection.AmIServer(client,server)!=QuicPunchConnection.AmIServer(server,client),"Role symmetry");
        byte[] token = Base64Url.DecodeFromChars(Utilities.EncodeEndpointToken(client));
        Require(token.Length==39,"Compact WAN invitation");
        token[0]=0;
        Reject(() => Utilities.DecodeEndpointToken(Base64Url.EncodeToString(token)));
        using var onion = new PeerInfo { OnionAddress=new string('a',56)+".onion", NetworkType=QP.NetworkType.Tor, PortArray=[443] };
        onion.SetDevice(tor.Certificate,tor.Pin,2);
        Require(Base64Url.DecodeFromChars(Utilities.EncodeEndpointToken(onion)).Length==70,"Compact Tor invitation");

        var ciphertext = new byte[1088];
        using var send = new ProbeKey(PqIdentity.Encapsulate(b.ProbePublicKey,ciphertext));
        using var receive = new ProbeKey(b.Decapsulate(ciphertext));
        var probe = ConnectivityProbe.Create(attempt,Guid.NewGuid(),Guid.Empty,client,server,send.Bytes);
        Require(ConnectivityProbe.TryVerify(probe,attempt,server,client,receive.Bytes,out _,out _) &&
            !ConnectivityProbe.TryVerify(probe,Guid.NewGuid(),server,client,receive.Bytes,out _,out _),"Probe attempt");
        probe[^1]^=1;
        Require(!ConnectivityProbe.TryVerify(probe,attempt,server,client,receive.Bytes,out _,out _),"Probe corruption");
        Reject(() => b.Decapsulate(ciphertext[..^1]));
        var exchange = new ControlExchange();
        Require(exchange.Publish(a.Certificate).Length==44,"No certificate in the offer");
        Reject(() => exchange.Publish(new byte[16385]));
        await using (var pending = MsQuicBridgeTransport.Create(a,b.Pin))
        {
            Require(pending.Authorization==null && pending.DatagramChannel==null,"No datagrams before proof");
            try { await pending.OpenOutboundStreamAsync(QuicStreamType.Bidirectional); throw new Exception("Premature stream"); }
            catch (InvalidOperationException) { }
        }

        Require(PqNative.CheckMail(b.Certificate,b.Certificate.Length,b.MailCertificate,b.MailCertificate.Length)==1,
            "Recipient delegation");
        var cms = a.Mail(false,b.MailCertificate,original);
        Require(b.Mail(true,a.Certificate,cms).SequenceEqual(original),"CMS interop");
        Reject(() => b.Mail(true,b.Certificate,cms));
        cms[^1]^=1;
        Reject(() => b.Mail(true,a.Certificate,cms));
        Reject(() => tor.Mail(false,b.MailCertificate,original));
        CheckRenewal();
        CheckUpdates(a);
        await CheckMigration(client);
        await CheckChannelFailure(a, b, wrongAttempt: true);
        await CheckChannelFailure(a, b, wrongAttempt: false);
    }

    private static void CheckUpdates(PqIdentity fixture)
    {
        using var rsa = RSA.Create(2048);
        var spki = new byte[4096];
        int n = PqNative.CredentialKey(fixture.Certificate,fixture.Certificate.Length,0,spki,spki.Length);
        Require(n>0,"ML-DSA-65 test SPKI");
        var feed = new Uri(ReleaseIdentity.FeedUrl);
        string digest = Convert.ToHexString(Sha3Crypto.Hash384("abc"u8));
        string hash = Convert.ToHexString(SHA256.HashData("abc"u8));
        byte[] body = Encoding.UTF8.GetBytes("{\"schema\":1,\"channel\":\"stable\",\"signaturePolicy\":\"rsa+mldsa65-v2\","+
            "\"version\":\"2.0.0\",\"build\":123,\"artifacts\":{\"win-x64\":{\"url\":\"new.exe\",\"size\":3,\"sha256\":\""+
            hash+"\",\"sha3_384\":\""+digest+"\"}}}");
        string signed = Convert.ToBase64String(rsa.SignData(body,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1));
        UpdateArtifact Parse(byte[]? anchor,byte[] signature) => UpdateManifest.ParseWithAnchor(
            Encoding.UTF8.GetBytes("{\"payload\":\""+Convert.ToBase64String(body)+"\",\"signature\":\""+signed+
            "\",\"mlDsa65\":\""+Convert.ToBase64String(signature)+"\"}"),feed,"win-x64",rsa.ExportSubjectPublicKeyInfoPem(),"stable",anchor);
        var proof = fixture.Sign(body);
        Require(Parse(spki[..n],proof).Sha3_384==digest,"Dual-signed exact payload");
        Reject(() => Parse(null,proof));
        Reject(() => Parse(spki[..n],[]));
        proof[0]^=1;
        Reject(() => Parse(spki[..n],proof));
    }

    private static void CheckRenewal()
    {
        byte[] root = new byte[16384], device = new byte[16384], sibling = new byte[16384];
        try
        {
            int rn = PqNative.Generate(0, root, root.Length);
            int dn = PqNative.Generate(0, device, device.Length);
            int sn = PqNative.Generate(0, sibling, sibling.Length);
            Require(rn > 0 && dn > 0 && sn > 0, "ML-DSA fixture.");
            byte[] Issue(byte[] key, int length, uint generation)
            {
                byte[] der = new byte[PqIdentity.MaxCertificate];
                int n = PqNative.Issue(root, rn, key, length, 1, generation, der, der.Length);
                Require(n > 0, "Delegation issuance.");
                return der[..n];
            }
            byte[] pin = new byte[32], original = Issue(device, dn, 1);
            Require(PqNative.Validate(original, original.Length, 1, pin) == 1, "Original generation.");
            using var peer = new PeerInfo();
            peer.SetDevice(original, pin, 1);
            byte[] renewal = Issue(device, dn, 2);
            Require(peer.AdmitVerifiedHello(original, pin, 1, 10, true) &&
                !peer.AdmitVerifiedHello(renewal, pin, 1, 9, false) &&
                !peer.AdmitVerifiedHello(Issue(sibling, sn, 3), pin, 1, 100, true) &&
                peer.AdmitVerifiedHello(renewal, pin, 1, 11, false) &&
                !peer.AdmitVerifiedHello(original, pin, 1, 12, true) &&
                peer.DeviceCertificate!.AsSpan().SequenceEqual(renewal), "Renewal allowed a replay or device substitution.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(root);
            CryptographicOperations.ZeroMemory(device);
            CryptographicOperations.ZeroMemory(sibling);
        }
    }

    private static ushort ReserveLoopbackPort()
    {
        using var udp = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return checked((ushort)((IPEndPoint)udp.Client.LocalEndPoint!).Port);
    }

    private static async Task CheckChannelFailure(PqIdentity a, PqIdentity b, bool wrongAttempt)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ReserveLoopbackPort();
        var address = new IPEndPoint(IPAddress.Loopback, port);
        Guid attempt = Guid.NewGuid();
        var clientAuth = new PeerAuthentication(attempt, null, [], b.Certificate);
        var serverAuth = new PeerAuthentication(wrongAttempt ? Guid.NewGuid() : attempt,
            wrongAttempt ? null : RandomNumberGenerator.GetBytes(32), [], a.Certificate);
        await using var server = MsQuicBridgeTransport.Create(b, a.Pin, authentication: serverAuth);
        await using var client = MsQuicBridgeTransport.Create(a, b.Pin, address, authentication: clientAuth);
        server.Listen(port);
        client.Connect(address, 0);
        var both = Task.WhenAll(server.WaitConnectedAsync(deadline.Token), client.WaitConnectedAsync(deadline.Token));
        try { await both; }
        catch (Exception) when (both.Exception?.Flatten().InnerExceptions.Any(e => e is CryptographicException) == true) { }
        Require(!deadline.IsCancellationRequested && both.IsFaulted &&
            server.Authorization == null && client.Authorization == null &&
            server.DatagramChannel == null && client.DatagramChannel == null,
            "Mismatched attempt or password must fail closed on both endpoints.");
    }

    // RFC 7693, appendix A, and RFC 9106, section 5.3.
    private static void CheckArgon2id()
    {
        var blake = new Argon2id.Blake2b(64); blake.Append("abc"u8);
        byte[] digest = new byte[64]; blake.Finish(digest);
        Require(Convert.ToHexString(digest).StartsWith("BA80A53F981C4D0D6A2797B69F12F6E94C212F14685AC4B74B12BB6FDBFFA2D1", StringComparison.Ordinal), "BLAKE2b vector");
        byte[] Bytes(int count, byte value) { var data = new byte[count]; data.AsSpan().Fill(value); return data; }
        byte[] tag = Argon2id.Derive(Bytes(32, 1), Bytes(16, 2), 32, 32, 3, 4, Bytes(8, 3), Bytes(12, 4));
        Require(Convert.ToHexString(tag) == "0D640DF58D78766C08C037A34A8B53C9D01EF0452D75B65EB52520E96B01E659", "Argon2id vector");
    }

    private static async Task CheckMigration(PeerInfo replacement)
    {
        var dir = Directory.CreateTempSubdirectory("quicnet-v2-fixture-");
        try
        {
            string path = Path.Combine(dir.FullName,"profile");
            byte[] nostr = RandomNumberGenerator.GetBytes(32);
            using var local = PqIdentity.LoadOrCreate(path,1,nostr);
            using var verifier = PqIdentity.LoadOrCreate(path+".remote",1,RandomNumberGenerator.GetBytes(32));
            CheckArgon2id();
            byte[] backup = local.Backup("test only passphrase"u8);
            Require(backup[5] == 2, "New backups must use Argon2id.");
            string restored = path+".restored";
            Reject(() => PqIdentity.RestoreNew(restored,1,backup,"wrong passphrase"u8,nostr));
            Reject(() => PqIdentity.RestoreNew(restored,2,backup,"test only passphrase"u8,nostr));
            // Simulate process death after the sealing key is durable.
            PqIdentity.WriteNew(restored + ".restoring", Sha3Crypto.Hash384(backup));
            File.Copy(path + ".seal", restored + ".seal");
            Reject(() => PqIdentity.LoadOrCreate(restored, 1, nostr));
            byte[] alternate = local.Backup("test only passphrase"u8);
            Reject(() => PqIdentity.RestoreNew(restored, 1, alternate, "test only passphrase"u8, nostr));
            PqIdentity.RestoreNew(restored,1,backup,"test only passphrase"u8,nostr);
            Require(!File.Exists(restored + ".restoring"), "Restore did not commit.");
            Reject(() => PqIdentity.RestoreNew(restored,1,backup,"test only passphrase"u8,nostr));
            using var recovered = PqIdentity.LoadOrCreate(restored,1,nostr);
            using (var standalone = new CertManager(Path.Combine(dir.FullName,"standalone"),"wan"))
            {
                standalone.ImportEncryptedIdentity(backup,"test only passphrase"u8);
                Require(standalone.NostrPrivateKey.SequenceEqual(nostr) && standalone.CertPublicHash.SequenceEqual(local.Pin),
                    "Standalone recovery did not retain relay identity");
            }
            Require(recovered.Pin.SequenceEqual(local.Pin) && recovered.MailboxSecret.SequenceEqual(local.MailboxSecret),"Recovery");
            Require(verifier.Accepts(local.Pin,local.Certificate,true),"First device");
            var meeting = RandomNumberGenerator.GetBytes(32);
            local.Remember(verifier.Pin,verifier.Certificate,meeting);
            verifier.Remember(local.Pin,local.Certificate,meeting);
            CryptographicOperations.ZeroMemory(meeting);
            Guid attempt = Guid.NewGuid();
            var tagged = local.AttachReunion(verifier.Pin,verifier.Certificate,attempt,new byte[1088]);
            Require(tagged.Length==1136 && verifier.CheckReunion(local.Pin,local.Certificate,attempt,tagged) &&
                !verifier.CheckReunion(local.Pin,local.Certificate,Guid.NewGuid(),tagged),"Pairwise MAC must bind the attempt");
            var otherId = RandomNumberGenerator.GetBytes(48);
            byte[] initialList = local.SignRevocations(1,DateTimeOffset.UtcNow.AddDays(1),[otherId]);
            local.ApplyRevocations(local.Pin, local.Certificate, initialList);
            Reject(() => local.Backup("test only passphrase"u8));
            local.PublishRevocations(initialList);
            byte[] withLedger = local.Backup("test only passphrase"u8);
            string snapshotPath = path + ".snapshot";
            PqIdentity.RestoreNew(snapshotPath,1,withLedger,"test only passphrase"u8,nostr);
            using (var snapshot = PqIdentity.LoadOrCreate(snapshotPath,1,nostr))
                Require(snapshot.PublishedRevocations().SequenceEqual(initialList), "Recovery lost revocations.");
            byte[] list = local.SignRevocations(2,DateTimeOffset.UtcNow.AddDays(1),
                [otherId, PqIdentity.DeviceId(local.Certificate)]);
            string refused = path + ".refused";
            Reject(() => PqIdentity.RestoreNew(refused,1,withLedger,"test only passphrase"u8,nostr,list));
            Require(!File.Exists(refused) && !File.Exists(refused+".seal") && !File.Exists(refused+".restoring"),
                "A revoked device left a partial installation.");
            byte[] expired = local.SignRevocations(1, DateTimeOffset.UtcNow.AddDays(-1), [otherId]);
            byte[] renewed = local.SignRevocations(2, DateTimeOffset.UtcNow.AddDays(1), [otherId]);
            Reject(() => local.ValidateRecoveryLists(expired, null));
            Reject(() => local.ValidateRecoveryLists(null, expired));
            Reject(() => local.ValidateRecoveryLists(expired, initialList));
            Reject(() => local.ApplyRevocations(local.Pin, local.Certificate, expired));
            local.ValidateRecoveryLists(expired, renewed);
            byte[] rollback = local.SignRevocations(2,DateTimeOffset.UtcNow.AddDays(1),[]);
            Reject(() => local.ValidateRecoveryLists(expired, rollback));
            Reject(() => PqIdentity.RestoreNew(refused,1,withLedger,"test only passphrase"u8,nostr,rollback));
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                ushort port = ReserveLoopbackPort();
                var address = new IPEndPoint(IPAddress.Loopback,port);
                await using var listener = MsQuicBridgeTransport.Create(verifier, local.Pin);
                await using var caller = MsQuicBridgeTransport.Create(local, verifier.Pin, address);
                listener.Listen(port);
                caller.Connect(address, 0);
                await Task.WhenAll(listener.WaitConnectedAsync(deadline.Token),caller.WaitConnectedAsync(deadline.Token));
                Require(listener.Authorization != null && listener.DatagramChannel != null, "Positive channel control.");
                byte[] forged = list.ToArray();
                forged[^1] ^= 1;
                Reject(() => verifier.ApplyRevocations(local.Pin,local.Certificate,forged));
                Require(listener.Authorization != null, "Forged revocation closed a valid channel.");
                verifier.ApplyRevocations(local.Pin,local.Certificate,list);
                Require(listener.Authorization == null && listener.DatagramChannel == null &&
                    !listener.SendDatagram(new byte[] { 1 }), "Revocation must disable the live transport.");
            }
            Require(!verifier.Accepts(local.Pin,local.Certificate),"Revocation");
            local.PublishRevocations(list);
            Reject(() => local.Backup("test only passphrase"u8));
            Reject(() => verifier.ApplyRevocations(local.Pin,local.Certificate,list));
            using var restarted = PqIdentity.LoadOrCreate(path+".remote",1,verifier.NostrSecret);
            Require(!restarted.Accepts(local.Pin,local.Certificate),"Persistent revocation");
            string oldPath = Path.Combine(dir.FullName,"peers.db");
            using (var old = new PeerStore(oldPath,watch:false))
                old.AddOrUpdate(new[] { IPAddress.Loopback },new ushort[] { 443 },local.Pin,true);
            byte[] before = File.ReadAllBytes(oldPath);
            using var book = PeerStore.OpenProfile(dir.FullName,watch:false);
            var pending = book.SavedPeers.Single();
            Require(pending.NeedsNewInvitation && !pending.Trusted && !pending.AutoConnect,"Suspend legacy rights");
            var updated = book.ConfirmInvitation(local.Pin,Utilities.EncodeEndpointToken(replacement));
            Require(updated.PreviousContactId==pending.PeerId && updated.AutomaticPermissions.Length==0 &&
                updated.Profile==PeerProfile.Friend && File.ReadAllBytes(oldPath).SequenceEqual(before),"Explicit migration");
        }
        finally { dir.Delete(recursive:true); }
    }
}
