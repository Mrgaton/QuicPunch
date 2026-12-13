using System.IO.Hashing;
using System.Security.Cryptography;

namespace QuicNet.VirtualDisk;

/// <summary>One open snapshot, one ordered sequence of reads, one final checksum.</summary>
internal sealed class DiskRead(DiskReply opened, Func<DiskRequest, Task<DiskReply>> send) : IAsyncDisposable
{
    private bool _closed;

    public async Task CopyAsync(Stream output, long start, long end, CancellationToken ct,
        Action<string>? rememberWriteVersion = null)
    {
        if (start < 0 || end < start || end > opened.Length || _closed) throw new InvalidDataException("Rango inválido.");
        var hash = opened.StreamHash ? new XxHash128() : null;
        // Older peers only supply a whole-file SHA-256. A writable DAV GET also needs
        // a separate compare-and-swap version, computed locally without another read.
        using var version = start == 0 && end == opened.Length && (hash == null || rememberWriteVersion != null)
            ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        ReadOnlyMemory<byte> last = default;
        for (long offset = start; offset < end;)
        {
            ct.ThrowIfCancellationRequested();
            long requested = Math.Min(VirtualDiskService.ChunkBytes, end - offset);
            var part = await send(new("read", TransferId: opened.TransferId, Offset: offset, Length: requested));
            if (!part.Success || part.Data is not { Length: > 0 } data ||
                data.Length > VirtualDiskService.ChunkBytes || hash != null && data.Length > requested)
                throw new IOException("Lectura interrumpida o permiso revocado.");
            // Legacy senders can ignore Length and return a full block.
            int count = (int)Math.Min(data.Length, requested);
            hash?.Append(data.AsSpan(0, count));
            version?.AppendData(data, 0, count);
            offset += count;
            if (offset == end) last = data.AsMemory(0, count);
            else await output.WriteAsync(data.AsMemory(0, count), ct);
        }

        var closed = await send(new("close", TransferId: opened.TransferId));
        _closed = true;
        string? completeVersion = version == null ? null : Convert.ToHexString(version.GetCurrentHash());
        if (!closed.Success || (hash != null
            ? closed.Length != end - start || Convert.ToHexString(hash.GetCurrentHash()) != closed.Xxh128
            : completeVersion != null && !completeVersion.Equals(opened.Version, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("La comprobación de integridad ha fallado.");

        // Never complete a Content-Length response before verifying the final reply.
        if (completeVersion != null) rememberWriteVersion?.Invoke(completeVersion);
        if (!last.IsEmpty) await output.WriteAsync(last, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed) return;
        _closed = true;
        try { await send(new("close", TransferId: opened.TransferId)); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException) { }
    }
}
