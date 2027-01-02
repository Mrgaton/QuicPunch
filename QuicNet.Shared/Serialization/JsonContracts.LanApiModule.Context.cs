#nullable enable
using System.Text.Json.Serialization;
namespace QuicNet.Serialization;

[JsonSerializable(typeof(global::QuicNet.Serialization.LanApiModuleMessage2))]
[JsonSerializable(typeof(global::QuicNet.Vpn.VpnZone))]
[JsonSerializable(typeof(global::QuicNet.Vpn.StoredVpnZone[]))]
[JsonSerializable(typeof(global::QuicNet.Vpn.VpnZoneCommand))]
[JsonSerializable(typeof(global::QuicNet.Vpn.VpnZoneInvitation))]
[JsonSerializable(typeof(global::QuicNet.Vpn.VpnZoneInvitationPreview))]
[JsonSerializable(typeof(global::QuicNet.Vpn.VpnZoneWorkspaceView))]
[JsonSerializable(typeof(global::QuicNet.Vpn.VpnZoneCommandResult))]
[JsonSerializable(typeof(global::QuicNet.Vpn.VpnZoneSettings))]
[JsonSerializable(typeof(global::QuicNet.Vpn.VpnStatsView))]
[JsonSerializable(typeof(global::QuicNet.Vpn.VpnConfigText))]
[JsonSerializable(typeof(global::QuicNet.Vpn.VpnConfigPreview))]
[JsonSerializable(typeof(global::QuicNet.Vpn.StoredVpnUsage[]))]
[JsonSerializable(typeof(object))]
internal partial class SharedJsonContext : JsonSerializerContext { }
