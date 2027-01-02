// Remote input against a real compositor: a Sway without screen or devices, apart from the desktop of the person. The
// window that receives the events is a minimal Wayland client.
using System.Diagnostics;
using System.Text.RegularExpressions;
using QuicNet.Video;

namespace QuicPunchTests.Tests;

internal static class LinuxNestedDesktopTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    internal static async Task StartAsync()
    {
        if (!File.Exists("/usr/bin/sway")) { Console.WriteLine("SKIP: Sway is not installed, so remote input was not tried on a compositor."); return; }
        // Under /tmp because the name of a Unix socket is short.
        string root = Directory.CreateTempSubdirectory("qnsway").FullName;
        try
        {
            string result = Path.Combine(root, "result"), config = Path.Combine(root, "config");
            string test = string.Join(' ', new[] { Environment.ProcessPath!, typeof(LinuxNestedDesktopTests).Assembly.Location, "--test-linux-capture", "nested" }.Select(part => $"'{part}'"));
            string script = Path.Combine(root, "run.sh");
            await File.WriteAllTextAsync(script, $"{test} --verbose > {result} 2>&1\necho exit $? >> {result}\nswaymsg exit\n");
            await File.WriteAllTextAsync(config, "xwayland disable\noutput HEADLESS-1 resolution 1280x720 position 0 0\n" +
                "output HEADLESS-2 resolution 1000x500 position 1280 0\ndefault_border none\nworkspace 1 output HEADLESS-1\nworkspace 2 output HEADLESS-2\n" +
                $"exec sh {script}\n");
            var start = new ProcessStartInfo("/usr/bin/sway", ["-c", config]) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string name in new[] { "WAYLAND_DISPLAY", "DISPLAY", "SWAYSOCK", "HYPRLAND_INSTANCE_SIGNATURE", "DBUS_SESSION_BUS_ADDRESS", "I3SOCK" }) start.Environment.Remove(name);
            start.Environment["XDG_RUNTIME_DIR"] = root;
            start.Environment["XDG_SESSION_TYPE"] = "wayland";
            start.Environment["WLR_BACKENDS"] = "headless";
            start.Environment["WLR_HEADLESS_OUTPUTS"] = "2";
            start.Environment["WLR_LIBINPUT_NO_DEVICES"] = "1";
            start.Environment["WLR_RENDERER"] = "pixman";
            using var sway = Process.Start(start)!;
            var log = sway.StandardError.ReadToEndAsync();
            _ = sway.StandardOutput.ReadToEndAsync();
            try { await sway.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40)); }
            catch (TimeoutException) { sway.Kill(entireProcessTree: true); }
            string output = File.Exists(result) ? await File.ReadAllTextAsync(result) : "";
            Console.WriteLine(output);
            if (!output.Contains("exit 0\n", StringComparison.Ordinal))
                throw new Exception("The test inside Sway failed. " + string.Join('\n', (await log).Split('\n').TakeLast(8)));
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>A window of one colour that writes down what it receives.</summary>
    private sealed class Window : IDisposable
    {
        internal readonly List<string> Events = [];
        internal string Keymap = "";
        internal bool Focused;
        private readonly WaylandConnection _connection = new();

        internal Window()
        {
            (uint, string, uint) Global(string name) => _connection.Globals.Find(global => global.Interface == name);
            uint compositor = _connection.Bind(Global("wl_compositor"), 4), memory = _connection.Bind(Global("wl_shm"), 1), shell = 0;
            shell = _connection.Bind(Global("xdg_wm_base"), 1, (code, arguments) => { if (code == 0) _connection.Send(shell, 3, arguments.Number()); });
            // The compositor only takes new objects in the order of their ids.
            uint window = 0, pool = _connection.NewObject(), buffer = _connection.NewObject(), surface = _connection.NewObject();
            window = _connection.NewObject((code, arguments) =>
            {
                if (code != 0) return;
                _connection.Send(window, 4, arguments.Number()); // ack_configure
                _connection.Send(surface, 1, buffer, 0, 0);
                _connection.Send(surface, 6);
            });
            const int Width = 1280, Height = 720, Size = Width * Height * 4;
            int file = WaylandConnection.MemoryFile(new byte[Size]);
            _connection.Send(memory, 0, file, pool, Size);
            WaylandConnection.CloseFile(file);
            _connection.Send(pool, 0, buffer, 0, Width, Height, Width * 4, 1u);
            _connection.Send(compositor, 0, surface);
            _connection.Send(shell, 2, window, surface);
            _connection.Send(window, 1, _connection.NewObject()); // A normal window.
            _connection.Send(surface, 6);
            // The virtual devices give the seat its abilities later on.
            uint seat = 0, keyboard = 0, pointer = 0;
            seat = _connection.Bind(Global("wl_seat"), 5, (code, arguments) =>
            {
                if (code != 0) return;
                uint abilities = arguments.Number();
                if ((abilities & 1) != 0 && pointer == 0)
                {
                    pointer = _connection.NewObject((kind, values) =>
                    {
                        if (kind == 0) { values.Number(); values.Number(); Events.Add($"move {values.Signed() / 256} {values.Signed() / 256}"); }
                        else if (kind == 2) { values.Number(); Events.Add($"move {values.Signed() / 256} {values.Signed() / 256}"); }
                        else if (kind == 3) { values.Number(); values.Number(); Events.Add($"button {values.Number():x} {values.Number()}"); }
                        else if (kind == 8) Events.Add($"wheel {values.Number()} {values.Signed()}");
                    });
                    _connection.Send(seat, 0, pointer);
                }
                if ((abilities & 2) != 0 && keyboard == 0)
                {
                    keyboard = _connection.NewObject((kind, values) =>
                    {
                        if (kind == 0)
                        {
                            values.Number();
                            int keys = _connection.TakeFile();
                            Keymap = System.Text.Encoding.UTF8.GetString(WaylandConnection.ReadFile(keys, (int)values.Number()));
                            WaylandConnection.CloseFile(keys);
                            Events.Add("keymap");
                        }
                        else if (kind == 1) Focused = true;
                        else if (kind == 3) { values.Number(); values.Number(); Events.Add($"key {values.Number()} {values.Number()}"); }
                        else if (kind == 4) { values.Number(); Events.Add($"modifiers {values.Number()}"); }
                    });
                    _connection.Send(seat, 1, keyboard);
                }
            });
            _connection.RoundTrip();
        }

        internal async Task<string> ReadAsync()
        {
            for (int turn = 0; turn < 10; turn++) { _connection.RoundTrip(); await Task.Delay(20); }
            string events = string.Join('|', Events);
            Events.Clear();
            return events;
        }

        public void Dispose() => _connection.Dispose();
    }

    internal static async Task RunAsync(string[] args)
    {
        Check(WlrRemoteInput.IsSupported && LinuxRemoteInput.WaylandSupported, "The compositor offers a virtual mouse and keyboard");
        List<WlrRemoteInput.Output> outputs;
        using (var connection = new WaylandConnection()) outputs = WlrRemoteInput.Outputs(connection);
        Check(string.Join('|', outputs.OrderBy(output => output.X).Select(output => $"{output.Name} {output.X},{output.Y} {output.Width}x{output.Height}")) ==
            "HEADLESS-1 0,0 1280x720|HEADLESS-2 1280,0 1000x500", "Monitors have their name, position and size");
        await Swaymsg("focus output HEADLESS-1");
        Check(LinuxCompositor.FocusedOutput() == "HEADLESS-1", "The monitor with the keyboard is known");

        var shared = WlrRemoteInput.Find(new(1, 0, 0, 1280, 720, 0, "HEADLESS-1"))!;
        using var window = new Window();
        await window.ReadAsync();
        // Sway opens it on the monitor where this program was started, whatever has the focus.
        await Swaymsg("[tiling] move container to output HEADLESS-1");
        await Swaymsg("[tiling] focus");
        await window.ReadAsync();
        using (var input = WlrRemoteInput.Open("HEADLESS-1")!)
        {
            Check(input.KeyboardAvailable, "The keyboard is offered when the monitor that has it can be checked");
            await window.ReadAsync();
            input.Apply(shared.Area, new("move", .75, .5));
            string events = await window.ReadAsync();
            Check(events.Contains("move 960 360", StringComparison.Ordinal), "The pointer goes to the point of the shared monitor: " + events);
            input.Apply(shared.Area, new("down", .25, .25, 2));
            input.Apply(shared.Area, new("up", .25, .25, 2));
            events = await window.ReadAsync();
            Check(events.Contains("move 320 180|button 111 1|button 111 0", StringComparison.Ordinal), "The buttons are pressed there: " + events);
            input.Apply(shared.Area, new("scroll", .25, .25, delta: 240));
            events = await window.ReadAsync();
            Check(events.Contains("wheel 0 2", StringComparison.Ordinal), "The wheel moves whole steps: " + events);

            input.Apply(shared.Area, new("down", .25, .25, 3));
            input.Apply(shared.Area, new("up", .25, .25, 3));
            input.Apply(shared.Area, new("scroll", .25, .25, delta: 120, horizontal: true));
            events = await window.ReadAsync();
            Check(events.Contains("button 113 1|button 113 0", StringComparison.Ordinal) && events.Contains("wheel 1 1", StringComparison.Ordinal),
                "The side buttons and the horizontal wheel work: " + events);
            input.Apply(shared.Area, new("move", relative: true, dx: 40, dy: -20));
            events = await window.ReadAsync();
            Check(events.Contains("move 360 160", StringComparison.Ordinal), "A captured mouse moves by steps: " + events);
            input.Apply(shared.Area, new("move", relative: true, dx: 4000));
            input.Apply(shared.Area, new("move", relative: true, dx: -10));
            events = await window.ReadAsync();
            Check(events.Contains(" 160", StringComparison.Ordinal) && !events.Contains("leave", StringComparison.Ordinal), "Its steps do not leave the shared monitor: " + events);

            Check(window.Focused, "The window has the keyboard");
            input.Apply(shared.Area, new("keydown", key: "ShiftLeft"));
            input.Apply(shared.Area, new("keydown", key: "KeyA"));
            input.Apply(shared.Area, new("keyup", key: "KeyA"));
            input.Apply(shared.Area, new("keyup", key: "ShiftLeft"));
            events = await window.ReadAsync();
            Check(Regex.IsMatch(events, @"key 42 1\|.*modifiers 1\|.*key 30 1\|.*key 30 0\|.*key 42 0.*modifiers 0"), "Keys arrive with their modifiers: " + events);

            input.Apply(shared.Area, new("text", text: "añ€a"));
            events = await window.ReadAsync();
            var keys = Regex.Matches(events, @"key (\d+) 1").Select(match => match.Groups[1].Value).ToArray();
            Check(keys.Length == 4 && keys[0] == keys[3] && keys.Distinct().Count() == 3 && Regex.IsMatch(window.Keymap, "EuroSign|20ac", RegexOptions.IgnoreCase),
                "Text arrives as characters that the real layout may lack: " + events + string.Concat(window.Keymap.Split('\n').Where(line => line.Contains("key <Q", StringComparison.Ordinal))));

            await Swaymsg("focus output HEADLESS-2");
            input.Apply(shared.Area, new("keydown", key: "KeyB"));
            input.Apply(shared.Area, new("text", text: "x"));
            events = await window.ReadAsync();
            Check(!events.Contains("key ", StringComparison.Ordinal), "Nothing is written while another monitor has the keyboard");
            await Swaymsg("focus output HEADLESS-1");
            input.Apply(shared.Area, new("keydown", key: "KeyC"));
            input.Apply(shared.Area, new("down", .1, .1));
        }
        string end = await window.ReadAsync();
        Check(end.Contains("key 46 0", StringComparison.Ordinal) && end.Contains("button 110 0", StringComparison.Ordinal), "Ending the control releases what was held: " + end);
    }

    private static async Task Swaymsg(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("swaymsg", ["-q", .. command.Split(' ')]))!;
        await process.WaitForExitAsync();
    }
}
