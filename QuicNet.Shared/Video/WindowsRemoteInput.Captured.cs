// A captured mouse: whoever controls sends how far it moves, as games and 3D programs expect from a real one.
namespace QuicNet.Video;

internal sealed partial class WindowsRemoteInput
{
    private void ApplyCaptured(RemoteInputArea area, RemoteDesktopInput input)
    {
        if (input.kind == "move")
        {
            // Without acceleration of our own: Windows applies the one the person has chosen, and raw input gets the step as it is.
            if (Send([Mouse(0x0001, input.dx, input.dy)])) KeepInside(area);
            return;
        }
        // Someone here may have taken the pointer to a monitor that is not shared, and a click there is not allowed.
        bool inside = KeepInside(area);
        if (input.kind == "up") PressButton(input, []);
        else if (!inside) return;
        else if (input.kind == "scroll") Send([Wheel(input)]);
        else PressButton(input, []);
    }

    /// <summary>Steps have no limit of their own, so the pointer is taken back to the shared part when it leaves it.</summary>
    private static bool KeepInside(RemoteInputArea area)
    {
        if (!GetCursorPos(out var point)) return false;
        var (x, y) = Inside(area, point.X, point.Y);
        if (x == point.X && y == point.Y) return true;
        return PhysicalDesktop() is { } desktop && Place(desktop, x, y) is { } back && Send([back]);
    }

    internal static (int X, int Y) Inside(RemoteInputArea area, int x, int y) =>
        (Math.Clamp(x, area.X, area.X + area.Width - 1), Math.Clamp(y, area.Y, area.Y + area.Height - 1));
}
