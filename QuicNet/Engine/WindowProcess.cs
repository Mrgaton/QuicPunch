// El proceso de la ventana: pinta la interfaz y el vídeo y no sabe nada de la red ni de la identidad. Se conecta al núcleo por
// el canal local y, si el núcleo se reinicia, espera a que vuelva y carga la página otra vez.
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using QuicNet.Hosting;
using QuicNet.Video;

namespace QuicNet;

internal sealed partial class WindowProcess(string data, bool hidden)
{
    internal const string Command = "--window", HiddenOption = "--hidden";
    private static readonly TimeSpan EngineLimit = TimeSpan.FromSeconds(90);
    private readonly TaskCompletionSource<DesktopWindow> _window = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception?> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();
    private volatile WindowLink? _link;
    private bool _opened;
    private volatile bool _background = hidden;

    internal static async Task<int> RunAsync(string[] args)
    {
        string data = EngineOptions.Parse(args).Data ?? throw new ArgumentException("Falta la carpeta de datos.");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.IsTerminating) Diagnostics.CrashLog.Write(data, e.ExceptionObject); };
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
        X11RemoteInput.InitializeThreads();
        return await new WindowProcess(data, args.Contains(HiddenOption)).RunAsync().ConfigureAwait(false);
    }

    private async Task<int> RunAsync()
    {
        DesktopWindowManager.Log = text => _link?.Send(WindowMessages.Log, text);
        var video = NativeVideoRuntime.Instance;
        video.CapabilitiesChanged += found => _link?.Send(Capabilities(found));
        video.StateChanged += state => _link?.Send(new WindowMessage(WindowMessages.State, Data: JsonSerializer.SerializeToElement(state, NativeVideoJsonContext.Default.NativeVideoState)));
        video.KeyFrameNeeded += peer => _link?.Send(WindowMessages.KeyFrame, peer.ToString());

        long lost = Environment.TickCount64;
        while (!_closed.Task.IsCompleted)
        {
            Stream? stream = null;
            try { stream = await ControlChannel.ConnectWindowAsync(data, _lifetime.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException) { }
            if (stream == null)
            {
                if (Environment.TickCount64 - lost > EngineLimit.TotalMilliseconds)
                {
                    if (!_opened) return 1;
                    CloseWindow();
                }
                await Task.WhenAny(_closed.Task, Task.Delay(300)).ConfigureAwait(false);
                continue;
            }
            using (var link = new WindowLink(stream))
            {
                _link = link;
                if (_window.Task.IsCompleted) link.Send(Capabilities(video.Capabilities));
                link.Send(WindowMessages.Background, _background ? "1" : "0");
                await link.RunAsync(Received, video.Enqueue, _lifetime.Token).ConfigureAwait(false);
                _link = null;
            }
            lost = Environment.TickCount64;
        }
        return 0;
    }

    private static WindowMessage Capabilities(NativeVideoCapabilities found) =>
        new(WindowMessages.Capabilities, Data: JsonSerializer.SerializeToElement(found, NativeVideoJsonContext.Default.NativeVideoCapabilities));

    private void Show(string url) => DesktopWindowManager.Show(new(url, data, _lifetime.Token, window => _window.TrySetResult(window), Closed)
    {
        Hidden = _background,
        Background = background =>
        {
            _background = background;
            _link?.Send(WindowMessages.Background, background ? "1" : "0");
        }
    });

    private void Closed(Exception? error)
    {
        if (error == null) _link?.Send(WindowMessages.Closing);
        else
        {
            // Lo explica el núcleo, que sigue aquí para volver a intentarlo.
            DesktopWindowManager.Log("[WebUI] No se pudo abrir la ventana: " + DesktopWindowManager.DescribeFailure(error));
            _link?.Send(WindowMessages.Failed, DesktopWindowManager.FailureHint(error));
        }
        _closed.TrySetResult(error);
        _lifetime.Cancel();
    }

    private void CloseWindow()
    {
        if (_window.Task.IsCompletedSuccessfully) _window.Task.Result.Close();
        else Closed(null);
    }

    private void Received(WindowMessage message)
    {
        var video = NativeVideoRuntime.Instance;
        switch (message.Type)
        {
            case WindowMessages.Load when message.Text is { } url:
                if (!_opened) { _opened = true; Show(url); }
                else OnWindow(window => window.Load(url));
                break;
            case WindowMessages.Show: OnWindow(window => window.Front(message.Text)); break;
            case WindowMessages.Close: CloseWindow(); break;
            case WindowMessages.Foreground: Answer(message, () => { if (OperatingSystem.IsWindows() && int.TryParse(message.Text, out int engine)) _ = AllowSetForegroundWindow(engine); return Task.FromResult<string?>(null); }); break;
            case WindowMessages.PickVideo: Answer(message, async () => await (await _window.Task.ConfigureAwait(false)).Videos.PickVideoFileAsync().ConfigureAwait(false)); break;
            case WindowMessages.PickFfmpeg: Answer(message, async () => (await _window.Task.ConfigureAwait(false)).Ffmpeg is { } pick ? await pick().ConfigureAwait(false) : null); break;
            case WindowMessages.ReadClipboard:
                _ = _link?.AnswerAsync(message, async () => (null,
                    (await _window.Task.ConfigureAwait(false)).Clipboard is { } clipboard &&
                    await clipboard.ReadAsync(long.TryParse(message.Text, out long known) ? known : -1).ConfigureAwait(false) is { } read
                        ? JsonSerializer.SerializeToElement(new(read.Sequence, read.Text == null ? null : Encoding.UTF8.GetBytes(read.Text), read.Private, read.TooLarge),
                            WindowJsonContext.Default.WindowClipboard) : null));
                break;
            case WindowMessages.WriteClipboard:
                Answer(message, async () => (await _window.Task.ConfigureAwait(false)).Clipboard is { } clipboard
                    ? (await clipboard.WriteAsync(Encoding.UTF8.GetString(Convert.FromBase64String(message.Text ?? "")), () => true).ConfigureAwait(false))?.ToString() : null);
                break;
            case WindowMessages.Layout:
                Answer(message, async () =>
                {
                    var layout = EngineWindows.Read(message, NativeVideoJsonContext.Default.NativeVideoLayout) ?? throw new ArgumentException("Falta la posición del vídeo.");
                    await _window.Task.ConfigureAwait(false);
                    await video.LayoutAsync(layout).ConfigureAwait(false);
                    return null;
                });
                break;
            case WindowMessages.Stop when message.Text is { } peer: Answer(message, async () => { await video.StopAsync(peer).ConfigureAwait(false); return null; }); break;
            case WindowMessages.Detect:
                _ = _link?.AnswerAsync(message, async () =>
                {
                    await _window.Task.ConfigureAwait(false);
                    var found = message.Text == "1" ? await video.DetectAsync().ConfigureAwait(false) : await video.EnsureCapabilitiesAsync().ConfigureAwait(false);
                    return (null, JsonSerializer.SerializeToElement(found, NativeVideoJsonContext.Default.NativeVideoCapabilities));
                });
                break;
            case WindowMessages.Options when EngineWindows.Read(message, NativeVideoJsonContext.Default.NativePlaybackOptions) is { } options: video.Configure(options); break;
            case WindowMessages.StreamOptions when message.Text is { } target:
                video.ConfigureStream(target, EngineWindows.Read(message, NativeVideoJsonContext.Default.NativePlaybackOptions));
                break;
            case WindowMessages.Controlled: video.SetControlledPeer(Guid.TryParse(message.Text, out var controlled) ? controlled : null); break;
            case WindowMessages.Cursor when EngineWindows.Read(message, NativeVideoJsonContext.Default.NativeVideoCursor) is { } cursor: video.MoveCursor(cursor); break;
        }
    }

    private void OnWindow(Action<DesktopWindow> action) => _ = Task.Run(async () =>
    {
        try { action(await _window.Task.WaitAsync(_lifetime.Token).ConfigureAwait(false)); }
        catch (OperationCanceledException) { }
    });

    private void Answer(WindowMessage message, Func<Task<string?>> work) => _ = _link?.AnswerAsync(message, async () => (await work().ConfigureAwait(false), null));

    [LibraryImport("user32.dll")] private static partial int AllowSetForegroundWindow(int processId);
}
