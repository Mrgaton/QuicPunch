using System.Globalization;

namespace QuicNet.Video;

/// <summary>Sizes the viewer can choose. Level 0 is the one the computer had; the percentages are sent for a single screen.</summary>
internal sealed record RemoteInputScaling(int level, int levels, int[]? percents = null);

/// <summary>Size of text and windows of the controlled computer. Disposing the input device puts it back.</summary>
internal interface IRemoteDisplayScale
{
    RemoteInputScaling? Read();
    bool Apply(int level, Func<bool> permitted);
}

/// <summary>Positions of a screen in <see cref="DisplayScaleGuard.Percents"/>.</summary>
internal readonly record struct DisplayScaleState(int Current, int Maximum);

internal interface IDisplayScales
{
    /// <summary>Identifiers that survive a restart, not the DISPLAY1 names, which Windows may hand out again.</summary>
    IReadOnlyList<string> Find(string source);
    DisplayScaleState? Read(string id);
    bool Set(string id, int step);
}

// Windows keeps a changed scale for good, so the previous one is written to disk before touching it. It goes back when the
// control ends or, if QuicNet died in between, the next time it starts.
internal sealed class DisplayScaleGuard(IDisplayScales displays, string directory)
{
    // The levels of the Settings app. Only a custom percentage needs signing out.
    internal static readonly int[] Percents = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];

    private sealed record Change(int Before, int[] Applied);

    private readonly object _gate = new();
    private readonly string _file = Path.Combine(directory, "restore.txt");
    private readonly Dictionary<string, Change> _changes = new(StringComparer.OrdinalIgnoreCase);
    private FileStream? _lock;
    private object? _user;
    private int _level;

    internal static DisplayScaleGuard Shared { get; } = new(new WindowsDisplayScales(),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuicNet", "display-scale"));

    internal RemoteInputScaling? Read(object user, string source)
    {
        lock (_gate) return Describe(user, Screens(source));
    }

    internal bool Apply(object user, string source, int level, Func<bool> permitted)
    {
        lock (_gate)
        {
            // Checked here, since a session that ends restores the scale after waiting for this lock.
            if (!permitted()) return false;
            var screens = Screens(source);
            if (Describe(user, screens) is not { } offered || level < 0 || level >= offered.levels || !Own()) return false;
            _user = user;
            _level = level;
            foreach (var screen in screens)
            {
                int step = Step(screen, level);
                if (step == screen.Before && !_changes.ContainsKey(screen.Id)) continue;
                var applied = _changes.TryGetValue(screen.Id, out var change) ? change.Applied : [];
                _changes[screen.Id] = new(screen.Before, applied.Contains(step) ? applied : [.. applied, step]);
            }
            Save();
            foreach (var screen in screens)
                if (Step(screen, level) is var step && step != screen.Current && !displays.Set(screen.Id, step))
                {
                    RestoreAll();
                    return false;
                }
            if (level == 0) RestoreAll();
            return true;
        }
    }

    /// <summary>Puts back what this user changed, or everything when there is none.</summary>
    internal void Restore(object? user = null)
    {
        lock (_gate)
            if (user == null || ReferenceEquals(user, _user)) RestoreAll();
    }

    /// <summary>Puts back what a previous run could not. Another QuicNet that is still open keeps its own changes.</summary>
    internal void Recover()
    {
        lock (_gate)
        {
            if (_lock != null || !File.Exists(_file) || !Own()) return;
            RestoreAll();
        }
    }

    private readonly record struct Screen(string Id, int Before, int Current, int Maximum);

    private List<Screen> Screens(string source)
    {
        var screens = new List<Screen>();
        foreach (string id in displays.Find(source))
            if (displays.Read(id) is { } state)
                // A scale we did not set was chosen by somebody on that computer: it is the one to go back to.
                screens.Add(new(id, _changes.TryGetValue(id, out var change) && change.Applied.Contains(state.Current)
                    ? change.Before : state.Current, state.Current, state.Maximum));
        return screens;
    }

    private static int Step(Screen screen, int level) => level <= 0 || screen.Maximum <= screen.Before ? screen.Before
        : level == 1 ? screen.Before + (screen.Maximum - screen.Before + 1) / 2 : screen.Maximum;

    private RemoteInputScaling? Describe(object user, List<Screen> screens)
    {
        int room = screens.Count == 0 ? 0 : screens.Max(screen => screen.Maximum - screen.Before);
        if (room < 1) return null;
        int levels = Math.Min(room, 2) + 1;
        return new(ReferenceEquals(user, _user) ? _level : 0, levels, screens.Count == 1
            ? [.. Enumerable.Range(0, levels).Select(level => Percents[Step(screens[0], level)])] : null);
    }

    private void RestoreAll()
    {
        _user = null;
        _level = 0;
        foreach (var (id, change) in _changes.ToArray())
        {
            // A disconnected screen keeps its scale in Windows, so its entry waits for the next chance.
            if (displays.Read(id) is not { } state) continue;
            if (!change.Applied.Contains(state.Current) || state.Current == change.Before ||
                displays.Set(id, Math.Min(change.Before, state.Maximum))) _changes.Remove(id);
        }
        if (_lock == null) return;
        if (_changes.Count > 0) { Save(); return; }
        File.Delete(_file);
        _lock.Dispose();
        _lock = null;
    }

    // One QuicNet at a time: two would take each other's scale for the original.
    private bool Own()
    {
        if (_lock != null) return true;
        try
        {
            Directory.CreateDirectory(directory);
            _lock = new FileStream(_file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        if (File.Exists(_file))
            foreach (string line in File.ReadAllLines(_file))
                if (line.Split('|', 3) is [var before, var applied, { Length: > 0 } id] && TryStep(before, out int original) &&
                    applied.Split(',').Select(value => TryStep(value, out int step) ? step : -1).ToArray() is var steps && !steps.Contains(-1))
                    _changes.TryAdd(id, new(original, steps));
        return true;
    }

    private static bool TryStep(string text, out int step) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out step) && step < Percents.Length;

    private void Save()
    {
        File.WriteAllLines(_file + ".tmp", _changes.Select(item =>
            FormattableString.Invariant($"{item.Value.Before}|{string.Join(',', item.Value.Applied)}|{item.Key}")));
        File.Move(_file + ".tmp", _file, true);
    }
}

/// <summary>The screens shared during one control session.</summary>
internal sealed class DisplayScaleSession(DisplayScaleGuard guard, string source) : IRemoteDisplayScale, IDisposable
{
    public RemoteInputScaling? Read() => guard.Read(this, source);
    public bool Apply(int level, Func<bool> permitted) => guard.Apply(this, source, level, permitted);

    // The session ends while holding locks that the change does not need.
    public void Dispose() => _ = Task.Run(() =>
    {
        try { guard.Restore(this); }
        catch (Exception ex) { QuicPunch.QuicPunchLog.Info("[SCREEN SCALE] " + ex.Message); }
    });
}
