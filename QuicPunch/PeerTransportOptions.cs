namespace QuicPunch;

/// <summary>Controls authenticated peer transport independently of application trust.</summary>
public sealed record PeerTransportOptions
{
    // Moves the live connection to the new address when the network changes. It only happens towards a server
    // with an open port; in any other case the session reconnects as before.
    public bool EnableActiveMigration { get; init; } = true;
    // Keeps two connections for a while. Not validated on real devices yet.
    public bool EnableParallelReplacement { get; init; }
    // Only gates the parallel replacement, which keeps two connections open. Moving the
    // existing one costs less data than the reconnection that would otherwise follow.
    public bool AllowMeteredMobility { get; init; }
    public int MaxParallelReplacements { get; init; } = 2;
    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public bool AutoConnectDiscoveredPeers { get; init; } = true;
    public int MaxConnectedPeers { get; init; } = 64;
    public int MaxConcurrentAttempts { get; init; } = 4;
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(8);
    internal Func<TimeSpan>? IdleHeartbeatInterval { get; init; }
    public TimeSpan SessionRecoveryWindow { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan SessionRetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan SessionMaxRetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    internal void Validate()
    {
        if (MaxParallelReplacements is < 1 or > 16 || DrainTimeout <= TimeSpan.Zero || DrainTimeout>TimeSpan.FromMinutes(5) || MaxConnectedPeers < 1 || MaxConcurrentAttempts < 1 ||
            AttemptTimeout <= TimeSpan.Zero || IdleTimeout <= TimeSpan.Zero ||
            InitialRetryDelay <= TimeSpan.Zero || MaxRetryDelay < InitialRetryDelay ||
            HeartbeatInterval <= TimeSpan.Zero || HeartbeatTimeout <= HeartbeatInterval ||
            SessionRecoveryWindow <= TimeSpan.Zero || SessionRetryDelay <= TimeSpan.Zero ||
            SessionMaxRetryDelay < SessionRetryDelay)
            throw new ArgumentOutOfRangeException(nameof(PeerTransportOptions));
    }
}
