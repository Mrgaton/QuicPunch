using System.Runtime.InteropServices;

namespace QuicPunch.Helpers;

public enum SettingOutcome { Applied, AlreadyMatches, ReconnectRequired, Unsupported, Invalid, Unverifiable, NativeError }
public sealed record QuicSettingResult(string Field, ulong Requested, ulong? Effective, SettingOutcome Outcome)
{
    public bool Satisfied => Outcome is SettingOutcome.Applied or SettingOutcome.AlreadyMatches;
}

// Immutable snapshot. Only public, readable MsQuic settings cross the bridge.
// Scheduling and DSCP are handle parameters. Priority belongs to each stream.
public sealed record QuicPolicy(
    ushort MinimumMtu = 1248, ushort MaximumMtu = 1500,
    uint ConnFlowControlWindow = 16777216, uint StreamRecvWindowDefault = 4194304,
    uint KeepAliveIntervalMs = 19000, byte MtuDiscoveryMissingProbeCount = 3,
    uint InitialWindowPackets = 10, bool PacingEnabled = true, bool EcnEnabled = true,
    bool HyStartEnabled = false, QuicCongestionAlgorithm CongestionControlAlgorithm = QuicCongestionAlgorithm.Bbr,
    bool MigrationEnabled = true, bool DatagramReceiveEnabled = true, bool SendBufferingEnabled = true,
    bool GreaseQuicBitEnabled = true, ulong MtuDiscoverySearchCompleteTimeoutUs = 600000000,
    QuicStreamSchedulingScheme Scheduling = QuicStreamSchedulingScheme.RoundRobin, byte? Dscp = null)
{
    internal bool Valid => MinimumMtu >= 1248 && MaximumMtu >= MinimumMtu && MaximumMtu <= 65527 &&
        ConnFlowControlWindow > 0 && StreamRecvWindowDefault >= 65536 &&
        System.Numerics.BitOperations.IsPow2(StreamRecvWindowDefault) && InitialWindowPackets > 0 &&
        MtuDiscoverySearchCompleteTimeoutUs > 0 && MtuDiscoveryMissingProbeCount > 0 &&
        Enum.IsDefined(CongestionControlAlgorithm) && Enum.IsDefined(Scheduling) && Dscp is null or <= 63 &&
        (!HyStartEnabled || CongestionControlAlgorithm == QuicCongestionAlgorithm.Cubic);

    internal NativePolicy Native => new()
    {
        Size = (uint)Marshal.SizeOf<NativePolicy>(), Version = 2, Present = 0xffff,
        MinimumMtu = MinimumMtu,
        MaximumMtu = MaximumMtu,
        ConnFlowControlWindow = ConnFlowControlWindow,
        StreamRecvWindowDefault = StreamRecvWindowDefault,
        KeepAliveIntervalMs = KeepAliveIntervalMs,
        MtuDiscoveryMissingProbeCount = MtuDiscoveryMissingProbeCount,
        InitialWindowPackets = InitialWindowPackets,
        PacingEnabled = PacingEnabled ? 1u : 0u,
        EcnEnabled = EcnEnabled ? 1u : 0u,
        HyStartEnabled = HyStartEnabled ? 1u : 0u,
        CongestionControlAlgorithm = (uint)CongestionControlAlgorithm,
        MigrationEnabled = MigrationEnabled ? 1u : 0u,
        DatagramReceiveEnabled = DatagramReceiveEnabled ? 1u : 0u,
        SendBufferingEnabled = SendBufferingEnabled ? 1u : 0u,
        GreaseQuicBitEnabled = GreaseQuicBitEnabled ? 1u : 0u,
        MtuDiscoverySearchCompleteTimeoutUs = MtuDiscoverySearchCompleteTimeoutUs,
    };
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativePolicy
{
    internal uint Size, Version;
    internal ulong Present;
    internal uint MinimumMtu,
        MaximumMtu,
        ConnFlowControlWindow,
        StreamRecvWindowDefault,
        KeepAliveIntervalMs,
        MtuDiscoveryMissingProbeCount,
        InitialWindowPackets,
        PacingEnabled,
        EcnEnabled,
        HyStartEnabled,
        CongestionControlAlgorithm,
        MigrationEnabled,
        DatagramReceiveEnabled,
        SendBufferingEnabled,
        GreaseQuicBitEnabled;
    internal uint Reserved;
    internal ulong MtuDiscoverySearchCompleteTimeoutUs;

    internal readonly IEnumerable<(string Field, ulong Value)> Values() =>
    [
        (nameof(MinimumMtu), MinimumMtu),
        (nameof(MaximumMtu), MaximumMtu),
        (nameof(ConnFlowControlWindow), ConnFlowControlWindow),
        (nameof(StreamRecvWindowDefault), StreamRecvWindowDefault),
        (nameof(KeepAliveIntervalMs), KeepAliveIntervalMs),
        (nameof(MtuDiscoveryMissingProbeCount), MtuDiscoveryMissingProbeCount),
        (nameof(InitialWindowPackets), InitialWindowPackets),
        (nameof(PacingEnabled), PacingEnabled),
        (nameof(EcnEnabled), EcnEnabled),
        (nameof(HyStartEnabled), HyStartEnabled),
        (nameof(CongestionControlAlgorithm), CongestionControlAlgorithm),
        (nameof(MigrationEnabled), MigrationEnabled),
        (nameof(DatagramReceiveEnabled), DatagramReceiveEnabled),
        (nameof(SendBufferingEnabled), SendBufferingEnabled),
        (nameof(GreaseQuicBitEnabled), GreaseQuicBitEnabled),
        (nameof(MtuDiscoverySearchCompleteTimeoutUs), MtuDiscoverySearchCompleteTimeoutUs),
    ];
}
