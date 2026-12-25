// Protocolo del relé sin red: cifrado, mensajes, etiquetas, cola y configuración.
using System.Net;
using System.Security.Cryptography;
using System.Text;
using QuicNet.Relay;

namespace QuicPunchTests.Tests;

internal static class RelayProtocolTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static bool Fails<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    public static async Task RunAsync()
    {
        Kem();
        Handshake();
        Identity();
        Messages();
        Tags();
        await QueueAsync();
        Options();
    }

    private static void Kem()
    {
        var implementations = new List<RelayKem>();
        if (MLKem.IsSupported) implementations.Add(new RelayKem.Managed());
        if (RelayKem.Native.Available) implementations.Add(new RelayKem.Native());
        Console.WriteLine("ML-KEM: " + string.Join(", ", implementations.Select(i => i.GetType().Name)));
        Check(implementations.Count > 0, "This system has ML-KEM-768");
        bool agree = true;
        foreach (var creates in implementations)
            foreach (var opens in implementations)
                foreach (var seals in implementations)
                {
                    byte[] key = creates.Generate();
                    byte[] shared = opens.Public(key);
                    var (ciphertext, secret) = seals.Encapsulate(shared);
                    agree &= shared.Length == 1184 && ciphertext.Length == 1088 && secret.AsSpan().SequenceEqual(opens.Decapsulate(key, ciphertext));
                }
        Check(agree, $"Every ML-KEM implementation reads the keys and secrets of the others ({implementations.Count})");
        Check(implementations.All(i => Fails<CryptographicException>(() => i.Encapsulate(new byte[1183]))), "A public key of the wrong size is rejected");
        Check(implementations.All(i => Fails<CryptographicException>(() => i.Encapsulate(Enumerable.Repeat((byte)0xff, 1184).ToArray()))), "A public key with impossible values is rejected");
    }

    private static void Handshake()
    {
        using var relay = RelayIdentity.Create();
        using var other = RelayIdentity.Create();
        using var client = new RelayHandshake.Client(relay.PublicKey, relay.Id);
        var (reply, server) = RelayHandshake.Accept(relay, client.Hello);
        var mine = client.Finish(reply);
        byte[] first = mine.Seal("hello"u8), second = mine.Seal("again"u8);
        Check(server.Open(first).AsSpan().SequenceEqual("hello"u8), "Client and relay agree on the keys");
        Check(Fails<CryptographicException>(() => server.Open(first)), "A repeated message is rejected");
        byte[] third = mine.Seal("third"u8);
        Check(Fails<CryptographicException>(() => server.Open(third)), "An out-of-order message is rejected");
        Check(server.Open(second).AsSpan().SequenceEqual("again"u8), "Rejected messages do not disturb the sequence");
        Check(mine.Open(server.Seal("back"u8)).AsSpan().SequenceEqual("back"u8), "The other direction has its own keys");
        Check(Fails<CryptographicException>(() => mine.Open(mine.Seal("mirror"u8))), "A message sent back to its author is rejected");
        Check(mine.Seal(new byte[1]).Length == mine.Seal(new byte[126]).Length && mine.Seal(new byte[127]).Length > 144, "Message sizes are rounded to 128 bytes");

        Check(Fails<CryptographicException>(() => new RelayHandshake.Client(other.PublicKey, relay.Id)), "Another relay's keys do not match the identifier");
        Check(Fails<CryptographicException>(() => RelayHandshake.Accept(other, client.Hello)), "Another relay cannot answer the greeting");
        // Un impostor que conoce las claves públicas del relé, pero no las privadas, contesta con las suyas.
        using var forged = new RelayHandshake.Client(other.PublicKey, other.Id);
        var (forgedReply, _) = RelayHandshake.Accept(other, forged.Hello);
        Check(Fails<CryptographicException>(() => client.Finish(forgedReply)), "An impostor's answer is rejected");

        bool rejected = true;
        foreach (int at in new[] { 0, 31, 32, 700, 1119, 1120, 2000, 2303, 2304, client.Hello.Length - 1 })
        {
            byte[] altered = [.. client.Hello];
            altered[at] ^= 1;
            rejected &= Fails<CryptographicException>(() => RelayHandshake.Accept(relay, altered));
        }
        foreach (int at in new[] { 0, 32, 1119, 1120, reply.Length - 1 })
        {
            byte[] altered = [.. reply];
            altered[at] ^= 1;
            rejected &= Fails<CryptographicException>(() => client.Finish(altered));
        }
        Check(rejected, "A greeting altered anywhere is rejected");
        Check(Fails<CryptographicException>(() => RelayHandshake.Accept(relay, new byte[client.Hello.Length])) && Fails<CryptographicException>(() => RelayHandshake.Accept(relay, new byte[10])), "An empty X25519 key and a short greeting are rejected");
        // Quien repite un saludo grabado no conoce las claves efímeras: ni abre la respuesta ni recibe la misma.
        var (replayed, replayedSealer) = RelayHandshake.Accept(relay, client.Hello);
        Check(!replayed.AsSpan().SequenceEqual(reply) && Fails<CryptographicException>(() => replayedSealer.Open(first)), "Replaying a recorded session does not reopen it");
        int[] sizes = [.. Enumerable.Range(0, 8).Select(_ => { using var c = new RelayHandshake.Client(relay.PublicKey, relay.Id); return c.Hello.Length; })];
        Check(sizes.Distinct().Count() > 1, "Greetings vary in size");
    }

    private static void Identity()
    {
        string folder = Directory.CreateTempSubdirectory("quicnet-relay-test-").FullName, path = Path.Combine(folder, "identity.key");
        try
        {
            using var created = RelayIdentity.LoadOrCreate(path);
            using var loaded = RelayIdentity.LoadOrCreate(path);
            using var client = new RelayHandshake.Client(created.PublicKey, created.Id);
            RelayHandshake.Accept(loaded, client.Hello);
            Check(created.Id.AsSpan().SequenceEqual(loaded.Id), "The relay keeps its identity after restarting");
            if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Only its owner can read the relay key");
            File.WriteAllBytes(path, File.ReadAllBytes(path)[..100]);
            Check(Fails<InvalidDataException>(() => RelayIdentity.LoadOrCreate(path)) && new FileInfo(path).Length == 100, "A damaged identity is an error and is not replaced");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void Messages()
    {
        byte[] tag = RandomNumberGenerator.GetBytes(16), ticket = RandomNumberGenerator.GetBytes(32);
        RelayMessage[] all =
        [
            new RelayMessage.Open("clave"), new RelayMessage.Open(""), new RelayMessage.Listen([tag, tag]), new RelayMessage.Unlisten([tag]), new RelayMessage.Call(7, tag, true),
            new RelayMessage.Accept(9, false), new RelayMessage.Decline(1), new RelayMessage.Ping(), new RelayMessage.Welcome(1_800_000_000, IPAddress.Parse("203.0.113.9"), 20_000, 1024),
            new RelayMessage.Rejected(RelayReason.AccessKey), new RelayMessage.Ring(3, tag), new RelayMessage.Circuit(4, true, ticket, IPAddress.Parse("2001:db8::1")),
            new RelayMessage.Circuit(4, false, ticket, null), new RelayMessage.Refused(5, false, RelayReason.NotFound), new RelayMessage.Pong(), new RelayMessage.Draining(30)
        ];
        bool same = true, strict = true;
        foreach (var message in all)
        {
            byte[] encoded = message.Encode();
            var decoded = RelayMessage.Decode(encoded);
            same &= decoded.GetType() == message.GetType() && decoded.Encode().AsSpan().SequenceEqual(encoded);
            for (int length = 0; length < encoded.Length; length++) strict &= Fails<InvalidDataException>(() => RelayMessage.Decode(encoded.AsSpan(0, length)));
            strict &= Fails<InvalidDataException>(() => RelayMessage.Decode([.. encoded, 0]));
        }
        Check(same, "Every message survives encoding");
        Check(strict, "Messages cut short or with extra data are rejected");
        var random = new Random(1);
        for (int i = 0; i < 200_000; i++)
        {
            byte[] noise = new byte[random.Next(0, 80)];
            random.NextBytes(noise);
            if (noise.Length > 0 && i % 2 == 0) noise[0] = (byte)random.Next(0, 28);
            try { RelayMessage.Decode(noise); }
            catch (InvalidDataException) { }
        }
        Check(true, "Random data never causes any other error");
    }

    private static void Tags()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32), relay = RandomNumberGenerator.GetBytes(32), ana = RandomNumberGenerator.GetBytes(32), luis = RandomNumberGenerator.GetBytes(32);
        var day = new DateOnly(2027, 1, 1);
        byte[] tag = RelayTags.Derive(secret, relay, ana, day);
        Check(tag.Length == 16 && tag.AsSpan().SequenceEqual(RelayTags.Derive(secret, relay, ana, day)), "Both contacts obtain the same tag");
        byte[][] others = [RelayTags.Derive(secret, relay, luis, day), RelayTags.Derive(secret, luis, ana, day), RelayTags.Derive(secret, relay, ana, day.AddDays(1)), RelayTags.Derive(luis, relay, ana, day)];
        Check(others.All(other => !other.AsSpan().SequenceEqual(tag)), "The tag changes with direction, relay, day and secret");
    }

    private static async Task QueueAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var queue = new PacketQueue(16 * 1024);
        byte[] buffer = new byte[16 * 1024];
        for (int i = 0; i < 100; i++) queue.Enqueue(Encoding.ASCII.GetBytes($"{i:000}" + new string('x', 997)));
        int length = await queue.DequeueAsync(buffer, deadline.Token);
        Check(queue.Dropped == 84 && Encoding.ASCII.GetString(buffer, 2, 3) == "084" && length == 16 * 1002 && queue.Count == 0, "A full queue drops the oldest packets");
        queue.Enqueue(new byte[PacketQueue.MaxPacket + 1]);
        queue.Enqueue([]);
        Check(queue.Count == 0, "Empty and oversized packets are ignored");
        Check(!PacketQueue.Split([0, 5, 1, 2], queue) && !PacketQueue.Split([0], queue) && !PacketQueue.Split([0, 0], queue) && !PacketQueue.Split([255, 255, 1], queue) && queue.Count == 0, "A malformed batch is rejected");

        var late = new PacketQueue(16 * 1024, 100);
        late.Enqueue([1]); late.Enqueue([2]);
        await Task.Delay(200, deadline.Token);
        late.Enqueue([3]);
        Check(await late.DequeueAsync(buffer, deadline.Token) == 3 && buffer[2] == 3 && late.Dropped == 2, "Packets that waited too long give way to new ones");
        late.Enqueue([4]);
        await Task.Delay(200, deadline.Token);
        Check(await late.DequeueAsync(buffer, deadline.Token) == 3 && buffer[2] == 4, "A single late packet is still delivered");

        // Varios productores a la vez: ningún paquete se pierde, se repite ni se queda esperando.
        var shared = new PacketQueue(8 << 20, 60_000);
        var seen = new System.Collections.Concurrent.ConcurrentDictionary<int, byte>();
        int total = 0;
        using var finished = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var consumer = Task.Run(async () =>
        {
            byte[] batch = new byte[4096];
            try
            {
                while (true)
                {
                    int read = await shared.DequeueAsync(batch, finished.Token);
                    for (int at = 0; at < read; at += 6)
                        if (!seen.TryAdd(BitConverter.ToInt32(batch, at + 2), 0)) throw new Exception("Repeated packet");
                        else if (Interlocked.Increment(ref total) == 400_000) finished.Cancel();
                }
            }
            catch (OperationCanceledException) { }
        });
        await Task.WhenAll(Enumerable.Range(0, 4).Select(p => Task.Run(() => { for (int i = 0; i < 100_000; i++) shared.Enqueue(BitConverter.GetBytes(p * 100_000 + i)); })));
        await consumer;
        Check(total == 400_000 && shared.Dropped == 0, "Several senders share a queue without losing or repeating packets");
    }

    private static void Options()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{ "port": 8443, /* comentario */ "limits": { "circuitMbps": 50 }, }""");
            var options = RelayOptions.Load(path);
            Check(options is { Port: 8443, AdminPort: 9464, Limits: { CircuitMbps: 50, SustainedMbps: 4, CircuitsPerAddress: 8 } } && options.AccessKey == "", "Omitted settings keep their defaults");
            File.WriteAllText(path, """{ "prot": 8443 }""");
            Check(Fails<InvalidDataException>(() => RelayOptions.Load(path)), "A misspelled setting is an error");
            File.WriteAllText(path, """{ "limits": { "circuitMbps": -1 } }""");
            Check(Fails<InvalidDataException>(() => RelayOptions.Load(path)), "A negative limit is an error");
        }
        finally { File.Delete(path); }
    }
}
