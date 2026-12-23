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
    /// <summary>True when the system ended the last capture because the device was locked.</summary>
    bool StoppedByLock => false;
    /// <summary>Waits until the user is back in the unlocked app; false once <paramref name="wanted"/> is no longer true.</summary>
    Task<bool> WaitForReturnAsync(Func<bool> wanted) => Task.FromResult(false);
    Task StopAsync();
}
internal sealed record NativeCamera(string id, string name);
internal sealed record PlatformScreenAudio(Func<byte[], Task> Send, Action<string> Failed);
