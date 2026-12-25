using QuicPunch;
using QuicNet.Watch.Domain;
using QuicNet.Watch.Protocols;

namespace QuicNet.Watch.Services;

public sealed class MediaLibrary : IDisposable
{
    public const int LogicalChunkBytes = MediaTransferHandler.MaxRangeBytes;
    public const long MaximumMediaBytes = 64L * 1024 * 1024 * 1024;
    internal const int MaximumCaches = 8;
    internal const int MaximumPeerCaches = 4;
    internal const int CacheBytes = 8 * 1024 * 1024; // 64 MiB globally / 32 MiB per origin. A room keeps only one.
    private const int ReadAhead = 3; // With the block being read, the four that a session serves at once.
    private const int MaximumChunks = 1024;

    private sealed class RemoteCache(MediaManifest manifest, MediaTransferHandler transfer)
    {
        private sealed class Chunk(int length)
        {
            internal readonly int Length = length;
            internal long Used;
            internal Task<byte[]> Data = null!;
        }

        private readonly object _sync = new();
        private readonly Dictionary<long, Chunk> _chunks = new();
        private readonly CancellationTokenSource _stop = new();
        private long _clock, _lastRead = -2;
        public MediaManifest Manifest { get; } = manifest;
        private long _cachedBytes;
        public long CachedBytes
        {
            get => Volatile.Read(ref _cachedBytes);
            private set => Volatile.Write(ref _cachedBytes, value);
        }
        public int Readers;
        public bool Retired;
        public long Used;

        public async Task<byte[]> ReadAsync(long offset, int length, CancellationToken ct)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            ct = lifetime.Token;
            byte[] result = new byte[length];
            int copied = 0;
            while (copied < length)
            {
                long position = offset + copied;
                long index = position / Manifest.ChunkSize;
                Task<byte[]> data = Get(index);
                byte[] bytes;
                try { bytes = await data.WaitAsync(ct).ConfigureAwait(false); }
                catch { Forget(index, data); throw; }
                int within = (int)(position % Manifest.ChunkSize);
                int count = Math.Min(length - copied, bytes.Length - within);
                bytes.AsSpan(within, count).CopyTo(result.AsSpan(copied));
                copied += count;
            }
            return result;
        }

        private Task<byte[]> Get(long index)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
                var wanted = Start(index, required: true)!;
                // Only while the video plays forward: after a jump the next blocks may never be needed.
                bool forward = index == _lastRead || index == _lastRead + 1;
                if (forward)
                    for (int ahead = 1; ahead <= ReadAhead; ahead++) Start(index + ahead, required: false);
                _lastRead = index;
                wanted.Used = ++_clock;
                return wanted.Data;
            }
        }

        private Chunk? Start(long index, bool required)
        {
            long start = index * Manifest.ChunkSize;
            if (start >= Manifest.Size) return null;
            if (_chunks.TryGetValue(index, out var existing))
            {
                existing.Used = ++_clock;
                return existing;
            }
            var chunk = new Chunk((int)Math.Min(Manifest.ChunkSize, Manifest.Size - start)) { Used = ++_clock };
            while (CachedBytes + chunk.Length > CacheBytes || _chunks.Count >= MaximumChunks)
            {
                var oldest = _chunks.Where(entry => entry.Value.Data.IsCompleted).OrderBy(entry => entry.Value.Used).FirstOrDefault();
                if (oldest.Value == null) { if (required) break; return null; }
                Remove(oldest.Key, oldest.Value);
            }
            // Its lifetime is the room's, not the reader's: several readers can wait for the same block.
            chunk.Data = transfer.RequestRangeAsync(Manifest.SourcePeerId, Manifest.MediaId, start, chunk.Length, _stop.Token);
            _chunks.Add(index, chunk);
            CachedBytes += chunk.Length;
            _ = chunk.Data.ContinueWith(task => { _ = task.Exception; Forget(index, chunk.Data); }, CancellationToken.None,
                TaskContinuationOptions.NotOnRanToCompletion, TaskScheduler.Default);
            return chunk;
        }

        private void Forget(long index, Task<byte[]> data)
        {
            lock (_sync)
                if (data.IsCompleted && !data.IsCompletedSuccessfully && _chunks.TryGetValue(index, out var chunk) && chunk.Data == data) Remove(index, chunk);
        }

        private void Remove(long index, Chunk chunk)
        {
            _chunks.Remove(index);
            CachedBytes -= chunk.Length;
        }

        public void Retire() { Retired = true; _stop.Cancel(); }
        public void Dispose()
        {
            // The parent counts active readers and waiters before allowing disposal.
            lock (_sync) { _chunks.Clear(); CachedBytes = 0; }
            _stop.Dispose();
        }
    }

    private readonly MediaTransferHandler _transfer;
    private readonly Dictionary<Guid, RemoteCache> _remoteCaches = new();
    private readonly object _gate = new();
    private long _clock;
    private bool _disposed;
    private MediaManifest? _localManifest;
    private string? _localPath;
    public event Action<Guid, long, long>? CacheProgress;
    internal Func<Guid, Guid, bool>? RemoteReadAllowed { get; set; }
    internal int RemoteCacheCount { get { lock (_gate) return _remoteCaches.Count; } }
    internal long RetainedBytes { get { lock (_gate) return _remoteCaches.Values.Sum(c => c.CachedBytes); } }

    internal long GetCachedBytes(Guid mediaId)
    {
        lock (_gate)
            return _remoteCaches.TryGetValue(mediaId, out var cache) && !cache.Retired ? cache.CachedBytes : 0;
    }

    public MediaLibrary(MediaTransferHandler transfer, string cacheRoot)
    {
        _transfer = transfer;
        // Old GUID.cache files are disposable. Never delete a file in use by another instance.
        if (Directory.Exists(cacheRoot))
            foreach (string path in Directory.EnumerateFiles(cacheRoot, "*.cache", SearchOption.TopDirectoryOnly))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _))
                    try { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } File.Delete(path); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
        _transfer.RangeRequested = ServeRemoteRangeAsync;
    }

    public MediaManifest SelectLocalMedia(string path, Guid localPeerId)
    {
        string fullPath = Path.GetFullPath(path);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("El archivo de vídeo no existe.", fullPath);
        var manifest = new MediaManifest(Guid.NewGuid(), info.Name, info.Length, MimeTypes.ForPath(fullPath), LogicalChunkBytes, localPeerId);
        ValidateManifest(manifest);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _localPath = fullPath; _localManifest = manifest;
        }
        KeepRemoteMedia(null);
        return manifest;
    }

    private static void ValidateManifest(MediaManifest manifest)
    {
        if (manifest.MediaId == Guid.Empty || manifest.SourcePeerId == Guid.Empty || manifest.Size is <= 0 or > MaximumMediaBytes ||
            manifest.ChunkSize is <= 0 or > MediaTransferHandler.MaxRangeBytes)
            throw new InvalidDataException("Medio no válido o superior al límite de 64 GiB.");
    }

    public void RegisterRemoteMedia(MediaManifest manifest)
    {
        ValidateManifest(manifest);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_remoteCaches.TryGetValue(manifest.MediaId, out var existing))
            {
                if (existing.Retired || existing.Manifest != manifest) throw new InvalidDataException("Media identity already belongs to another manifest.");
                existing.Used = ++_clock; return;
            }
            bool FromPeer(RemoteCache cache) => cache.Manifest.SourcePeerId == manifest.SourcePeerId;
            while (_remoteCaches.Count >= MaximumCaches || _remoteCaches.Values.Count(FromPeer) >= MaximumPeerCaches)
            {
                bool peerFull = _remoteCaches.Values.Count(FromPeer) >= MaximumPeerCaches;
                var oldest = _remoteCaches.Values.Where(c => c.Readers == 0 && (!peerFull || FromPeer(c))).MinBy(c => c.Used);
                if (oldest == null) throw new IOException("La caché de vídeo está ocupada; espera a que terminen las lecturas.");
                RemoveCache(oldest);
            }
            _remoteCaches.Add(manifest.MediaId, new(manifest, _transfer) { Used = ++_clock });
        }
    }

    private void RemoveCache(RemoteCache cache)
    {
        if (!cache.Retired) cache.Retire();
        _remoteCaches.Remove(cache.Manifest.MediaId);
        cache.Dispose();
    }

    internal void KeepRemoteMedia(Guid? mediaId)
    {
        lock (_gate)
            foreach (var cache in _remoteCaches.Values.Where(c => c.Manifest.MediaId != mediaId).ToArray())
            {
                if (cache.Readers == 0) RemoveCache(cache);
                else if (!cache.Retired) cache.Retire();
            }
    }

    public MediaManifest? GetManifest(Guid mediaId)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (_localManifest?.MediaId == mediaId) return _localManifest;
            return _remoteCaches.TryGetValue(mediaId, out var cache) && !cache.Retired ? cache.Manifest : null;
        }
    }

    public async Task<byte[]> ReadRangeAsync(Guid mediaId, long offset, int length, CancellationToken ct)
    {
        MediaManifest manifest;
        string? localPath = null;
        RemoteCache? cache = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_localManifest?.MediaId == mediaId) { manifest = _localManifest; localPath = _localPath; }
            else
            {
                if (!_remoteCaches.TryGetValue(mediaId, out cache) || cache.Retired) throw new FileNotFoundException("Media is not available.");
                manifest = cache.Manifest;
            }
            if (offset < 0 || length is <= 0 or > MediaTransferHandler.MaxRangeBytes || offset > manifest.Size - length)
                throw new ArgumentOutOfRangeException(nameof(length));
            if (cache != null) { cache.Readers++; cache.Used = ++_clock; }
        }
        if (cache == null)
        {
            await using var source = new FileStream(localPath!, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
            source.Seek(offset, SeekOrigin.Begin);
            byte[] result = new byte[length];
            await source.ReadExactlyAsync(result, ct).ConfigureAwait(false);
            return result;
        }
        try
        {
            byte[] result = await cache.ReadAsync(offset, length, ct).ConfigureAwait(false);
            CacheProgress?.Invoke(mediaId, cache.CachedBytes, manifest.Size);
            return result;
        }
        finally { lock (_gate) { cache.Readers--; if (cache.Retired && cache.Readers == 0) RemoveCache(cache); } }
    }

    private async Task ServeRemoteRangeAsync(PeerInfo peer, MediaRangeRequest request, CancellationToken ct)
    {
        if (RemoteReadAllowed?.Invoke(peer.Id, request.MediaId) != true) throw new UnauthorizedAccessException("Media access denied.");
        string path;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_localManifest?.MediaId != request.MediaId || _localPath == null || request.Offset < 0 ||
                request.Length is <= 0 or > MediaTransferHandler.MaxRangeBytes || request.Offset > _localManifest.Size - request.Length)
                throw new InvalidDataException("Invalid media range.");
            path = _localPath;
        }
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
        await _transfer.SendRangeAsync(peer.Id, request, source, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        KeepRemoteMedia(null);
    }
}
