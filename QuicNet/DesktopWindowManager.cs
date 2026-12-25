using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Photino.NET;
using QuicNet.Watch.Services;
using QuicNet.Watch.Web;

namespace QuicNet;

public sealed class PhotinoWatchFilePicker(PhotinoWindow window) : IWatchFilePicker
{
    public async Task<string?> PickVideoFileAsync()
    {
        string[] files = await window.ShowOpenFileAsync(
            "Elegir vídeo",
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            false,
            [("Vídeos", ["*.mp4", "*.m4v", "*.webm", "*.mov", "*.mkv", "*.ogv", "*.ogg"]), ("Todos", ["*.*"])]).ConfigureAwait(false);
        return files.FirstOrDefault();
    }
}

public static class DesktopWindowManager
{
    private const string WindowsIconResource = "QuicNet.Assets.quicnet.ico";

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(nint window);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement { public uint Length, Flags, ShowCommand; public int MinX, MinY, MaxX, MaxY, Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll", EntryPoint = "ShowWindow")] private static extern bool ShowNativeWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    /// <summary>Shows the window in front after a notification, the tray icon or a second launch.</summary>
    private static void BringToFront(nint window)
    {
        // SW_RESTORE keeps a maximized window maximized; SW_NORMAL would shrink it.
        if (IsIconic(window)) ShowNativeWindow(window, 9);
        if (SetForegroundWindow(window)) return;
        // Windows may deny the focus. Passing through topmost still leaves the window above the others.
        const uint keepPlace = 0x0001 | 0x0002 | 0x0010; // no size, no move, no activate
        SetWindowPos(window, -1, 0, 0, 0, 0, keepPlace);
        SetWindowPos(window, -2, 0, 0, 0, 0, keepPlace);
    }

    // A window that starts minimized has not been maximized yet: apply it on its first restore.
    private static void RestoreMaximizedLater(nint window)
    {
        var placement = new WindowPlacement { Length = (uint)Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(window, ref placement)) return;
        placement.Flags |= 0x0002; // WPF_RESTORETOMAXIMIZED
        placement.ShowCommand = 7; // stay minimized without taking the focus
        SetWindowPlacement(window, ref placement);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_init_check")]
    private static extern int GtkInitCheck(nint argc, nint argv);

    /// <summary>Opens the interface of this device. External addresses go through <see cref="OpenExternal"/> after the user's confirmation.</summary>
    internal static void OpenBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var local) || local.Scheme != Uri.UriSchemeHttp || !local.IsLoopback)
            throw new ArgumentException("La dirección no es de la interfaz local.", nameof(url));
        Console.WriteLine($"[WebUI] QuicNet en el navegador: {new Uri(url).GetLeftPart(UriPartial.Path)}");
        try { using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine("[WebUI] No se pudo abrir el navegador predeterminado: " + ex.Message);
        }
    }

    // Solo lo llama /api/external/open, que con Tor activado exige antes el aviso.
    internal static void OpenExternal(Uri address)
    {
        address = WebUi.OutsideTorGate.ParseExternal(address.AbsoluteUri);
        // Como administrador, el explorador lo abre con los permisos normales del usuario.
        var start = OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess
            ? new ProcessStartInfo("explorer.exe") { ArgumentList = { address.AbsoluteUri } }
            : new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true };
        try { using var opened = Process.Start(start); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new IOException("No se pudo abrir la aplicación predeterminada: " + ex.Message, ex);
        }
    }

    public static void ShowWindow(Func<string?, string> launchUrl, string nodeAppDataPath, CancellationTokenSource cts, WatchWebServer? watchWeb = null,
        Func<bool>? keepRunning = null, bool startMinimized = false, Action<Action<string?>>? registerOpen = null,
        Action<Func<Task<string?>>?>? setFfmpegPicker = null, bool temporary = false)
    {
        var thread = new Thread(() =>
        {
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    if (QuicPunch.Helpers.NativeAssetBundle.Prepare() is { } native)
                        NativeLibrary.Load(Path.Combine(native, "Photino.Native.so"));
                    LinuxVideoHost.PreferX11();
                    if (GtkInitCheck(0, 0) == 0) throw new InvalidOperationException("GTK no pudo abrir la sesión gráfica.");
                }
                var window = new PhotinoWindow()
                    .SetTitle(temporary ? "QuicNet · Sesión temporal" : "QuicNet")
                    // La interfaz tiene sus propios menús (context-menu.js); el del navegador solo sale con Mayús + clic derecho.
                    .SetContextMenuEnabled(true)
                    .SetUseOsDefaultSize(false);
                WebEngineIsolation.Apply(window);
                if (temporary) window.SetTemporaryFilesPath(Path.Combine(nodeAppDataPath, "webview"));
                if (OperatingSystem.IsWindows())
                    window.SetZoom(115);

                string statePath = Path.Combine(nodeAppDataPath, "window_state.json");
                Directory.CreateDirectory(nodeAppDataPath);
                if (PrepareWindowIcon(nodeAppDataPath) is { } iconPath)
                    window.SetIconFile(iconPath);

                WindowStateConfig state = LoadWindowState(statePath);
                window.SetSize(state.Width >= 700 ? state.Width : 1320, state.Height >= 500 ? state.Height : 860);
                if (state.Left >= 0 && state.Top >= 0) window.SetLocation(new System.Drawing.Point(state.Left, state.Top));
                else window.Center();
                if (state.IsMaximized && !startMinimized) window.SetMaximized(true);
                if (startMinimized) window.SetMinimized(true);

                bool navigationReady = false;
                string? pendingRoute = null;
                void NavigateToNotice()
                {
                    if (!navigationReady || pendingRoute == null) return;
                    window.SendWebMessage("quicnet:navigate:" + pendingRoute);
                    pendingRoute = null;
                }

                if (watchWeb != null)
                {
                    watchWeb.SetFilePicker(new PhotinoWatchFilePicker(window));
                }

                LinuxVideoHost? linuxVideo = null;
                window.RegisterWindowCreatedHandler((_, _) =>
                {
                    if (OperatingSystem.IsLinux())
                        setFfmpegPicker?.Invoke(async () =>
                        {
                            string[] paths = await window.ShowOpenFileAsync("Elegir el ejecutable FFmpeg",
                                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false, []).ConfigureAwait(false);
                            return paths.FirstOrDefault();
                        });
                    registerOpen?.Invoke(route => window.Invoke(() =>
                    {
                        if (cts.IsCancellationRequested) return;
                        if (OperatingSystem.IsWindows()) BringToFront(window.WindowHandle);
                        else window.SetMinimized(false);
                        if (route == null) return;
                        pendingRoute = route;
                        NavigateToNotice();
                    }));
                    if (OperatingSystem.IsWindows())
                    {
                        if (startMinimized && state.IsMaximized) RestoreMaximizedLater(window.WindowHandle);
                        QuicNet.Video.NativeVideoRuntime.Instance.Attach(new WindowsVideoHost(window));
                        if (VoiceCallHandler.Instance is { } voice) voice.RemoteSessionClipboard = new DesktopSessionClipboard(window, window.WindowHandle);
                    }
                    else if (OperatingSystem.IsLinux() && LinuxVideoHost.FindForWindow(window.Title) is { } host)
                    {
                        linuxVideo = host;
                        QuicNet.Video.NativeVideoRuntime.Instance.Attach(host);
                        if (VoiceCallHandler.Instance is { } voice) voice.RemoteSessionClipboard = new DesktopSessionClipboard(window, 0);
                    }
                });
                // Execution state belongs to the calling thread. Set and clear it
                // on the Photino UI thread, including when minimizing to the tray.
                bool videoFullscreen = false, displayRequired = false;
                void UpdateDisplayRequest(bool visible)
                {
                    if (!OperatingSystem.IsWindows()) return;
                    bool required = visible && videoFullscreen && window.FullScreen;
                    if (displayRequired == required) return;
                    const uint continuous = 0x80000000, display = 0x00000002;
                    if (SetThreadExecutionState(required ? continuous | display : continuous) != 0)
                        displayRequired = required;
                }
                void SetVideoFullscreen(bool enabled) => window.Invoke(() =>
                {
                    videoFullscreen = enabled;
                    window.FullScreen = enabled;
                    UpdateDisplayRequest(enabled && !window.Minimized);
                });
                if (OperatingSystem.IsWindows())
                {
                    window.WindowMinimized += (_, _) => UpdateDisplayRequest(false);
                    window.WindowRestored += (_, _) => UpdateDisplayRequest(true);
                    window.WindowMaximized += (_, _) => UpdateDisplayRequest(true);
                }
                window.RegisterWebMessageReceivedHandler((_, message) =>
                {
                    if (message == "quicnet:video-fullscreen:on") SetVideoFullscreen(true);
                    else if (message == "quicnet:video-fullscreen:off") SetVideoFullscreen(false);
                    else if (message == "quicnet:navigation:ready")
                    {
                        navigationReady = true;
                        NavigateToNotice();
                    }
                    else if (message == "quicnet:navigation:loading")
                    {
                        navigationReady = false;
                        if (videoFullscreen) SetVideoFullscreen(false);
                    }
                });
                window.Load(launchUrl(startMinimized ? "/?background=1" : null));

                window.WindowClosing += (_, _) =>
                {
                    if (videoFullscreen || window.FullScreen) SetVideoFullscreen(false);
                    if (temporary)
                    {
                        cts.Cancel();
                        return false;
                    }
                    SaveWindowState(statePath, window);
                    if (!cts.IsCancellationRequested && keepRunning?.Invoke() == true)
                    {
                        window.SetMinimized(true);
                        return true;
                    }
                    setFfmpegPicker?.Invoke(null);
                    if (linuxVideo != null)
                    {
                        QuicNet.Video.NativeVideoRuntime.Instance.DetachAsync().GetAwaiter().GetResult();
                        linuxVideo.Dispose();
                    }
                    if (VoiceCallHandler.Instance is { } voice) voice.RemoteSessionClipboard = null;
                    try { cts.Cancel(); } catch { }
                    ScheduleExit();
                    return false;
                };
                window.WaitForClose();
                try { cts.Cancel(); } catch { }
                if (!temporary) ScheduleExit();
            }
            catch (Exception ex)
            {
                setFfmpegPicker?.Invoke(null);
                if (temporary)
                {
                    Console.Error.WriteLine("[WebUI] No se pudo abrir la ventana temporal: " + ex.Message);
                    Environment.ExitCode = 1;
                    cts.Cancel();
                    return;
                }
                WebUi.WebUiServer.LogEvent($"[WebUI] Ventana nativa no disponible. Se usará el navegador. {ex.Message}");
                registerOpen?.Invoke(route => OpenBrowser(launchUrl(route)));
                if (!startMinimized) OpenBrowser(launchUrl(null));
            }
        });

        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
    }

    private static void ScheduleExit() => _ = Task.Run(async () =>
    {
        await Task.Delay(1000).ConfigureAwait(false);
        Environment.Exit(0);
    });

    internal static string? PrepareWindowIcon(string nodeAppDataPath)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return null;

        bool windows = OperatingSystem.IsWindows();
        using Stream? asset = windows
            ? typeof(DesktopWindowManager).Assembly.GetManifestResourceStream(WindowsIconResource)
            : typeof(WebUiServer).Assembly.GetManifestResourceStream("QuicNet.wwwroot.quicnet-icon.png");
        if (asset == null) return null;

        try
        {
            using var buffer = new MemoryStream();
            asset.CopyTo(buffer);
            byte[] bytes = buffer.ToArray();
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            string extension = windows ? ".ico" : ".png";
            string path = Path.GetFullPath(Path.Combine(nodeAppDataPath, $"quicnet-{hash}{extension}"));
            if (File.Exists(path)) return path;

            string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporaryPath, bytes);
                File.Move(temporaryPath, path, overwrite: true);
            }
            finally { File.Delete(temporaryPath); }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WebUiServer.LogEvent("[WebUI] Could not prepare the QuicNet window icon: " + ex.Message);
            return null;
        }
    }

    private static WindowStateConfig LoadWindowState(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), QuicNet.Serialization.NativeUiJsonContext.Default.WindowStateConfig) ?? new WindowStateConfig() : new WindowStateConfig(); }
        catch { return new WindowStateConfig(); }
    }

    private static void SaveWindowState(string path, PhotinoWindow window)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new WindowStateConfig
            {
                Width = window.Width,
                Height = window.Height,
                Left = window.Left,
                Top = window.Top,
                IsMaximized = window.Maximized
            }, new QuicNet.Serialization.NativeUiJsonContext(new JsonSerializerOptions { WriteIndented = true }).WindowStateConfig));
        }
        catch { }
    }
}

public sealed class WindowStateConfig
{
    public int Width { get; set; } = 1320;
    public int Height { get; set; } = 860;
    public int Left { get; set; } = -1;
    public int Top { get; set; } = -1;
    public bool IsMaximized { get; set; }
}
