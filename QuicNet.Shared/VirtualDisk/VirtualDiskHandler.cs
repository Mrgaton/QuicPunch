using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;
using QuicPunch;
using QuicConnection = QuicPunch.QuicConnection;

namespace QuicNet.VirtualDisk;

public sealed class VirtualDiskHandler(VirtualDiskService service) : QuicPunch.QuicPunch.IProtocolHandler, IDisposable
{
    public static readonly Guid Id = Guid.Parse("00000000-0000-0000-0000-000000000009");
    public Guid ProtocolId => Id;
    public string ProtocolName => "Disco virtual";
    public string Capability => global::QuicPunch.Permissions.PermissionCatalog.DiskConnect;
    public IReadOnlyCollection<Guid> ConnectedPeers => _sessions.Keys.ToArray();
    private Func<PeerInfo, string, QuicPunch.Permissions.PermissionDecision>? _permission;
    public void OnPermissionsAttached(Func<PeerInfo, string, QuicPunch.Permissions.PermissionDecision> permission) => _permission = permission;
    // La sesión sirve en los dos sentidos: abrirla para ver sus carpetas no le abre las de este equipo.
    private bool Blocks(PeerInfo peer) => _permission?.Invoke(peer, Capability).Blocked == true;
    private const int MaxFrameBytes = 512 * 1024;
    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();
    internal string? ConnectedCertificate(Guid peer) =>
        _sessions.TryGetValue(peer, out var session) && session.Peer.TryGetCertificateHash(out var hash)
            ? Convert.ToBase64String(hash) : null;
    private sealed class Session(PeerInfo peer, Stream stream)
    {
        public readonly PeerInfo Peer = peer;
        public readonly Stream Stream = stream;
        public readonly SemaphoreSlim Writer = new(1, 1);
        public readonly SemaphoreSlim Requests = new(8, 8);
        public readonly SemaphoreSlim Outbound = new(8, 8);
        public readonly ConcurrentDictionary<Guid, TaskCompletionSource<DiskReply>> Pending = new();
        public readonly CancellationTokenSource Lifetime = new();
        // The peer announces it in every message: it understands data outside the JSON and keeps the order of each transfer.
        public volatile bool Fast;
        public readonly Dictionary<Guid, Task> Transfers = [];
    }

    public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;

    public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
    {
        var session = new Session(peer, stream);
        if (!_sessions.TryAdd(peer.Id, session)) { stream.Dispose(); return; }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime.Token);
        try
        {
            byte[] header = new byte[4];
            while (true)
            {
                await stream.ReadExactlyAsync(header, lifetime.Token).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is <= 0 or > MaxFrameBytes) throw new InvalidDataException("Invalid virtual disk frame.");
                byte[] bytes = new byte[length];
                await stream.ReadExactlyAsync(bytes, lifetime.Token).ConfigureAwait(false);
                var message = Decode(bytes);
                if (message.Fast) session.Fast = true;
                if (message.Response)
                {
                    if (message.Reply != null && session.Pending.TryRemove(message.Id, out var pending)) pending.TrySetResult(message.Reply);
                    continue;
                }
                if (message.Request == null) throw new InvalidDataException();
                // Never block the frame reader on a response write: both sides can make requests at once.
                if (!session.Requests.Wait(0)) throw new InvalidDataException("Too many outstanding disk operations.");
                // Blocks of one transfer are read, written and hashed in the order in which they were asked.
                var transfer = message.Request.TransferId;
                Task? previous = null;
                lock (session.Transfers) if (transfer != Guid.Empty) session.Transfers.TryGetValue(transfer, out previous);
                var response = RespondAsync(session, message, previous, lifetime.Token);
                if (transfer == Guid.Empty) continue;
                lock (session.Transfers)
                {
                    foreach (var done in session.Transfers.Where(entry => entry.Value.IsCompleted).Select(entry => entry.Key).ToArray()) session.Transfers.Remove(done);
                    session.Transfers[transfer] = response;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        finally
        {
            _sessions.TryRemove(new KeyValuePair<Guid, Session>(peer.Id, session));
            session.Lifetime.Cancel();
            foreach (var pending in session.Pending.Values) pending.TrySetException(new IOException("Disco virtual desconectado."));
            stream.Dispose();
        }
    }

    private async Task RespondAsync(Session session, DiskWire message, Task? previous, CancellationToken ct)
    {
        try
        {
            if (previous != null) await previous.ConfigureAwait(false);
            // The actor comes exclusively from the authenticated transport, never the message.
            DiskReply reply = Blocks(session.Peer) ? new(false, "Este contacto no puede abrir las carpetas de este equipo.", "Denied")
                : session.Peer.TryGetCertificateHash(out var hash)
                ? await Task.Run(() => service.Execute(Convert.ToBase64String(hash), message.Request!, ct), ct).ConfigureAwait(false)
                : new(false, "Identidad no autenticada.", "Denied");
            await SendAsync(session, new(message.Id, true, Reply: reply), ct).ConfigureAwait(false);
        }
        catch (Exception) { session.Lifetime.Cancel(); try { session.Stream.Dispose(); } catch { } }
        finally { session.Requests.Release(); }
    }

    /// <summary>How many blocks of a transfer may be asked for before the first answer arrives.</summary>
    internal int Window(Guid peer) => _sessions.TryGetValue(peer, out var session) && session.Fast ? 6 : 1;

    public async Task<DiskReply> RequestAsync(Guid peer, DiskRequest request, CancellationToken ct = default) =>
        await (await BeginAsync(peer, request, ct).ConfigureAwait(false)).ConfigureAwait(false);

    /// <summary>Completes when the request has been sent, so that the next one of the same transfer goes behind it.</summary>
    internal async Task<Task<DiskReply>> BeginAsync(Guid peer, DiskRequest request, CancellationToken ct)
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = RequestCoreAsync(peer, request, sent, ct);
        await Task.WhenAny(sent.Task, reply).ConfigureAwait(false);
        return reply;
    }

    private async Task<DiskReply> RequestCoreAsync(Guid peer, DiskRequest request, TaskCompletionSource sent, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(peer, out var session)) throw new IOException("Conecta primero el disco virtual del contacto.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        await session.Outbound.WaitAsync(deadline.Token).ConfigureAwait(false);
        var id = Guid.NewGuid();
        var pending = new TaskCompletionSource<DiskReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Pending[id] = pending;
        try
        {
            await SendAsync(session, new(id, false, Request: request), deadline.Token).ConfigureAwait(false);
            sent.TrySetResult();
            return await pending.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        finally { session.Pending.TryRemove(id, out _); session.Outbound.Release(); }
    }

    // [1][length of the JSON][JSON without the data][data]. Base64 inside the JSON costs a third more; it stays for older versions.
    private const byte BinaryFrame = 1;
    internal static byte[] Encode(DiskWire message, bool binary)
    {
        byte[]? data = message.Request?.Data ?? message.Reply?.Data;
        if (!binary || data is not { Length: > 0 }) return JsonSerializer.SerializeToUtf8Bytes(message, DiskJsonContext.Default.DiskWire);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(message with
        {
            Request = message.Request == null ? null : message.Request with { Data = null },
            Reply = message.Reply == null ? null : message.Reply with { Data = null }
        }, DiskJsonContext.Default.DiskWire);
        byte[] frame = new byte[5 + json.Length + data.Length];
        frame[0] = BinaryFrame;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), json.Length);
        json.CopyTo(frame, 5);
        data.CopyTo(frame, 5 + json.Length);
        return frame;
    }

    internal static DiskWire Decode(byte[] frame)
    {
        if (frame[0] != BinaryFrame) return JsonSerializer.Deserialize(frame, DiskJsonContext.Default.DiskWire) ?? throw new InvalidDataException();
        if (frame.Length < 6) throw new InvalidDataException("Invalid virtual disk frame.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(1));
        if (length <= 0 || length > frame.Length - 5) throw new InvalidDataException("Invalid virtual disk frame.");
        var message = JsonSerializer.Deserialize(frame.AsSpan(5, length), DiskJsonContext.Default.DiskWire) ?? throw new InvalidDataException();
        byte[] data = frame[(5 + length)..];
        return message with
        {
            Request = message.Request == null ? null : message.Request with { Data = data },
            Reply = message.Reply == null ? null : message.Reply with { Data = data }
        };
    }

    private static async Task SendAsync(Session session, DiskWire message, CancellationToken ct)
    {
        byte[] payload = Encode(message with { Fast = true }, session.Fast);
        if (payload.Length > MaxFrameBytes) throw new InvalidDataException("Disk frame too large.");
        byte[] header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await session.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            // Once a header is written, caller cancellation must not leave a partial frame in the stream.
            await session.Stream.WriteAsync(header, deadline.Token).ConfigureAwait(false);
            await session.Stream.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
            await session.Stream.FlushAsync(deadline.Token).ConfigureAwait(false);
        }
        catch { session.Lifetime.Cancel(); session.Stream.Dispose(); throw; }
        finally { session.Writer.Release(); }
    }

    public void Dispose()
    {
        foreach (var session in _sessions.Values) { session.Lifetime.Cancel(); session.Stream.Dispose(); }
        _sessions.Clear();
    }
}
