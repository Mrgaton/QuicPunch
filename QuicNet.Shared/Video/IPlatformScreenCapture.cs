namespace QuicNet.Video;

// Capture owns the system permission and resources; the call owns transport and consent per peer.
internal interface IPlatformScreenCapture
{
    NativeCamera[] Cameras() => [];
    ScreenEncoderCapability[] Encoders() => [];
    ScreenCaptureStatistics? Statistics => null;
    Task<NativeScreenProfile> StartAsync(ScreenEncoderOptions options, Func<byte[], Task> output, Action<string?> stopped,
        CancellationToken ct = default);
    async Task<NativeScreenProfile> StartAsync(ScreenEncoderOptions options, Func<byte[], Task> output, Action<string?> stopped,
        Func<Task> beforeStart, Action<NativeScreenProfile> profileChanged, PlatformScreenAudio? audio, CancellationToken ct)
    {
        await beforeStart().ConfigureAwait(false);
        return await StartAsync(options, output, stopped, ct).ConfigureAwait(false);
    }
    void Resume();
    void RequestKeyFrame() { }
    Task StopAsync();
}
internal sealed record NativeCamera(string id, string name);
internal sealed record PlatformScreenAudio(Func<byte[], Task> Send, Action<string> Failed);
