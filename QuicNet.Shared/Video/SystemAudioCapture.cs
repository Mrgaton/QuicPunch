// The sound of the computer without the call: what every system has to offer and which one is used here.
namespace QuicNet.Video;

internal interface ISystemAudioCapture : IAsyncDisposable
{
    event Action<Exception>? Failed;
}

internal static class SystemAudioCapture
{
    /// <summary>True where the sound of the call can be left out. On Linux it needs a previous <see cref="CheckAsync"/>.</summary>
    internal static bool IsSupported => WindowsSystemAudioCapture.IsSupported || LinuxSystemAudioCapture.IsSupported;

    internal static Task CheckAsync(bool refresh, CancellationToken token) =>
        OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid() ? LinuxSystemAudioCapture.CheckAsync(refresh, token) : Task.CompletedTask;

    /// <param name="output">Receives 20 ms of interleaved stereo PCM16 at 48 kHz each time.</param>
    internal static async Task<ISystemAudioCapture> StartAsync(Func<byte[], Task> output) =>
        OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()
            ? await LinuxSystemAudioCapture.StartAsync(output).ConfigureAwait(false)
            : await WindowsSystemAudioCapture.StartAsync(output).ConfigureAwait(false);
}
