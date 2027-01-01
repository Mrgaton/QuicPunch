// Quién puede abrir la interfaz y qué contesta el núcleo por el canal local.
using System.Diagnostics;
using QuicNet.Hosting;
using QuicNet.Protocols;
using QuicNet.Watch.Web;

namespace QuicNet;

internal sealed partial class EngineCore
{
    private EngineCommands? _commands;

    private async Task<ControlReply> ExecuteAsync(ControlRequest request, CancellationToken token)
    {
        string[] args = request.Args;
        await _ready.Task.WaitAsync(token).ConfigureAwait(false);
        switch (args[0])
        {
            case "ping": return new(Node.GetHealth().Responsive ? 0 : 1, "");
            case "session": return new(LostScreen(request) ? EngineGuard.Restart : 0, "");
            case "open": return Open(request);
            case "url" when args.Length == 1:
                return new(0, $"{_web.CreateLaunchUrl()}\n\nAbre QuicNet en un navegador de este equipo una sola vez, en los próximos dos minutos. " +
                    $"Desde otro, abre antes un túnel: ssh -L {new Uri(_web.Url).Port}:127.0.0.1:{new Uri(_web.Url).Port} ESTE-EQUIPO");
            case "stop" or "restart" when args.Length == 1:
                // systemd volvería a arrancar lo que se pare desde aquí.
                if (args[0] == "stop" && _options.Foreground && SystemService.Supervised) return new(1, "QuicNet lo mantiene encendido systemd. Para pararlo: sudo systemctl stop quicnet");
                _ = Task.Delay(200, CancellationToken.None).ContinueWith(_ => Stop(args[0] == "stop" ? 0 : EngineGuard.Restart), TaskScheduler.Default);
                return new(0, args[0] == "stop" ? "QuicNet se cierra." : "El núcleo se reinicia.");
            case "setup":
                // La descarga de Tor se permite antes de arrancar el nodo.
                break;
        }
        return await (_commands ??= new(this)).ExecuteAsync(args, token).ConfigureAwait(false);
    }

    public Task SetupAsync(HeadlessSetup choices)
    {
        Node.AllowTorDownload |= choices.DownloadTor;
        return (_web.Onboarding ?? throw new InvalidOperationException("La configuración no está disponible.")).CompleteAsync(choices);
    }

    /// <summary>Quien pregunta tiene una pantalla y la de este núcleo ya no existe: conviene arrancar otro en la sesión nueva.</summary>
    private bool LostScreen(ControlRequest request) => request.Session != null && !_options.Foreground && !DesktopSession.IsReachable();

    private ControlReply Open(ControlRequest request)
    {
        if (LostScreen(request)) return new(EngineGuard.Restart, "");
        bool browser = request.Args.Contains(EngineOptions.BrowserOption);
        // Cualquier web puede abrir un enlace qp://. Solo rellena el diálogo de invitación: nada se guarda sin que el usuario actúe ahí.
        string route = WebUiServer.InvitationRoute(request.Args.Length > 1 ? request.Args[^1] : null);
        if (browser) DesktopWindowManager.OpenBrowser(_web.CreateLaunchUrl(route));
        else if (!_screen && request.Session == null) return new(1, "Este equipo no tiene una pantalla donde abrir QuicNet. Usa «quicnet help» para manejarlo con órdenes, o «quicnet url» para abrirlo en un navegador.");
        else OpenInterface(route == "/" ? null : route, request.Session);
        return new(0, "");
    }

    private void OpenInterface(string? route, Dictionary<string, string>? session)
    {
        if (_options.Browser) DesktopWindowManager.OpenBrowser(_web.CreateLaunchUrl(route));
        else if (_windows != null)
        {
            // Quien ha recibido el clic es el núcleo, por ejemplo en la bandeja: deja que la ventana pase delante.
            if (OperatingSystem.IsWindows()) DesktopWindowManager.AllowForeground();
            _windows.Open(route, session);
        }
    }

    private void PrepareWindows(WebUiServer web, VoiceCallHandler voice, WatchWebServer? watch)
    {
        EngineWindows windows = null!;
        windows = _windows = new EngineWindows(web.CreateLaunchUrl, StartWindow, _lifetime.Token)
        {
            Changed = open =>
            {
                watch?.SetFilePicker(open ? windows : null);
                if (!OperatingSystem.IsLinux()) return;
                web.FfmpegExecutablePicker = open ? windows.PickFfmpegAsync : null;
                voice.RemoteSessionClipboard = open ? windows : null;
            },
            Closed = () =>
            {
                if (_preferences.Snapshot().RunInBackground) _platform?.TellStillRunning();
            },
            Failing = () => _platform?.TellWindowFailed(),
            Failed = hint => DesktopWindowManager.ExplainFailure(hint, () => windows.Open(null), () => DesktopWindowManager.OpenBrowser(web.CreateLaunchUrl()))
        };
        if (!OperatingSystem.IsWindows() || _platform == null) return;
        voice.RemoteSessionClipboard = new DesktopSessionClipboard(null, _platform.TrayWindow);
        ForegroundPrompt.Take = async () =>
        {
            await windows.GrantForegroundAsync().ConfigureAwait(false);
            DesktopWindowManager.SetForegroundWindow(_platform.TrayWindow);
        };
    }

    private Task<int> StartWindow(bool hidden, Dictionary<string, string>? session)
    {
        string[] args = [WindowProcess.Command, EngineOptions.DataOption, _data];
        var start = SelfProcess.StartInfo(hidden ? [.. args, WindowProcess.HiddenOption] : args);
        DesktopSession.Apply(start, session);
        return EndOf(Process.Start(start) ?? throw new IOException("No se pudo abrir la ventana."));

        static async Task<int> EndOf(Process window)
        {
            using (window)
            {
                await window.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                return window.ExitCode;
            }
        }
    }

    /// <summary>Una sesión temporal vive en un solo proceso y termina con su ventana.</summary>
    private void ShowTemporaryWindow(WebUiServer web, VoiceCallHandler voice) =>
        DesktopWindowManager.Show(new(web.CreateLaunchUrl(), _data, _lifetime.Token,
            window =>
            {
                voice.RemoteSessionClipboard = window.Clipboard;
                web.FfmpegExecutablePicker = window.Ffmpeg;
            },
            error =>
            {
                voice.RemoteSessionClipboard = null;
                if (error == null) Stop(0);
                else DesktopWindowManager.ExplainFailure(DesktopWindowManager.FailureHint(error), () => ShowTemporaryWindow(web, voice),
                    () => DesktopWindowManager.OpenBrowser(web.CreateLaunchUrl()));
            }) { Temporary = true });
}
