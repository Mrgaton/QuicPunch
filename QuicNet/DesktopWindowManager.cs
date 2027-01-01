using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Photino.NET;
using QuicNet.Video;
using QuicNet.Watch.Services;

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

/// <param name="Front">Trae la ventana al frente y, si se indica, abre una página.</param>
/// <param name="Load">Carga otra dirección completa, como la de un núcleo que se ha reiniciado.</param>
internal sealed record DesktopWindow(Action<string?> Front, Action<string> Load, Action Close, IWatchFilePicker Videos,
    Func<Task<string?>>? Ffmpeg, IRemoteSessionClipboard? Clipboard);

/// <param name="Closed">Con el motivo si no pudo abrirse.</param>
internal sealed record DesktopWindowOptions(string Url, string Data, CancellationToken Lifetime, Action<DesktopWindow> Created, Action<Exception?> Closed)
{
    internal bool Temporary { get; init; }
    /// <summary>Carga la página sin que se vea, para comprobar que una versión nueva abre.</summary>
    internal bool Hidden { get; init; }
    internal Action<bool>? Background { get; init; }
}

public static partial class DesktopWindowManager
{
    private const string WindowsIconResource = "QuicNet.Assets.quicnet.ico";

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
    /// <summary>Lets the window of another process of QuicNet come to the front on behalf of this one.</summary>
    internal static void AllowForeground() => AllowSetForegroundWindow(-1);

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

    /// <summary>A window process tells the engine; a temporary session has both in one.</summary>
    internal static Action<string> Log = WebUiServer.LogEvent;

    /// <summary>
    /// Opens the only window of this process. Closing it ends the process: what keeps QuicNet running is the engine, which is
    /// another one, except in a temporary session.
    /// </summary>
    internal static void Show(DesktopWindowOptions options)
    {
        var closed = options.Closed;
        var thread = new Thread(() =>
        {
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    UseBundledPhotino();
                    LinuxVideoHost.PreferX11();
                    if (GtkInitCheck(0, 0) == 0) throw new InvalidOperationException("GTK no pudo abrir la sesión gráfica.");
                    EndWithoutWebKitDestructors();
                }
                var window = new PhotinoWindow()
                    .SetTitle(options.Temporary ? "QuicNet · Sesión temporal" : "QuicNet")
                    // La interfaz tiene sus propios menús (context-menu.js); el del navegador solo sale con Mayús + clic derecho.
                    .SetContextMenuEnabled(true)
                    .SetUseOsDefaultSize(false);
                WebEngineIsolation.Apply(window);
                if (options.Temporary) window.SetTemporaryFilesPath(Path.Combine(options.Data, "webview"));
                // WebView2 no comparte carpeta entre procesos con otros argumentos o permisos: la ventana se queda en negro.
                // La compilación de desarrollo usa la suya para convivir con la aplicación instalada.
                else if (OperatingSystem.IsWindows() && DesktopIntegration.IsDevelopmentBuild)
                    window.SetTemporaryFilesPath(Path.Combine(options.Data, "webview-dev"));
                if (OperatingSystem.IsWindows())
                    window.SetZoom(115);

                string statePath = Path.Combine(options.Data, "window_state.json");
                Directory.CreateDirectory(options.Data);
                if (PrepareWindowIcon(options.Data) is { } iconPath)
                    window.SetIconFile(iconPath);

                WindowStateConfig state = LoadWindowState(statePath);
                window.SetSize(state.Width >= 700 ? state.Width : 1320, state.Height >= 500 ? state.Height : 860);
                if (state.Left >= 0 && state.Top >= 0) window.SetLocation(new System.Drawing.Point(state.Left, state.Top));
                else window.Center();
                if (state.IsMaximized && !options.Hidden) window.SetMaximized(true);
                if (options.Hidden) window.SetMinimized(true);
                window.WindowMinimized += (_, _) => options.Background?.Invoke(true);
                window.WindowRestored += (_, _) => options.Background?.Invoke(false);
                window.WindowMaximized += (_, _) => options.Background?.Invoke(false);

                bool navigationReady = false;
                string? pendingRoute = null;
                void NavigateToNotice()
                {
                    if (!navigationReady || pendingRoute == null) return;
                    window.SendWebMessage("quicnet:navigate:" + pendingRoute);
                    pendingRoute = null;
                }
                nint gtkWindow = 0;
                void Front(string? route) => window.Invoke(() =>
                {
                    if (options.Lifetime.IsCancellationRequested) return;
                    options.Background?.Invoke(false);
                    if (OperatingSystem.IsWindows()) BringToFront(window.WindowHandle);
                    else
                    {
                        window.SetMinimized(false);
                        ShowGtkWindow(gtkWindow);
                    }
                    if (route == null) return;
                    pendingRoute = route;
                    NavigateToNotice();
                });

                LinuxVideoHost? linuxVideo = null;
                WindowsVideoHost? windowsVideo = null;
                window.RegisterWindowCreatedHandler((_, _) =>
                {
                    IRemoteSessionClipboard? clipboard = null;
                    if (OperatingSystem.IsLinux())
                    {
                        gtkWindow = FindGtkWindow(window.Title);
                        if (options.Hidden) HideGtkWindow(window, gtkWindow);
                        if (LinuxVideoHost.FindForWindow(window.Title) is { } host)
                        {
                            linuxVideo = host;
                            NativeVideoRuntime.Instance.Attach(host);
                            clipboard = new DesktopSessionClipboard(window, 0);
                        }
                    }
                    else if (OperatingSystem.IsWindows())
                    {
                        if (options.Hidden && state.IsMaximized) RestoreMaximizedLater(window.WindowHandle);
                        windowsVideo = new WindowsVideoHost(window);
                        NativeVideoRuntime.Instance.Attach(windowsVideo);
                        clipboard = new DesktopSessionClipboard(window, window.WindowHandle);
                        // La abre el núcleo, que no está delante: sin pedirlo quedaría detrás de las demás.
                        if (!options.Hidden) BringToFront(window.WindowHandle);
                    }
                    options.Created(new(Front, url => window.Invoke(() => { navigationReady = false; window.Load(url); }),
                        () => window.Invoke(window.Close), new PhotinoWatchFilePicker(window),
                        OperatingSystem.IsLinux() ? () => PickFfmpegAsync(window) : null, clipboard));
                });
                // Execution state belongs to the calling thread. Set and clear it
                // on the Photino UI thread, including when minimizing.
                bool videoFullscreen = false, displayRequired = false;
                var videoAwake = new QuicNet.Linux.DesktopInhibitor("Vídeo a pantalla completa");
                void UpdateDisplayRequest(bool visible)
                {
                    _ = videoAwake.Hold(visible && videoFullscreen);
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
                window.WindowMinimized += (_, _) => UpdateDisplayRequest(false);
                window.WindowRestored += (_, _) => UpdateDisplayRequest(true);
                window.WindowMaximized += (_, _) => UpdateDisplayRequest(true);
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
                window.Load(options.Url);
                window.WindowClosing += (_, _) =>
                {
                    if (videoFullscreen || window.FullScreen) SetVideoFullscreen(false);
                    // Minimizada u oculta no tiene una posición ni un tamaño que recordar.
                    if (!options.Temporary && !window.Minimized) SaveWindowState(statePath, window);
                    windowsVideo?.Close();
                    return false;
                };
                window.WaitForClose();
                NativeVideoRuntime.Instance.DetachAsync().Wait(TimeSpan.FromSeconds(2));
                linuxVideo?.Dispose();
                closed(null);
            }
            catch (Exception ex) { closed(ex); }
        });

        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Name = "QuicNet window";
        thread.Start();
    }

    private static async Task<string?> PickFfmpegAsync(PhotinoWindow window)
    {
        string[] paths = await window.ShowOpenFileAsync("Elegir el ejecutable FFmpeg",
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false, []).ConfigureAwait(false);
        return paths.FirstOrDefault();
    }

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
            Log("[WebUI] Could not prepare the QuicNet window icon: " + ex.Message);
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
