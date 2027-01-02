using QuicNet.Video;

namespace QuicPunchTests.Tests;

// The scale of the real screens is only read: changing it would resize the windows of whoever runs the tests.
internal static class DisplayScaleTests
{
    private sealed class Screens : IDisplayScales
    {
        public readonly Dictionary<string, DisplayScaleState> State = new() { ["main|1"] = new(2, 5), ["side"] = new(0, 3) };
        public readonly HashSet<string> Missing = [];
        public string? Reject;
        public IReadOnlyList<string> Find(string source) => source == "desktop" ? [.. State.Keys] : [source];
        public DisplayScaleState? Read(string id) => Missing.Contains(id) ? null : State[id];
        public bool Set(string id, int step)
        {
            if (Reject == id) return false;
            State[id] = State[id] with { Current = step };
            return true;
        }
        public string Now => string.Join(',', State.Values.Select(state => state.Current));
    }

    public static Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "qp-display-scale-" + Guid.NewGuid().ToString("N"));
        try
        {
            var screens = new Screens();
            string file = Path.Combine(directory, "restore.txt");
            DisplayScaleGuard New() => new(screens, directory);
            static bool Yes() => true;
            object first = new(), second = new();

            var guard = New();
            Check(guard.Read(first, "main|1") is { level: 0, levels: 3, percents: [150, 200, 225] }, "Levels of the main screen.");
            Check(guard.Read(first, "side")!.percents!.SequenceEqual([100, 150, 175]), "Levels of the other screen.");
            Check(guard.Read(first, "desktop") is { levels: 3, percents: null }, "Several screens have no common percentage.");
            Check(!Directory.Exists(directory), "Reading must not leave files.");

            Check(!guard.Apply(first, "side", 1, () => false) && !guard.Apply(first, "side", 3, Yes) && screens.Now == "2,0", "Refused changes.");
            Check(guard.Apply(first, "side", 1, Yes) && screens.Now == "2,2" && File.Exists(file), "Larger size.");
            Check(guard.Apply(first, "side", 2, Yes) && screens.Now == "2,3" && guard.Read(first, "side")!.level == 2, "Largest size.");
            Check(guard.Apply(first, "side", 0, Yes) && screens.Now == "2,0" && !File.Exists(file), "Back to normal.");

            Check(guard.Apply(first, "desktop", 2, Yes) && screens.Now == "5,3", "Every shared screen.");
            // A new session may begin before the previous one has put the size back.
            Check(guard.Read(second, "main|1") is { level: 0, percents: [150, 200, 225] }, "The original size was forgotten.");
            Check(guard.Apply(second, "main|1", 1, Yes) && screens.Now == "4,3", "Change of session.");
            guard.Restore(first);
            Check(screens.Now == "4,3", "An old session undid the new one.");
            guard.Restore(second);
            Check(screens.Now == "2,0" && !File.Exists(file), "Not every screen went back.");

            // Somebody on that computer chooses another size.
            guard.Apply(first, "side", 2, Yes);
            screens.State["side"] = new(1, 3);
            guard.Restore(first);
            Check(screens.Now == "2,1", "A size chosen on that computer was lost.");
            screens.State["side"] = new(0, 3);

            // One of the screens refuses: nothing stays half changed.
            screens.Reject = "side";
            Check(!guard.Apply(first, "desktop", 1, Yes) && screens.Now == "2,0", "Partial change.");
            screens.Reject = null;
            guard.Restore();
            Check(!File.Exists(file), "Record left after a partial change.");

            // QuicNet closes without restoring. Another copy cannot take over while the first is alive.
            guard.Apply(first, "main|1", 2, Yes);
            var other = New();
            other.Recover();
            Check(screens.Now == "5,0" && !other.Apply(second, "side", 1, Yes), "Another copy interfered.");
            string record = File.ReadAllText(file);
            guard.Restore();
            screens.State["main|1"] = new(5, 5);
            File.WriteAllText(file, "bad line\n99|1|side\n" + record);
            screens.Missing.Add("main|1");
            other.Recover();
            Check(File.Exists(file), "The record of a disconnected screen was lost.");
            screens.Missing.Clear();
            other.Restore();
            Check(screens.Now == "2,0" && !File.Exists(file), "The size was not recovered.");

            screens.State["side"] = new(3, 3);
            Check(guard.Read(first, "side") == null, "A screen at its largest size offers nothing.");
            screens.State["side"] = new(2, 3);
            Check(guard.Read(first, "side") is { levels: 2, percents: [150, 175] }, "Only one larger size.");

            if (OperatingSystem.IsWindows())
            {
                var real = new WindowsDisplayScales();
                // With a custom percentage Windows gives no step for any screen, and nothing is offered.
                using var desktop = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                bool custom = desktop?.GetValue("Win8DpiScaling") is 1;
                foreach (var display in ScreenCaptureInventory.Displays())
                {
                    var ids = real.Find("display:" + display.Id);
                    var state = ids.Count == 1 ? real.Read(ids[0]) : null;
                    if (custom && ids.Count == 1 && state == null)
                    {
                        Console.WriteLine($"{display.Width}x{display.Height}: custom percentage");
                        continue;
                    }
                    Check(state is { Current: >= 0 } value && value.Current <= value.Maximum, "Windows did not report the scale of a screen.");
                    Console.WriteLine($"{display.Width}x{display.Height}: {DisplayScaleGuard.Percents[state!.Value.Current]} %, up to {DisplayScaleGuard.Percents[state.Value.Maximum]} %");
                }
                Check(real.Find("window:1").Count == 0 && real.Read("missing") == null && !real.Set("missing", 0), "Unknown screens.");
            }
            Console.WriteLine("Display scale tests passed.");
            return Task.CompletedTask;
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    /// <summary>Changes a real secondary screen for a moment, and recovers it as after a crash.</summary>
    public static async Task RunLiveAsync()
    {
        var display = ScreenCaptureInventory.Displays().LastOrDefault(item => !item.Primary);
        if (!OperatingSystem.IsWindows() || display == null) { Console.WriteLine("Skipped: needs Windows and a second screen."); return; }
        string root = Path.Combine(Path.GetTempPath(), "qp-display-scale-" + Guid.NewGuid().ToString("N")), crashed = Path.Combine(root, "crashed");
        var screens = new WindowsDisplayScales();
        string source = "display:" + display.Id, id = screens.Find(source).Single();
        var original = screens.Read(id)!.Value;
        var guard = new DisplayScaleGuard(screens, root);
        try
        {
            object user = new();
            if (guard.Read(user, source) is not { } offered) { Console.WriteLine("Skipped: that screen has no larger size."); return; }
            var area = WindowsRemoteInput.CaptureArea(source);
            for (int level = 1; level < offered.levels; level++)
            {
                Check(guard.Apply(user, source, level, () => true), "Windows refused the change.");
                await Task.Delay(700);
                Check(DisplayScaleGuard.Percents[screens.Read(id)!.Value.Current] == offered.percents![level], "The scale did not change.");
                Check(WindowsRemoteInput.CaptureArea(source) == area, "The shared area changed, which would end the control.");
                Console.WriteLine($"{offered.percents[0]} % -> {offered.percents[level]} %");
            }
            Directory.CreateDirectory(crashed);
            File.Copy(Path.Combine(root, "restore.txt"), Path.Combine(crashed, "restore.txt"));
            new DisplayScaleGuard(screens, crashed).Recover();
            await Task.Delay(300);
            Check(screens.Read(id) == original && !File.Exists(Path.Combine(crashed, "restore.txt")), "The scale was not recovered.");
            Console.WriteLine("Recovered.");
        }
        finally
        {
            guard.Restore();
            if (screens.Read(id) is { } state && state != original) screens.Set(id, original.Current);
            Directory.Delete(root, true);
        }
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }
}
