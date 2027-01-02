// Mouse and keyboard through the RemoteDesktop portal, for GNOME, KDE and the other desktops without the protocols of
// WlrRemoteInput. The person accepts them in the same question of the system that chooses the picture.
using System.Globalization;
using System.Text;

namespace QuicNet.Video;

internal sealed class PortalRemoteInput(LinuxPortalStream stream, Func<string, bool> send) : IRemoteInputDevice
{
    private static readonly int[] Buttons = [0x110, 0x112, 0x111, 0x113, 0x114]; // BTN_LEFT, BTN_MIDDLE, BTN_RIGHT, BTN_SIDE and BTN_EXTRA.
    private WheelSteps _vertical, _horizontal;
    // The portal moves the pointer by steps anywhere, also outside what is shared, and does not say where it is.
    public RemoteMouse Mouse => RemoteMouse.Full;
    private readonly HashSet<uint> _heldKeys = [];
    private readonly HashSet<int> _heldButtons = [];

    /// <summary>A window can be controlled as well: the desktop keeps the pointer inside what is shared.</summary>
    internal static RemoteInputArea? Area(LinuxPortalStream stream) =>
        (stream.Devices & 2) != 0 && stream is { Width: > 0, Height: > 0 } ? new(0, 0, stream.Width, stream.Height) : null;

    public bool StopKeys => false; // The desktop shows its own notice, with a way of ending it.
    public bool KeyboardAvailable => (stream.Devices & 1) != 0;

    public void Apply(RemoteInputArea area, RemoteDesktopInput input)
    {
        switch (input.kind)
        {
            case "release": Release(); return;
            case "keydown" or "keyup" or "key":
                if (!KeyboardAvailable || !RemoteKeyboard.TryScan(input.key, out ushort scan) || X11RemoteInput.Evdev(scan) is not (> 8 and var code)) return;
                uint key = code - 8;
                if (input.kind == "key") { Send($"k {key} 1"); Send($"k {key} 0"); }
                else if (input.kind == "keydown") { _heldKeys.Add(key); Send($"k {key} 1"); }
                else if (_heldKeys.Remove(key)) Send($"k {key} 0");
                return;
            case "text":
                if (!KeyboardAvailable) return;
                foreach (var rune in input.text!.EnumerateRunes())
                {
                    int symbol = Symbol(rune);
                    Send($"y {symbol} 1");
                    Send($"y {symbol} 0");
                }
                return;
        }
        Send($"m {input.x * (area.Width - 1):0.###} {input.y * (area.Height - 1):0.###}");
        if (input.kind is "down" or "up")
        {
            int button = Buttons[input.button];
            bool down = input.kind == "down";
            if (down ? _heldButtons.Add(button) : _heldButtons.Remove(button)) Send($"b {button} {(down ? 1 : 0)}");
        }
        else if (input.kind == "scroll" && (input.horizontal ? _horizontal.Add(input.delta) : _vertical.Add(input.delta)) is not 0 and var steps)
            Send($"{(input.horizontal ? 'h' : 's')} {steps}");
    }

    // X keysyms: Latin-1 as it is and the rest of Unicode with a mark.
    internal static int Symbol(Rune rune) => rune.Value is >= 0x20 and <= 0x7e or >= 0xa0 and <= 0xff ? rune.Value : rune.Value | 0x01000000;

    private void Send(FormattableString line) => send(line.ToString(CultureInfo.InvariantCulture));

    public void Release()
    {
        foreach (uint key in _heldKeys) Send($"k {key} 0");
        foreach (int button in _heldButtons) Send($"b {button} 0");
        _heldKeys.Clear();
        _heldButtons.Clear();
    }

    public void Dispose() => Release();
}
