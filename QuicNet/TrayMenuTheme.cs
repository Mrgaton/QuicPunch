// Aspecto del menú de la bandeja: paleta, medidas e iconos de context-menu.css, dibujados sobre el menú de Windows.
using System.Globalization;
using System.Runtime.InteropServices;

namespace QuicNet;

/// <summary>Paints the lines of a native menu. Windows keeps the keyboard, the submenus and the screen reader.</summary>
internal sealed class TrayMenuTheme : IDisposable
{
    internal sealed record Palette(uint Surface, uint Hover, uint Text, uint Muted, uint Line, uint Border, uint Accent, uint Danger, uint DangerHover);
    // Los valores de theme.css para la conexión directa y para solo Tor.
    internal static readonly Palette Direct = new(0x152840, 0x27415B, 0xF3F8FF, 0xB2C5D9, 0x314A65, 0x657F9B, 0x80D4FF, 0xFFA7B3, 0x3D252F);
    internal static readonly Palette Tor = new(0x261D32, 0x413052, 0xF6F0FC, 0xC4B6D4, 0x493C58, 0x89769D, 0xCFB4EE, 0xFFA7B3, 0x3D252F);
    private const int RowHeight = 34, HeadingHeight = 30, LineHeight = 11, Inset = 3, Padding = 10, IconSize = 18, Gap = 10, Radius = 7, MinWidth = 208;

    private readonly Palette _palette;
    private readonly float _scale;
    private readonly nint _regular, _strong, _heading;
    internal nint Background { get; }

    internal TrayMenuTheme(bool tor, uint dpi)
    {
        EnsureGraphics();
        _palette = tor ? Tor : Direct;
        _scale = Math.Max(96, dpi) / 96f;
        _regular = Font(14, 400);
        _strong = Font(14, 600);
        _heading = Font(13, 650);
        Background = CreateSolidBrush(ColorRef(_palette.Surface));
    }

    /// <summary>With high contrast the colours are the user's: the menu stays as Windows draws it.</summary>
    internal static bool Allowed
    {
        get
        {
            var contrast = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
            return !SystemParametersInfo(0x0042, contrast.Size, ref contrast, 0) || (contrast.Flags & 1) == 0;
        }
    }

    private int Px(float value) => (int)MathF.Round(value * _scale);
    private nint Font(int size, int weight) => CreateFont(-Px(size), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
    private nint FontFor(TrayItem item) => item.Heading ? _heading : item.Default ? _strong : _regular;
    internal static uint ColorRef(uint rgb) => (rgb & 0xFF) << 16 | rgb & 0xFF00 | rgb >> 16 & 0xFF;

    internal (int Width, int Height) Measure(TrayItem item)
    {
        if (item.Text == null) return (Px(MinWidth), Px(LineHeight));
        nint screen = GetDC(0);
        nint previous = SelectObject(screen, FontFor(item));
        var bounds = new Rect();
        DrawText(screen, WindowsNotificationIcon.CleanText(item.Text), -1, ref bounds, SingleLine | NoPrefix | 0x400);
        SelectObject(screen, previous);
        ReleaseDC(0, screen);
        int width = Px(2 * (Inset + Padding)) + bounds.Right;
        if (!item.Heading) width += Px(IconSize + Gap);
        if (item.Children != null || item.Checked) width += Px(Gap + IconSize);
        return (Math.Max(Px(MinWidth), width), Px(item.Heading ? HeadingHeight : RowHeight));
    }

    internal void Draw(nint target, Rect area, TrayItem item, bool selected)
    {
        int width = area.Right - area.Left, height = area.Bottom - area.Top;
        // En memoria y de una vez: al pasar el ratón no parpadea.
        nint canvas = CreateCompatibleDC(target), bitmap = CreateCompatibleBitmap(target, width, height);
        nint oldBitmap = SelectObject(canvas, bitmap);
        try
        {
            var all = new Rect { Right = width, Bottom = height };
            FillRect(canvas, ref all, Background);
            Paint(canvas, width, height, item, selected);
            BitBlt(target, area.Left, area.Top, width, height, canvas, 0, 0, 0x00CC0020);
        }
        finally { SelectObject(canvas, oldBitmap); DeleteObject(bitmap); DeleteDC(canvas); }
        // Windows dibuja después su propia flecha de submenú, en negro.
        ExcludeClipRect(target, area.Left, area.Top, area.Right, area.Bottom);
    }

    private void Paint(nint canvas, int width, int height, TrayItem item, bool selected)
    {
        if (item.Text == null)
        {
            nint brush = CreateSolidBrush(ColorRef(_palette.Line));
            var line = new Rect { Left = Px(Inset + 8), Right = width - Px(Inset + 8), Top = height / 2 };
            line.Bottom = line.Top + Math.Max(1, Px(1));
            FillRect(canvas, ref line, brush);
            DeleteObject(brush);
            return;
        }

        bool enabled = item.Run != null || item.Children != null;
        uint text = item.Danger ? _palette.Danger : enabled || item.Heading ? _palette.Text : _palette.Muted;
        uint mark = item.Danger ? _palette.Danger : item.Checked ? _palette.Accent : _palette.Muted;
        float left = Px(Inset + Padding), right = width - Px(Inset + Padding), icon = Px(IconSize);
        if (GdipCreateFromHDC(canvas, out nint graphics) == 0)
        {
            GdipSetSmoothingMode(graphics, 4);
            if (selected && enabled)
                FillRounded(graphics, Px(Inset), 0, width - 2 * Px(Inset), height, Px(Radius), item.Danger ? _palette.DangerHover : _palette.Hover);
            float top = (height - icon) / 2f;
            if (item.Icon != null) Stroke(graphics, item.Icon, left, top, icon, mark);
            if (item.Children != null) Stroke(graphics, TrayMenuIcons.Chevron, right - Px(14), (height - Px(14)) / 2f, Px(14), _palette.Muted);
            else if (item.Checked) Stroke(graphics, TrayMenuIcons.Check, right - icon, top, icon, _palette.Accent);
            GdipDeleteGraphics(graphics);
        }

        nint previous = SelectObject(canvas, FontFor(item));
        SetBkMode(canvas, 1);
        SetTextColor(canvas, ColorRef(text));
        var bounds = new Rect
        {
            Left = (int)left + (item.Heading ? 0 : Px(IconSize + Gap)), Right = (int)right, Bottom = height
        };
        DrawText(canvas, WindowsNotificationIcon.CleanText(item.Text), -1, ref bounds, SingleLine | NoPrefix | 0x4);
        SelectObject(canvas, previous);
    }

    /// <summary>The margin around the lines belongs to the window of the menu, and Windows would leave it white.</summary>
    internal void PaintFrame(nint window, nint target)
    {
        nint context = target != 0 ? target : GetWindowDC(window);
        if (context == 0) return;
        GetWindowRect(window, out var outer);
        GetClientRect(window, out var client);
        var origin = new Position();
        ClientToScreen(window, ref origin);
        var all = new Rect { Right = outer.Right - outer.Left, Bottom = outer.Bottom - outer.Top };
        int x = origin.X - outer.Left, y = origin.Y - outer.Top, saved = SaveDC(context);
        ExcludeClipRect(context, x, y, x + client.Right, y + client.Bottom);
        FillRect(context, ref all, Background);
        if (!_roundedByWindows)
        {
            nint border = CreateSolidBrush(ColorRef(_palette.Border));
            FrameRect(context, ref all, border);
            DeleteObject(border);
        }
        RestoreDC(context, saved);
        if (target == 0) ReleaseDC(window, context);
    }

    private bool _roundedByWindows;
    /// <summary>Rounded corners and the border colour, where Windows 11 offers them.</summary>
    internal void Shape(nint window)
    {
        uint round = 2, border = ColorRef(_palette.Border);
        _roundedByWindows = DwmSetWindowAttribute(window, 33, ref round, 4) == 0 && DwmSetWindowAttribute(window, 34, ref border, 4) == 0;
    }

    public void Dispose()
    {
        foreach (nint handle in new[] { _regular, _strong, _heading, Background }) DeleteObject(handle);
    }

    internal static void FillRounded(nint graphics, float x, float y, float width, float height, float radius, uint color)
    {
        float size = radius * 2;
        // El último píxel queda dentro: GDI+ cuenta desde el centro de cada píxel.
        width -= 1; height -= 1;
        GdipCreatePath(0, out nint path);
        GdipAddPathArc(path, x, y, size, size, 180, 90);
        GdipAddPathArc(path, x + width - size, y, size, size, 270, 90);
        GdipAddPathArc(path, x + width - size, y + height - size, size, size, 0, 90);
        GdipAddPathArc(path, x, y + height - size, size, size, 90, 90);
        GdipClosePathFigure(path);
        GdipCreateSolidFill(0xFF000000 | color, out nint brush);
        GdipFillPath(graphics, brush, path);
        GdipDeleteBrush(brush);
        GdipDeletePath(path);
    }

    internal static void Stroke(nint graphics, string icon, float x, float y, float size, uint color)
    {
        float unit = size / 24f;
        GdipCreatePath(0, out nint path);
        float startX = 0, startY = 0, lastX = 0, lastY = 0;
        foreach (var (command, values) in Commands(icon))
        {
            float X(int index) => x + values[index] * unit;
            float Y(int index) => y + values[index + 1] * unit;
            switch (command)
            {
                case 'M':
                    GdipStartPathFigure(path);
                    (startX, startY) = (lastX, lastY) = (X(0), Y(0));
                    break;
                case 'L':
                    GdipAddPathLine(path, lastX, lastY, X(0), Y(0));
                    (lastX, lastY) = (X(0), Y(0));
                    break;
                case 'C':
                    GdipAddPathBezier(path, lastX, lastY, X(0), Y(0), X(2), Y(2), X(4), Y(4));
                    (lastX, lastY) = (X(4), Y(4));
                    break;
                case 'Z':
                    GdipClosePathFigure(path);
                    (lastX, lastY) = (startX, startY);
                    break;
            }
        }
        GdipCreatePen1(0xFF000000 | color, 1.75f * unit, 2, out nint pen);
        GdipSetPenLineCap(pen, 2, 2, 2);
        GdipSetPenLineJoin(pen, 2);
        GdipDrawPath(graphics, pen, path);
        GdipDeletePen(pen);
        GdipDeletePath(path);
    }

    internal static IEnumerable<(char Command, float[] Values)> Commands(string icon)
    {
        for (int i = 0; i < icon.Length;)
        {
            char command = icon[i++];
            int end = icon.AsSpan(i).IndexOfAny("MLCZ");
            end = end < 0 ? icon.Length : i + end;
            yield return (command, icon[i..end].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(value => float.Parse(value, CultureInfo.InvariantCulture)).ToArray());
            i = end;
        }
    }

    private static readonly object GraphicsGate = new();
    private static nuint _graphics;
    internal static void EnsureGraphics()
    {
        lock (GraphicsGate)
        {
            if (_graphics != 0) return;
            var input = new GraphicsStartup { Version = 1 };
            if (GdiplusStartup(out _graphics, ref input, 0) != 0) throw new InvalidOperationException("GDI+ no está disponible.");
        }
    }

    private const uint SingleLine = 0x20, NoPrefix = 0x800;
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Position { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct HighContrast { public uint Size, Flags; public nint Scheme; }
    [StructLayout(LayoutKind.Sequential)] private struct GraphicsStartup { public uint Version; public nint Callback; public int NoThread, NoCodecs; }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", ExactSpelling = true)] private static extern bool SystemParametersInfo(uint action, uint size, ref HighContrast value, uint change);
    [DllImport("user32.dll", EntryPoint = "DrawTextW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int DrawText(nint context, string text, int length, ref Rect bounds, uint format);
    [DllImport("user32.dll")] private static extern int FillRect(nint context, ref Rect area, nint brush);
    [DllImport("user32.dll")] private static extern int FrameRect(nint context, ref Rect area, nint brush);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindowDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint context);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect area);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect area);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Position point);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, uint attribute, ref uint value, uint size);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll", EntryPoint = "CreateFontW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strikeout,
        uint charset, uint outPrecision, uint clipPrecision, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint context, nint handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint context);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint context, int width, int height);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint context);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint target, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint operation);
    [DllImport("gdi32.dll")] private static extern int ExcludeClipRect(nint context, int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int SaveDC(nint context);
    [DllImport("gdi32.dll")] private static extern bool RestoreDC(nint context, int saved);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint context, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint context, uint color);
    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out nuint token, ref GraphicsStartup input, nint output);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateFromHDC(nint context, out nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipSetSmoothingMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePath(int fill, out nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePath(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipStartPathFigure(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipClosePathFigure(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathArc(nint path, float x, float y, float width, float height, float start, float sweep);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathLine(nint path, float x1, float y1, float x2, float y2);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathBezier(nint path, float x1, float y1, float x2, float y2, float x3, float y3, float x4, float y4);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint color, out nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPath(nint graphics, nint brush, nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePen1(uint color, float width, int unit, out nint pen);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePen(nint pen);
    [DllImport("gdiplus.dll", EntryPoint = "GdipSetPenLineCap197819")] private static extern int GdipSetPenLineCap(nint pen, int start, int end, int dash);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPenLineJoin(nint pen, int join);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawPath(nint graphics, nint pen, nint path);
}
