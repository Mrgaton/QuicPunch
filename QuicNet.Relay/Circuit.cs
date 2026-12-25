// Un circuito une a dos equipos que se han aceptado. Solo ve paquetes opacos con su largo delante: los pasa de una cola a
// otra respetando el caudal asignado, y descarta los más viejos si el destino no da abasto.
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;

namespace QuicNet.Relay;

internal sealed class Pacer
{
    private readonly object _gate = new();
    private double _rate, _tokens;
    private long _updated = Environment.TickCount64;

    /// <summary>Bytes por segundo; 0 es sin límite.</summary>
    internal double Rate { get { lock (_gate) return _rate; } set { lock (_gate) { Refill(); _rate = value; _tokens = Math.Min(_tokens, value / 20); } } }

    private void Refill()
    {
        long now = Environment.TickCount64;
        _tokens = Math.Min(_rate / 20, _tokens + (now - _updated) * _rate / 1000);
        _updated = now;
    }

    /// <summary>Anota lo que se va a enviar y devuelve cuánto hay que esperar antes.</summary>
    internal TimeSpan Take(int bytes)
    {
        lock (_gate)
        {
            if (_rate <= 0) return TimeSpan.Zero;
            Refill();
            _tokens -= bytes;
            return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(1, -_tokens / _rate));
        }
    }
}

internal sealed class Circuit
{
    private const int QueueBytes = 1024 * 1024; // Como mucho: crece solo con lo que llega en 150 ms.
    private static readonly TimeSpan JoinTime = TimeSpan.FromSeconds(15), IdleTime = TimeSpan.FromMinutes(5);

    internal sealed class Side(IPAddress address)
    {
        internal IPAddress Address { get; } = address;
        internal byte[] Ticket { get; } = RandomNumberGenerator.GetBytes(RelayMessage.TicketBytes);
        internal PacketQueue Outgoing { get; } = new(QueueBytes);
        internal Pacer Pacer { get; } = new();
        internal int Joined;
        internal long Offered; // Lo leído de la cola en el reparto anterior.
    }

    private readonly CancellationTokenSource _life = new();
    private readonly long _created = Environment.TickCount64;
    private long _active = Environment.TickCount64, _bytes;

    internal Circuit(IPAddress caller, IPAddress callee) => (Caller, Callee) = (new(caller), new(callee));
    internal Side Caller { get; }
    internal Side Callee { get; }
    internal bool Ended => _life.IsCancellationRequested;
    internal long Bytes => Interlocked.Read(ref _bytes);
    internal long Dropped => Caller.Outgoing.Dropped + Callee.Outgoing.Dropped;
    internal void End() => _life.Cancel();

    internal bool Expired(long now) => (now - _created > JoinTime.TotalMilliseconds && (Volatile.Read(ref Caller.Joined) == 0 || Volatile.Read(ref Callee.Joined) == 0))
        || now - Volatile.Read(ref _active) > IdleTime.TotalMilliseconds;

    /// <summary>Atiende la conexión de un lado hasta que termina el circuito. Cada billete vale una vez y que caiga un lado lo termina.</summary>
    internal async Task RunAsync(Side side, RelayChannel channel, RelayStatistics statistics)
    {
        if (Interlocked.Exchange(ref side.Joined, 1) != 0 || Ended) return;
        var other = side == Caller ? Callee : Caller;
        try
        {
            await channel.SendAsync(new byte[] { 1 }, _life.Token).ConfigureAwait(false);
            await Task.WhenAll(ReceiveAsync(), SendAsync()).ConfigureAwait(false);
        }
        catch (Exception e) when (RelayCircuit.IsClosure(e)) { }
        finally { await _life.CancelAsync().ConfigureAwait(false); }

        async Task ReceiveAsync()
        {
            byte[] buffer = new byte[RelayChannel.MaxMessage];
            try
            {
                int length;
                while ((length = await channel.ReceiveAsync(buffer, _life.Token).ConfigureAwait(false)) > 0)
                {
                    Volatile.Write(ref _active, Environment.TickCount64);
                    if (!PacketQueue.Split(buffer.AsSpan(0, length), other.Outgoing)) break;
                }
            }
            finally { await _life.CancelAsync().ConfigureAwait(false); }
        }

        async Task SendAsync()
        {
            byte[] batch = new byte[RelayChannel.MaxMessage];
            try
            {
                while (true)
                {
                    int length = await side.Outgoing.DequeueAsync(batch, _life.Token).ConfigureAwait(false);
                    var wait = side.Pacer.Take(length);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, _life.Token).ConfigureAwait(false);
                    await channel.SendAsync(batch.AsMemory(0, length), _life.Token).ConfigureAwait(false);
                    Interlocked.Add(ref _bytes, length);
                    statistics.Relayed(length);
                }
            }
            finally { await _life.CancelAsync().ConfigureAwait(false); }
        }
    }
}

/// <summary>Circuitos abiertos, sus billetes de entrada y el reparto del caudal entre ellos.</summary>
internal sealed class CircuitTable(RelayLimits limits, RelayStatistics statistics)
{
    private readonly ConcurrentDictionary<string, (Circuit Circuit, Circuit.Side Side)> _tickets = new();
    private readonly ConcurrentDictionary<Circuit, byte> _circuits = new();
    private readonly AddressLimiter _perAddress = new(limits.CircuitsPerAddress);

    internal int Count => _circuits.Count;

    internal Circuit? TryCreate(IPAddress caller, IPAddress callee)
    {
        if (_circuits.Count >= limits.MaxCircuits) return null;
        if (!_perAddress.TryTake(caller)) return null;
        if (!_perAddress.TryTake(callee)) { _perAddress.Release(caller); return null; }
        var circuit = new Circuit(caller, callee);
        foreach (var side in new[] { circuit.Caller, circuit.Callee })
        {
            side.Pacer.Rate = limits.CircuitMbps * 125_000;
            _tickets[Convert.ToHexString(side.Ticket)] = (circuit, side);
        }
        _circuits[circuit] = 0;
        statistics.CircuitOpened();
        return circuit;
    }

    internal (Circuit Circuit, Circuit.Side Side)? Find(ReadOnlySpan<byte> ticket) => _tickets.TryGetValue(Convert.ToHexString(ticket), out var found) ? found : null;

    internal void Maintain(double seconds, bool overMonthlyLimit)
    {
        long now = Environment.TickCount64;
        var active = new List<(Circuit.Side Side, double Wanted)>();
        foreach (var circuit in _circuits.Keys)
        {
            if (circuit.Expired(now)) circuit.End();
            if (circuit.Ended) { Remove(circuit); continue; }
            double ceiling = overMonthlyLimit ? 16_000
                : 125_000 * (limits.BurstMegabytes > 0 && circuit.Bytes > limits.BurstMegabytes * 1e6 ? limits.SustainedMbps : limits.CircuitMbps);
            foreach (var side in new[] { circuit.Caller, circuit.Callee })
            {
                long offered = side.Outgoing.AcceptedBytes;
                // Un cuarto más de lo que pidió, para que pueda crecer, y un mínimo para que arrancar no cueste.
                double wanted = Math.Max(16_000, (offered - side.Offered) / seconds * 1.25);
                side.Offered = offered;
                if (limits.TotalMbps <= 0) side.Pacer.Rate = ceiling;
                else active.Add((side, ceiling > 0 ? Math.Min(ceiling, wanted) : wanted));
            }
        }
        if (active.Count == 0) return;
        double[] shares = Share([.. active.Select(item => item.Wanted)], limits.TotalMbps * 125_000);
        for (int i = 0; i < shares.Length; i++) active[i].Side.Pacer.Rate = shares[i];
    }

    /// <summary>Reparto equitativo: quien pide poco lo recibe entero y el resto se divide a partes iguales entre los demás.</summary>
    internal static double[] Share(double[] wanted, double total)
    {
        double[] result = new double[wanted.Length];
        int left = wanted.Length;
        foreach (int i in Enumerable.Range(0, wanted.Length).OrderBy(i => wanted[i]))
        {
            result[i] = Math.Max(2_000, Math.Min(wanted[i], total / left--));
            total = Math.Max(0, total - result[i]);
        }
        return result;
    }

    private void Remove(Circuit circuit)
    {
        if (!_circuits.TryRemove(circuit, out _)) return;
        foreach (var side in new[] { circuit.Caller, circuit.Callee })
        {
            _tickets.TryRemove(Convert.ToHexString(side.Ticket), out _);
            _perAddress.Release(side.Address);
        }
        statistics.CircuitClosed(circuit.Dropped);
    }

    internal void EndAll() { foreach (var circuit in _circuits.Keys) { circuit.End(); Remove(circuit); } }
}
