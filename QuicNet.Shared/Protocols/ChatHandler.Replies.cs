// A single reply writer keeps the chat reader free when both sides fill their send windows.
using QuicNet.Serialization;
using QuicPunch;

namespace QuicNet.Protocols;

public sealed partial class ChatHandler
{
    internal sealed class ReplyQueue
    {
        private readonly Queue<string> _receipts = new();
        private HashSet<ulong>? _pending;
        private bool _running;
        internal Task Completion { get; private set; } = Task.CompletedTask;

        // Only the session reader enqueues. Never wait here for space on the outgoing stream.
        internal void Enqueue(ChatHandler handler, ChatSession session, CancellationToken ct,
            string? receipt = null, HashSet<ulong>? history = null)
        {
            lock (_receipts)
            {
                if (receipt != null)
                {
                    if (_receipts.Count >= 1024)
                        throw new InvalidDataException("Chat receipt budget exceeded.");
                    _receipts.Enqueue(receipt);
                }
                else _pending = history; // Only the most recent snapshot of known IDs matters.
                if (_running) return;
                _running = true;
            }
            Completion = DrainAsync(handler, session, ct);
        }

        private async Task DrainAsync(ChatHandler handler, ChatSession session, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    HashSet<ulong>? known;
                    lock (_receipts)
                    {
                        known = _pending;
                        _pending = null;
                        if (known == null && _receipts.Count == 0) { _running = false; return; }
                    }
                    await SendReceiptsAsync(session, ct).ConfigureAwait(false);
                    if (known != null) await handler.SendHistoryAsync(session, known, ct).ConfigureAwait(false);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                QuicPunchLog.Recovered("Chat reply failed", ex);
                try { session.Stream.Close(); } catch { }
            }
        }

        internal async Task SendReceiptsAsync(ChatSession session, CancellationToken ct)
        {
            // Keep a continuous stream of receipts from starving history.
            for (int i = 0; i < 16; i++)
            {
                string? id;
                lock (_receipts) if (!_receipts.TryDequeue(out id)) return;
                await session.SendJsonAsync(new ChatHandlerMessage2("chat_ack", id, "delivered"), ct).ConfigureAwait(false);
            }
        }
    }
}
