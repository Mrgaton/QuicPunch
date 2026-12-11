using System.Text.Json.Serialization;
using QuicNet.Video;
using QuicNet.Protocols;

namespace QuicNet.Serialization;

internal sealed record NativeVideoPeerCapabilities(string peerId, string? name, NativeVideoCapabilities? capabilities,
    VideoPerformanceProfile[]? verifiedProfiles = null, ScreenReceptionStatus? reception = null);
internal sealed record NativeVideoSnapshot(NativeVideoCapabilities local, NativeVideoPeerCapabilities[] peers,
    NativeVideoState[] streams, ScreenCaptureStatistics? capture = null, ScreenTransportStatistics[]? transport = null,
    NativeScreenProfile? output = null);
[JsonSerializable(typeof(NativeVideoCapabilities))]
[JsonSerializable(typeof(ScreenReceptionSample))]
[JsonSerializable(typeof(ScreenReceptionStatus))]
[JsonSerializable(typeof(NativeVideoLayout))]
[JsonSerializable(typeof(NativeVideoState))]
[JsonSerializable(typeof(NativeVideoSnapshot))]
[JsonSerializable(typeof(NativeCamera[]))]
internal partial class SharedJsonContext { }
