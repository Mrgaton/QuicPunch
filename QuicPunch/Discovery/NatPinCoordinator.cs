using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using QuicPunch.Helpers;

namespace QuicPunch.Discovery
{
    public sealed class NatPinCoordinator : IDisposable
    {
        public const int DefaultBurstBatchSize = 40;
        public const int HistoryCapacity = 3; // Manual sample batches.
        public static readonly TimeSpan DefaultResponseCollectionDelay = TimeSpan.FromMilliseconds(700);
        internal static readonly TimeSpan SamplingInterval = TimeSpan.FromMilliseconds(750);
        internal static readonly TimeSpan ObservationLifetime = TimeSpan.FromSeconds(40);
        private static readonly TimeSpan IdleResponseGrace = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan CatalogRefreshInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan MaximumCatalogRefreshInterval = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan MaximumUnansweredInterval = TimeSpan.FromSeconds(30);
        private const int UnansweredProbesBeforeBackoff = 8;
        private static readonly TimeSpan AddressChangeBurstInterval = TimeSpan.FromSeconds(5);
        private const int KnownServerProbePeriod = 4;

        private readonly object _lock = new();
        internal TimeProvider Clock { get; set; }
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private readonly SemaphoreSlim _samplingWake = new(0, 1);
        private TimeSpan? _deviceIdleTime;
        private long _deviceIdleMeasuredAt;
        private IPEndPoint[] _allServers = [];
        private IPEndPoint[] _shuffledServers = [];
        private int _serverCursor;

        private readonly LinkedList<StunBurstSample> _burstHistory = new();
        private readonly record struct Observation(IPEndPoint Server, IPEndPoint Mapped, long Timestamp, long RequestSentAt);
        private readonly Queue<Observation> _burstObservations = new();
        private readonly Queue<Observation> _rollingObservations = new();
        private int _scheduledProbes;
        private long? _lastBurstStarted;
        private long? _lastAddressChangeBurstStarted;
        private IPEndPoint? _addressChangeServer;
        private long? _lastProbeStarted;
        private long? _lastCatalogRefresh;
        private TimeSpan _catalogRefreshPause = CatalogRefreshInterval;
        private int _unansweredProbes;
        private Task? _catalogRefreshTask;

        private UdpClient? _udp;
        private int _localPort;
        private volatile SimpleStunClient? _stunClient;
        private volatile NatMappingResult _currentMapping = new();
        private Task? _samplingLoopTask;
        private CancellationTokenSource? _loopCts;

        public int BurstBatchSize { get; set; } = DefaultBurstBatchSize;
        public TimeSpan ResponseCollectionDelay { get; set; } = DefaultResponseCollectionDelay;

        public IReadOnlyList<IPEndPoint> Servers
        {
            get
            {
                lock (_lock) return _allServers;
            }
        }

        public SimpleStunClient? StunClient => _stunClient;
        public NatMappingResult CurrentMapping => _currentMapping;

        public event EventHandler<NatMappingResult>? MappingChanged;
        public Func<bool, CancellationToken, Task<bool>>? OnStunRefreshRequested;
        internal Func<IPEndPoint, IPEndPoint>? TranslateTarget { get; set; }

        public NatPinCoordinator(IEnumerable<IPEndPoint>? initialServers = null)
            : this(initialServers, TimeProvider.System) { }

        internal NatPinCoordinator(IEnumerable<IPEndPoint>? initialServers, TimeProvider clock)
        {
            Clock = clock;
            if (initialServers != null)
                SetServerEndpoints(initialServers);
        }

        public void SetServerEndpoints(IEnumerable<IPEndPoint> endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            lock (_lock)
            {
                _allServers = endpoints.Distinct().ToArray();
                _shuffledServers = _allServers.ToArray();
                Random.Shared.Shuffle(_shuffledServers);
                _serverCursor = 0;

                if (_stunClient != null && _allServers.Length > 0)
                    _stunClient.UpdateServers(_allServers);
                else
                    RebuildStunClient();
            }
        }

        public void AddServerEndpoints(IEnumerable<IPEndPoint> endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            lock (_lock)
            {
                var existingSet = new HashSet<IPEndPoint>(_allServers);
                var toAdd = endpoints.Where(ep => existingSet.Add(ep)).ToArray();
                if (toAdd.Length == 0) return;

                _allServers = _allServers.Concat(toAdd).ToArray();

                var shuffledToAdd = toAdd.ToArray();
                Random.Shared.Shuffle(shuffledToAdd);
                _shuffledServers = _shuffledServers.Concat(shuffledToAdd).ToArray();

                if (_stunClient != null)
                {
                    _stunClient.AddServers(toAdd);
                }
                else
                {
                    RebuildStunClient();
                }
            }
        }

        public void SetUdpClient(UdpClient udp)
        {
            ArgumentNullException.ThrowIfNull(udp);
            lock (_lock)
            {
                if (ReferenceEquals(udp, _udp)) return;
                _udp = udp;
                _localPort = udp.Client.LocalEndPoint is IPEndPoint endpoint ? endpoint.Port : 0;
                ResetMapping();
            }
        }

        private void RebuildStunClient()
        {
            if (_stunClient != null)
                _stunClient.MappedAddressResolved -= OnStunMappedAddressResolved;

            _stunClient = _udp != null && _allServers.Length > 0
                ? new SimpleStunClient(_udp, _allServers) { TrackEndpointHits = false }
                : null;
            if (_stunClient != null)
            {
                _stunClient.MappedAddressResolved += OnStunMappedAddressResolved;
                WakeSampler();
            }
        }

        private void OnStunMappedAddressResolved(object? sender, StunResultEventArgs e)
        {
            if (e.ServerEndpoint is not IPEndPoint server) return;
            lock (_lock)
            {
                if (!ReferenceEquals(sender, _stunClient) || _loopCts?.IsCancellationRequested == true) return;
                _unansweredProbes = 0;

                if (!e.IsBurstSample && _addressChangeServer == null &&
                    (_lastAddressChangeBurstStarted is not long lastBurst || e.RequestSentAt > lastBurst) &&
                    HasPublicAddressChanged(server, e))
                {
                    _addressChangeServer = server;
                    WakeSampler();
                }

                var history = e.IsBurstSample ? _burstObservations : _rollingObservations;
                if (history.Count == DefaultBurstBatchSize)
                    history.Dequeue();
                history.Enqueue(new(server, e.MappedEndPoint, Clock.GetTimestamp(), e.RequestSentAt));

                // Publish the first useful answer immediately. Batch further
                // replies until the burst's collection window closes.
                if (!e.IsBurstSample || !CurrentMapping.HasMapping ||
                    BurstCollectionRemaining(Environment.TickCount64) <= 0)
                    PublishObservedMapping();
            }
        }

        private bool HasPublicAddressChanged(IPEndPoint server, StunResultEventArgs result)
        {
            PruneObservations();
            var address = result.MappedEndPoint.Address;
            Observation? previous = null;
            foreach (var observation in _burstObservations.Concat(_rollingObservations))
            {
                if (!observation.Server.Equals(server) || observation.Mapped.AddressFamily != address.AddressFamily)
                    continue;

                // A late response cannot supersede a newer measurement of this server.
                if (observation.RequestSentAt >= result.RequestSentAt)
                    return false;

                if (previous == null || previous.Value.RequestSentAt < observation.RequestSentAt)
                    previous = observation;
            }
            return previous is { } known && !known.Mapped.Address.Equals(address);
        }

        public bool TryProcessIncoming(ReadOnlySpan<byte> buffer, IPEndPoint remoteEndPoint)
        {
            var client = _stunClient;
            return client != null && client.TryProcessIncoming(buffer, remoteEndPoint);
        }

        public bool TryProcessIncoming(byte[] buffer, IPEndPoint remoteEndPoint) =>
            TryProcessIncoming(buffer.AsSpan(), remoteEndPoint);

        public IReadOnlyList<IPEndPoint> GetNextBurstBatch(int batchSize)
        {
            lock (_lock)
            {
                if (_shuffledServers.Length == 0 || batchSize <= 0)
                    return Array.Empty<IPEndPoint>();

                if (_shuffledServers.Length <= batchSize)
                    return _shuffledServers;

                var batch = new IPEndPoint[batchSize];
                for (int i = 0; i < batchSize; i++)
                {
                    batch[i] = _shuffledServers[(_serverCursor + i) % _shuffledServers.Length];
                }

                _serverCursor = (_serverCursor + batchSize) % _shuffledServers.Length;
                if (_serverCursor == 0)
                {
                    Random.Shared.Shuffle(_shuffledServers);
                }

                return batch;
            }
        }

        public void Start(UdpClient udp, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                StopLoop();
                SetUdpClient(udp);
                _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var token = _loopCts.Token;
                _samplingLoopTask = Task.Run(() => SamplingLoopAsync(token), token);
            }
        }

        private void StopLoop()
        {
            _loopCts?.Cancel();
            _loopCts?.Dispose();
            _loopCts = null;
            _samplingLoopTask = null;
        }

        public void Stop()
        {
            lock (_lock)
            {
                StopLoop();
                _udp = null;
                _localPort = 0;
                RebuildStunClient();
            }
        }

        public async Task StopAsync()
        {
            Task? worker;
            lock (_lock) { worker = _samplingLoopTask; Stop(); }
            if (worker != null)
            {
                try { await worker.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            await _sendGate.WaitAsync().ConfigureAwait(false);
            _sendGate.Release();
        }

        internal void SetDeviceIdleTime(TimeSpan? idleTime)
        {
            lock (_lock)
            {
                var previousInterval = GetCurrentSamplingInterval();
                _deviceIdleMeasuredAt = Clock.GetTimestamp();
                _deviceIdleTime = idleTime;
                if (GetCurrentSamplingInterval() != previousInterval) WakeSampler();
            }
        }

        internal static TimeSpan SamplingIntervalForIdleTime(TimeSpan? idleTime) => idleTime?.TotalSeconds switch
        {
            >= 600 => TimeSpan.FromSeconds(90),
            >= 300 => TimeSpan.FromSeconds(30),
            >= 180 => TimeSpan.FromSeconds(15),
            >= 60 => TimeSpan.FromSeconds(5),
            >= 0 => TimeSpan.FromSeconds(1.5),
            _ => SamplingInterval
        };

        private TimeSpan GetIdleSamplingInterval() => SamplingIntervalForIdleTime(
            _deviceIdleTime is { } idle ? idle + Clock.GetElapsedTime(_deviceIdleMeasuredAt) : null);

        // Sin respuestas (sin internet o con UDP bloqueado) las sondas se van espaciando.
        internal static TimeSpan SamplingIntervalForUnanswered(int probes) => probes < UnansweredProbesBeforeBackoff
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(Math.Min(MaximumUnansweredInterval.TotalSeconds,
                3 * Math.Pow(2, Math.Min(probes - UnansweredProbesBeforeBackoff, 10))));

        private TimeSpan GetCurrentSamplingInterval()
        {
            var idle = GetIdleSamplingInterval();
            var unanswered = SamplingIntervalForUnanswered(_unansweredProbes);
            return idle > unanswered ? idle : unanswered;
        }

        private void WakeSampler()
        {
            if (_samplingWake.CurrentCount == 0) _samplingWake.Release();
        }

        private async Task SamplingLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TimeSpan pause = SamplingInterval;
                try
                {
                    await SendProbesAsync(initialOnly: false, token).ConfigureAwait(false);
                    lock (_lock)
                    {
                        if (token.IsCancellationRequested) break;
                        PublishObservedMapping();
                        long now = Environment.TickCount64;
                        RefreshCatalogIfNeeded(now, GetIdleSamplingInterval(), token);
                        pause = GetSamplingPause(now, GetCurrentSamplingInterval());
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex) { QuicPunchLog.Error("[NAT PIN] STUN sampling failed", ex); }

                try { await _samplingWake.WaitAsync(pause, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            }
        }

        private TimeSpan GetSamplingPause(long now, TimeSpan interval)
        {
            var pause = interval.TotalMilliseconds;
            if (_stunClient != null && _lastProbeStarted is long last)
                pause -= now - last;
            double untilBurstCollection = BurstCollectionRemaining(now);
            if (untilBurstCollection > 0)
                pause = Math.Min(pause, untilBurstCollection);
            if (_stunClient != null && _addressChangeServer != null)
            {
                var untilBurst = _lastAddressChangeBurstStarted is long previous
                    ? AddressChangeBurstInterval.TotalMilliseconds - (now - previous) : 0;
                pause = Math.Min(pause, untilBurst);
            }

            long timestamp = Clock.GetTimestamp();
            var lifetime = GetObservationLifetime(interval);
            LimitToExpiry(_burstObservations);
            LimitToExpiry(_rollingObservations);
            return TimeSpan.FromMilliseconds(Math.Max(1, pause));

            void LimitToExpiry(Queue<Observation> history)
            {
                if (history.TryPeek(out var oldest))
                    pause = Math.Min(pause, (lifetime - Clock.GetElapsedTime(oldest.Timestamp, timestamp)).TotalMilliseconds);
            }
        }

        private double BurstCollectionRemaining(long now) => _lastBurstStarted is long started
            ? ResponseCollectionDelay.TotalMilliseconds - (now - started) : 0;

        // Explicit requests share the current path's burst. The periodic sampler
        // can send during collection and schedule a new burst on an address change.
        public async Task<NatMappingResult> ExecuteBurstAsync(CancellationToken token = default)
        {
            var (client, started) = await SendProbesAsync(initialOnly: true, token).ConfigureAwait(false);
            if (started is long start)
            {
                var remaining = ResponseCollectionDelay - TimeSpan.FromMilliseconds(Environment.TickCount64 - start);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, token).ConfigureAwait(false);
            }

            lock (_lock)
            {
                if (client != null && ReferenceEquals(client, _stunClient))
                    PublishObservedMapping();
                return CurrentMapping;
            }
        }

        private async Task<(SimpleStunClient? Client, long? BurstStarted)> SendProbesAsync(bool initialOnly, CancellationToken token)
        {
            await _sendGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                Task dispatch;
                SimpleStunClient? client;
                long? started;
                lock (_lock)
                {
                    token.ThrowIfCancellationRequested();
                    client = _stunClient;
                    started = _lastBurstStarted;
                    if (client == null || (initialOnly && started.HasValue))
                        return (client, started);

                    long now = Environment.TickCount64;
                    var changedServer = _addressChangeServer;
                    bool addressChange = changedServer != null && (_lastAddressChangeBurstStarted is not long previous ||
                        now - previous >= AddressChangeBurstInterval.TotalMilliseconds);
                    bool burst = !started.HasValue || addressChange;
                    var interval = GetCurrentSamplingInterval();
                    if (!burst && _lastProbeStarted is long last && now - last < interval.TotalMilliseconds)
                        return (client, started);

                    var targets = SelectTargets(burst, addressChange ? changedServer : null, GetIdleSamplingInterval());

                    if (targets.Count == 0) return (client, started);

                    if (burst) started = _lastBurstStarted = now;
                    if (addressChange)
                    {
                        _lastAddressChangeBurstStarted = now;
                        _addressChangeServer = null;
                    }
                    _lastProbeStarted = now;
                    if (!burst) _unansweredProbes++;
                    dispatch = client.SendRequest(token, targets, isBurstSample: burst);
                }

                await dispatch.ConfigureAwait(false);
                return (client, started);
            }
            finally { _sendGate.Release(); }
        }

        private IReadOnlyList<IPEndPoint> SelectTargets(bool burst, IPEndPoint? changedServer, TimeSpan interval)
        {
            IPEndPoint Translate(IPEndPoint endpoint) => TranslateTarget?.Invoke(endpoint) ?? endpoint;

            // Keep measuring a proven route even while exploring a large catalog.
            if (!burst && (++_scheduledProbes == KnownServerProbePeriod || interval >= TimeSpan.FromSeconds(30)))
            {
                _scheduledProbes = 0;
                PruneObservations();
                var known = _rollingObservations.LastOrDefault().Server ?? _burstObservations.LastOrDefault().Server;
                if (known != null && _allServers.Any(endpoint => known.Equals(Translate(endpoint))))
                    return [known];
            }

            int batchSize = burst ? Math.Clamp(BurstBatchSize, 1, DefaultBurstBatchSize) : 1;
            var targets = GetNextBurstBatch(batchSize).Select(Translate);
            if (changedServer != null && _allServers.Any(endpoint => changedServer.Equals(Translate(endpoint))))
                targets = targets.Prepend(changedServer);
            return targets.Distinct().Take(batchSize).ToArray();
        }

        private void RefreshCatalogIfNeeded(long now, TimeSpan interval, CancellationToken token)
        {
            if (CurrentMapping.HasMapping ||
                (_stunClient != null && interval >= TimeSpan.FromSeconds(5)) ||
                (_lastBurstStarted is long start && now - start < 5000) ||
                (_lastCatalogRefresh is long last && now - last < _catalogRefreshPause.TotalMilliseconds) ||
                _catalogRefreshTask is { IsCompleted: false } ||
                OnStunRefreshRequested is not { } refresh)
                return;

            // Cada refresco que sigue sin lograr respuesta espera el doble que el anterior.
            _catalogRefreshPause = _lastCatalogRefresh == null ? CatalogRefreshInterval
                : TimeSpan.FromTicks(Math.Min(_catalogRefreshPause.Ticks * 2, MaximumCatalogRefreshInterval.Ticks));
            _lastCatalogRefresh = now;
            bool force = _stunClient != null;
            _catalogRefreshTask = Task.Run(async () =>
            {
                try { await refresh(force, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) { QuicPunchLog.Info($"[NAT PIN] STUN catalog refresh failed: {ex.Message}"); }
            }, token);
        }

        private static TimeSpan GetObservationLifetime(TimeSpan interval) =>
            interval + IdleResponseGrace > ObservationLifetime ? interval + IdleResponseGrace : ObservationLifetime;

        private void PruneObservations()
        {
            long now = Clock.GetTimestamp();
            var lifetime = GetObservationLifetime(GetCurrentSamplingInterval());
            Prune(_burstObservations);
            Prune(_rollingObservations);

            void Prune(Queue<Observation> observations)
            {
                while (observations.TryPeek(out var oldest) && Clock.GetElapsedTime(oldest.Timestamp, now) >= lifetime)
                    observations.Dequeue();
            }
        }

        private NatMappingResult ComputeObservedMapping()
        {
            PruneObservations();
            var hits = new Dictionary<IPEndPoint, int>();
            foreach (var observation in _burstObservations.Concat(_rollingObservations))
                hits[observation.Mapped] = hits.GetValueOrDefault(observation.Mapped) + 1;
            return ComputeMapping(hits, _burstObservations.Count + _rollingObservations.Count);
        }

        private void PublishObservedMapping()
        {
            var mapping = ComputeObservedMapping();
            if (mapping.HistorySamplesCount == 0 && _burstHistory.Count > 0) return;
            if (mapping.HasMapping) _catalogRefreshPause = CatalogRefreshInterval;
            bool changed = HasMappingChanged(CurrentMapping, mapping);
            _currentMapping = mapping;
            if (changed) MappingChanged?.Invoke(this, mapping);
        }

        public NatMappingResult ComputeAggregatedMapping()
        {
            var aggregatedHits = new Dictionary<IPEndPoint, int>();
            int samplesCount;

            lock (_lock)
            {
                samplesCount = _burstHistory.Count;
                if (samplesCount == 0)
                    return ComputeObservedMapping();
                foreach (var sample in _burstHistory)
                {
                    foreach (var (endpoint, count) in sample.EndpointHits)
                    {
                        aggregatedHits[endpoint] = aggregatedHits.GetValueOrDefault(endpoint, 0) + count;
                    }
                }
            }

            return ComputeMapping(aggregatedHits, samplesCount);
        }

        private NatMappingResult ComputeMapping(Dictionary<IPEndPoint, int> aggregatedHits, int samplesCount)
        {
            if (aggregatedHits.Count == 0)
            {
                return new NatMappingResult
                {
                    HistorySamplesCount = samplesCount
                };
            }

            // Native IPv6 ports must not widen an IPv4 NAT's predicted port range.
            var portHits = aggregatedHits.Where(p => p.Key.Address.AddressFamily == AddressFamily.InterNetwork).ToDictionary();
            if (portHits.Count == 0) portHits = aggregatedHits;
            var connectionFlags = Utilities.GetConnectionFlags(portHits, _localPort);
            int mostUsedPort = Utilities.GetMostUsedPort(portHits);

            var ports = portHits.Keys.Select(static endpoint => endpoint.Port).ToList();
            int minObservedPort = ports.Count > 0 ? ports.Min() : mostUsedPort;
            int maxObservedPort = ports.Count > 0 ? ports.Max() : mostUsedPort;

            int minPort = minObservedPort == maxObservedPort || ports.All(p => p == mostUsedPort)
                ? mostUsedPort
                : Math.Clamp(minObservedPort, 1, 65535);

            int maxPort = minObservedPort == maxObservedPort || ports.All(p => p == mostUsedPort)
                ? mostUsedPort
                : Math.Clamp(maxObservedPort, 1, 65535);

            var addressHits = aggregatedHits
                .Where(static pair => pair.Key.Port is >= 1 and <= 65535)
                .Where(static pair => !SimpleStunClient.IsBogonOrLocalhost(pair.Key.Address))
                .GroupBy(static pair => pair.Key.Address)
                .Select(static group => new { Address = group.Key, Hits = group.Sum(pair => pair.Value) })
                .OrderByDescending(static entry => entry.Hits)
                .ThenBy(static entry => entry.Address.ToString(), StringComparer.Ordinal)
                .ToArray();

            var discoveredAddresses = addressHits
                .GroupBy(entry => entry.Address.AddressFamily)
                .SelectMany(group => group)
                .Take(32)
                .Select(entry => entry.Address)
                .OrderBy(static address => address.ToString(), StringComparer.Ordinal)
                .ToArray();
            connectionFlags.MultipleIps = discoveredAddresses.Length > 1;

            ushort[] portArray = connectionFlags.PortMode switch
            {
                PortMode.Single => [(ushort)mostUsedPort],
                PortMode.Multiple => ports.Distinct().Select(static port => (ushort)port).OrderBy(static port => port).ToArray(),
                PortMode.Range => [(ushort)minPort, (ushort)maxPort],
                _ => [(ushort)mostUsedPort]
            };

            return new NatMappingResult
            {
                DiscoveredAddresses = discoveredAddresses,
                PortArray = portArray,
                MostUsedPort = mostUsedPort,
                ConnectionFlags = connectionFlags,
                AggregatedHits = aggregatedHits,
                HistorySamplesCount = samplesCount
            };
        }

        public void ResetMapping()
        {
            lock (_lock)
            {
                RebuildStunClient();
                _burstHistory.Clear();
                _burstObservations.Clear();
                _rollingObservations.Clear();
                _lastBurstStarted = null;
                _lastAddressChangeBurstStarted = null;
                _addressChangeServer = null;
                _lastProbeStarted = null;
                _lastCatalogRefresh = null;
                _unansweredProbes = 0;
                _scheduledProbes = 0;
                WakeSampler();
                bool hadMapping = CurrentMapping.HasMapping;
                _currentMapping = new();
                if (hadMapping) MappingChanged?.Invoke(this, CurrentMapping);
            }
        }

        internal void InvalidateNetworkPath() => ResetMapping();

        public Task RefreshForNetworkChangeAsync(CancellationToken token = default)
        {
            InvalidateNetworkPath();
            return ExecuteBurstAsync(token);
        }

        public Dictionary<IPEndPoint, int> GetStunHitsSnapshot() => new(CurrentMapping.AggregatedHits);

        public void AddManualSample(IPEndPoint mappedEndpoint, int count = 1)
        {
            ArgumentNullException.ThrowIfNull(mappedEndpoint);
            var dict = new Dictionary<IPEndPoint, int> { [mappedEndpoint] = count };
            var sample = new StunBurstSample(dict, 16);

            lock (_lock)
            {
                if (_burstHistory.Count >= HistoryCapacity)
                    _burstHistory.RemoveFirst();

                _burstHistory.AddLast(sample);
                _currentMapping = ComputeAggregatedMapping();
            }
        }

        private static bool HasMappingChanged(NatMappingResult oldMap, NatMappingResult newMap)
        {
            if (oldMap.ConnectionFlags.RawValue != newMap.ConnectionFlags.RawValue) return true;
            if (oldMap.MostUsedPort != newMap.MostUsedPort) return true;
            if (!oldMap.PortArray.SequenceEqual(newMap.PortArray)) return true;
            if (oldMap.AggregatedHits.Count != newMap.AggregatedHits.Count ||
                oldMap.AggregatedHits.Keys.Any(endpoint => !newMap.AggregatedHits.ContainsKey(endpoint))) return true;

            if (oldMap.DiscoveredAddresses.Length != newMap.DiscoveredAddresses.Length) return true;
            for (int i = 0; i < oldMap.DiscoveredAddresses.Length; i++)
            {
                if (!oldMap.DiscoveredAddresses[i].Equals(newMap.DiscoveredAddresses[i]))
                    return true;
            }

            return false;
        }

        public void Dispose() => Stop();
    }

    public sealed class NatMappingResult
    {
        public IPAddress[] DiscoveredAddresses { get; init; } = Array.Empty<IPAddress>();
        public ushort[] PortArray { get; init; } = [];
        public int MostUsedPort { get; init; }
        public ConnectionFlags ConnectionFlags { get; init; } = new();
        public QuicPunch.NetworkType NetworkType => Utilities.GetNetworkType(ConnectionFlags);
        public IReadOnlyDictionary<IPEndPoint, int> AggregatedHits { get; init; } = new Dictionary<IPEndPoint, int>();
        public int HistorySamplesCount { get; init; }
        public bool HasMapping => DiscoveredAddresses.Length > 0 && MostUsedPort > 0;
    }

    public sealed class StunBurstSample
    {
        public long TimestampTicks { get; }
        public IReadOnlyDictionary<IPEndPoint, int> EndpointHits { get; }
        public int ServersContacted { get; }
        public int ResponsesReceived { get; }

        public StunBurstSample(IReadOnlyDictionary<IPEndPoint, int> hits, int serversContacted)
        {
            TimestampTicks = Environment.TickCount64;
            EndpointHits = new Dictionary<IPEndPoint, int>(hits);
            ServersContacted = serversContacted;
            ResponsesReceived = hits.Values.Sum();
        }
    }
}
