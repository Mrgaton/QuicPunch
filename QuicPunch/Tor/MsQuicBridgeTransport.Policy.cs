using System.Runtime.InteropServices;
using QuicPunch.Helpers;

namespace QuicPunch;

internal sealed partial class MsQuicBridgeTransport
{
    internal QuicPolicy InitialPolicy { get; private init; } = new();
    internal IReadOnlyList<QuicSettingResult> LastSettings { get; private set; } = [];

    internal bool MoveClient(System.Net.IPAddress address, long generation)
    {
        lock (_nativeGate)
        {
            if (_context==0 || generation<=0 || Authorization is not { IsServer:false, Scope:1, MigrationAllowed:true } ||
                !ReadSettings(out var settings) || settings.MigrationEnabled==0 ||
                RemoteEndPoint is not System.Net.IPEndPoint remote || remote.AddressFamily!=address.AddressFamily ||
                System.Net.IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6Multicast ||
                address.Equals(System.Net.IPAddress.Any) || address.Equals(System.Net.IPAddress.IPv6Any)) return false;
            byte[] bytes=address.GetAddressBytes();
            return MsQuicBridgeNative.Migrate(_context,(ulong)generation,bytes,(uint)bytes.Length)==1 &&
                LocalEndPoint is System.Net.IPEndPoint ep && ep.Address.Equals(address) && ep.Port>0;
        }
    }

    private bool ReadSettings(out NativePolicy value)
    {
        value = default;
        return _context != 0 && MsQuicBridgeNative.ReadPolicy(_context,1,out value,(uint)Marshal.SizeOf<NativePolicy>())!=0 &&
            value.Version==2 && value.Present==0xffff;
    }

    private Dictionary<string,ulong> Snapshot()
    {
        var fields = ReadSettings(out var settings)
            ? settings.Values().ToDictionary(v=>v.Field,v=>v.Value) : new Dictionary<string,ulong>();
        if (TryGetNative<uint>(MsQuicTuner.QuicParamConnStreamSchedulingScheme,out var scheme))
            fields[nameof(QuicPolicy.Scheduling)] = scheme;
        if (TryGetNative<byte>(MsQuicTuner.QuicParamConnSendDscp,out var dscp))
            fields[nameof(QuicPolicy.Dscp)] = dscp;
        return fields;
    }

    internal IReadOnlyList<QuicSettingResult> ApplyPolicy(QuicPolicy policy)
    {
        lock (_nativeGate)
        {
            var requested = policy.Native.Values().ToDictionary(v=>v.Field,v=>v.Value);
            requested[nameof(policy.Scheduling)] = (uint)policy.Scheduling;
            if (policy.Dscp is byte priority) requested[nameof(policy.Dscp)] = priority;
            bool valid = policy.Valid && !(policy.MigrationEnabled && _device?.Scope==2);
            var prior = Snapshot();
            var attempted = new HashSet<string>();
            void Change(Func<bool> apply, params string[] fields)
            {
                if (!valid || fields.Any(k=>!prior.ContainsKey(k)) || fields.All(k=>prior[k]==requested[k])) return;
                attempted.UnionWith(fields);
                _ = apply();
            }
            Change(()=>Tune(0,policy.KeepAliveIntervalMs),nameof(policy.KeepAliveIntervalMs));
            Change(()=>Tune(1,policy.ConnFlowControlWindow,policy.StreamRecvWindowDefault),
                nameof(policy.ConnFlowControlWindow),nameof(policy.StreamRecvWindowDefault));
            if (prior.GetValueOrDefault(nameof(policy.MinimumMtu))==policy.MinimumMtu &&
                prior.GetValueOrDefault(nameof(policy.MaximumMtu))==policy.MaximumMtu)
                Change(()=>Tune(2,policy.MinimumMtu,policy.MaximumMtu,policy.MtuDiscoverySearchCompleteTimeoutUs,
                    policy.MtuDiscoveryMissingProbeCount),nameof(policy.MtuDiscoverySearchCompleteTimeoutUs),
                    nameof(policy.MtuDiscoveryMissingProbeCount));
            Change(()=>TrySetNative(MsQuicTuner.QuicParamConnStreamSchedulingScheme,(uint)policy.Scheduling),nameof(policy.Scheduling));
            if (policy.Dscp is byte dscp) Change(()=>TrySetNative(MsQuicTuner.QuicParamConnSendDscp,dscp),nameof(policy.Dscp));
            var final = attempted.Count==0 ? prior : Snapshot();
            return LastSettings = requested.Select(field =>
            {
                ulong? actual = final.TryGetValue(field.Key,out ulong v) ? v : null;
                var outcome = !valid ? SettingOutcome.Invalid :
                    actual==null ? SettingOutcome.Unverifiable :
                    actual==field.Value ? (prior.GetValueOrDefault(field.Key)==field.Value
                        ? SettingOutcome.AlreadyMatches : SettingOutcome.Applied) :
                    attempted.Contains(field.Key) ? SettingOutcome.NativeError : SettingOutcome.ReconnectRequired;
                return new QuicSettingResult(field.Key,field.Value,actual,outcome);
            }).ToArray();
        }
    }
}
