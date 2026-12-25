using System.Buffers.Binary;
using QuicPunch;
using QuicPunch.Helpers;
using QuicConnection = QuicPunch.QuicConnection;

namespace QuicNet.Protocols;

// Each file travels on its own low-priority stream, so a large transfer never delays a message.
// Stream: file ID (16) + offset (8), then blocks of wire length (4, high bit = Zstandard) + original length (4) + data.
// A zero block ends the file. Contacts without this capability keep receiving chunks on the chat stream.
public sealed partial class ChatHandler
{
    private const int FileStreamHeaderBytes = 24;
    internal const int FileBlockBytes = 256 * 1024;
    private const int MaxIncomingFileStreams = 8;
    private const int CompressedBlock = unchecked((int)0x80000000);

    internal sealed class FileStreamWriter : IAsyncDisposable
    {
        private readonly QuicPunch.QuicStream _stream;
        private readonly byte[] _wire = new byte[8 + FileBlockBytes];
        private int _skipCompression;
        private bool _completed;

        private FileStreamWriter(QuicPunch.QuicStream stream) => _stream = stream;

        internal static async Task<FileStreamWriter> OpenAsync(QuicConnection connection, Guid fileId, long offset, CancellationToken ct)
        {
            var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct).ConfigureAwait(false);
            try
            {
                MsQuicTuner.TrySetStreamPriority(stream, QuicStreamPriority.Low);
                byte[] header = new byte[FileStreamHeaderBytes];
                fileId.TryWriteBytes(header);
                BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), offset);
                await stream.WriteAsync(header, ct).ConfigureAwait(false);
                return new FileStreamWriter(stream);
            }
            catch { await stream.DisposeAsync().ConfigureAwait(false); throw; }
        }

        internal async Task WriteBlockAsync(ReadOnlyMemory<byte> block, CancellationToken ct)
        {
            if (block.Length is 0 or > FileBlockBytes) throw new ArgumentOutOfRangeException(nameof(block));
            int wireLength = block.Length;
            bool packed = false;
            // Photos, video and archives do not shrink: after a failed attempt, only sample one block in sixteen.
            if (_skipCompression > 0) _skipCompression--;
            else if (ChatCompression.TryPackBlock(block.Span, _wire.AsSpan(8), out int written)) { packed = true; wireLength = written; }
            else _skipCompression = 15;
            if (!packed) block.CopyTo(_wire.AsMemory(8));
            BinaryPrimitives.WriteInt32LittleEndian(_wire, packed ? wireLength | CompressedBlock : wireLength);
            BinaryPrimitives.WriteInt32LittleEndian(_wire.AsSpan(4), block.Length);
            await _stream.WriteAsync(_wire.AsMemory(0, 8 + wireLength), ct).ConfigureAwait(false);
        }

        internal async Task CompleteAsync(CancellationToken ct)
        {
            await _stream.WriteAsync(new byte[8], ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
            _stream.CompleteWrites();
            _completed = true;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_completed) try { _stream.Abort(QuicAbortDirection.Both, 0); } catch { }
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static async Task<FileStreamWriter?> TryOpenFileStreamAsync(Guid peerId, Guid fileId, long offset, CancellationToken ct)
    {
        if (!ActiveChats.TryGetValue(peerId, out var chat) || !chat.SupportsFileStreams) return null;
        return await FileStreamWriter.OpenAsync(chat.Connection!, fileId, offset, ct).ConfigureAwait(false);
    }

    private async Task AcceptFileStreamsAsync(ChatSession session, CancellationToken ct)
    {
        using var slots = new SemaphoreSlim(MaxIncomingFileStreams, MaxIncomingFileStreams);
        var transfers = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await slots.WaitAsync(ct).ConfigureAwait(false);
                QuicPunch.QuicStream stream;
                try { stream = await session.Connection!.AcceptInboundStreamAsync(ct).ConfigureAwait(false); }
                catch { slots.Release(); throw; }
                transfers.RemoveAll(task => task.IsCompleted);
                transfers.Add(ReceiveFileStreamAsync(session, stream, slots, ct));
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        // The session ended or this transport has a single stream; the conversation itself reports its own errors.
        catch (Exception ex) { QuicPunchLog.Recovered("Chat file streams closed", ex); }
        await Task.WhenAll(transfers).ConfigureAwait(false);
    }

    private async Task ReceiveFileStreamAsync(ChatSession session, QuicPunch.QuicStream stream, SemaphoreSlim slots, CancellationToken ct)
    {
        Guid fileId = Guid.Empty;
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                MsQuicTuner.TrySetStreamPriority(stream, QuicStreamPriority.Low);
                byte[] header = new byte[FileStreamHeaderBytes];
                byte[] wire = new byte[FileBlockBytes], block = new byte[FileBlockBytes];
                // Nothing may hold a slot without progress.
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                async Task ReadAsync(Memory<byte> target)
                {
                    idle.CancelAfter(TimeSpan.FromMinutes(2));
                    await stream.ReadExactlyAsync(target, idle.Token).ConfigureAwait(false);
                }
                await ReadAsync(header).ConfigureAwait(false);
                fileId = new Guid(header.AsSpan(0, 16));
                long offset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16));
                if (fileId == Guid.Empty || offset < 0) throw new InvalidDataException("Invalid file stream.");
                while (true)
                {
                    await ReadAsync(header.AsMemory(0, 8)).ConfigureAwait(false);
                    int wireLength = BinaryPrimitives.ReadInt32LittleEndian(header);
                    int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                    if (wireLength == 0 && length == 0)
                    {
                        await DeliverFileChunkAsync(session.Peer, fileId, offset, ReadOnlyMemory<byte>.Empty, true, ct).ConfigureAwait(false);
                        return;
                    }
                    bool packed = (wireLength & CompressedBlock) != 0;
                    wireLength &= ~CompressedBlock;
                    if (length is <= 0 or > FileBlockBytes || wireLength <= 0 || wireLength > length || (!packed && wireLength != length))
                        throw new InvalidDataException("Invalid file block.");
                    await ReadAsync(wire.AsMemory(0, wireLength)).ConfigureAwait(false);
                    ReadOnlyMemory<byte> data = wire.AsMemory(0, length);
                    if (packed)
                    {
                        ChatCompression.Unpack(wire.AsSpan(0, wireLength), block.AsSpan(0, length));
                        data = block.AsMemory(0, length);
                    }
                    for (int position = 0; position < length; position += FileChunkBytes)
                    {
                        var chunk = data.Slice(position, Math.Min(FileChunkBytes, length - position));
                        await DeliverFileChunkAsync(session.Peer, fileId, offset, chunk, false, ct).ConfigureAwait(false);
                        offset += chunk.Length;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || fileId == Guid.Empty) return;
            QuicPunchLog.Recovered("Chat file stream ended early", ex);
            // Keep what has arrived and let the person resume it.
            try { await CancelReceivedFileAsync(session.Peer, fileId, ct).ConfigureAwait(false); }
            catch (Exception cleanup) { QuicPunchLog.Recovered("Interrupted chat file not paused", cleanup); }
        }
        finally { slots.Release(); }
    }

    private async Task DeliverFileChunkAsync(PeerInfo peer, Guid fileId, long offset, ReadOnlyMemory<byte> data, bool isEnd, CancellationToken ct)
    {
        if (OnFileChunkReceivedAsync == null) return;
        foreach (Func<PeerInfo, Guid, long, ReadOnlyMemory<byte>, bool, CancellationToken, Task> callback in OnFileChunkReceivedAsync.GetInvocationList())
            await callback(peer, fileId, offset, data, isEnd, ct).ConfigureAwait(false);
    }

    private async Task CancelReceivedFileAsync(PeerInfo peer, Guid fileId, CancellationToken ct)
    {
        if (OnFileCancelReceivedAsync == null) return;
        foreach (Func<PeerInfo, Guid, CancellationToken, Task> callback in OnFileCancelReceivedAsync.GetInvocationList())
            await callback(peer, fileId, ct).ConfigureAwait(false);
    }
}
