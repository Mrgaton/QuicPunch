// What Wayland does not tell to programs and Hyprland and Sway answer on their own sockets: which monitor has the
// keyboard and where the pointer is. With other compositors both stay unknown.
using System.Net.Sockets;
using System.Text.Json;

namespace QuicNet.Video;

internal static class LinuxCompositor
{
    private static string? Hyprland => Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE") is { Length: > 0 } instance &&
        Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime &&
        Path.Combine(runtime, "hypr", instance, ".socket.sock") is var path && File.Exists(path) ? path : null;
    private static string? Sway => Environment.GetEnvironmentVariable("SWAYSOCK") is { Length: > 0 } path && File.Exists(path) ? path : null;

    internal static bool KnowsFocus => Hyprland != null || Sway != null;

    internal static string? FocusedOutput()
    {
        try
        {
            if (Hyprland is { } hyprland) return ParseHyprlandFocus(Ask(hyprland, "j/activeworkspace"u8.ToArray()));
            if (Sway is { } sway)
            {
                byte[] request = [.. "i3-ipc"u8, 0, 0, 0, 0, 1, 0, 0, 0]; // GET_WORKSPACES, without a body.
                var reply = Ask(sway, request, framed: true);
                return reply.Length > 14 ? ParseSwayFocus(reply[14..]) : null;
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or JsonException) { }
        return null;
    }

    internal static (int X, int Y)? Pointer()
    {
        if (Hyprland is not { } path) return null;
        try
        {
            using var answer = JsonDocument.Parse(Ask(path, "j/cursorpos"u8.ToArray()));
            return answer.RootElement.ValueKind == JsonValueKind.Object && answer.RootElement.TryGetProperty("x", out var x) &&
                answer.RootElement.TryGetProperty("y", out var y) && x.TryGetInt32(out int left) && y.TryGetInt32(out int top) ? (left, top) : null;
        }
        catch (Exception ex) when (ex is SocketException or IOException or JsonException) { return null; }
    }

    internal static string? ParseHyprlandFocus(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("monitor", out var name) &&
            name.ValueKind == JsonValueKind.String ? name.GetString() : null;
    }

    internal static string? ParseSwayFocus(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
        foreach (var workspace in document.RootElement.EnumerateArray())
            if (workspace.TryGetProperty("focused", out var focused) && focused.ValueKind == JsonValueKind.True) return workspace.GetProperty("output").GetString();
        return null;
    }

    // Local and answered at once. A compositor that is stuck must not hold the remote control for long.
    private static byte[] Ask(string path, byte[] request, bool framed = false)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { ReceiveTimeout = 250, SendTimeout = 250 };
        socket.Connect(new UnixDomainSocketEndPoint(path));
        socket.Send(request);
        using var reply = new MemoryStream();
        byte[] buffer = new byte[8192];
        int count;
        while (reply.Length < 256 * 1024 && (count = socket.Receive(buffer)) > 0)
        {
            reply.Write(buffer, 0, count);
            // Sway leaves the connection open and says how much it sends.
            if (framed && reply.Length >= 14 && reply.Length >= 14 + BitConverter.ToInt32(reply.GetBuffer(), 6)) break;
        }
        return reply.ToArray();
    }
}
