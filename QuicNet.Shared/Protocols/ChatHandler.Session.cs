using System.Buffers.Binary;
using System.Text.Json;
using QuicPunch;
using QuicConnection = QuicPunch.QuicConnection;

namespace QuicNet.Protocols;

// One conversation: how its frames are written, and what the other side has said it understands.
public sealed partial class ChatHandler
{
    internal const string FileStreamCapability = "file-stream";
    internal const string CompressionCapability = "zstd";
    private static readonly string[] LocalCapabilities = [FileStreamCapability, CompressionCapability];

    public sealed class ChatSession : IDisposable
    {
        public PeerInfo Peer { get; }
        public Stream Stream { get; }
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        private int _disposed;
        private readonly Func<PeerInfo, string>? _localSenderName;
        private readonly CancellationToken _lifetime;
        private volatile bool _fileStreams, _compression;
        internal QuicConnection? Connection { get; }
        internal bool SupportsFileStreams => _fileStreams && Connection != null;
        internal bool IsTor => Peer.ActiveTransport == QuicPunch.QuicPunch.TransportType.Tor ||
            Peer.NetworkType == QuicPunch.QuicPunch.NetworkType.Tor || !string.IsNullOrWhiteSpace(Peer.OnionAddress);
        internal string SenderNameForTransport(string requested) => IsTor ? _localSenderName?.Invoke(Peer) ?? "Tor" : requested;

        public ChatSession(PeerInfo peer, Stream stream, Func<PeerInfo, string>? localSenderName = null)
            : this(peer, stream, localSenderName, null, CancellationToken.None) { }

        internal ChatSession(PeerInfo peer, Stream stream, Func<PeerInfo, string>? localSenderName,
            QuicConnection? connection, CancellationToken lifetime)
        {
            Peer = peer;
            Stream = stream;
            Connection = connection;
            _localSenderName = localSenderName;
            _lifetime = lifetime;
        }

        internal void SetCapabilities(IReadOnlyCollection<string> capabilities)
        {
            _fileStreams = capabilities.Contains(FileStreamCapability);
            _compression = capabilities.Contains(CompressionCapability);
        }

        public Task SendJsonAsync(object value, CancellationToken ct = default)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, global::QuicNet.Serialization.SharedJson.Options);
            if (payload.Length <= 0 || payload.Length > MaxFrameBytes)
                throw new InvalidDataException("Chat frame is too large.");
            return SendFrameAsync(_compression ? ChatCompression.TryPackMessage(payload) ?? payload : payload, ct);
        }

        public Task SendBinaryChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct = default)
        {
            if (chunk.Length <= 0 || chunk.Length > MaxFrameBytes)
                throw new InvalidDataException("Binary frame size is invalid.");
            return SendFrameAsync(chunk, ct);
        }

        private async Task SendFrameAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            byte[] frame = new byte[4 + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
            payload.CopyTo(frame.AsMemory(4));
            await WriteLock.WaitAsync(ct).ConfigureAwait(false);
            // The caller may stop waiting, but a frame that has started always finishes: half a frame
            // would leave the conversation unusable. Only the end of the session interrupts it.
            await WriteFrameAsync(frame).WaitAsync(ct).ConfigureAwait(false);
        }

        private async Task WriteFrameAsync(byte[] frame)
        {
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                await Stream.WriteAsync(frame, _lifetime).ConfigureAwait(false);
                await Stream.FlushAsync(_lifetime).ConfigureAwait(false);
            }
            catch { try { Stream.Close(); } catch { } throw; }
            finally { WriteLock.Release(); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // A sender can still be unwinding its finally block after session closure.
            // This managed gate must stay alive until those references are released.
        }
    }
}
