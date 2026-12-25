using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuicNet.Protocols;
using QuicNet.WebUi;
using QuicPunch;

namespace QuicPunchTests.Tests;

/// <summary>What leaves this computer in a conversation, and what survives a slow or cancelled send.</summary>
internal static class ChatDeliveryTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
    }

    public static async Task RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("qp-chat-delivery-").FullName;
        try
        {
            UpgradeRemovesPaths(root);
            CompressionIsBounded();
            await SlowFrameSurvivesCancellation();
            await HistoryIsIncremental();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static void UpgradeRemovesPaths(string root)
    {
        const string secretPath = "C:\\\\Users\\\\nombre-privado\\\\outbox\\\\a.txt";
        string offer = "{\"type\":\"file_offer\",\"fileId\":\"" + Guid.NewGuid() + "\",\"name\":\"a.txt\",\"size\":3,\"sha256\":\"" + new string('a', 64) +
            "\",\"mime\":\"text/plain\",\"isMe\":true,\"path\":\"" + secretPath + "\"}";
        Check(!ChatHandler.WithoutLocalPath(offer).Contains("nombre-privado") && ChatHandler.WithoutLocalPath(offer).Contains("a.txt"), "a file offer leaves without its local path");
        Check(ChatHandler.WithoutLocalPath("{\"type\":\"text\",\"text\":\"\\\"file_offer\\\" path\"}").Contains("path") &&
            ChatHandler.WithoutLocalPath("{roto \"file_offer\"") == "{roto \"file_offer\"", "other messages are left exactly as written");

        string path = Path.Combine(root, "history.db");
        string peer = Guid.NewGuid().ToString();
        var store = new ChatHistoryStore(path);
        store.Save(new(peer, "offer", "Me", offer, DateTime.Now, true, true));
        store.Save(new(peer, "deleted", "Me", "texto-borrado-unico", DateTime.Now, true, true));
        using (var db = new SqliteConnection($"Data Source={path}"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA user_version=0";
            command.ExecuteNonQuery();
        }
        store = new ChatHistoryStore(path);
        Check(!store.GetMessage(peer, "offer")!.Message.Contains("nombre-privado"), "opening an older history removes the stored paths");
        store.DeleteMessage(peer, "deleted");
        SqliteConnection.ClearAllPools();
        foreach (string file in Directory.GetFiles(root, "history.db*"))
        {
            string bytes = Encoding.Latin1.GetString(File.ReadAllBytes(file));
            Check(!bytes.Contains("texto-borrado-unico") && !bytes.Contains("nombre-privado"), $"{Path.GetFileName(file)} keeps no deleted text or path");
        }
        store.Save(new(peer, "waiting", "Me", "hola", DateTime.Now, true, false));
        Check(store.GetKnownIds(peer, 10).Order().SequenceEqual(["deleted", "offer"]), "unconfirmed messages are requested again and deleted ones are not");
    }

    private static void CompressionIsBounded()
    {
        byte[] text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("mensaje repetido ", 400)));
        byte[] packed = ChatCompression.TryPackMessage(text)!;
        Check(packed.Length < text.Length / 10 && ChatCompression.UnpackMessage(packed, text.Length).AsSpan().SequenceEqual(text), "a message travels compressed");
        Check(ChatCompression.TryPackMessage(RandomNumberGenerator.GetBytes(4096)) == null, "incompressible data travels as it is");
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(1), text.Length - 1);
        foreach (var attempt in new Action[] { () => ChatCompression.UnpackMessage(packed, text.Length), () => ChatCompression.UnpackMessage(packed, 100) })
        {
            bool rejected = false;
            try { attempt(); } catch (InvalidDataException) { rejected = true; }
            Check(rejected, "a false or excessive length is rejected");
        }
    }

    private sealed class GateStream : MemoryStream
    {
        public readonly TaskCompletionSource Open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Closed;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Open.Task.WaitAsync(ct);
            await base.WriteAsync(buffer, ct);
        }
        public override void Close() => Closed = true;
    }

    private static async Task SlowFrameSurvivesCancellation()
    {
        using var peer = new PeerInfo();
        var stream = new GateStream();
        var session = new ChatHandler.ChatSession(peer, stream);
        using var timeout = new CancellationTokenSource();
        bool cancelled = false;
        Task started = session.SendJsonAsync(new QuicNet.Serialization.ChatHandlerMessage1("first"), timeout.Token);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        timeout.Cancel();
        try { await started; } catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && !stream.Closed, "an expired send stops waiting without closing the conversation");
        Task second = session.SendJsonAsync(new QuicNet.Serialization.ChatHandlerMessage1("second"));
        stream.Open.SetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        byte[] sent = stream.ToArray();
        int first = BinaryPrimitives.ReadInt32LittleEndian(sent);
        int next = BinaryPrimitives.ReadInt32LittleEndian(sent.AsSpan(4 + first));
        Check(JsonDocument.Parse(sent.AsMemory(4, first)).RootElement.GetProperty("type").GetString() == "first" &&
            JsonDocument.Parse(sent.AsMemory(8 + first, next)).RootElement.GetProperty("type").GetString() == "second" &&
            sent.Length == 8 + first + next, "both frames arrive whole and in order");
    }

    private sealed class Duplex(Stream input, Stream output) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => output.WriteAsync(buffer, ct);
        public override Task FlushAsync(CancellationToken ct) => output.FlushAsync(ct);
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static async Task HistoryIsIncremental()
    {
        var toB = new Pipe(); var toA = new Pipe();
        using var peerA = new PeerInfo { Name = "Ana" }; using var peerB = new PeerInfo { Name = "Blas" };
        peerA.SetCertificateHash(RandomNumberGenerator.GetBytes(32)); peerB.SetCertificateHash(RandomNumberGenerator.GetBytes(32));
        var a = new ChatHandler(); var b = new ChatHandler();
        var received = new List<ChatHandler.HistoryItem>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string longText = new('x', 200_000);
        a.OnGetHistoryForPeer += _ => [("known", "Me", "no debe repetirse", DateTime.Now, null), ("mine", "Me", longText, DateTime.Now.AddYears(3), null),
            ("yours", "Blas", "lo escribió Blas", DateTime.Now, null), ("file", "Me", "{\"type\":\"file_offer\",\"name\":\"a\",\"path\":\"C:\\\\privado\"}", DateTime.Now, null)];
        b.OnGetKnownMessageIds += _ => ["known"];
        b.OnHistoryItemReceived += (_, item) => { received.Add(item); if (received.Count == 3) done.TrySetResult(); };
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var first = QuicPunch.QuicConnection.CreateDummy(new MemoryStream(), QuicConnectionRole.Client);
        await using var second = QuicPunch.QuicConnection.CreateDummy(new MemoryStream(), QuicConnectionRole.Client);
        Task runA = a.HandleAsync(first, new Duplex(toA.Reader.AsStream(), toB.Writer.AsStream()), peerB, lifetime.Token);
        Task runB = b.HandleAsync(second, new Duplex(toB.Reader.AsStream(), toA.Writer.AsStream()), peerA, lifetime.Token);
        await done.Task.WaitAsync(lifetime.Token);
        Check(received.Select(item => item.MsgId).SequenceEqual(["mine", "yours", "file"]), "only the missing messages are sent");
        Check(received[0].FromContact && !received[1].FromContact, "each recovered message keeps its author");
        Check(received[0].Content == longText && received[0].Timestamp <= DateTime.Now, "a long message arrives whole and never dated in the future");
        Check(!received[2].Content.Contains("privado"), "history recovery never carries a local path");
        lifetime.Cancel();
        await Task.WhenAll(runA, runB);
    }
}
