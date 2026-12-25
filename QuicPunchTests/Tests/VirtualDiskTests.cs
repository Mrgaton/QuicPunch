using System.IO.Pipes;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuicNet.VirtualDisk;
using QuicNet.WebUi;
using QuicNet.WebUi.Modules;
using QuicNet.Settings;
using QuicNet.Protocols;
using QuicPunch;

namespace QuicPunchTests.Tests;

public static class VirtualDiskTests
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static DiskReply Ok(DiskReply reply) { Check(reply.Success, reply.Error ?? "Disk operation failed"); return reply; }
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "quicnet-disk-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await RemovalTests();
            Console.WriteLine("Testing disk host permissions and transactions...");
            await ServiceTests(directory).WaitAsync(TimeSpan.FromSeconds(15));
            await RevokeDuringVerification(directory);
            VolumeBindingTests(directory);
            VirtualDiskDocumentsTests.Run(directory);
            await StreamingReadTests(directory);
            await HostModeTests(directory).WaitAsync(TimeSpan.FromSeconds(15));
            Console.WriteLine("Testing duplex disk protocol...");
            await WireTests(directory).WaitAsync(TimeSpan.FromSeconds(15));
            Console.WriteLine("Testing local HTTP and WebDAV bridge...");
            await HttpTests(directory).WaitAsync(TimeSpan.FromSeconds(55));
            Console.WriteLine("PASS virtual disk: host ACLs, administrator scope, concurrent snapshots/writes, integrity, revocation, traversal, wire and HTTP/WebDAV");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class DelayedFlush(string path, TaskCompletionSource started, ManualResetEventSlim resume)
        : FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
    {
        public override void Flush(bool flushToDisk)
        {
            if (flushToDisk)
            {
                started.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Upload verification stalled.");
            }
            base.Flush(flushToDisk);
        }
    }

    private static async Task RevokeDuringVerification(string directory)
    {
        string root = Directory.CreateDirectory(Path.Combine(directory, "slow-storage")).FullName;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        using var disk = new VirtualDiskService(Path.Combine(directory, "slow-acl"), _ => true, _ => false)
        {
            CreateUploadStream = path => new DelayedFlush(path, started, resume)
        };
        var share = Ok(disk.Execute(null, new("grant", Path: root, Recipient: "a", Writable: true))).Shares![0].Id;
        var other = Ok(disk.Execute(null, new("grant", Path: root, Recipient: "b"))).Shares![0].Id;
        var id = Ok(disk.Execute("a", new("begin-write", ShareId: share, Path: "pending", Length: 1))).TransferId;
        Ok(disk.Execute("a", new("write", TransferId: id, Data: [42])));
        var commit = Task.Run(() => disk.Execute("a", new("commit", TransferId: id)));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() =>
            {
                Ok(disk.Execute("b", new("list", ShareId: other)));
                Check(disk.Execute("a", new("commit", TransferId: id)).Code == "Locked", "Second commit acquired a reserved writer");
                Check(disk.Execute("a", new("write", TransferId: id, Data: [])).Code == "Locked", "Write raced with verification");
                Ok(disk.Execute(null, new("revoke", ShareId: share)));
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            resume.Set();
            await commit.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Check((await commit).Code == "Denied", "Revoked upload passed final authorization");
        Check(!Directory.EnumerateFileSystemEntries(root).Any(), "Revocation left a published or partial file");
    }

    private static async Task RemovalTests()
    {
        string? drive = "X:";
        (bool, string?) Probe() => (true, drive);
        Check(!await VirtualDiskWebDav.RemoveWindowsAsync(Probe, _ => Task.FromResult(false)), "Rejected removal reported success");
        Check(!await VirtualDiskWebDav.RemoveWindowsAsync(Probe, _ => Task.FromResult(true)), "Busy drive reported absent");
        Check(!await VirtualDiskWebDav.RemoveWindowsAsync(() => (false, null), _ => throw new Exception()), "Unknown state reported absent");
        Check(await VirtualDiskWebDav.RemoveWindowsAsync(Probe, _ => { drive = null; return Task.FromResult(true); }), "Retry failed");
        Check(await VirtualDiskWebDav.RemoveWindowsAsync(Probe, _ => throw new Exception()), "Repeated removal was not idempotent");
    }

    private static async Task HostModeTests(string directory)
    {
        string profile = Path.Combine(directory, "headless");
        Directory.CreateDirectory(profile);
        AppPreferencesStore.OpenForApp(profile).Update(p =>
        {
            p.OnboardingCompleted = true;
            p.WanEnabled = false;
            p.TorEnabled = false;
        });
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await QuicNet.VirtualDiskHost.RunAsync(profile, () => throw new Exception("Unapproved disk host started"), stop.Token);
            throw new Exception("The disk host did not require a local identity.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("migración")) { }
        await using (var setup = new QuicPunch.QuicPunch(stop.Token, appDataPath: profile, requireIdentityConsent: true))
            setup.ApproveIdentity();
        Task host = QuicNet.VirtualDiskHost.RunAsync(profile, started.SetResult, stop.Token);
        try
        {
            await (await Task.WhenAny(started.Task, host).WaitAsync(TimeSpan.FromSeconds(7)));
            Check(!host.IsCompleted, "Headless disk host exited during startup");
            try
            {
                using var second = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await QuicNet.VirtualDiskHost.RunAsync(profile, () => throw new Exception("A second disk host acquired the same profile"), second.Token);
                throw new Exception("A second disk host acquired the same profile");
            }
            catch (IOException) { }
            Check(!File.Exists(Path.Combine(profile, "desktop-url.txt")), "Disk host advertised a desktop admin listener");
        }
        finally
        {
            stop.Cancel();
            try { await host; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        using var released = File.Open(Path.Combine(profile, "desktop.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static void VolumeBindingTests(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        string storage = Path.Combine(directory, "volume-acl");
        Guid share;
        using (var disk = new VirtualDiskService(storage, _ => true, _ => false))
        {
            var version = Ok(disk.Execute(null, new("explore", Path: directory))).Version;
            Check(!string.IsNullOrEmpty(version), "Missing volume identity on selection");
            Check(disk.Execute(null, new("grant", Path: directory, Recipient: "friend", Version:"replacement")).Code == "VolumeUnavailable",
                "A different volume inherited an unconfirmed selection");
            share = Ok(disk.Execute(null, new("grant", Path: directory, Recipient: "friend", Version:version))).Shares!.Single().Id;
            Check(!Ok(disk.Execute("friend", new("shares"))).Shares!.Single().VolumeUnavailable, "A connected local volume was marked unavailable");
            Ok(disk.Execute("friend", new("list", ShareId: share)));
        }

        string data = Path.Combine(storage, "virtual-disks.json");
        var stored = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(data))!.AsArray()[0]!.AsObject();
        Check(stored["volume"]?.GetValue<string>() is { Length: > 0 }, "A local Windows grant failed to store its volume identity");
        stored["volume"] = Guid.NewGuid().ToString();
        File.WriteAllText(data, new System.Text.Json.Nodes.JsonArray(stored.DeepClone()).ToJsonString());

        using var reloaded = new VirtualDiskService(storage, _ => true, _ => false);
        Check(Ok(reloaded.Execute("friend", new("shares"))).Shares!.Single().VolumeUnavailable, "Persisted access hid a missing volume");
        Check(reloaded.Execute("friend", new("list", ShareId: share)).Code == "VolumeUnavailable", "The host served a different volume at a previously shared path");
    }

    private static async Task ServiceTests(string directory)
    {
        string root = Path.Combine(directory, "shared"); Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "first.txt"), "original");
        var trusted = new HashSet<string> { "friend", "other", "admin" };
        var admins = new HashSet<string> { "admin" };
        string storage = Path.Combine(directory, "acl");
        using var disk = new VirtualDiskService(storage, trusted.Contains, admins.Contains);
        Check(!disk.Execute("friend", new("explore", Path: root)).Success, "Friend explored host filesystem");
        Check(!disk.Execute("friend", new("grant", Path: root, Recipient: "friend")).Success, "Friend granted itself access");
        Check(Ok(disk.Execute("admin", new("explore"))).Entries!.Length > 0, "Admin cannot list drive roots");
        Check(Ok(disk.Execute("admin", new("explore", Path: root))).Entries!.Any(e => e.Name == "first.txt"), "Admin cannot explore");
        Guid adminShare = Ok(disk.Execute("admin", new("grant", Path: root, Recipient: "other"))).Shares![0].Id;
        Check(Ok(disk.Execute("admin", new("shares"))).Shares!.Single().Recipient == "admin", "Admin impersonated a grant recipient");
        admins.Clear(); Check(!disk.Execute("admin", new("list", ShareId: adminShare)).Success, "Admin grant survived downgrade"); admins.Add("admin");
        Guid readShare = Ok(disk.Execute(null, new("grant", Path: root, Recipient: "friend"))).Shares![0].Id;
        Check(Ok(disk.Execute("friend", new("shares"))).Shares!.All(s => s.Root == null), "Share disclosed host absolute paths");
        Check(!disk.Execute("other", new("list", ShareId: readShare)).Success, "Share leaked to a different certificate");
        foreach (string path in new[] { "../secret", "x/../../secret", "first.txt:stream", "..\\secret", root, "first.txt.", "first.txt ", ".quicnet-upload-test" })
            Check(!disk.Execute("friend", new("open-read", ShareId: readShare, Path: path)).Success, "Unsafe path accepted: " + path);
        Check(!disk.Execute("friend", new("begin-write", ShareId: readShare, Path: "new.txt", Length: 1)).Success, "Read-only share accepted a write");
        Guid fileShare = Ok(disk.Execute(null, new("grant-file", Path: Path.Combine(root, "first.txt"), Recipient: "friend"))).Shares![0].Id;
        File.WriteAllText(Path.Combine(root, "private.txt"), "private");
        Check(Ok(disk.Execute("friend", new("list", ShareId: fileShare))).Entries!.Single().Name == "first.txt", "Single-file grant listed sibling files");
        Check(!disk.Execute("friend", new("open-read", ShareId: fileShare, Path: "private.txt")).Success, "Single-file grant allowed a sibling read");
        Check(!disk.Execute(null, new("update-grant", ShareId: fileShare, Writable: true)).Success, "Single-file grant became writable");
        var singleRead = Ok(disk.Execute("friend", new("open-read", ShareId: fileShare, Path: "first.txt")));
        var partialRead = Ok(disk.Execute("friend", new("read", TransferId: singleRead.TransferId, Offset: 2, Length: 3)));
        Check(Encoding.UTF8.GetString(partialRead.Data!) == "igi", "A partial read sent additional bytes");
        Ok(disk.Execute("friend", new("close", TransferId: singleRead.TransferId)));
        Check(!disk.Execute("admin", new("update-grant", ShareId: readShare, Writable: true)).Success, "Remote administrator changed another person's grant");
        Ok(disk.Execute(null, new("update-grant", ShareId: readShare, Writable: true, AllowDelete: true)));
        var downgraded = Ok(disk.Execute("friend", new("begin-write", ShareId: readShare, Path: "downgraded.txt", Length: 0)));
        var downgradedLease = Ok(disk.Execute("friend", new("lock", ShareId: readShare, Path: "first.txt")));
        var updated = Ok(disk.Execute(null, new("update-grant", ShareId: readShare))).Shares!.Single();
        Check(updated.Id == readShare && !updated.Writable && !updated.AllowDelete, "Editing a grant lost its identity or kept delete permission");
        Check(!disk.Execute("friend", new("commit", TransferId: downgraded.TransferId)).Success, "Downgraded transfer published a file");
        Check(!disk.Execute("friend", new("unlock", ShareId: readShare, Path: "first.txt", LeaseId: downgradedLease.LeaseId)).Success, "Downgrade retained a file lease");
        var deposit = Ok(disk.Execute(null, new("deposit-inbox", Recipient: "friend"))).Shares!.Single();
        File.WriteAllText(Path.Combine(deposit.Root!, "private.txt"), "private");
        Check(deposit.UploadOnly && Ok(disk.Execute("friend", new("list", ShareId: deposit.Id))).Entries!.Length == 0, "Deposit inbox exposed existing names");
        Check(!disk.Execute("friend", new("open-read", ShareId: deposit.Id, Path: "private.txt")).Success, "Deposit inbox let a sender open private content");
        Check(!disk.Execute("friend", new("begin-write", ShareId: deposit.Id, Path: "private.txt", Version: Convert.ToHexString(SHA256.HashData("private"u8)))).Success,
            "Deposit inbox let a sender replace a file");
        Check(!disk.Execute("friend", new("mkdir", ShareId: deposit.Id, Path: "subfolder")).Success, "Only flat deposits should be accepted");
        var depositWrite = Ok(disk.Execute("friend", new("begin-write", ShareId: deposit.Id, Path: "delivery.txt")));
        Ok(disk.Execute("friend", new("commit", TransferId: depositWrite.TransferId)));
        Check(Ok(disk.Execute(null, new("list", ShareId: deposit.Id))).Entries!.Any(e => e.Name == "delivery.txt"), "Owner could not see the deposit");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (string argument in new[] { "/d", "/c", "mklink", "/J", Path.Combine(root, "outside"), directory }) start.ArgumentList.Add(argument);
                using var junction = System.Diagnostics.Process.Start(start)!;
                await junction.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(junction.ExitCode == 0, "Could not create isolated junction fixture: " + await junction.StandardError.ReadToEndAsync());
            }
            else Directory.CreateSymbolicLink(Path.Combine(root, "outside"), directory);
            Check(!disk.Execute("friend", new("list", ShareId: readShare, Path: "outside")).Success, "Symlink escaped share");
            Check(!Ok(disk.Execute("friend", new("list", ShareId: readShare))).Entries!.Any(e => e.Name == "outside"), "Symlink appeared in listing");
            Directory.Delete(Path.Combine(root, "outside"));
        }
        catch (UnauthorizedAccessException) { Console.WriteLine("SKIP symlink creation requires local OS privilege; traversal checks still ran."); }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 1314) { Console.WriteLine("SKIP symlink creation: Windows privilege unavailable."); }
        Guid share = Ok(disk.Execute(null, new("grant", Path: root, Recipient: "friend", Writable: true))).Shares![0].Id;
        var lease = Ok(disk.Execute("friend", new("lock", ShareId: share, Path: "first.txt")));
        Check(disk.Execute("friend", new("begin-write", ShareId: share, Path: "first.txt", Length: 0, Version: lease.Version)).Code == "Locked", "Browser writer bypassed native file lease");
        Guid overlapping = Ok(disk.Execute(null, new("grant", Path: root, Recipient: "other", Writable: true))).Shares![0].Id;
        Check(disk.Execute("other", new("begin-write", ShareId: overlapping, Path: "first.txt", Length: 0, Version: lease.Version)).Code == "Locked", "Another share bypassed a file lease");
        Check(!disk.Execute("other", new("unlock", ShareId: share, Path: "first.txt", LeaseId: lease.LeaseId)).Success, "Another identity released a lease");
        Ok(disk.Execute("friend", new("unlock", ShareId: share, Path: "first.txt", LeaseId: lease.LeaseId)));
        var read1 = Ok(disk.Execute("friend", new("open-read", ShareId: share, Path: "first.txt")));
        var read2 = Ok(disk.Execute("friend", new("open-read", ShareId: share, Path: "first.txt")));
        Check(Ok(disk.Execute("friend", new("read", TransferId: read2.TransferId))).Data!.SequenceEqual(Encoding.UTF8.GetBytes("original")), "Concurrent reader failed");
        Ok(disk.Execute("friend", new("close", TransferId: read2.TransferId)));
        var write1 = Ok(disk.Execute("friend", new("begin-write", ShareId: share, Path: "first.txt", Length: 7, Version: read1.Version)));
        var write2 = Ok(disk.Execute("friend", new("begin-write", ShareId: share, Path: "first.txt", Length: 7, Version: read1.Version)));
        Ok(disk.Execute("friend", new("write", TransferId: write1.TransferId, Data: Encoding.UTF8.GetBytes("changed"))));
        Ok(disk.Execute("friend", new("write", TransferId: write2.TransferId, Data: Encoding.UTF8.GetBytes("another"))));
        Check(File.ReadAllText(Path.Combine(root, "first.txt")) == "original", "Partial write became visible");
        Ok(disk.Execute("friend", new("commit", TransferId: write1.TransferId)));
        Check(disk.Execute("friend", new("commit", TransferId: write2.TransferId)).Code == "Conflict", "Stale writer silently overwrote content");
        Check(Encoding.UTF8.GetString(Ok(disk.Execute("friend", new("read", TransferId: read1.TransferId))).Data!) == "original", "Open reader mixed file versions");
        Ok(disk.Execute("friend", new("close", TransferId: read1.TransferId)));
        Check(!disk.Execute("friend", new("delete", ShareId: share, Path: "first.txt", Version: read1.Version)).Success, "Write implied permission to delete");
        var partial = Ok(disk.Execute("friend", new("begin-write", ShareId: share, Path: "incomplete", Length: 10)));
        Check(!disk.Execute("friend", new("commit", TransferId: partial.TransferId)).Success && !File.Exists(Path.Combine(root, "incomplete")), "Incomplete upload was published");
        var corrupt = Ok(disk.Execute("friend", new("begin-write", ShareId: share, Path: "corrupt", Length: 1)));
        Ok(disk.Execute("friend", new("write", TransferId: corrupt.TransferId, Data: [42])));
        Check(!disk.Execute("friend", new("commit", TransferId: corrupt.TransferId, Sha256: "wrong")).Success, "Integrity mismatch was accepted");
        Check(!disk.Execute("friend", new("begin-write", ShareId: share, Path: "huge", Length: VirtualDiskService.MaxFileBytes + 1)).Success, "Unbounded upload accepted");
        var revoked = Ok(disk.Execute("friend", new("open-read", ShareId: share, Path: "first.txt")));
        Check(!disk.Execute("other", new("read", TransferId: revoked.TransferId)).Success, "Transfer stolen by another identity");
        Ok(disk.Execute(null, new("revoke", ShareId: share)));
        Check(!disk.Execute("friend", new("read", TransferId: revoked.TransferId)).Success, "Open transfer retained revoked permission");
        Guid expired = Ok(disk.Execute(null, new("grant", Path: root, Recipient: "friend", ExpiresUtc: DateTime.UtcNow.AddMilliseconds(150)))).Shares![0].Id;
        await Task.Delay(200);
        Check(!disk.Execute("friend", new("list", ShareId: expired)).Success, "Expired grant remained usable");
        using (var reload = new VirtualDiskService(storage, trusted.Contains, admins.Contains))
        {
            var permanent = Ok(reload.Execute("friend", new("shares"))).Shares!.Single(s => s.Id == readShare);
            Check(permanent.ExpiresUtc == null && !permanent.Writable && !permanent.AllowDelete, "The updated permanent grant did not persist");
            Directory.CreateDirectory(Path.Combine(root, "future"));
            File.WriteAllText(Path.Combine(root, "future", "added.txt"), "added after granting");
            Check(Ok(reload.Execute("friend", new("list", ShareId: readShare, Path: "future"))).Entries!.Single().Name == "added.txt",
                "A permanent folder grant failed to include newly added descendants");
        }
        trusted.Remove("friend"); Check(!disk.Execute("friend", new("list", ShareId: readShare)).Success, "Untrusted contact kept filesystem access");
        Check(!Directory.EnumerateFiles(root, ".quicnet-upload-*").Any(), "Temporary uploads leaked after failure/revocation");
        Check(Ok(disk.Execute(null, new("audit"))).Audit!.Any(a => !a.Success), "Denied accesses were not recorded");
        string crashed = Path.Combine(root, ".quicnet-upload-" + Guid.NewGuid().ToString("N"));
        string preserve = Path.Combine(root, "must-not-delete.txt");
        File.WriteAllText(crashed, "incomplete"); File.WriteAllText(preserve, "keep");
        string recoveryStore = Path.Combine(directory, "recovery"); Directory.CreateDirectory(recoveryStore);
        File.WriteAllText(Path.Combine(recoveryStore, "virtual-disk-uploads.json"), JsonSerializer.Serialize(new[] { crashed, preserve }));
        using (var recovered = new VirtualDiskService(recoveryStore, _ => false, _ => false))
            Check(!File.Exists(crashed) && File.Exists(preserve), "Crash cleanup deleted an unrelated file or retained a partial upload");
    }

    private static async Task StreamingReadTests(string directory)
    {
        string root = Directory.CreateDirectory(Path.Combine(directory, "stream-source")).FullName;
        using var disk = new VirtualDiskService(Path.Combine(directory, "stream-profile"), _ => true, _ => false);
        Guid share = Ok(disk.Execute(null, new("grant", Recipient: "reader", Path: root))).Shares!.Single().Id;
        byte[] contents = RandomNumberGenerator.GetBytes(2 * VirtualDiskService.ChunkBytes + 151);
        File.WriteAllBytes(Path.Combine(root, "data.bin"), contents);
        foreach (bool modern in new[] { true, false })
        {
            foreach (var (start, end) in new[] { (0, contents.Length), (4097, 148123), (77, 77) })
            {
                var open = Ok(disk.Execute("reader", new("open-read", ShareId: share, Path: "data.bin", StreamHash: modern)));
                Check(modern ? open.Version == null : open.Version == Convert.ToHexString(SHA256.HashData(contents)), "Unexpected open version");
                using var output = new MemoryStream();
                await using var reader = new DiskRead(open, request =>
                {
                    if (!modern && request.Operation == "read") request = request with { Length = 0 };
                    var reply = Ok(disk.Execute("reader", request));
                    if (modern && request.Operation == "close")
                        Check(reply.Length == end - start && reply.Xxh128 == Convert.ToHexString(System.IO.Hashing.XxHash128.Hash(contents[start..end])),
                            "Streaming checksum missed or duplicated a block");
                    return Task.FromResult(reply);
                });
                await reader.CopyAsync(output, start, end, CancellationToken.None);
                Check(output.ToArray().SequenceEqual(contents[start..end]), "Receiver changed the byte range");
            }
        }
        foreach (var fault in new[] { "corrupt", "missing", "length" })
        {
            var open = Ok(disk.Execute("reader", new("open-read", ShareId: share, Path: "data.bin", StreamHash: true)));
            using var output = new MemoryStream();
            await using var reader = new DiskRead(open, request =>
            {
                var reply = Ok(disk.Execute("reader", request));
                if (request.Operation == "close")
                    reply = fault == "length" ? reply with { Length = 99 } : reply with { Xxh128 = fault == "missing" ? null : "BAD" };
                return Task.FromResult(reply);
            });
            try { await reader.CopyAsync(output, 0, contents.Length, CancellationToken.None); throw new Exception("Invalid final checksum accepted"); }
            catch (IOException) { Check(output.Length < contents.Length, "Unverified download was completed"); }
        }
    }

    private static async Task WireTests(string directory)
    {
        using var first = new PeerInfo().SetCertificateHash(RandomNumberGenerator.GetBytes(32));
        using var second = new PeerInfo().SetCertificateHash(RandomNumberGenerator.GetBytes(32));
        string a = Convert.ToBase64String(first.CertHash), b = Convert.ToBase64String(second.CertHash);
        using var serviceA = new VirtualDiskService(Path.Combine(directory, "wire-a"), h => h == b, h => h == b);
        using var serviceB = new VirtualDiskService(Path.Combine(directory, "wire-b"), h => h == a, _ => false);
        using var handlerA = new VirtualDiskHandler(serviceA); using var handlerB = new VirtualDiskHandler(serviceB);
        string pipe = "quicnet-disk-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Task.WhenAll(server.WaitForConnectionAsync(lifetime.Token), client.ConnectAsync(lifetime.Token));
        Console.WriteLine("Duplex pipe connected.");
        var ta = handlerA.HandleAsync(null!, server, second, lifetime.Token);
        var tb = handlerB.HandleAsync(null!, client, first, lifetime.Token);
        Console.WriteLine("Disk protocol readers started.");
        var replies = await Task.WhenAll(handlerA.RequestAsync(second.Id, new("shares"), lifetime.Token), handlerB.RequestAsync(first.Id, new("explore", Path: directory), lifetime.Token));
        Console.WriteLine("Simultaneous disk replies received.");
        Check(Ok(replies[1]).CanExplore, "Authenticated wire identity lost administrator authority");
        Check(!Ok(replies[0]).CanExplore, "Wire request invented administrator authority");
        var fixture = RandomNumberGenerator.GetBytes(9000);
        File.WriteAllBytes(Path.Combine(directory, "wire.bin"), fixture);
        Guid share = Ok(serviceB.Execute(null, new("grant", Path: directory, Recipient: a))).Shares!.Single().Id;
        var open = Ok(await handlerA.RequestAsync(second.Id, new("open-read", ShareId: share, Path: "wire.bin", StreamHash: true)));
        Check(open.StreamHash && open.Version == null, "Wire did not negotiate streaming checksums");
        var chunk = Ok(await handlerA.RequestAsync(second.Id, new("read", TransferId: open.TransferId, Offset: 317, Length: 4096)));
        var closed = Ok(await handlerA.RequestAsync(second.Id, new("close", TransferId: open.TransferId)));
        Check(chunk.Data!.SequenceEqual(fixture[317..4413]) && closed.Length == 4096 &&
            closed.Xxh128 == Convert.ToHexString(System.IO.Hashing.XxHash128.Hash(chunk.Data!)), "Wire lost the range checksum");
        // Several blocks in flight, binary frames and one running checksum over all of them.
        Check(handlerA.Window(second.Id) > 1, "Both ends are new and still ask for one block at a time");
        var large = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 77);
        File.WriteAllBytes(Path.Combine(directory, "large.bin"), large);
        var openLarge = Ok(await handlerA.RequestAsync(second.Id, new("open-read", ShareId: share, Path: "large.bin", StreamHash: true)));
        using (var copy = new MemoryStream())
        {
            await using (var reader = new DiskRead(openLarge, r => handlerA.RequestAsync(second.Id, r),
                r => handlerA.BeginAsync(second.Id, r, default), handlerA.Window(second.Id)))
                await reader.CopyAsync(copy, 0, large.Length, lifetime.Token);
            Check(copy.ToArray().AsSpan().SequenceEqual(large), "Parallel blocks changed the file");
        }
        var frame = new DiskWire(Guid.NewGuid(), true, Reply: new(true, Data: large[..1000]), Fast: true);
        Check(VirtualDiskHandler.Encode(frame, true).Length < VirtualDiskHandler.Encode(frame, false).Length &&
            new[] { true, false }.All(binary => VirtualDiskHandler.Decode(VirtualDiskHandler.Encode(frame, binary)).Reply!.Data!.SequenceEqual(large[..1000])),
            "Binary and text frames do not carry the same data");
        var denied = await handlerA.RequestAsync(second.Id, new("grant", Path: directory, Recipient: a));
        Check(!denied.Success, "Remote payload overrode transport ACLs");
        Console.WriteLine("Closing duplex disk session.");
        lifetime.Cancel(); await Task.WhenAll(ta, tb);
    }

    private static async Task HttpTests(string directory)
    {
        string storage = Path.Combine(directory, "http"); string root = Path.Combine(directory, "http-files"); Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "MixedCase.txt"), "hello");
        using var qcc = new QuicPunch.QuicPunch(appDataPath: storage);
        using var peer = new PeerInfo().SetCertificateHash(RandomNumberGenerator.GetBytes(32)); qcc.TrustPeer(peer.CertHash);
        var chat = new ChatHandler(); using var voice = new VoiceCallHandler(qcc); using var speed = new SpeedTestHandler();
        using var cts = new CancellationTokenSource();
        var preferences = new AppPreferencesStore(Path.Combine(storage, "ui.json")); preferences.Update(p => p.Notifications.Enabled = false);
        var ui = new WebUiServer(qcc, chat, voice, speed, preferences, cts, port: 18500); ui.Start();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(ui.Url), Timeout = TimeSpan.FromSeconds(Environment.GetEnvironmentVariable("QUICNET_TEST_NATIVE_DRIVE") == "1" ? 28 : 8) };
            http.SignIn(ui);
            async Task<DiskReply> Post(string endpoint, object body)
            {
                using var response = await http.PostAsJsonAsync("api/virtual-disk/" + endpoint, body);
                response.EnsureSuccessStatusCode(); return JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), DiskJsonContext.Default.DiskReply)!;
            }
            using (var denied = await http.PostAsJsonAsync("api/virtual-disk/operation", new { request = new DiskRequest("shares") }))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "Filesystem API bypassed CSRF");
            http.DefaultRequestHeaders.Add("X-QuicPunch-CSRF", ui.CsrfToken);
            var granted = Ok(await Post("operation", new { request = new DiskRequest("grant", Path: root, Recipient: Convert.ToBase64String(peer.CertHash), Writable: true) }));
            Guid share = granted.Shares![0].Id;
            var mounted = Ok(await Post("mount", new { shareId = share }));
            string dav = mounted.MountUrl!;
            using (var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), dav))
            {
                request.Headers.Add("Depth", "1"); using var listing = await http.SendAsync(request);
                Check((int)listing.StatusCode == 207 && (await listing.Content.ReadAsStringAsync()).Contains("MixedCase.txt"), "Native directory listing lost case or files");
            }
            // Metadata is available even when another process has the content open exclusively.
            using (var locked = File.Open(Path.Combine(root, "MixedCase.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                using var head = new HttpRequestMessage(HttpMethod.Head, dav + "MixedCase.txt");
                using var headers = await http.SendAsync(head);
                Check(headers.StatusCode == HttpStatusCode.OK && headers.Content.Headers.ContentLength == 5,
                    "HEAD did not return the known length without opening content");
                using var prop = new HttpRequestMessage(new HttpMethod("PROPFIND"), dav + "MixedCase.txt");
                prop.Headers.Add("Depth", "0");
                using var details = await http.SendAsync(prop);
                Check((int)details.StatusCode == 207 && System.Xml.Linq.XDocument.Parse(await details.Content.ReadAsStringAsync())
                    .Descendants(System.Xml.Linq.XName.Get("getcontentlength", "DAV:")).Single().Value == "5",
                    "PROPFIND failed to report the known length without opening content");
            }
            using var read = await http.GetAsync(dav + "MixedCase.txt");
            Check(await read.Content.ReadAsStringAsync() == "hello", "WebDAV did not read shared file");
            string version = read.Headers.ETag!.Tag;
            using (var request = new HttpRequestMessage(HttpMethod.Get, dav + "MixedCase.txt"))
            {
                request.Headers.Add("Range", "bytes=1-3");
                request.Headers.Add("If-Range", version);
                using var response = await http.SendAsync(request);
                Check(response.StatusCode == HttpStatusCode.PartialContent && await response.Content.ReadAsStringAsync() == "ell", "Matching If-Range did not resume");
            }
            foreach (var (range, expected, code) in new[] {
                ("1-3", "ell", 206), ("-2", "lo", 206), ("2-", "llo", 206), ("3-999", "lo", 206),
                ("5-", "", 416), ("-0", "", 416), ("0-1,3-4", "hello", 200) })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, dav + "MixedCase.txt");
                request.Headers.Add("Range", "bytes=" + range);
                using var response = await http.SendAsync(request);
                Check((int)response.StatusCode == code && await response.Content.ReadAsStringAsync() == expected, "Invalid DAV range " + range);
                if (code != 200) Check(response.Content.Headers.ContentRange?.Length == 5, "Missing range length");
            }
            using (var request = new HttpRequestMessage(HttpMethod.Get, dav + "MixedCase.txt"))
            {
                request.Headers.Add("Range", "bytes=1-3");
                request.Headers.Add("If-Range", "\"previous\"");
                using var response = await http.SendAsync(request);
                Check(response.StatusCode == HttpStatusCode.OK && await response.Content.ReadAsStringAsync() == "hello", "Stale range mixed versions");
            }
            Check(!(await Post("automount", new { shareId = share, enabled = true })).Success, "Local grant became an automatic remote mount");
            Check(!(await Post("automount", new { peerId = peer.Id, shareId = share, enabled = true })).Success, "An offline peer authorized a new mount");
            Check(!(await Post("open-mount", new { shareId = Guid.NewGuid(), path = root })).Success, "Arbitrary folder opened without an active mount");
            using (var inventory = await http.PostAsJsonAsync("api/virtual-disk/mounts", new { }))
            {
                string json = await inventory.Content.ReadAsStringAsync();
                var list = JsonSerializer.Deserialize(json, DiskJsonContext.Default.DiskMountList)!;
                Check(list.Mounts.Single().ShareId == share && !json.Contains(dav), "Mount inventory lost a share or leaked its capability");
            }
            if (Environment.GetEnvironmentVariable("QUICNET_TEST_NATIVE_DRIVE") == "1")
            {
                var native = Ok(await Post("mount", new { shareId = share, native = true }));
                try
                {
                    if (native.Code == "Mounted")
                    {
                        Check(File.ReadAllText(Path.Combine(native.NativePath!, "MixedCase.txt")) == "hello", "Native mounted drive lost content");
                        File.WriteAllText(Path.Combine(native.NativePath!, "NativeCreated.txt"), "native content");
                        for (int i = 0; i < 50 && (!File.Exists(Path.Combine(root, "NativeCreated.txt")) || File.ReadAllText(Path.Combine(root, "NativeCreated.txt")) != "native content"); i++) await Task.Delay(100);
                        Check(File.ReadAllText(Path.Combine(root, "NativeCreated.txt")) == "native content", "Native drive creation did not reach the host: " + string.Join("; ", WebUiServer.EventLogs.Where(l => l.Contains("DISK DAV"))));
                        File.WriteAllText(Path.Combine(native.NativePath!, "NativeCreated.txt"), "native updated");
                        for (int i = 0; i < 50 && File.ReadAllText(Path.Combine(root, "NativeCreated.txt")) != "native updated"; i++) await Task.Delay(100);
                        Check(File.ReadAllText(Path.Combine(root, "NativeCreated.txt")) == "native updated", "Native drive could not replace an existing file");
                        Console.WriteLine("PASS Windows native drive mapping, file read, creation and replacement with host-side leases.");
                    }
                    else Console.WriteLine("[SKIP] Windows WebDAV redirector could not mount; local HTTP WebDAV tests still ran.");
                }
                finally
                {
                    Ok(await Post("unmount", new { url = native.MountUrl }));
                    Check(QuicNet.WebUi.Modules.VirtualDiskWebDav.FindWindowsMapping(native.NativePath!) == null, "Temporary Windows drive mapping was not removed");
                }
                dav = Ok(await Post("mount", new { shareId = share })).MountUrl!;
            }
            using (var create = await http.PutAsync(dav + "new.txt", new StringContent("created"))) Check(create.StatusCode == HttpStatusCode.Created, "WebDAV could not create file");
            using (var overwrite = await http.PutAsync(dav + "MixedCase.txt", new StringContent("unsafe"))) Check(overwrite.StatusCode == HttpStatusCode.PreconditionFailed, "Unconditional overwrite accepted");
            using (var request = new HttpRequestMessage(HttpMethod.Put, dav + "MixedCase.txt"))
            {
                request.Headers.TryAddWithoutValidation("If-Match", version); request.Content = new StringContent("updated");
                using var result = await http.SendAsync(request); Check(result.StatusCode == HttpStatusCode.NoContent, "Versioned WebDAV write failed");
            }
            using (var foreign = new HttpRequestMessage(HttpMethod.Get, dav + "MixedCase.txt"))
            { foreign.Headers.Add("Origin", "https://example.invalid"); using var result = await http.SendAsync(foreign); Check(result.StatusCode == HttpStatusCode.Forbidden, "Native bridge bypassed origin check"); }
            var documents = new VirtualDiskDocumentsTests.Documents();
            ui.DiskDocuments = documents;
            var picked = Ok(await Post("pick-folder", new { }));
            Check(picked.NativePath == VirtualDiskDocumentsTests.Documents.Root && picked.Entries!.Single().Name == "Phone documents", "Native picker result lost");
            Ok(await Post("save", new { shareId = share, path = "MixedCase.txt" }));
            Check(SpinWait.SpinUntil(() => documents.LastDownload?.Disposed == true, 1000), "Successful save did not dispose its destination");
            Check(documents.LastDownload is { Completed: true, Disposed: true } && Encoding.UTF8.GetString(documents.LastDownload.Buffer.ToArray()) == "updated", "Native save did not verify and finish download");
            Check(!(await Post("save", new { shareId = Guid.NewGuid(), path = "missing" })).Success, "Missing file was reported as saved");
            Check(SpinWait.SpinUntil(() => documents.LastDownload?.Disposed == true, 1000) && documents.LastDownload is { Completed: false }, "Failed native save kept partial destination");
            documents.CancelDownload = true;
            Check((await Post("save", new { shareId = share, path = "MixedCase.txt" })).Code == "Cancelled", "Cancelled picker started download");
            Ok(await Post("operation", new { request = new DiskRequest("revoke", ShareId: share) }));
            using var revoked = await http.GetAsync(dav + "MixedCase.txt"); Check(revoked.StatusCode == HttpStatusCode.Forbidden, "Mounted share retained revoked access");
            Check((await http.GetStringAsync("virtual-disk.html")).Contains("id=\"view-virtual-disk\""), "Virtual disk route was not served");
            await RemoteMountTests(qcc, peer, root, storage, http, Post);
        }
        finally { ui.Stop(); cts.Cancel(); }
    }

    private static async Task RemoteMountTests(QuicPunch.QuicPunch node, PeerInfo peer, string root, string storage,
        HttpClient api, Func<string, object, Task<DiskReply>> post)
    {
        using var self = new PeerInfo().SetCertificateHash(RandomNumberGenerator.GetBytes(32));
        string actor = Convert.ToBase64String(self.CertHash);
        using var host = new VirtualDiskService(Path.Combine(storage, "remote"), h => h == actor, _ => false);
        var folder = Ok(host.Execute(null, new("grant", Path: root, Recipient: actor))).Shares!.Single();
        var inbox = Ok(host.Execute(null, new("deposit-inbox", Recipient: actor))).Shares!.Single();
        var local = (VirtualDiskHandler)node.ProtocolHandlers[VirtualDiskHandler.Id];
        using var remote = new VirtualDiskHandler(host);
        string pipe = "quicnet-mount-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await Task.WhenAll(server.WaitForConnectionAsync(stop.Token), client.ConnectAsync(stop.Token));
        var first = local.HandleAsync(null!, client, peer, stop.Token);
        var second = remote.HandleAsync(null!, server, self, stop.Token);
        try
        {
            Check(!(await post("automount", new { peerId = peer.Id, shareId = inbox.Id, enabled = true })).Success, "An upload-only inbox was automatically mounted");
            var mounted = Ok(await post("mount", new { peerId = peer.Id, shareId = folder.Id }));
            using var http = new HttpClient();
            using (var denied = await http.PutAsync(mounted.MountUrl + "forbidden.txt", new StringContent("denied")))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "Read-only remote mapping accepted a write");
            Ok(await post("automount", new { peerId = peer.Id, shareId = folder.Id, enabled = true }));
            var filename = Path.Combine(storage, "virtual-disk-mounts.json");
            Check(!File.ReadAllText(filename).Contains(mounted.MountUrl!), "A bearer URL was persisted");
            using var otherNode = new QuicPunch.QuicPunch(appDataPath: Path.Combine(storage, "reload"));
            Directory.CreateDirectory(otherNode.NodeAppDataPath);
            File.Copy(filename, Path.Combine(otherNode.NodeAppDataPath, "virtual-disk-mounts.json"));
            using var restored = new QuicNet.WebUi.Modules.VirtualDiskApiModule(otherNode, stop.Token);
            Check(restored.MountList().Mounts.Single() is { Automatic: true, Active: false } saved &&
                saved.PeerId == peer.Id && saved.ShareId == folder.Id, "Automatic mount did not survive restart");
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("QUICNET_TEST_NATIVE_DRIVE") == "1")
            {
                string? drive = null;
                for (int attempt = 0; attempt < 105; attempt++)
                {
                    using var response = await api.PostAsJsonAsync("api/virtual-disk/mounts", new { });
                    var state = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), DiskJsonContext.Default.DiskMountList)!;
                    var item = state.Mounts.Single(m => m.PeerId == peer.Id && m.ShareId == folder.Id);
                    drive = item.Drive;
                    if (drive != null || item.Problem != null) break;
                    await Task.Delay(250);
                }
                Check(drive != null, "Windows did not automatically mount the remote folder");
                string driveRoot = drive + Path.DirectorySeparatorChar;
                Check(File.ReadAllText(Path.Combine(driveRoot, "MixedCase.txt")) == "updated", "Remote mounted content differs");
                // Only use a local system fixture in this isolated named-pipe test.
                string program = Path.Combine(Environment.SystemDirectory, "hostname.exe");
                File.Copy(program, Path.Combine(root, "hostname.exe"));
                string mountedProgram = Path.Combine(driveRoot, "hostname.exe");
                Check(File.ReadAllBytes(program).SequenceEqual(File.ReadAllBytes(mountedProgram)), "Mounted program content differs");
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(mountedProgram)
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
                await process.WaitForExitAsync(stop.Token);
                Check(process.ExitCode == 0, "Failed to launch the test program from the automatic drive");
                Console.WriteLine("PASS Windows automatic remote drive, file read and direct program launch.");
            }
            Ok(await post("unmount", new { peerId = peer.Id, shareId = folder.Id }));
            Check(File.ReadAllText(filename) == "[]", "Unmount left an automatic mapping behind");
            using var removed = await http.GetAsync(mounted.MountUrl);
            Check(removed.StatusCode == HttpStatusCode.NotFound, "Unmount left the capability active");
            string corrupted = Path.Combine(storage, "corrupt-profile");
            Directory.CreateDirectory(corrupted);
            string invalid = Path.Combine(corrupted, "virtual-disk-mounts.json");
            File.WriteAllText(invalid, "[null]");
            using var corruptNode = new QuicPunch.QuicPunch(appDataPath: corrupted);
            using var disabled = new QuicNet.WebUi.Modules.VirtualDiskApiModule(corruptNode, stop.Token);
            Check(disabled.MountList() is { AutoSupported: false, Warning: not null, Mounts.Length: 0 }
                && File.ReadAllText(invalid) == "[null]", "Invalid mount configuration was accepted or overwritten");
        }
        finally { stop.Cancel(); await Task.WhenAll(first, second); }
    }
}
