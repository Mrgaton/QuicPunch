// Una conexión TCP abierta por CONNECT: lo que se lee y escribe viaja en tramas DATA de su flujo QUIC.
using System.Buffers;
using System.Net.Quic;

namespace QuicNet.Warp;

/// <summary>A connection that can end what it sends while it keeps receiving.</summary>
internal interface IHalfClose
{
    void CompleteWrites();
}

internal sealed partial class Http3Session
{
    private sealed class Http3Stream(QuicStream quic) : Stream, IHalfClose
    {
        private const int Chunk = 16384;
        private readonly byte[] one = new byte[1];
        private long remaining;

        public override bool CanRead => quic.CanRead;
        public override bool CanWrite => quic.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        internal async Task<int> ReadStatusAsync(CancellationToken token)
        {
            while (true)
            {
                var (type, length) = await ReadFrameHeaderAsync(token).ConfigureAwait(false)
                    ?? throw new IOException("WARP closed the connection without answering.");
                if (length > MaxHeaderBlock || type == DataFrame) throw new InvalidDataException("Invalid HTTP/3 response.");
                byte[] payload = new byte[length];
                await quic.ReadExactlyAsync(payload, token).ConfigureAwait(false);
                if (type == HeadersFrame) return Qpack.ReadStatus(payload);
            }
        }

        // Devuelve null cuando el otro extremo terminó justo entre dos tramas.
        private async ValueTask<(long Type, long Length)?> ReadFrameHeaderAsync(CancellationToken token)
        {
            long type = await ReadVariableIntegerAsync(optional: true, token).ConfigureAwait(false);
            if (type < 0) return null;
            return (type, await ReadVariableIntegerAsync(optional: false, token).ConfigureAwait(false));
        }

        private async ValueTask<long> ReadVariableIntegerAsync(bool optional, CancellationToken token)
        {
            if (await quic.ReadAsync(one, token).ConfigureAwait(false) == 0)
                return optional ? -1 : throw new EndOfStreamException();
            long value = one[0] & 0x3f;
            for (int extra = (1 << (one[0] >> 6)) - 1; extra > 0; extra--)
            {
                await quic.ReadExactlyAsync(one, token).ConfigureAwait(false);
                value = (value << 8) | one[0];
            }
            return value;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            try
            {
                while (remaining == 0)
                {
                    if (await ReadFrameHeaderAsync(token).ConfigureAwait(false) is not { } frame) return 0;
                    if (frame.Type == DataFrame) remaining = frame.Length;
                    else
                    {
                        // Las tramas desconocidas se ignoran.
                        if (frame.Length > MaxHeaderBlock) throw new InvalidDataException("Oversized HTTP/3 frame.");
                        await quic.ReadExactlyAsync(new byte[frame.Length], token).ConfigureAwait(false);
                    }
                }
                if (buffer.IsEmpty) return 0;
                int count = await quic.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], token).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException("Truncated HTTP/3 data.");
                remaining -= count;
                return count;
            }
            catch (QuicException ex) { throw new IOException("The WARP connection was reset.", ex); }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            byte[] frame = ArrayPool<byte>.Shared.Rent(Chunk + 8);
            try
            {
                while (!buffer.IsEmpty)
                {
                    int count = Math.Min(buffer.Length, Chunk);
                    List<byte> header = [(byte)DataFrame];
                    Qpack.WriteVariableInteger(header, count);
                    header.CopyTo(frame);
                    buffer[..count].CopyTo(frame.AsMemory(header.Count));
                    await quic.WriteAsync(frame.AsMemory(0, header.Count + count), token).ConfigureAwait(false);
                    buffer = buffer[count..];
                }
            }
            catch (QuicException ex) { throw new IOException("The WARP connection was reset.", ex); }
            finally { ArrayPool<byte>.Shared.Return(frame); }
        }

        public void CompleteWrites() => quic.CompleteWrites();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;

        public override ValueTask DisposeAsync() => quic.DisposeAsync();

        protected override void Dispose(bool disposing)
        {
            if (disposing) quic.Dispose();
            base.Dispose(disposing);
        }
    }
}
