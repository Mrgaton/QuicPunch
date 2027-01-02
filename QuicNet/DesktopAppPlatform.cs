using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using QuicNet.Notifications;

namespace QuicNet;

internal sealed partial class DesktopAppPlatform : IAppPlatform, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size; public uint Tick; }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInput input);
    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();
    public TimeSpan? GetUserIdleTime() => DesktopUpdateIdle.GetIdleTime();
    internal static TimeSpan? GetWindowsIdleTime()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        if (!GetLastInputInfo(ref input)) return null;
        // The input timestamp uses the Win32 clock, which includes suspend time on .NET 11 too.
        uint elapsed = unchecked(GetTickCount() - input.Tick);
        // GetLastInputInfo can report ticks out of order; a future tick is not weeks of inactivity.
        return elapsed <= int.MaxValue ? TimeSpan.FromMilliseconds(elapsed) : TimeSpan.Zero;
    }
    private readonly string _sounds;
    private readonly WindowsNotificationIcon? _icon;
    private readonly TaskCompletionSource<Action<string?>> _windowOpener = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _ringtonePlaying;
    public bool SupportsFirewallDiagnostics => OperatingSystem.IsWindows();
    public Task<QuicNet.Networking.HostFirewallProfile[]> ReadFirewallStatusAsync(CancellationToken token) =>
        WindowsFirewallDiagnostics.ReadAsync(token);
    public Task<QuicNet.Networking.HostFirewallProfile[]> AllowInFirewallAsync(CancellationToken token) =>
        WindowsFirewallDiagnostics.AllowAsync(token);
    public bool StartupSupported => !DesktopIntegration.IsDevelopmentBuild && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux());
    public string? ElevatedStartupHelp => ElevatedStartup.Help;
    public string Description => DesktopIntegration.IsDevelopmentBuild
        ? "El inicio automático no está disponible en compilaciones de desarrollo."
        : OperatingSystem.IsWindows()
        ? "Inicio al iniciar sesión. Con segundo plano activo, cerrar la ventana libera su memoria y QuicNet sigue en la bandeja. Haz clic derecho en su icono para ver mensajes, llamadas y No molestar."
        : "Inicio al iniciar sesión. Con segundo plano activo, cerrar la ventana libera su memoria y QuicNet sigue en la bandeja, si tu escritorio tiene una. El sonido de los avisos usa paplay o aplay.";
    public DesktopAppPlatform(string directory, CancellationTokenSource lifetime)
    {
        _sounds = Path.Combine(directory, "notification-sounds");
        if (OperatingSystem.IsWindows())
            _icon = new(directory, route => _ = OpenWindowAsync(route, lifetime.Token), () => lifetime.Cancel());
        else if (OperatingSystem.IsLinux()) StartLinuxDesktop(directory, lifetime);
    }
    /// <summary>A window that outlives the interface, for system calls that need an owner.</summary>
    internal nint TrayWindow => _icon?.WindowHandle ?? 0;
    /// <summary>Until this is called the tray menu only opens and closes the application.</summary>
    internal void SetTrayMenu(Func<TrayItem[]> menu, Func<bool> torColors)
    {
        SetLinuxTrayMenu(menu);
        if (_icon == null) return;
        _icon.TorColors = _torColors = torColors;
        _icon.Menu = menu;
    }
    internal void SetWindowOpener(Action<string?> open) => _windowOpener.TrySetResult(open);
    internal void Open(string? route) => _ = OpenWindowAsync(route, CancellationToken.None);

    private async Task OpenWindowAsync(string? route, CancellationToken ct)
    {
        try
        {
            var open = await _windowOpener.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (!ct.IsCancellationRequested) open(route);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { WebUi.WebUiServer.LogEvent("[NOTIFICATIONS] No se pudo abrir la ventana de QuicNet: " + ex.Message); }
    }
    internal static string StartupCommand()
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("No se encuentra el ejecutable.");
        if (OperatingSystem.IsWindows()) executable = ElevatedStartup.NormalWindowsExecutable(executable);
        if (OperatingSystem.IsLinux()) executable = WindowsAutoUpdate.EscapeDesktopExecutable(executable);
        return "\"" + executable + "\" --startup";
    }
    public void SetStartWithSystem(bool enabled) => ApplyStartWithSystem(enabled);

    public async Task ChangeStartupAsync(bool enabled, bool elevated, bool wasElevated)
    {
        if (!StartupSupported) throw new InvalidDataException("Inicio automático no disponible.");
        if (elevated != wasElevated) await ElevatedStartup.RegisterAsync(elevated);
        try { SynchronizeStartup(enabled, elevated); }
        catch
        {
            if (elevated != wasElevated) await ElevatedStartup.RegisterAsync(wasElevated);
            throw;
        }
    }

    // Login synchronization never requests authorization or creates a privileged task.
    // Windows uses exactly one logon trigger. Linux uses XDG to pass the desktop session to systemd.
    internal static void SynchronizeStartup(bool enabled, bool elevated) =>
        ApplyStartWithSystem(enabled && !(OperatingSystem.IsWindows() && elevated));

    internal static void ApplyStartWithSystem(bool enabled)
    {
        // Development apphosts are tied to their build directory and cannot self-update.
        // Do not replace a user's installed release in the login configuration.
        if (DesktopIntegration.IsDevelopmentBuild) return;
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (enabled) key.SetValue("QuicNet", StartupCommand()); else key.DeleteValue("QuicNet", false);
        }
        else if (OperatingSystem.IsLinux())
        {
            string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            string path = Path.Combine(config, "autostart", "quicnet.desktop");
            if (!enabled) { if (File.Exists(path)) File.Delete(path); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "[Desktop Entry]\nType=Application\nName=QuicNet\nExec=" + StartupCommand() + "\nTerminal=false\n");
        }
        else throw new PlatformNotSupportedException();
    }
    private static async Task<bool> RunAsync(string command, IEnumerable<string> arguments, CancellationToken ct)
    {
        try
        {
            var start = new ProcessStartInfo(command) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try { await Task.WhenAll(process.StandardError.ReadToEndAsync(deadline.Token), process.StandardOutput.ReadToEndAsync(deadline.Token), process.WaitForExitAsync(deadline.Token)); }
            catch { try { process.Kill(); } catch { } throw; }
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
    public async Task NotifyAsync(AppNotice notice, bool desktop, CancellationToken ct)
    {
        if (desktop && notice.Popup && !(notice.Call == "incoming" && await ShowCallAsync(notice, ct)))
        {
            if (_icon != null) _icon.Notify(notice.Title, notice.Message, notice.Url, notice.Tag, notice.Picture);
            else if (OperatingSystem.IsLinux() && !await ShowLinuxNoticeAsync(notice))
                if (!await RunAsync("notify-send", ["--app-name=QuicNet", "--hint=boolean:suppress-sound:true", "--expire-time=8000", "--", notice.Title, System.Security.SecurityElement.Escape(notice.Message) ?? ""], ct))
                    WebUi.WebUiServer.LogEvent("[NOTIFICATIONS] Este escritorio no muestra avisos: no hay un servicio de notificaciones ni notify-send.");
        }
        if (!notice.Sound || Volatile.Read(ref _ringtonePlaying) != 0) return;
        Directory.CreateDirectory(_sounds);
        string audio = Path.Combine(_sounds, $"v4-{notice.Category}-{notice.Tone}-{notice.Volume}.wav");
        if (!File.Exists(audio)) await File.WriteAllBytesAsync(audio, NotificationAudio.Wave(notice.Tone, notice.Volume, notice.Category), ct);
        if (OperatingSystem.IsWindows() && !PlaySound(audio, 0, 0x00020003))
            throw new IOException("Windows no pudo reproducir el aviso.");
        if (OperatingSystem.IsLinux() && !await RunAsync("paplay", [audio], ct) && !await RunAsync("aplay", ["-q", audio], ct))
            throw new IOException("No se pudo reproducir el aviso.");
    }
    public async Task PlayRingtoneAsync(int volume, CancellationToken ct)
    {
        await PlayCallSoundAsync($"ring-v4-{volume}.wav", () => NotificationAudio.Ringtone(volume), NotificationAudio.RingtoneDurationMs, ct);
    }
    public Task PlayOutgoingCallToneAsync(CancellationToken ct) => PlayCallSoundAsync("outgoing-v4.wav",
        NotificationAudio.OutgoingCallTone, NotificationAudio.OutgoingCallToneDurationMs, ct);

    private async Task PlayCallSoundAsync(string filename, Func<byte[]> wave, int durationMs, CancellationToken ct)
    {
        Directory.CreateDirectory(_sounds);
        string audio = Path.Combine(_sounds, filename);
        if (!File.Exists(audio)) await File.WriteAllBytesAsync(audio, wave(), CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref _ringtonePlaying, 1);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // ASYNC | FILENAME | NODEFAULT: never block the notification queue.
                PlaySound(audio, 0, 0x00020003);
                try { await Task.Delay(durationMs, ct); }
                finally { PlaySound(null, 0, 0); }
            }
            else if (OperatingSystem.IsLinux() && !await RunAsync("paplay", [audio], ct))
                await RunAsync("aplay", ["-q", audio], ct);
        }
        finally { Interlocked.Exchange(ref _ringtonePlaying, 0); }
    }
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern bool PlaySound(string? sound, nint module, uint flags);
    public void Dispose() { CloseCalls(); _icon?.Dispose(); StopLinuxDesktop(); }
}

/// <summary>A native tray icon and message loop, without a Windows-only UI framework.</summary>
internal sealed partial class WindowsNotificationIcon : IDisposable
{
    private const uint Callback = 0x8001;
    private const nuint RetryTimer = 1;
    private const uint ImageIcon = 1, LoadFromFile = 0x0010;
    private readonly Action<string?> _open;
    private readonly Action _exit;
    private readonly WndProc _procedure;
    private nint _window, _picture;
    private string? _target, _tag;
    private IconData _data;
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _ready = new();
    private readonly Thread _thread;
    private uint _taskbarCreated;
    internal bool IsReady { get; private set; }
    internal nint WindowHandle => _window;
    public WindowsNotificationIcon(string appDataPath, Action<string?> open, Action exit)
    {
        _open = open; _exit = exit; _procedure = Handle; _menuCreated = MenuCreated; _menuProcedure = HandleMenuWindow;
        _thread = new Thread(() => Run(appDataPath)) { IsBackground = true, Name = "QuicNet notifications" }; _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(3));
    }
    private void Run(string appDataPath)
    {
        nint icon = 0;
        try
        {
            if (DesktopWindowManager.PrepareWindowIcon(appDataPath) is { } iconPath)
                icon = LoadImage(0, iconPath, ImageIcon, 16, 16, LoadFromFile);
            var cls = new WindowClass { Size = (uint)Marshal.SizeOf<WindowClass>(), Procedure = Marshal.GetFunctionPointerForDelegate(_procedure), Name = "QuicNet.Notifications", Instance = GetModuleHandle(null) };
            RegisterClassEx(ref cls);
            // The taskbar announces itself when it appears, also after Explorer restarts.
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            _window = CreateWindowEx(0, cls.Name, "QuicNet", 0, 0, 0, 0, 0, 0, 0, cls.Instance, 0);
            lock (_gate)
            {
                _data = new() { Size = (uint)Marshal.SizeOf<IconData>(), Window = _window, Id = 1, Flags = 7, Callback = Callback, Icon = icon != 0 ? icon : LoadIcon(0, 32512), Tip = "QuicNet · doble clic para abrir · clic derecho para más opciones", Info = "", Title = "" };
            }
            // An elevated process must explicitly accept this message from Explorer.
            if (_window != 0) ChangeWindowMessageFilterEx(_window, _taskbarCreated, 1, 0);
            AddIcon();
            _ready.Set();
            while (GetMessage(out var message, 0, 0, 0) > 0) { TranslateMessage(ref message); DispatchMessage(ref message); }
        }
        catch (Exception ex) { WebUi.WebUiServer.LogEvent("[NOTIFICATIONS] Icono de Windows: " + ex.Message); }
        finally
        {
            lock (_gate)
            {
                if (_window != 0) ShellNotify(2, ref _data);
                _window = 0;
                IsReady = false;
            }
            if (icon != 0) DestroyIcon(icon);
            if (_picture != 0) DestroyIcon(_picture);
            _ready.Set();
        }
    }
    private nint Handle(nint window, uint message, nuint wparam, nint lparam)
    {
        if (message == Callback)
        {
            try
            {
                if ((uint)lparam == 0x0203) _open(null);
                if ((uint)lparam == 0x0405) _open(Volatile.Read(ref _target)); // NIN_BALLOONUSERCLICK
                if ((uint)lparam == 0x0205) ShowMenu(window);
            }
            catch (Exception ex) { WebUi.WebUiServer.LogEvent("[TRAY] " + ex.Message); }
        }
        try { if (HandleMenuDrawing(message, lparam)) return 1; }
        catch (Exception ex) { QuicPunch.QuicPunchLog.Recovered("Tray menu not drawn", ex); }
        // At logon the taskbar may not be ready yet: without the icon there are no notifications to click.
        if ((message == _taskbarCreated && _taskbarCreated != 0) || (message == 0x0113 && wparam == RetryTimer)) AddIcon();
        if (message == 0x0010) { DestroyWindow(window); return 0; }
        if (message == 0x0002) { PostQuitMessage(0); return 0; }
        return DefWindowProc(window, message, wparam, lparam);
    }
    private void AddIcon()
    {
        lock (_gate)
        {
            if (_window == 0) return;
            _data.Flags = 7;
            // NIM_MODIFY first: a slow taskbar can report failure for an icon it did add.
            IsReady = ShellNotify(1, ref _data) || ShellNotify(0, ref _data);
            if (IsReady) KillTimer(_window, RetryTimer);
            else SetTimer(_window, RetryTimer, 3000, 0);
        }
    }
    /// <param name="picture">PNG shown next to the text. Windows takes it as it is, at any size.</param>
    public void Notify(string title, string message, string target, string? tag = null, string? picture = null)
    {
        nint photo = LoadPicture(picture);
        lock (_gate)
        {
            if (_window == 0) { if (photo != 0) DestroyIcon(photo); return; }
            Volatile.Write(ref _target, target);
            _tag = tag;
            _data.Flags = 0x10; _data.Info = message[..Math.Min(255, message.Length)];
            _data.Title = title[..Math.Min(63, title.Length)];
            // No OS sound. The photo of the contact at its large size, or the information symbol.
            _data.InfoFlags = photo != 0 ? 0x34u : 0x11u; _data.BalloonIcon = photo;
            ShellNotify(1, ref _data);
            // The previous photo may have been on screen until now.
            if (_picture != 0) DestroyIcon(_picture);
            _picture = photo;
        }
    }
    internal static nint LoadPicture(string? path)
    {
        if (path == null) return 0;
        try
        {
            byte[] png = File.ReadAllBytes(path);
            return CreateIconFromResourceEx(png, (uint)png.Length, true, 0x00030000, 0, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
    /// <summary>Takes away the balloon about something that is over, unless another one has replaced it.</summary>
    internal void Withdraw(string tag)
    {
        lock (_gate)
        {
            if (_window == 0 || _tag != tag) return;
            _tag = null;
            _data.Flags = 0x10; _data.Info = _data.Title = "";
            ShellNotify(1, ref _data);
        }
    }
    public void Dispose() { if (_window != 0) PostMessage(_window, 0x0010, 0, 0); }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WndProc(nint window, uint message, nuint wparam, nint lparam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass { public uint Size, Style; public nint Procedure; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Background; public string? Menu; public string Name; public nint SmallIcon; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nuint Wparam; public nint Lparam; public uint Time; public Point Point; public uint Private; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct IconData { public uint Size; public nint Window; public uint Id, Flags, Callback; public nint Icon; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip; public uint State, StateMask; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info; public uint Timeout; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title; public uint InfoFlags; public Guid Guid; public nint BalloonIcon; }
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(nint window, uint message, uint action, nint status);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint window, nuint id, uint milliseconds, nint callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint window, nuint id);
    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)] private static extern bool ShellNotify(uint action, ref IconData data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WindowClass cls);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint window, uint msg, nuint w, nint l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "LoadIconW", ExactSpelling = true)] private static extern nint LoadIcon(nint instance, nint name);
    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconFromResourceEx(byte[] data, uint size, [MarshalAs(UnmanagedType.Bool)] bool icon, uint version, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint msg, nuint w, nint l);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
}
