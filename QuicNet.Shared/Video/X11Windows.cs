// The windows that an X11 desktop shows. XCB answers with an error when a window closes meanwhile; Xlib would end the process.
using System.Runtime.InteropServices;
using System.Text;

namespace QuicNet.Video;

internal static unsafe partial class X11Windows
{
    internal static IReadOnlyList<CaptureWindow> List()
    {
        if (!X11RemoteInput.IsSession) return [];
        try
        {
            nint connection = xcb_connect(null, out int screen);
            try { return connection == 0 || xcb_connection_has_error(connection) != 0 ? [] : List(connection, screen); }
            finally { if (connection != 0) xcb_disconnect(connection); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return []; }
    }

    private static List<CaptureWindow> List(nint connection, int screen)
    {
        var result = new List<CaptureWindow>();
        var roots = xcb_setup_roots_iterator(xcb_get_setup(connection));
        for (; screen > 0 && roots.Remaining > 1; screen--) xcb_screen_next(&roots);
        if (roots.Remaining < 1) return result;
        uint root = *(uint*)roots.Data;
        uint utf8 = Atom(connection, "UTF8_STRING"), name = Atom(connection, "_NET_WM_NAME"), type = Atom(connection, "_NET_WM_WINDOW_TYPE");
        uint[] skipped = [Atom(connection, "_NET_WM_WINDOW_TYPE_DOCK"), Atom(connection, "_NET_WM_WINDOW_TYPE_DESKTOP")];
        // The window manager keeps this list; the last one is on top.
        byte[] windows = Property(connection, root, Atom(connection, "_NET_CLIENT_LIST_STACKING"), 33);
        if (windows.Length == 0) windows = Property(connection, root, Atom(connection, "_NET_CLIENT_LIST"), 33);
        foreach (uint window in MemoryMarshal.Cast<byte, uint>(windows).ToArray().Reverse().Take(256))
        {
            byte* attributes = xcb_get_window_attributes_reply(connection, xcb_get_window_attributes(connection, window), 0);
            bool visible = attributes != null && attributes[26] == 2; // Minimized windows and other desktops are not drawn.
            free(attributes);
            if (!visible || MemoryMarshal.Cast<byte, uint>(Property(connection, window, type, 4)).IndexOfAny(skipped) >= 0) continue;
            byte* geometry = xcb_get_geometry_reply(connection, xcb_get_geometry(connection, window), 0);
            if (geometry == null) continue;
            int width = *(ushort*)(geometry + 16), height = *(ushort*)(geometry + 18);
            free(geometry);
            string title = Encoding.UTF8.GetString(Property(connection, window, name, utf8)).Trim('\0', ' ');
            if (title.Length == 0) title = Encoding.Latin1.GetString(Property(connection, window, 39, 0)).Trim('\0', ' '); // WM_NAME
            if (title.Length is > 0 and <= 4096 && width >= 2 && height >= 2) result.Add(new(window, title, width, height));
        }
        return result;
    }

    private static uint Atom(nint connection, string name)
    {
        byte* reply = xcb_intern_atom_reply(connection, xcb_intern_atom(connection, 1, (ushort)name.Length, name), 0);
        uint atom = reply == null ? 0 : *(uint*)(reply + 8);
        free(reply);
        return atom;
    }

    private static byte[] Property(nint connection, uint window, uint property, uint type)
    {
        if (property == 0) return [];
        byte* reply = xcb_get_property_reply(connection, xcb_get_property(connection, 0, window, property, type, 0, 4096), 0);
        if (reply == null) return [];
        try { return new ReadOnlySpan<byte>(xcb_get_property_value(reply), xcb_get_property_value_length(reply)).ToArray(); }
        finally { free(reply); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct ScreenIterator { public byte* Data; public int Remaining, Index; }
    private const string Library = "libxcb.so.1";
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)] private static partial nint xcb_connect(string? display, out int screen);
    [LibraryImport(Library)] private static partial int xcb_connection_has_error(nint connection);
    [LibraryImport(Library)] private static partial void xcb_disconnect(nint connection);
    [LibraryImport(Library)] private static partial nint xcb_get_setup(nint connection);
    [LibraryImport(Library)] private static partial ScreenIterator xcb_setup_roots_iterator(nint setup);
    [LibraryImport(Library)] private static partial void xcb_screen_next(ScreenIterator* iterator);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)] private static partial uint xcb_intern_atom(nint connection, byte onlyExisting, ushort length, string name);
    [LibraryImport(Library)] private static partial byte* xcb_intern_atom_reply(nint connection, uint cookie, nint error);
    [LibraryImport(Library)] private static partial uint xcb_get_property(nint connection, byte delete, uint window, uint property, uint type, uint offset, uint length);
    [LibraryImport(Library)] private static partial byte* xcb_get_property_reply(nint connection, uint cookie, nint error);
    [LibraryImport(Library)] private static partial byte* xcb_get_property_value(byte* reply);
    [LibraryImport(Library)] private static partial int xcb_get_property_value_length(byte* reply);
    [LibraryImport(Library)] private static partial uint xcb_get_window_attributes(nint connection, uint window);
    [LibraryImport(Library)] private static partial byte* xcb_get_window_attributes_reply(nint connection, uint cookie, nint error);
    [LibraryImport(Library)] private static partial uint xcb_get_geometry(nint connection, uint window);
    [LibraryImport(Library)] private static partial byte* xcb_get_geometry_reply(nint connection, uint cookie, nint error);
    [LibraryImport("libc.so.6")] private static partial void free(byte* pointer);
}
