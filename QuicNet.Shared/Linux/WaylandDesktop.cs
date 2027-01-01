// Dos preguntas al compositor de Wayland: cuánto hace que nadie toca este equipo y que encienda los monitores.
// Las admiten Hyprland, Sway y otros basados en wlroots; la inactividad, también KDE. GNOME ninguna de las dos.
using System.Net.Sockets;
using QuicNet.Video;
using QuicPunch;

namespace QuicNet.Linux;

internal static class WaylandDesktop
{
    // El compositor solo avisa al pasar este tiempo sin uso; antes de eso se cuenta como actividad.
    private const int ThresholdMs = 5000;
    private static readonly object Gate = new();
    private static WaylandConnection? _idle;
    private static bool _unavailable;
    private static long _idleSince = -1;

    private static bool IsSession => OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    /// <summary>
    /// Time without keyboard, mouse or touch, or null when the compositor does not tell. The first call starts to count, and
    /// the changes are read in each one, so it falls short by up to the time between calls.
    /// </summary>
    internal static TimeSpan? IdleTime()
    {
        if (!IsSession) return null;
        lock (Gate)
        {
            if (_unavailable) return null;
            try
            {
                if (_idle == null) StartCounting();
                else _idle.Drain();
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                QuicPunchLog.Info("[DESKTOP] The compositor does not report inactivity: " + ex.Message);
                _unavailable = true;
            }
            if (_unavailable)
            {
                _idle?.Dispose();
                _idle = null;
                return null;
            }
            return _idleSince < 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Environment.TickCount64 - _idleSince);
        }
    }

    private static void StartCounting()
    {
        _idle = new WaylandConnection();
        var notifier = _idle.Globals.FirstOrDefault(global => global.Interface == "ext_idle_notifier_v1");
        var seat = _idle.Globals.FirstOrDefault(global => global.Interface == "wl_seat");
        if (notifier.Interface == null || seat.Interface == null) { _unavailable = true; return; }
        uint manager = _idle.Bind(notifier, 2), person = _idle.Bind(seat, 1);
        uint notification = _idle.NewObject((code, _) => _idleSince = code == 0 ? Environment.TickCount64 - ThresholdMs : -1);
        // La versión 2 mira solo la entrada. La 1 deja de contar mientras algo mantenga los monitores encendidos.
        _idle.Send(manager, (ushort)(notifier.Version >= 2 ? 2 : 1), notification, ThresholdMs, person);
        _idle.RoundTrip();
    }

    /// <summary>Turns on the monitors that are off. False when none was, or the compositor does not allow it.</summary>
    internal static bool WakeMonitors()
    {
        if (!IsSession) return false;
        try
        {
            using var connection = new WaylandConnection();
            var power = connection.Globals.FirstOrDefault(global => global.Interface == "zwlr_output_power_manager_v1");
            if (power.Interface == null) return false;
            uint manager = connection.Bind(power, 1);
            List<uint> off = [];
            foreach (var output in connection.Globals.Where(global => global.Interface == "wl_output").ToArray())
            {
                uint monitor = connection.Bind(output, 1), control = 0;
                control = connection.NewObject((code, arguments) => { if (code == 0 && arguments.Number() == 0) off.Add(control); });
                connection.Send(manager, 0, control, monitor); // get_output_power, which answers with its state
            }
            connection.RoundTrip();
            if (off.Count == 0) return false;
            foreach (uint control in off.ToArray()) connection.Send(control, 0, 1); // set_mode on
            connection.RoundTrip();
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            QuicPunchLog.Info("[DESKTOP] The monitors could not be turned on: " + ex.Message);
            return false;
        }
    }
}
