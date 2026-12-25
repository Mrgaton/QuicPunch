// Qué ha salido, por dónde y cuánto. Los destinos solo se guardan en memoria.
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace QuicNet.Routing;

public enum FlowState { Open, Closed, Blocked, Failed }

/// <summary>One connection or UDP destination of a routed application.</summary>
public sealed class RouteFlow
{
    internal long up, down;

    public required string Profile { get; init; }
    public required string Protocol { get; init; }
    public required string Destination { get; init; }
    public required string Tunnel { get; set; }
    public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;
    public FlowState State { get; internal set; }
    public string? Error { get; internal set; }
    public double ConnectMilliseconds { get; internal set; }
    public long BytesUp => Interlocked.Read(ref up);
    public long BytesDown => Interlocked.Read(ref down);
}

public sealed record RouteTotals(string Profile, string Tunnel, long Flows, long Blocked, long Failed, long BytesUp, long BytesDown,
    double AverageConnectMilliseconds);

public sealed class RouteMetrics
{
    private const int Kept = 500;
    private static readonly Meter Meter = new("QuicNet.Routing");
    private static readonly Counter<long> FlowCount = Meter.CreateCounter<long>("quicnet.routing.flows");
    private static readonly Histogram<double> ConnectTime = Meter.CreateHistogram<double>("quicnet.routing.connect", "ms");

    private readonly ConcurrentQueue<RouteFlow> recent = new();
    private readonly ConcurrentDictionary<(string Profile, string Tunnel), Sum> sums = new();

    private sealed class Sum
    {
        public long Flows, Blocked, Failed, Up, Down, Connected;
        public double ConnectTime;
    }

    /// <summary>The latest flows, oldest first.</summary>
    public IReadOnlyList<RouteFlow> Recent => [.. recent];

    public IReadOnlyList<RouteTotals> Totals
    {
        get
        {
            var open = recent.Where(flow => flow.State == FlowState.Open).ToLookup(flow => (flow.Profile, flow.Tunnel));
            return [.. sums.Select(entry =>
            {
                lock (entry.Value)
                {
                    var sum = entry.Value;
                    // Lo de las conexiones abiertas aún no está sumado.
                    return new RouteTotals(entry.Key.Profile, entry.Key.Tunnel, sum.Flows, sum.Blocked, sum.Failed,
                        sum.Up + open[entry.Key].Sum(flow => flow.BytesUp), sum.Down + open[entry.Key].Sum(flow => flow.BytesDown),
                        sum.Connected == 0 ? 0 : sum.ConnectTime / sum.Connected);
                }
            })];
        }
    }

    internal void Add(RouteFlow flow)
    {
        recent.Enqueue(flow);
        while (recent.Count > Kept && recent.TryDequeue(out _)) { }
        FlowCount.Add(1, new KeyValuePair<string, object?>("tunnel", flow.Tunnel), new KeyValuePair<string, object?>("state", flow.State.ToString()));
        if (flow.State == FlowState.Open) ConnectTime.Record(flow.ConnectMilliseconds, new KeyValuePair<string, object?>("tunnel", flow.Tunnel));
        var sum = sums.GetOrAdd((flow.Profile, flow.Tunnel), _ => new Sum());
        lock (sum)
        {
            sum.Flows++;
            if (flow.State == FlowState.Blocked) sum.Blocked++;
            else if (flow.State == FlowState.Failed) sum.Failed++;
            else
            {
                sum.Connected++;
                sum.ConnectTime += flow.ConnectMilliseconds;
            }
        }
    }

    internal void Close(RouteFlow flow)
    {
        var sum = sums.GetOrAdd((flow.Profile, flow.Tunnel), _ => new Sum());
        lock (sum)
        {
            sum.Up += flow.BytesUp;
            sum.Down += flow.BytesDown;
            flow.State = FlowState.Closed;
        }
    }
}
