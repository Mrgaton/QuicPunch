using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using QuicNet.Protocols;
using QuicNet.WebUi;
using QuicNet.WebUi.Modules;

namespace QuicPunchTests.Tests;

internal static class ResumableFileTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
    }

    private static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));

    private static ChatTransferRecord Manifest(string root, byte[] data) => new(Guid.NewGuid(), Guid.NewGuid(),
        "large.bin", data.LongLength, "application/octet-stream", Hash(data), Path.Combine(root, Guid.NewGuid() + ".part"),
        Path.Combine(root, Guid.NewGuid() + ".bin"), 0, Hash([]));

    private static ChatFileDownload Open(ChatTransferStore store, ChatTransferRecord record) => new(record.PeerId,
        record.FileId, record.Name, record.Size, record.Sha256, record.TempPath, record.FinalPath,
        new FileStream(record.TempPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            ChatHandler.FileChunkBytes, FileOptions.Asynchronous), store, record);

    public static async Task RunAsync()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "resume-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await PauseAndRestart(root);
            await AutomaticCheckpoint(root);
            await RecoverCheckpoint(root);
            await RejectCorruption(root);
            await RestartModule(root);
            await MaintenanceFailure(root);
            await Task.WhenAll(Task.Run(() => QueryBounds(root)), AttachmentRestart(root));
            LongOffsets(root);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            string resolved = Path.GetFullPath(root);
            if (!resolved.StartsWith(Path.GetFullPath(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Test cleanup escaped the build directory.");
            Directory.Delete(resolved, recursive: true);
        }
    }

    private static async Task AttachmentRestart(string root)
    {
        string profile = Path.Combine(root, "cleanup");
        using var node = new QuicPunch.QuicPunch(appDataPath: profile);
        using var lifetime = new CancellationTokenSource();
        await using var hub = new WebUiWebSocketHub(lifetime);
        var history = new ChatHistoryStore(Path.Combine(profile, "chat-history.db"));
        var transfers = new ChatTransferStore(Path.Combine(profile, "chat-transfers.db"));
        var part = Manifest(root, [1]);
        part = part with { ManagedWorkingFile = true, TempPath = Path.Combine(root, $".{part.PeerId:N}.{part.FileId:N}.{Guid.NewGuid():N}.qp-part") };
        var final = Manifest(root, [2]) with { PeerId = part.PeerId, Completed = true };
        var unknown = Manifest(root, [3]) with { PeerId = part.PeerId };
        var retained = Manifest(root, [4]) with { PeerId = part.PeerId };
        retained = retained with { ManagedWorkingFile = true, TempPath = Path.Combine(root, $".{retained.PeerId:N}.{retained.FileId:N}.{Guid.NewGuid():N}.qp-part") };
        string outbox = Directory.CreateDirectory(Path.Combine(root, "outbox")).FullName;
        ChatTransferRecord StageUpload(bool publish)
        {
            var r = Manifest(root, [5]) with { PeerId = part.PeerId, IsUpload = true, ManagedWorkingFile = true, TempPath = "" };
            r = r with { FinalPath = Path.Combine(outbox, $"{r.FileId:N}_{r.Name}") };
            File.WriteAllBytes(r.FinalPath, [5]);
            string message = Guid.NewGuid().ToString();
            history.ReserveUpload(r.PeerId, message, r.FileId, r.Sha256);
            transfers.Save(r);
            if (publish)
                history.Save(new(r.PeerId.ToString(), message, "Me",
                    System.Text.Json.JsonSerializer.Serialize(new { type = "file_offer", fileId = r.FileId, sha256 = r.Sha256 }),
                    DateTime.Now, true, false));
            return r;
        }
        var abandoned = StageUpload(false);
        var published = StageUpload(true);
        void Offer(ChatTransferRecord r, string id, bool expired) =>
            history.Save(new(r.PeerId.ToString(), id, "sender",
                System.Text.Json.JsonSerializer.Serialize(new { type = "file_offer", fileId = r.FileId, sha256 = r.Sha256 }),
                DateTime.Now.AddDays(-2), false, true, expired ? DateTime.UtcNow.AddDays(-1) : null));
        foreach (var r in new[] { part, final, unknown, retained })
        {
            transfers.Save(r);
            File.WriteAllBytes(r.Completed ? r.FinalPath : r.TempPath, [2]);
            Offer(r, r.FileId.ToString(), true);
        }
        Offer(retained, "live", false);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={profile}/chat-history.db"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<1001)
                INSERT INTO messages(peer_id,message_id,sender,content,timestamp_ms,is_me,is_confirmed)
                SELECT 'other', i, 'a', 'text', 1900000000000+i, 0, 1 FROM n
                """;
            cmd.ExecuteNonQuery();
        }
        // Simulate process loss after history commit, before touching the transfer database.
        history.DeleteExpired(DateTime.UtcNow);
        using (var module = new ChatApiModule(node, new ChatHandler(), hub, root, Path.Combine(root, "outbox")))
        {
            Check(!File.Exists(part.TempPath) && transfers.Find(part.PeerId, part.FileId, true) == null,
                "evicted expired attachment cleanup survives history commit and restart");
            Check(File.ReadAllBytes(final.FinalPath).SequenceEqual(new byte[] { 2 }) && transfers.Find(final.PeerId, final.FileId, true) == null,
                "final user file survives cleanup without its manifest");
            Check(File.Exists(unknown.TempPath) && File.Exists(retained.TempPath) && transfers.Find(retained.PeerId, retained.FileId) != null,
                "unknown paths and active references are preserved");
            Check(!File.Exists(abandoned.FinalPath) && transfers.FindRecord(abandoned.PeerId, abandoned.FileId, true, true) == null,
                "restart retires the sender copy after interruption before message insertion");
            Check(File.Exists(published.FinalPath) && transfers.FindRecord(published.PeerId, published.FileId, true, true) != null,
                "message insertion activates the sender copy");
        }
        history.DeletePeer(part.PeerId.ToString());
        using var again = new ChatApiModule(node, new ChatHandler(), hub, root, Path.Combine(root, "outbox"));
        Check(!File.Exists(retained.TempPath) && !File.Exists(published.FinalPath) &&
            transfers.FindRecord(published.PeerId, published.FileId, true, true) == null,
            "clearing the last reference retires both managed working files");
        Check(File.Exists(final.FinalPath) && File.Exists(unknown.TempPath), "repeated cleanup never deletes final or unknown files");
    }

    private static void QueryBounds(string root)
    {
        string path = Path.Combine(root, "bounds.db");
        var store = new ChatTransferStore(path);
        var r = Manifest(root, [4]);
        store.Save(r);
        store.Save(r with { IsUpload = true });
        var history = new ChatHistoryStore(path);
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<10000)
            INSERT INTO chat_transfers SELECT peer, i, 0, manifest FROM chat_transfers, n WHERE upload=1;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<8193)
            INSERT INTO messages(peer_id,message_id,sender,content,timestamp_ms,is_me,is_confirmed)
            SELECT 'peer', i, 'a', 'text', 1, 0, 1 FROM n;
            INSERT INTO message_actions SELECT peer_id,message_id,0,'reaction','x',1,2 FROM messages WHERE message_id != '1';
            INSERT INTO message_actions VALUES ('peer','1',0,'pin','',1,1);
            """;
        cmd.ExecuteNonQuery();
        store.Find(r.PeerId, r.FileId);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 5; i++) store.Find(r.PeerId, r.FileId);
        Console.WriteLine($"Transfer lookup, 10002 rows, allocated bytes / call: {(GC.GetAllocatedBytesForCurrentThread()-start)/5}");
        Check(history.GetPinnedMessages("peer").SingleOrDefault()?.MsgId == "1", "old pin survives 8192 later reactions");
        cmd.CommandText = "UPDATE messages SET is_me=1,is_confirmed=0,delivery_state='pending' WHERE CAST(message_id AS INTEGER) BETWEEN 2 AND 513";
        cmd.ExecuteNonQuery();
        Check(history.LoadPending("peer", 16).Count == 16 && history.LoadPending("peer").Count == 512,
            "outbox SQL honors delivery batches and the public history limit");
        cmd.CommandText = "UPDATE chat_transfers SET manifest='invalid' WHERE file='1'";
        cmd.ExecuteNonQuery();
        Check(store.Find(r.PeerId, r.FileId) == r, "unrelated manifests never deserialized");
        store.UpdateUpload(r.PeerId, r.FileId, item => item with { Completed = true });
        Check(store.Find(r.PeerId, r.FileId) == r, "upload mutation leaves download intact");
        store.UpdateUpload(r.PeerId, r.FileId, item =>
        {
            new ChatTransferStore(path).Delete(r.PeerId, r.FileId, true);
            return item;
        });
        Check(store.FindRecord(r.PeerId, r.FileId, true, true) == null, "late receipt did not recreate deleted upload");
    }

    private sealed class FailingFlush(string path) : FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
    {
        public override void Flush(bool flushToDisk)
        {
            if (flushToDisk) throw new IOException("Synthetic disk full");
            base.Flush(false);
        }
    }

    private static async Task MaintenanceFailure(string root)
    {
        string profile = Path.Combine(root, "maintenance");
        using var node = new QuicPunch.QuicPunch(appDataPath: profile);
        using var lifetime = new CancellationTokenSource();
        await using var hub = new WebUiWebSocketHub(lifetime);
        using var module = new ChatApiModule(node, new ChatHandler(), hub, root, Path.Combine(root, "outbox"));
        var active = (IDictionary)typeof(ChatApiModule).GetField("_activeDownloads", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(module)!;
        string db = Path.Combine(profile, "chat-transfers.db");
        var store = new ChatTransferStore(db);
        byte[] data = [1, 2, 3];
        var entries = new List<KeyValuePair<(Guid, Guid), ChatFileDownload>>();
        for (int i = 0; i < 4; i++)
        {
            var r = Manifest(root, data) with { Received = 1, PrefixHash = Hash([1]) };
            store.Save(r);
            File.WriteAllBytes(r.TempPath, [1]);
            var download = i == 0 ? new ChatFileDownload(r.PeerId, r.FileId, r.Name, r.Size, r.Sha256,
                r.TempPath, r.FinalPath, new FailingFlush(r.TempPath), store, r) : Open(store, r);
            await download.RestoreAsync(default);
            await download.WriteChunkAsync(r.PeerId, 1, data.AsMemory(1, 1), false, default);
            active.Add((r.PeerId, r.FileId), download);
            entries.Add(new((r.PeerId, r.FileId), download));
        }
        // The second file flushes successfully but its checkpoint cannot be committed.
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TRIGGER reject_checkpoint BEFORE INSERT ON chat_transfers
                WHEN NEW.file='{entries[1].Key.Item2:D}'
                BEGIN SELECT RAISE(ABORT, 'Synthetic checkpoint failure'); END;
                """;
            command.ExecuteNonQuery();
            await module.MaintainDownloadsAsync(entries.Take(3));
            command.CommandText = "DROP TRIGGER reject_checkpoint";
            command.ExecuteNonQuery();
        }
        await module.MaintainDownloadsAsync(entries.Skip(3));
        Check(active.Count == 0, "maintenance continues after flush and SQLite failures and on the next tick");
        var reopened = new ChatTransferStore(db);
        foreach (var (index, item) in entries.Index())
        {
            var saved = reopened.Find(item.Key.Item1, item.Key.Item2)!;
            await using var download = Open(reopened, saved);
            await download.RestoreAsync(default);
            Check(saved.Received == (index < 2 ? 1 : 2) &&
                new FileInfo(saved.TempPath).Length == saved.Received, "only durable prefixes survive restart");
            await download.PauseAsync();
        }
    }

    private static async Task PauseAndRestart(string root)
    {
        string database = Path.Combine(root, "resume.db");
        var store = new ChatTransferStore(database);
        byte[] data = RandomNumberGenerator.GetBytes(3 * ChatHandler.FileChunkBytes + 17);
        var record = Manifest(root, data);
        store.Save(record);
        await using (var first = Open(store, record))
        {
            await first.RestoreAsync(default);
            await first.WriteChunkAsync(record.PeerId, 0, data.AsMemory(0, ChatHandler.FileChunkBytes), false, default);
            await first.PauseAsync();
        }
        store = new ChatTransferStore(database);
        record = store.Find(record.PeerId, record.FileId)!;
        Check(record.Received == ChatHandler.FileChunkBytes && File.Exists(record.TempPath), "pause persists flushed bytes and offset across database restart");
        await using (var resumed = Open(store, record))
        {
            await resumed.RestoreAsync(default);
            Check(resumed.ReceivedBytes == record.Received, "resume reconstructs the hash and starts at the saved offset");
            Check(!await resumed.WriteChunkAsync(record.PeerId, 0, data.AsMemory(0, ChatHandler.FileChunkBytes), false, default),
                "a late duplicate from the previous upload cannot append bytes twice");
            for (long offset = resumed.ReceivedBytes; offset < data.Length; offset += ChatHandler.FileChunkBytes)
                await resumed.WriteChunkAsync(record.PeerId, offset, data.AsMemory((int)offset, (int)Math.Min(ChatHandler.FileChunkBytes, data.Length - offset)), false, default);
            Check(await resumed.WriteChunkAsync(record.PeerId, data.Length, ReadOnlyMemory<byte>.Empty, true, default), "resumed file passes the original whole-file SHA-256");
        }
        Check(File.ReadAllBytes(record.FinalPath).SequenceEqual(data), "resumed output is byte-for-byte identical");
        Check(new ChatTransferStore(database).Find(record.PeerId, record.FileId)!.Completed, "verified completion survives another restart");
        Check(store.Find(Guid.NewGuid(), record.FileId) == null, "checkpoints are isolated by authenticated peer");
    }

    private static async Task RecoverCheckpoint(string root)
    {
        var store = new ChatTransferStore(Path.Combine(root, "crash.db"));
        byte[] data = RandomNumberGenerator.GetBytes(2 * ChatHandler.FileChunkBytes);
        var record = Manifest(root, data) with { Received = ChatHandler.FileChunkBytes, PrefixHash = Hash(data.AsSpan(0, ChatHandler.FileChunkBytes)) };
        store.Save(record);
        // Simulate a process dying after writing a tail but before committing its offset.
        File.WriteAllBytes(record.TempPath, data);
        await using (var resumed = Open(store, record))
        {
            await resumed.RestoreAsync(default);
            Check(new FileInfo(record.TempPath).Length == record.Received, "crash recovery discards only the uncommitted tail");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { await resumed.WriteChunkAsync(record.PeerId, record.Received, data.AsMemory(ChatHandler.FileChunkBytes), false, cancelled.Token); }
            catch (OperationCanceledException) { }
            await resumed.PauseAsync();
        }
        Check(store.Find(record.PeerId, record.FileId)!.Received == record.Received, "connection cancellation preserves the last valid prefix");
        await using (var discarded = Open(store, record)) await discarded.RestoreAsync(default);
        Check(!File.Exists(record.TempPath) && store.Find(record.PeerId, record.FileId) == null, "explicit discard removes partial bytes and resumable state");
    }

    private static async Task AutomaticCheckpoint(string root)
    {
        var store = new ChatTransferStore(Path.Combine(root, "automatic.db"));
        byte[] chunk = RandomNumberGenerator.GetBytes(ChatHandler.FileChunkBytes);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int i = 0; i < 1024; i++) hash.AppendData(chunk);
        var record = Manifest(root, []) with { Size = 64L * 1024 * 1024, Sha256 = Convert.ToHexString(hash.GetCurrentHash()) };
        store.Save(record);
        await using var download = Open(store, record);
        await download.RestoreAsync(default);
        for (int i = 0; i < 1024; i++)
            await download.WriteChunkAsync(record.PeerId, (long)i * chunk.Length, chunk, false, default);
        var checkpoint = new ChatTransferStore(Path.Combine(root, "automatic.db")).Find(record.PeerId, record.FileId)!;
        Check(checkpoint.Received == record.Size && checkpoint.PrefixHash == record.Sha256 && !checkpoint.Completed,
            "64 MiB checkpoint is committed automatically before pause or shutdown");
        await download.PauseAsync();
        await using var resumed = Open(store, checkpoint);
        await resumed.RestoreAsync(default);
        Check(await resumed.WriteChunkAsync(record.PeerId, record.Size, ReadOnlyMemory<byte>.Empty, true, default),
            "fully saved download resumes with an empty terminal frame");
    }

    private static async Task RejectCorruption(string root)
    {
        var store = new ChatTransferStore(Path.Combine(root, "corruption.db"));
        foreach (bool truncate in new[] { false, true })
        {
            byte[] data = RandomNumberGenerator.GetBytes(ChatHandler.FileChunkBytes);
            var record = Manifest(root, data) with { Received = data.Length, PrefixHash = Hash(data) };
            store.Save(record);
            if (truncate) File.WriteAllBytes(record.TempPath, data[..10]);
            else { data[0] ^= 1; File.WriteAllBytes(record.TempPath, data); }
            bool rejected = false;
            await using (var download = Open(store, record))
                try { await download.RestoreAsync(default); }
                catch (InvalidDataException) { rejected = true; }
            Check(rejected && !File.Exists(record.FinalPath) && store.Find(record.PeerId, record.FileId) == null,
                truncate ? "truncated checkpoint is rejected" : "corrupted checkpoint is rejected before requesting more bytes");
        }
    }

    private static async Task RestartModule(string root)
    {
        string appData = Path.Combine(root, "node");
        using var node = new QuicPunch.QuicPunch(appDataPath: appData);
        using var lifetime = new CancellationTokenSource();
        await using var hub = new WebUiWebSocketHub(lifetime);
        var handler = new ChatHandler();
        using var peer = new QuicPunch.PeerInfo().SetCertificateHash(RandomNumberGenerator.GetBytes(32));
        node.AvailablePeers[peer.Id] = peer;
        node.TrustPeer(peer.CertHash);
        node.ReputationFilter?.Dispose();
        node.ReputationFilter = null;
        byte[] data = RandomNumberGenerator.GetBytes(2 * ChatHandler.FileChunkBytes);
        var record = Manifest(root, data) with { PeerId = peer.Id };
        var store = new ChatTransferStore(Path.Combine(appData, "chat-transfers.db"));
        store.Save(record);
        var module = new ChatApiModule(node, handler, hub, root, Path.Combine(root, "outbox"));
        var download = Open(store, record);
        await download.RestoreAsync(default);
        await download.WriteChunkAsync(record.PeerId, 0, data.AsMemory(0, ChatHandler.FileChunkBytes), false, default);
        var active = (IDictionary)typeof(ChatApiModule).GetField("_activeDownloads", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(module)!;
        active.Add((record.PeerId, record.FileId), download);
        module.Dispose();
        record = store.Find(record.PeerId, record.FileId)!;
        Check(record.Received == ChatHandler.FileChunkBytes && File.Exists(record.TempPath), "closing the application checkpoints active downloads");
        var upload = record with { FileId = Guid.NewGuid(), IsUpload = true, FinalPath = record.TempPath };
        store.Save(upload);
        using var restarted = new ChatApiModule(node, handler, hub, root, Path.Combine(root, "outbox"));
        var status = restarted.GetDownloadStatuses(record.PeerId).Single();
        Check(status.status == "paused" && status.received == record.Received, "reopened chat restores resumable progress without recent message history");
        var shared = (IDictionary)typeof(ChatApiModule).GetField("_sharedFiles", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(restarted)!;
        Check(shared.Contains(upload.FileId), "sender restores persisted offers after restarting");
        bool offline = false;
        try { await restarted.BeginDownloadAsync(record.PeerId, record.FileId); }
        catch (IOException) { offline = true; }
        Check(offline && store.Find(record.PeerId, record.FileId)!.Received == record.Received && File.Exists(record.TempPath),
            "retry while the sender is offline preserves saved progress");
        // Simulate a crash after rename but before saving Completed=true.
        File.WriteAllBytes(record.FinalPath, data);
        File.Delete(record.TempPath);
        Check(await restarted.RecoverCompletedDownloadAsync(record.PeerId, record.FileId, default) == record.FinalPath &&
            store.Find(record.PeerId, record.FileId)!.Completed, "verified rename is recovered if the process died before committing completion");
    }

    private static void LongOffsets(string root)
    {
        var store = new ChatTransferStore(Path.Combine(root, "large.db"));
        var record = Manifest(root, []) with { Size = 300L * 1024 * 1024 * 1024, Received = 237L * 1024 * 1024 * 1024 };
        store.Save(record);
        var saved = new ChatTransferStore(Path.Combine(root, "large.db")).Find(record.PeerId, record.FileId)!;
        Check(saved.Size == record.Size && saved.Received == record.Received, "300 GiB manifest and 237 GiB offset survive SQLite without 32-bit overflow");
        byte[] frame = ChatHandler.BuildFileChunkFrame(record.FileId, record.Received, [1], 1, false);
        Check(System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(17, 8)) == record.Received,
            "wire protocol retains offsets above 2 GiB");
        Check(WebUiContext.GetRequestBodyLimit("/api/chat/share-file") >= record.Size, "local upload accepts a 300 GiB offered file");
    }
}
