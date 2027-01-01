// Icono de la bandeja en Linux con el protocolo StatusNotifierItem: KDE, Waybar, Quickshell, y GNOME con su extensión.
// Su menú está en LinuxTrayIcon.Menu.cs.
using System.Runtime.InteropServices;
using System.Text;
using QuicNet.Linux;

namespace QuicNet;

internal sealed partial class LinuxTrayIcon : IDisposable
{
    private const string Watcher = "org.kde.StatusNotifierWatcher", WatcherPath = "/StatusNotifierWatcher",
        Item = "org.kde.StatusNotifierItem", ItemPath = "/StatusNotifierItem", MenuPath = "/MenuBar";
    private const string Description = $"""
        <node><interface name="{Item}">
          <property name="Category" type="s" access="read"/><property name="Id" type="s" access="read"/>
          <property name="Title" type="s" access="read"/><property name="Status" type="s" access="read"/>
          <property name="WindowId" type="i" access="read"/><property name="IconThemePath" type="s" access="read"/>
          <property name="IconName" type="s" access="read"/><property name="IconPixmap" type="a(iiay)" access="read"/>
          <property name="OverlayIconName" type="s" access="read"/><property name="OverlayIconPixmap" type="a(iiay)" access="read"/>
          <property name="AttentionIconName" type="s" access="read"/><property name="AttentionIconPixmap" type="a(iiay)" access="read"/>
          <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
          <property name="ItemIsMenu" type="b" access="read"/><property name="Menu" type="o" access="read"/>
          <method name="Activate"><arg type="i" direction="in"/><arg type="i" direction="in"/></method>
          <method name="SecondaryActivate"><arg type="i" direction="in"/><arg type="i" direction="in"/></method>
          <method name="ContextMenu"><arg type="i" direction="in"/><arg type="i" direction="in"/></method>
          <method name="Scroll"><arg type="i" direction="in"/><arg type="s" direction="in"/></method>
          <signal name="NewStatus"><arg type="s"/></signal>
        </interface></node>
        """;

    private readonly SessionBus _bus;
    private readonly Action _open;
    private readonly string _name, _pixels;

    private LinuxTrayIcon(SessionBus bus, string? icon, Action open, Action exit)
    {
        (_bus, _open) = (bus, open);
        _name = $"{Item}-{Environment.ProcessId}-1";
        _pixels = Pixels(icon);
        // Until the application is ready the menu only opens and closes it, like in Windows.
        Menu = () => [new("Abrir QuicNet", () => { open(); return Task.CompletedTask; }) { Default = true }, TrayItem.Separator,
            new("Salir de QuicNet", () => { exit(); return Task.CompletedTask; })];
    }

    /// <param name="bus">A connection of its own: closing it is what takes the icon away.</param>
    internal static LinuxTrayIcon? Create(SessionBus bus, string? icon, Action open, Action exit)
    {
        var tray = new LinuxTrayIcon(bus, icon, open, exit);
        if (!bus.Export(ItemPath, Description, new(tray.Method, tray.Property)) || !bus.Export(MenuPath, MenuDescription, new(tray.MenuMethod, MenuProperty)) ||
            !bus.RequestName(tray._name)) return null;
        // The panel may start after QuicNet, or restart: whoever takes the name does not know the icons that were there.
        bus.Subscribe("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameOwnerChanged",
            values => { if (values[2].Text != "") _ = Task.Run(tray.Register); }, Watcher);
        tray.Register();
        return tray;
    }

    private void Register() => _bus.Call(Watcher, WatcherPath, Watcher, "RegisterStatusNotifierItem", $"({SessionBus.Quote(_name)},)", start: true);

    /// <summary>Somebody is drawing the icon right now, so a hidden window can be opened again from it.</summary>
    internal bool Visible => _bus.Property(Watcher, WatcherPath, Watcher, "IsStatusNotifierHostRegistered")?.Text == "true";

    private string? Method(string name, BusValue[] values)
    {
        if (name is "Activate" or "SecondaryActivate") _open();
        return name is "Activate" or "SecondaryActivate" or "ContextMenu" or "Scroll" ? "()" : null;
    }

    private string? Property(string name) => name switch
    {
        "Category" => "'Communications'",
        "Id" => "'quicnet'",
        "Title" => "'QuicNet'",
        "Status" => "'Active'",
        "WindowId" => "0",
        "IconThemePath" or "IconName" or "OverlayIconName" or "AttentionIconName" => "''",
        "IconPixmap" => _pixels,
        "OverlayIconPixmap" or "AttentionIconPixmap" => "@a(iiay) []",
        "ToolTip" => "('', @a(iiay) [], 'QuicNet', '')",
        "ItemIsMenu" => "false",
        "Menu" => $"objectpath '{MenuPath}'",
        _ => null
    };

    // Todos los paneles entienden los píxeles; un nombre de icono solo sirve si está instalado en el tema.
    private static string Pixels(string? path)
    {
        const int size = 48;
        if (path == null) return "@a(iiay) []";
        nint image = LoadImage(path, size, size, 1, 0);
        if (image == 0) return "@a(iiay) []";
        try
        {
            int width = ImageWidth(image), height = ImageHeight(image), stride = ImageStride(image), channels = ImageChannels(image);
            nint pixels = ImagePixels(image);
            var text = new StringBuilder(width * height * 16).Append($"[({width}, {height}, @ay [");
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int at = y * stride + x * channels;
                    if (x + y > 0) text.Append(',');
                    // ARGB, el byte más alto primero.
                    text.Append(channels == 4 ? Marshal.ReadByte(pixels, at + 3) : (byte)255);
                    for (int color = 0; color < 3; color++) text.Append(',').Append(Marshal.ReadByte(pixels, at + color));
                }
            return text.Append("])]").ToString();
        }
        finally { ReleaseImage(image); }
    }

    public void Dispose() => _bus.Dispose();

    [DllImport("libgdk_pixbuf-2.0.so.0", EntryPoint = "gdk_pixbuf_new_from_file_at_scale")]
    private static extern nint LoadImage([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int width, int height, int keepShape, nint error);
    [DllImport("libgdk_pixbuf-2.0.so.0", EntryPoint = "gdk_pixbuf_get_width")] private static extern int ImageWidth(nint image);
    [DllImport("libgdk_pixbuf-2.0.so.0", EntryPoint = "gdk_pixbuf_get_height")] private static extern int ImageHeight(nint image);
    [DllImport("libgdk_pixbuf-2.0.so.0", EntryPoint = "gdk_pixbuf_get_rowstride")] private static extern int ImageStride(nint image);
    [DllImport("libgdk_pixbuf-2.0.so.0", EntryPoint = "gdk_pixbuf_get_n_channels")] private static extern int ImageChannels(nint image);
    [DllImport("libgdk_pixbuf-2.0.so.0", EntryPoint = "gdk_pixbuf_read_pixels")] private static extern nint ImagePixels(nint image);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_object_unref")] private static extern void ReleaseImage(nint image);
}
