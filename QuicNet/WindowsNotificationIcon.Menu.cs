// Menú del icono de la bandeja: se monta de nuevo en cada clic. Windows lo maneja y TrayMenuTheme lo dibuja.
using System.Runtime.InteropServices;

namespace QuicNet;

internal sealed partial class WindowsNotificationIcon
{
    private const uint Grayed = 0x0001, CheckMark = 0x0008, Popup = 0x0010, SeparatorLine = 0x0800;
    private const int MaxMenuText = 60;
    private bool _menuOpen;
    private TrayMenuTheme? _theme;
    private List<TrayItem> _drawn = [];
    private readonly Dictionary<nint, nint> _menuWindows = [];
    private readonly HookProc _menuCreated;
    private readonly WndProc _menuProcedure;

    /// <summary>Contents of the menu, asked for each time it opens.</summary>
    internal Func<TrayItem[]>? Menu { get; set; }
    /// <summary>Whether the application is using the colours of the Tor-only mode.</summary>
    internal Func<bool>? TorColors { get; set; }

    private void ShowMenu(nint window)
    {
        if (_menuOpen) return;
        _menuOpen = true;
        nint menu = 0;
        try
        {
            List<TrayItem> commands = [];
            var items = ReadMenu();
            menu = CreateMenu(items, commands);
            PrepareTheme(window, menu, items);
            GetCursorPos(out var point);
            DesktopWindowManager.SetForegroundWindow(window);
            int selection;
            // Las ventanas de los menús solo se pueden retocar según se crean, y las crea este hilo.
            nint hook = _theme == null ? 0 : SetWindowsHookEx(5, _menuCreated, 0, GetCurrentThreadId());
            // TPM_RETURNCMD | TPM_RIGHTBUTTON
            try { selection = TrackPopupMenu(menu, 0x0102, point.X, point.Y, 0, window, 0); }
            finally { if (hook != 0) UnhookWindowsHookEx(hook); }
            // Sin este mensaje, el menú siguiente puede cerrarse nada más abrirse.
            PostMessage(window, 0, 0, 0);
            if (selection > 0 && selection <= commands.Count) Run(commands[selection - 1]);
        }
        finally
        {
            if (menu != 0) DestroyMenu(menu); // También destruye los submenús.
            _theme?.Dispose();
            _theme = null;
            _drawn = [];
            _menuOpen = false;
        }
    }

    private TrayItem[] ReadMenu()
    {
        try { if (Menu?.Invoke() is { Length: > 0 } items) return items; }
        catch (Exception ex) { WebUi.WebUiServer.LogEvent("[TRAY] No se pudo leer el estado para el menú: " + ex.Message); }
        // Abrir y salir tienen que estar siempre, también mientras arranca.
        return [new("Abrir QuicNet", () => { _open(null); return Task.CompletedTask; }) { Default = true }, TrayItem.Separator,
            new("Salir de QuicNet", () => { _exit(); return Task.CompletedTask; })];
    }

    // Las acciones no ocupan el hilo del icono: por él pasan los avisos.
    private void Run(TrayItem item) => _ = Task.Run(async () =>
    {
        try { if (item.Run != null) await item.Run().ConfigureAwait(false); }
        catch (Exception ex)
        {
            WebUi.WebUiServer.LogEvent($"[TRAY] {item.Text}: {ex.Message}");
            Notify("QuicNet", ex.Message, "/");
        }
    });

    internal static nint CreateMenu(TrayItem[] items, List<TrayItem> commands)
    {
        nint menu = CreatePopupMenu();
        foreach (var item in items)
        {
            if (item.Text == null) { AppendMenu(menu, SeparatorLine, 0, null); continue; }
            string text = MenuText(item.Text);
            if (item.Children is { } children)
            {
                AppendMenu(menu, Popup, (nuint)CreateMenu(children, commands), text);
                continue;
            }
            if (item.Run == null) { AppendMenu(menu, Grayed, 0, text); continue; }
            commands.Add(item);
            AppendMenu(menu, item.Checked ? CheckMark : 0, (nuint)commands.Count, text);
            if (item.Default) SetMenuDefaultItem(menu, (uint)commands.Count, 0);
        }
        return menu;
    }

    // El nombre lo elige el contacto: ni atajos con «&», ni columnas con tabuladores, ni texto que invierta la línea.
    internal static string MenuText(string text) => CleanText(text).Replace("&", "&&");

    internal static string CleanText(string text)
    {
        var clean = new System.Text.StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069 or 0x200E or 0x200F) continue;
            if (clean.Length >= MaxMenuText) { clean.Append('…'); break; }
            clean.Append(System.Text.Rune.IsControl(rune) ? " " : rune.ToString());
        }
        return clean.ToString();
    }

    // Si algo falla, el menú sale con el aspecto normal de Windows.
    internal void PrepareTheme(nint window, nint menu, TrayItem[] items)
    {
        if (!TrayMenuTheme.Allowed) return;
        try
        {
            _theme = new(TorColors?.Invoke() == true, GetDpiForWindow(window));
            Style(menu, items);
        }
        catch (Exception ex)
        {
            QuicPunch.QuicPunchLog.Recovered("Tray menu theme not available", ex);
        }
    }

    private void Style(nint menu, TrayItem[] lines)
    {
        var look = new MenuLook { Size = (uint)Marshal.SizeOf<MenuLook>(), Mask = 0x2, Background = _theme!.Background };
        SetMenuInfo(menu, ref look);
        for (int i = 0; i < lines.Length; i++)
        {
            _drawn.Add(lines[i]);
            // El texto sigue en el menú: lo leen los lectores de pantalla.
            var info = new MenuLine
            {
                Size = (uint)Marshal.SizeOf<MenuLine>(), Mask = 0x100 | 0x20,
                Type = 0x100 | (lines[i].Text == null ? SeparatorLine : 0), Data = (nuint)_drawn.Count
            };
            SetMenuItemInfo(menu, (uint)i, true, ref info);
            if (lines[i].Children is { } children) Style(GetSubMenu(menu, i), children);
        }
    }

    // WM_MEASUREITEM y WM_DRAWITEM
    private bool HandleMenuDrawing(uint message, nint data)
    {
        if (_theme is not { } theme || message is not (0x002C or 0x002B)) return false;
        if (message == 0x002C)
        {
            var measure = Marshal.PtrToStructure<MeasureLine>(data);
            if (measure.Type != 1 || Line(measure.Data) is not { } line) return false;
            var (width, height) = theme.Measure(line);
            // Windows reserva además el hueco de su marca de verificación.
            measure.Width = (uint)Math.Max(1, width - GetSystemMetrics(71));
            measure.Height = (uint)height;
            Marshal.StructureToPtr(measure, data, false);
            return true;
        }
        var draw = Marshal.PtrToStructure<DrawLine>(data);
        if (draw.Type != 1 || Line(draw.Data) is not { } item) return false;
        theme.Draw(draw.Context, draw.Area, item, selected: (draw.State & 1) != 0);
        return true;

        TrayItem? Line(nuint index) => index >= 1 && index <= (nuint)_drawn.Count ? _drawn[(int)index - 1] : null;
    }

    private nint MenuCreated(int code, nuint window, nint data)
    {
        if (code == 3 && _theme != null) // HCBT_CREATEWND
        {
            var name = new char[8];
            int length = GetClassName((nint)window, name, name.Length);
            if (name.AsSpan(0, length).SequenceEqual("#32768") && !_menuWindows.ContainsKey((nint)window))
                _menuWindows[(nint)window] = SetWindowLongPtr((nint)window, -4, Marshal.GetFunctionPointerForDelegate(_menuProcedure));
        }
        return CallNextHookEx(0, code, window, data);
    }

    private nint HandleMenuWindow(nint window, uint message, nuint wparam, nint lparam)
    {
        if (!_menuWindows.TryGetValue(window, out nint original)) return DefWindowProc(window, message, wparam, lparam);
        if (message == 0x0085 && _theme is { } theme) // WM_NCPAINT
        {
            theme.Shape(window); // Antes, la ventana aún no admite esquinas ni color de borde.
            theme.PaintFrame(window, 0);
            return 0;
        }
        if (message == 0x0082) // WM_NCDESTROY
        {
            _menuWindows.Remove(window);
            SetWindowLongPtr(window, -4, original);
        }
        nint result = CallWindowProc(original, window, message, wparam, lparam);
        // WM_PRINT: la animación de apertura pide el marco aparte.
        if (message == 0x0317) _theme?.PaintFrame(window, (nint)wparam);
        return result;
    }

    private delegate nint HookProc(int code, nuint wparam, nint lparam);
    [StructLayout(LayoutKind.Sequential)] private struct MenuLook { public uint Size, Mask, Style, MaxHeight; public nint Background; public uint Help; public nuint Data; }
    [StructLayout(LayoutKind.Sequential)] private struct MenuLine { public uint Size, Mask, Type, State, Id; public nint SubMenu, CheckedMark, UncheckedMark; public nuint Data; public nint Text; public uint Length; public nint Bitmap; }
    [StructLayout(LayoutKind.Sequential)] private struct MeasureLine { public uint Type, Control, Id, Width, Height; public nuint Data; }
    [StructLayout(LayoutKind.Sequential)] private struct DrawLine { public uint Type, Control, Id, Action, State; public nint Window, Context; public TrayMenuTheme.Rect Area; public nuint Data; }
    [DllImport("user32.dll")] private static extern bool SetMenuInfo(nint menu, ref MenuLook look);
    [DllImport("user32.dll", EntryPoint = "SetMenuItemInfoW", ExactSpelling = true)] private static extern bool SetMenuItemInfo(nint menu, uint item, bool byPosition, ref MenuLine line);
    [DllImport("user32.dll")] private static extern nint GetSubMenu(nint menu, int position);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetClassName(nint window, [Out] char[] name, int length);
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", ExactSpelling = true)] private static extern nint SetWindowsHookEx(int kind, HookProc procedure, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nuint wparam, nint lparam);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", ExactSpelling = true)] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll", EntryPoint = "CallWindowProcW", ExactSpelling = true)] private static extern nint CallWindowProc(nint procedure, nint window, uint message, nuint wparam, nint lparam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern bool SetMenuDefaultItem(nint menu, uint item, uint byPosition);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint window, nint rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] internal static extern bool DestroyMenu(nint menu);
}
