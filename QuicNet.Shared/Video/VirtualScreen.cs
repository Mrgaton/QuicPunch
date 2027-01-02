using System.Diagnostics;
using System.Globalization;
using QuicPunch;

namespace QuicNet.Video;

/// <summary>Size of a screen made for the device that looks at it. It travels as the source "virtual:1080x2400".</summary>
internal readonly record struct ScreenShape(int Width, int Height)
{
    private const string Prefix = "virtual:";
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Prefix}{Width}x{Height}");
    internal static bool IsVirtual(string? source) => source?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    internal static bool TryParse(string? source, out ScreenShape shape)
    {
        shape = default;
        if (!IsVirtual(source) || source![Prefix.Length..].Split('x') is not [var width, var height] ||
            !int.TryParse(width, NumberStyles.None, CultureInfo.InvariantCulture, out int w) ||
            !int.TryParse(height, NumberStyles.None, CultureInfo.InvariantCulture, out int h) ||
            w is < 320 or > 7680 || h is < 320 or > 7680 || Math.Max(w, h) > Math.Min(w, h) * 3) return false;
        shape = new(w, h);
        return true;
    }

    /// <summary>
    /// What the driver offers: every phone and tablet has one of these shapes within one percent. Windows refuses a monitor
    /// with more than 100 sizes, and the encoder already reduces the picture, so there is one size for each shape.
    /// </summary>
    internal static readonly ScreenShape[] Catalogue = BuildCatalogue();

    private static ScreenShape[] BuildCatalogue()
    {
        const int side = 1080;
        // The first one is what Windows uses until somebody asks for a shape.
        var shapes = new List<ScreenShape> { new(1920, side) };
        for (int step = 0; step <= 44; step++)
        {
            int length = (int)Math.Round(side * Math.Pow(1.02, step) / 4) * 4; // Encoders and drivers like multiples of 4.
            shapes.Add(new(length, side));
            shapes.Add(new(side, length));
        }
        return [.. shapes.Distinct()];
    }

    /// <summary>The offered shape that leaves the thinnest bars and then the closest size.</summary>
    internal ScreenShape? Closest(IEnumerable<ScreenShape> offered)
    {
        double wanted = Math.Log((double)Width / Height), side = Math.Min(Width, Height);
        ScreenShape? best = null;
        double least = double.MaxValue;
        foreach (var shape in offered)
        {
            double cost = Math.Abs(Math.Log((double)shape.Width / shape.Height) - wanted) * 100 +
                Math.Abs(Math.Log(Math.Min(shape.Width, shape.Height) / side));
            if (cost < least) (best, least) = (shape, cost);
        }
        // Something this different is not the requested shape but another monitor mode.
        return best is { } found && Math.Abs(Math.Log((double)found.Width / found.Height) - wanted) < 0.1 ? found : null;
    }
}

internal interface IVirtualScreenDriver
{
    /// <summary>"ready", "missing" when it can be installed here, or null where it cannot work.</summary>
    string? Status { get; }
    /// <summary>Asks for the administrator permission that Windows needs. Only where the status can be "missing".</summary>
    Task<VirtualDeviceInstallResult> InstallAsync() => throw new NotSupportedException();
    /// <summary>What <see cref="Restore"/> needs to undo a change, also from another process.</summary>
    string Snapshot();
    /// <summary>Leaves the desktop on a single screen of that shape and returns its capture source.</summary>
    string Show(ScreenShape shape);
    void Restore(string snapshot);
}

/// <summary>
/// A desktop with the shape of the viewer's device. While it is shown the real monitors are off or adapted, so they have
/// to come back in every case: when the capture ends, and also if QuicNet dies, which a small second process watches.
/// </summary>
internal sealed class VirtualScreen(IVirtualScreenDriver driver, Func<ProcessStartInfo?>? guardCommand = null, Action? leaving = null)
{
    internal const string Command = "--virtual-screen", Guard = "guard";
    private readonly object _gate = new();
    private string? _snapshot, _source;
    private Process? _guard;
    private IReadOnlyList<CaptureDisplay> _displays = [];
    private int _installing, _retrying;

    internal static VirtualScreen Shared { get; set; } = new(
        OperatingSystem.IsWindows() ? new WindowsVirtualScreen() : new X11VirtualScreen(), GuardCommand,
        () => DisplayScaleGuard.Shared.Restore());

    /// <summary>The status of the driver, or "asking" while the person at this computer decides and Windows installs it.</summary>
    internal string? Status => Volatile.Read(ref _installing) != 0 ? "asking" : driver.Status;
    internal bool Shown => Volatile.Read(ref _snapshot) != null;

    /// <summary>The monitors of the computer, also while they are off.</summary>
    internal IReadOnlyList<CaptureDisplay> Displays()
    {
        lock (_gate) return _snapshot != null ? _displays : ScreenCaptureInventory.Displays();
    }

    /// <summary>The source to capture now for a virtual one. Any other is returned as it is.</summary>
    internal string Resolve(string source)
    {
        if (!ScreenShape.IsVirtual(source)) return source;
        lock (_gate) return _source ?? source;
    }

    internal string Show(ScreenShape shape)
    {
        lock (_gate)
        {
            if (Status != "ready") throw new InvalidOperationException("La pantalla virtual no está instalada en ese equipo.");
            if (_snapshot == null)
            {
                _displays = ScreenCaptureInventory.Displays();
                string snapshot = driver.Snapshot();
                _guard = StartGuard(snapshot);
                _snapshot = snapshot;
            }
            try { return _source = driver.Show(shape); }
            catch
            {
                HideOrRetry();
                throw;
            }
        }
    }

    internal void Hide()
    {
        lock (_gate) HideOrRetry();
    }

    // Windows refuses any change while it shows the lock screen or an administrator confirmation. Nobody may be left without
    // monitors for that, so it is tried until it works or until somebody asks for the virtual screen again.
    private void HideOrRetry()
    {
        for (int attempt = 0; ; attempt++)
        {
            try { HideCore(); return; }
            catch (Exception error)
            {
                Log(error.Message);
                if (attempt == 2) break;
                Thread.Sleep(200);
            }
        }
        if (Interlocked.Exchange(ref _retrying, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(RetryDelay).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_snapshot == null || _source != null) return;
                        try { HideCore(); return; }
                        catch (Exception) { }
                    }
                }
            }
            finally { Volatile.Write(ref _retrying, 0); }
        });
    }

    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    private void HideCore()
    {
        if (_snapshot is not { } snapshot) return;
        _source = null;
        // Windows only changes the scale of a screen that is on, and remembers it for the next time.
        try { leaving?.Invoke(); }
        catch (Exception error) { Log(error.Message); }
        // The guard stays if this fails, and tries again when QuicNet closes.
        driver.Restore(snapshot);
        _snapshot = null;
        // The next capture looks for its monitor right after this, and they take a moment to come back.
        for (int attempt = 0; attempt < 40 && ScreenCaptureInventory.Displays().Count < _displays.Count; attempt++) Thread.Sleep(50);
        try
        {
            _guard?.StandardInput.WriteLine("done");
            _guard?.StandardInput.Close();
        }
        catch (IOException) { }
        _guard?.Dispose();
        _guard = null;
    }

    /// <summary>
    /// Installs the driver if the person who sees this computer accepts, here or through the shared screen. False when there
    /// is already a question on the screen. The answer arrives as a new <see cref="Status"/>.
    /// </summary>
    internal bool RequestInstall(Func<Task<bool>> confirm)
    {
        if (driver.Status != "missing" || Interlocked.CompareExchange(ref _installing, 1, 0) != 0) return false;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await confirm().ConfigureAwait(false)) return;
                var result = await driver.InstallAsync().ConfigureAwait(false);
                Log(result.message);
            }
            catch (Exception error) { Log(error.Message); }
            finally { Volatile.Write(ref _installing, 0); }
        });
        return true;
    }

    private Process? StartGuard(string snapshot)
    {
        if (guardCommand?.Invoke() is not { } start) return null;
        start.UseShellExecute = false;
        start.CreateNoWindow = start.RedirectStandardInput = start.RedirectStandardOutput = true;
        var process = Process.Start(start) ?? throw new InvalidOperationException("No se pudo proteger el cambio de pantalla.");
        process.StandardInput.WriteLine(snapshot);
        process.StandardInput.Flush();
        // Nothing is touched until somebody is able to put it back.
        if (process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult() != "ready")
            throw new InvalidOperationException("No se pudo proteger el cambio de pantalla.");
        return process;
    }

    private static ProcessStartInfo? GuardCommand()
    {
        if (Environment.ProcessPath is not { } path) return null;
        var start = new ProcessStartInfo(path);
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, AppDomain.CurrentDomain.FriendlyName + ".dll"));
        start.ArgumentList.Add(Command);
        start.ArgumentList.Add(Guard);
        return start;
    }

    /// <summary>Second process: the pipe closes by itself when the first one ends, whatever the reason.</summary>
    internal static int RunGuard(IVirtualScreenDriver driver, TextReader input, TextWriter output)
    {
        if (input.ReadLine() is not { } snapshot) return 2;
        output.WriteLine("ready");
        output.Flush();
        if (input.ReadLine() == "done") return 0;
        for (int attempt = 0; attempt < 5; attempt++)
            try { driver.Restore(snapshot); return 0; }
            catch (Exception) { Thread.Sleep(1000); }
        return 1;
    }

    internal static int RunCommand(string[] arguments) => arguments switch
    {
        [Guard] => RunGuard(OperatingSystem.IsWindows() ? new WindowsVirtualScreen() : new X11VirtualScreen(),
            new StreamReader(Console.OpenStandardInput()), new StreamWriter(Console.OpenStandardOutput())),
        [WindowsVirtualScreenDriver.Install] when OperatingSystem.IsWindows() => WindowsVirtualScreenDriver.InstallElevated(),
        [WindowsVirtualScreenDriver.Remove] when OperatingSystem.IsWindows() => WindowsVirtualScreenDriver.RemoveElevated(),
        _ => 2
    };

    internal static void Log(string message) => QuicPunchLog.Info("[VIRTUAL SCREEN] " + message);
}
