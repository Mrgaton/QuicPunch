// Mouse and keyboard on Wayland compositors that let programs create virtual ones: Hyprland, Sway, river, niri, labwc and
// others with wlr-virtual-pointer and virtual-keyboard. GNOME and KDE use PortalRemoteInput.
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace QuicNet.Video;

internal sealed class WlrRemoteInput : IRemoteInputDevice
{
    internal sealed record Output(uint Id, string Name, int X, int Y, int Width, int Height, int PixelWidth, int PixelHeight)
    {
        internal RemoteInputArea Area => new(X, Y, Width, Height);
    }

    private sealed class OutputState
    {
        internal string Name = "";
        internal int X, Y, Width, Height, PixelWidth, PixelHeight, Scale = 1, Transform;
        internal bool Exact;
    }

    private const string PointerManager = "zwlr_virtual_pointer_manager_v1", KeyboardManager = "zwp_virtual_keyboard_manager_v1";
    private static readonly uint[] Buttons = [0x110, 0x112, 0x111, 0x113, 0x114]; // BTN_LEFT, BTN_MIDDLE, BTN_RIGHT, BTN_SIDE and BTN_EXTRA.
    private WheelSteps _vertical, _horizontal;
    public RemoteMouse Mouse => RemoteMouse.Captured;
    private static readonly Lazy<bool> Supported = new(Probe);

    private readonly WaylandConnection _connection;
    private readonly Output _output;
    private readonly bool _single;
    private readonly uint _pointer, _keyboard, _writer;
    private readonly HashSet<uint> _heldKeys = [], _heldButtons = [];
    private readonly List<int> _written = [];
    private readonly long _started = Stopwatch.GetTimestamp();
    private uint _locked = NumLock;
    private bool _broken;

    /// <summary>The compositor offers both protocols. It does not change while the session lasts.</summary>
    internal static bool IsSupported => LinuxScreenPortal.IsWayland && Supported.Value;

    private static bool Probe()
    {
        try
        {
            using var connection = new WaylandConnection();
            return Offers(connection);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { return false; }
    }

    private static bool Offers(WaylandConnection connection) => new[] { PointerManager, KeyboardManager, "wl_seat" }
        .All(name => connection.Globals.Exists(global => global.Interface == name));

    /// <summary>The monitor that the portal is showing, or null when it is a window, a region or cannot be told for sure.</summary>
    internal static Output? Find(LinuxPortalStream stream)
    {
        if (!IsSupported || stream.Kind != 1) return null;
        try
        {
            using var connection = new WaylandConnection();
            return Match(stream, Outputs(connection));
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { return null; }
    }

    internal static Output? Match(LinuxPortalStream stream, IReadOnlyList<Output> outputs)
    {
        if (stream.Kind != 1) return null;
        if (stream.Output.Length > 0) return outputs.SingleOrDefault(output => output.Name == stream.Output);
        // Some portals always say 0,0, so the position only decides between monitors when it is another one.
        var same = outputs.Where(output => (stream.Width, stream.Height) == (output.Width, output.Height) ||
            (stream.Width, stream.Height) == (output.PixelWidth, output.PixelHeight)).ToArray();
        if (same.Length == 1) return same[0];
        return (stream.X, stream.Y) == (0, 0) ? null : same.SingleOrDefault(output => (output.X, output.Y) == (stream.X, stream.Y));
    }

    internal static List<Output> Outputs(WaylandConnection connection)
    {
        var states = new List<(uint Id, OutputState State)>();
        var manager = connection.Globals.Find(global => global.Interface == "zxdg_output_manager_v1");
        uint shapes = manager.Interface == null ? 0 : connection.Bind(manager, 3);
        foreach (var global in connection.Globals.Where(global => global.Interface == "wl_output").ToArray())
        {
            var state = new OutputState();
            uint id = connection.Bind(global, 4, (code, arguments) =>
            {
                if (code == 0)
                {
                    int x = arguments.Signed(), y = arguments.Signed();
                    if (!state.Exact) (state.X, state.Y) = (x, y);
                    arguments.Number(); arguments.Number(); arguments.Number(); arguments.Text(); arguments.Text();
                    state.Transform = arguments.Signed();
                }
                else if (code == 1 && (arguments.Number() & 1) != 0) (state.PixelWidth, state.PixelHeight) = (arguments.Signed(), arguments.Signed());
                else if (code == 3) state.Scale = Math.Max(1, arguments.Signed());
                else if (code == 4) state.Name = arguments.Text();
            });
            states.Add((id, state));
            if (shapes == 0) continue;
            uint shape = connection.NewObject((code, arguments) =>
            {
                if (code == 0) (state.X, state.Y, state.Exact) = (arguments.Signed(), arguments.Signed(), true);
                else if (code == 1) (state.Width, state.Height) = (arguments.Signed(), arguments.Signed());
                else if (code == 3) state.Name = arguments.Text();
            });
            connection.Send(shapes, 1, shape, id);
        }
        connection.RoundTrip();
        return [.. states.Select(item =>
        {
            var state = item.State;
            var (width, height) = state.Transform % 2 == 0 ? (state.PixelWidth, state.PixelHeight) : (state.PixelHeight, state.PixelWidth);
            return new Output(item.Id, state.Name, state.X, state.Y, state.Width > 0 ? state.Width : width / state.Scale,
                state.Height > 0 ? state.Height : height / state.Scale, width, height);
        }).Where(output => output.Width > 0 && output.Height > 0)];
    }

    /// <summary>Null when the monitor is no longer there or the compositor refuses.</summary>
    internal static WlrRemoteInput? Open(string output)
    {
        WaylandConnection? connection = null;
        try
        {
            connection = new WaylandConnection();
            var outputs = Outputs(connection);
            if (Offers(connection) && outputs.SingleOrDefault(item => item.Name == output) is { } chosen)
                return new(connection, chosen, outputs.Count == 1);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            QuicPunch.QuicPunchLog.Recovered("Wayland remote input unavailable", ex);
        }
        connection?.Dispose();
        return null;
    }

    private WlrRemoteInput(WaylandConnection connection, Output output, bool single)
    {
        (_connection, _output, _single) = (connection, output, single);
        uint abilities = 0, keyboardFormat = 0;
        byte[]? layout = null;
        uint seat = connection.Bind(Global("wl_seat"), 5, (code, arguments) => { if (code == 0) abilities = arguments.Number(); });
        connection.RoundTrip();
        if ((abilities & 2) != 0)
        {
            uint real = connection.NewObject((code, arguments) =>
            {
                if (code != 0) return;
                keyboardFormat = arguments.Number();
                int file = connection.TakeFile();
                try { if (file >= 0 && arguments.Number() is > 0 and < 4 << 20 and var size) layout = WaylandConnection.ReadFile(file, (int)size); }
                finally { WaylandConnection.CloseFile(file); }
            });
            connection.Send(seat, 1, real);
            connection.RoundTrip();
        }
        var pointers = Global(PointerManager);
        uint manager = connection.Bind(pointers, 2);
        _pointer = connection.NewObject();
        // Tied to the monitor, positions cannot leave it. The first version of the protocol covers the whole desktop.
        if (pointers.Version >= 2) connection.Send(manager, 2, seat, output.Id, _pointer);
        else if (single) connection.Send(manager, 0, seat, _pointer);
        else throw new IOException("El compositor no permite limitar el ratón a un monitor.");
        uint keyboards = connection.Bind(Global(KeyboardManager), 1);
        _keyboard = connection.NewObject();
        connection.Send(keyboards, 0, seat, _keyboard);
        // The same layout as the real keyboard: the keys of the viewer do here what they do on this computer.
        SetKeymap(_keyboard, layout is { Length: > 1 } && keyboardFormat == 1 ? layout : Encoding.UTF8.GetBytes(DefaultKeymap + '\0'));
        // Text has its own keyboard, whose keys are the characters.
        _writer = connection.NewObject();
        connection.Send(keyboards, 0, seat, _writer);
        connection.RoundTrip();
    }

    private (uint Name, string Interface, uint Version) Global(string name) => _connection.Globals.Find(global => global.Interface == name) is { Interface: not null } found
        ? found : throw new IOException("El compositor no admite " + name);

    private const string DefaultKeymap = "xkb_keymap { xkb_keycodes { include \"evdev+aliases(qwerty)\" }; xkb_types { include \"complete\" }; " +
        "xkb_compat { include \"complete\" }; xkb_symbols { include \"pc+us+inet(evdev)\" }; };";

    private void SetKeymap(uint keyboard, byte[] keymap)
    {
        int file = WaylandConnection.MemoryFile(keymap);
        try { _connection.Send(keyboard, 0, file, 1u, (uint)keymap.Length); } // Format xkb_v1; the descriptor goes apart.
        finally { WaylandConnection.CloseFile(file); }
    }

    // Keys go to the program that has the focus. With several monitors it may be on one that is not shared.
    public bool KeyboardAvailable => _single || LinuxCompositor.KnowsFocus;
    private bool KeyboardInside => _single || LinuxCompositor.FocusedOutput() == _output.Name;

    private uint Now => (uint)Stopwatch.GetElapsedTime(_started).TotalMilliseconds;

    public void Apply(RemoteInputArea area, RemoteDesktopInput input)
    {
        if (_broken) return;
        try
        {
            _connection.Drain();
            ApplyEvent(input);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { Break(ex); }
    }

    private void Break(Exception error)
    {
        _broken = true;
        QuicPunch.QuicPunchLog.Recovered("Wayland remote input lost", error);
    }

    private void ApplyEvent(RemoteDesktopInput input)
    {
        switch (input.kind)
        {
            case "release": ReleaseHeld(); return;
            case "keydown" or "keyup":
                if (!RemoteKeyboard.TryScan(input.key, out ushort scan) || X11RemoteInput.Evdev(scan) is not (> 8 and var code)) return;
                bool press = input.kind == "keydown";
                if (press ? KeyboardInside : _heldKeys.Contains(code - 8)) Key(code - 8, press);
                return;
            case "key":
                if (RemoteKeyboard.TryScan(input.key, out ushort named) && X11RemoteInput.Evdev(named) is > 8 and var tapped && KeyboardInside)
                {
                    Key(tapped - 8, true);
                    Key(tapped - 8, false);
                }
                return;
            case "text":
                if (KeyboardInside) Write(input.text!);
                return;
        }
        const uint Extent = 1 << 16;
        // A step of the mouse, in fixed point. An empty one brings the pointer back to the monitor of this device before a click.
        if (input.relative) _connection.Send(_pointer, 0, Now, input.dx * 256, input.dy * 256);
        else _connection.Send(_pointer, 1, Now, (uint)Math.Min(input.x * Extent, Extent - 1), (uint)Math.Min(input.y * Extent, Extent - 1), Extent, Extent);
        if (input.kind is "down" or "up")
        {
            uint button = Buttons[input.button];
            bool down = input.kind == "down";
            if (down ? _heldButtons.Add(button) : _heldButtons.Remove(button)) _connection.Send(_pointer, 2, Now, button, down ? 1u : 0);
        }
        else if (input.kind == "scroll")
        {
            int steps = input.horizontal ? _horizontal.Add(input.delta) : _vertical.Add(input.delta);
            if (steps != 0)
            {
                _connection.Send(_pointer, 5, 0u); // From a wheel.
                _connection.Send(_pointer, 7, Now, input.horizontal ? 1u : 0u, steps * 15 * 256, steps); // Fixed point with 8 bits, and whole steps.
            }
        }
        _connection.Send(_pointer, 4);
    }

    private const uint Shift = 1, CapsLock = 2, Control = 4, Alt = 8, NumLock = 16, Super = 64, AltGraph = 128;

    private void Key(uint key, bool down)
    {
        if (down && _heldKeys.Add(key)) _locked ^= key switch { 58 => CapsLock, 69 => NumLock, _ => 0 };
        else if (!down) _heldKeys.Remove(key);
        _connection.Send(_keyboard, 1, Now, key, down ? 1u : 0);
        // The compositor does not deduce the modifiers of a virtual keyboard.
        _connection.Send(_keyboard, 2, Modifiers(_heldKeys), 0u, _locked, 0u);
    }

    internal static uint Modifiers(IEnumerable<uint> held) => held.Aggregate(0u, (mask, key) => mask | key switch
    {
        42 or 54 => Shift, 29 or 97 => Control, 56 => Alt, 100 => AltGraph, 125 or 126 => Super, _ => 0
    });

    // Codes of ordinary keys only: some programs look at the code and take the others for Escape, Enter or Tab.
    private static readonly uint[] WritingKeys = [.. Range(2, 13), .. Range(16, 27), .. Range(30, 41), .. Range(43, 53)];
    private static IEnumerable<uint> Range(uint first, uint last) { for (; first <= last; first++) yield return first; }

    private void Write(string text)
    {
        foreach (var part in text.EnumerateRunes().Chunk(WritingKeys.Length))
        {
            var missing = part.Select(rune => rune.Value).Distinct().Except(_written).ToArray();
            if (missing.Length > 0)
            {
                if (_written.Count + missing.Length > WritingKeys.Length) { _written.Clear(); missing = [.. part.Select(rune => rune.Value).Distinct()]; }
                _written.AddRange(missing);
                SetKeymap(_writer, Encoding.UTF8.GetBytes(WritingKeymap(_written) + '\0'));
            }
            _connection.Send(_writer, 2, 0u, 0u, 0u, 0u);
            foreach (var rune in part)
            {
                uint key = WritingKeys[_written.IndexOf(rune.Value)];
                _connection.Send(_writer, 1, Now, key, 1u);
                _connection.Send(_writer, 1, Now, key, 0u);
            }
        }
        // Back to the real layout for the keys that follow.
        _connection.Send(_keyboard, 2, Modifiers(_heldKeys), 0u, _locked, 0u);
    }

    internal static string WritingKeymap(IReadOnlyList<int> characters)
    {
        var codes = new StringBuilder("xkb_keymap { xkb_keycodes { minimum = 8; maximum = 255; ");
        var symbols = new StringBuilder("xkb_types { include \"complete\" }; xkb_compat { include \"complete\" }; xkb_symbols { ");
        for (int index = 0; index < characters.Count; index++)
        {
            codes.Append(CultureInfo.InvariantCulture, $"<Q{index}> = {WritingKeys[index] + 8}; ");
            symbols.Append(CultureInfo.InvariantCulture, $"key <Q{index}> {{ [ U{characters[index]:X4} ] }}; ");
        }
        return codes.Append("}; ").Append(symbols).Append("}; };").ToString();
    }

    private void ReleaseHeld()
    {
        foreach (uint key in _heldKeys.ToArray()) Key(key, false);
        foreach (uint button in _heldButtons) _connection.Send(_pointer, 2, Now, button, 0u);
        if (_heldButtons.Count > 0) _connection.Send(_pointer, 4);
        _heldButtons.Clear();
    }

    public void Release()
    {
        if (_broken) return;
        try { ReleaseHeld(); }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { Break(ex); }
    }

    // Asked several times a second during the whole session, which also keeps the connection read. No program sees the
    // keys of other windows on Wayland, so there is no key combination that stops the control from here.
    public bool StopRequested
    {
        get
        {
            if (_broken) return false;
            try { _connection.Drain(); }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { Break(ex); }
            return false;
        }
    }

    public bool StopKeys => false;

    public (int X, int Y)? Pointer => LinuxCompositor.Pointer();

    public void Dispose()
    {
        Release();
        try { if (!_broken) _connection.RoundTrip(); } // Closing now could leave a key held down.
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { }
        _connection.Dispose();
    }
}
