using System.Text.Json.Serialization;
namespace QuicNet.Serialization;

[JsonSerializable(typeof(QuicNet.WebUi.Modules.AppBehaviorSettings))]
[JsonSerializable(typeof(QuicNet.WebUi.Modules.AppSettingsResponse))]
[JsonSerializable(typeof(QuicNet.WebUi.Modules.OnboardingState))]
[JsonSerializable(typeof(QuicNet.WebUi.Modules.OnboardingChoices))]
[JsonSerializable(typeof(QuicNet.Notifications.AppNotice))]
[JsonSerializable(typeof(QuicNet.Notifications.NotificationTestResult))]
[JsonSerializable(typeof(QuicNet.Notifications.NotificationPlatformStatus))]
[JsonSerializable(typeof(QuicNet.Notifications.LocalNetworkPermissionStatus))]
[JsonSerializable(typeof(QuicNet.Networking.HostFirewallProfile[]))]
[JsonSerializable(typeof(QuicNet.Presence.UserPresence))]
[JsonSerializable(typeof(QuicPunch.Multiplexer.QuicPeerMultiplexer.UserPresence), TypeInfoPropertyName = "PeerUserPresence")]
[JsonSerializable(typeof(QuicNet.Networking.PeerLocation))]
[JsonSerializable(typeof(QuicNet.Networking.GeolocationStatus))]
internal partial class SharedJsonContext : JsonSerializerContext { }
