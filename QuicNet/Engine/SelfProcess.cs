// QuicNet es un solo programa con varios papeles: este archivo lo arranca en otro papel y sabe en qué pantalla está.
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace QuicNet;

internal static partial class SelfProcess
{
    /// <summary>Este mismo programa con otros argumentos. Una compilación de desarrollo puede ejecutarse con «dotnet».</summary>
    internal static ProcessStartInfo StartInfo(params IEnumerable<string> args)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("No se encuentra el ejecutable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, typeof(SelfProcess).Assembly.GetName().Name + ".dll"));
        foreach (string arg in args) start.ArgumentList.Add(arg);
        // systemd habla con el proceso que arrancó él, no con los que abre QuicNet.
        foreach (string name in new[] { "NOTIFY_SOCKET", "WATCHDOG_USEC", "WATCHDOG_PID" }) start.Environment.Remove(name);
        return start;
    }

    /// <summary>Cerrar el terminal desde el que se abrió QuicNet no debe cerrar el núcleo.</summary>
    internal static void Detach()
    {
        if (!OperatingSystem.IsLinux()) return;
        _ = setsid();
        int nothing = open("/dev/null", 2);
        if (nothing < 0) return;
        for (int stream = 0; stream < 3; stream++) _ = dup2(nothing, stream);
        if (nothing > 2) _ = close(nothing);
    }

    /// <summary>Pide a un proceso que termine por las buenas.</summary>
    internal static void Terminate(int pid) { if (OperatingSystem.IsLinux()) _ = kill(pid, 15); }

    [LibraryImport("libc")] private static partial int setsid();
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)] private static partial int open(string path, int flags);
    [LibraryImport("libc")] private static partial int dup2(int from, int to);
    [LibraryImport("libc")] private static partial int close(int handle);
    [LibraryImport("libc")] private static partial int kill(int pid, int signal);
}

/// <summary>La sesión gráfica. El núcleo puede durar más que ella, así que quien pide una ventana dice dónde está la suya.</summary>
internal static class DesktopSession
{
    // Solo esto pasa de quien llama a la ventana: nada que cambie qué programa o qué bibliotecas se cargan.
    private static readonly string[] Variables = ["DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "XDG_RUNTIME_DIR", "XDG_SESSION_TYPE", "XDG_SESSION_ID",
        "XDG_CURRENT_DESKTOP", "DBUS_SESSION_BUS_ADDRESS", "GDK_BACKEND", "GDK_SCALE", "GDK_DPI_SCALE", "XCURSOR_SIZE", "XCURSOR_THEME", "LANG", "LANGUAGE"];

    internal static Dictionary<string, string>? Capture()
    {
        if (!OperatingSystem.IsLinux() || !IsReachable()) return null;
        var session = new Dictionary<string, string>();
        foreach (string name in Variables)
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) session[name] = value;
        return session;
    }

    internal static void Apply(ProcessStartInfo start, Dictionary<string, string>? session)
    {
        if (session == null) return;
        foreach (string name in Variables)
            if (session.TryGetValue(name, out string? value)) start.Environment[name] = value;
            else start.Environment.Remove(name);
    }

    /// <summary>Hay una pantalla y sigue ahí. Después de cerrar la sesión las variables se quedan, pero nadie contesta.</summary>
    internal static bool IsReachable()
    {
        if (!OperatingSystem.IsLinux()) return true;
        if (Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 } wayland &&
            Answers(Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "", wayland))) return true;
        if (Environment.GetEnvironmentVariable("DISPLAY") is not { Length: > 0 } display) return false;
        int colon = display.LastIndexOf(':');
        if (colon < 0) return false;
        // Una pantalla de otro equipo, como la de «ssh -X», no tiene un socket que comprobar.
        if (colon > 0 && !display.StartsWith("unix", StringComparison.Ordinal)) return true;
        return Answers("/tmp/.X11-unix/X" + display[(colon + 1)..].Split('.')[0]);
    }

    private static bool Answers(string path)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(path));
            return true;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException) { return false; }
    }
}
