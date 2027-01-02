// Ventana de llamada entrante de Windows: quién llama, Rechazar y Contestar, encima de lo demás y sin quitar el teclado a nadie.
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace QuicNet;

/// <summary>One window for each call that is ringing. The buttons are real ones, so a screen reader finds them.</summary>
internal sealed class WindowsCallWindow
{
    private const int Width = 344, Height = 132, Margin = 16, Avatar = 44, ButtonTop = 76, ButtonHeight = 40, Gap = 10, Radius = 8;
    internal const int AnswerId = 1, DeclineId = 2;
    private const uint AnswerColor = 0x087D49, DeclineColor = 0xC52D3E;
    private const string ClassName = "QuicNet.IncomingCall";

    private static readonly ConcurrentDictionary<nint, WindowsCallWindow> Windows = new();
    private static readonly WndProc Procedure = Handle;
    private static readonly Lazy<bool> Registered = new(() =>
    {
        var cls = new WindowClass
        {
            Size = (uint)Marshal.SizeOf<WindowClass>(), Procedure = Marshal.GetFunctionPointerForDelegate(Procedure),
            Name = ClassName, Instance = GetModuleHandle(null), Cursor = LoadCursor(0, 32512)
        };
        return RegisterClassEx(ref cls) != 0;
    });

    private readonly string _title, _message;
    private readonly Action<bool> _answer;
    private readonly TrayMenuTheme.Palette _palette;
    private readonly TaskCompletionSource<WindowsCallWindow> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private float _scale = 1;
    private nint _name, _text, _strong, _surface, _photo;
    private readonly string? _picture;
    private int _slot, _answered;
    internal nint Window { get; private set; }

    /// <summary>A game or a presentation fills the screen. Windows holds its own notices then, and so does the call.</summary>
    internal static bool Busy => SHQueryUserNotificationState(out int state) == 0 && state is 3 or 4;

    private WindowsCallWindow(string title, string message, bool tor, Action<bool> answer, string? picture)
    {
        _title = title; _message = message; _answer = answer; _picture = picture;
        _palette = tor ? TrayMenuTheme.Tor : TrayMenuTheme.Direct;
    }

    /// <summary>Ends when the window is on the screen, so that closing it always finds it.</summary>
    internal static Task<WindowsCallWindow> ShowAsync(string title, string message, bool tor, Action<bool> answer, string? picture = null)
    {
        var window = new WindowsCallWindow(title, message, tor, answer, picture);
        new Thread(window.Run) { IsBackground = true, Name = "QuicNet incoming call" }.Start();
        return window._ready.Task;
    }

    internal void Close() { if (Window is not 0 and var window) PostMessage(window, 0x0010, 0, 0); }

    private int Px(float value) => (int)MathF.Round(value * _scale);
    private nint Font(int size, int weight) => CreateFont(-Px(size), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");

    private void Run()
    {
        try
        {
            TrayMenuTheme.EnsureGraphics();
            if (_picture != null && GdipLoadImageFromFile(_picture, out _photo) != 0) _photo = 0;
            if (!Registered.Value) throw new InvalidOperationException("Windows no ha creado la ventana de llamada.");
            // TOPMOST | TOOLWINDOW | NOACTIVATE, POPUP | CLIPCHILDREN
            Window = CreateWindowEx(0x08000088, ClassName, "Llamada de " + _title, 0x82000000, 0, 0, 0, 0, 0, 0, GetModuleHandle(null), 0);
            if (Window == 0) throw new InvalidOperationException("Windows no ha creado la ventana de llamada.");
            _scale = Math.Max(96, GetDpiForWindow(Window)) / 96f;
            (_name, _text, _strong) = (Font(16, 600), Font(13, 400), Font(14, 600));
            _surface = CreateSolidBrush(TrayMenuTheme.ColorRef(_palette.Surface));
            int button = (Width - 2 * Margin - Gap) / 2;
            AddButton("Rechazar", DeclineId, Margin, button);
            AddButton("Contestar", AnswerId, Margin + button + Gap, button);
            Place();
            uint round = 2, border = TrayMenuTheme.ColorRef(_palette.Border);
            DwmSetWindowAttribute(Window, 33, ref round, 4);
            DwmSetWindowAttribute(Window, 34, ref border, 4);
            ShowWindow(Window, 4); // SHOWNOACTIVATE
            UpdateWindow(Window);
            _ready.TrySetResult(this);
            while (GetMessage(out var message, 0, 0, 0) > 0)
            {
                if (IsDialogMessage(Window, ref message)) continue;
                TranslateMessage(ref message); DispatchMessage(ref message);
            }
        }
        catch (Exception ex) { _ready.TrySetException(ex); }
        finally
        {
            Windows.TryRemove(Window, out _);
            Window = 0;
            foreach (nint handle in new[] { _name, _text, _strong, _surface }) if (handle != 0) DeleteObject(handle);
            if (_photo != 0) GdipDisposeImage(_photo);
        }
    }

    // Varias llamadas a la vez se apilan desde la esquina, cada una en el primer hueco libre.
    private void Place()
    {
        lock (Windows)
        {
            var used = Windows.Values.Select(other => other._slot).ToHashSet();
            while (used.Contains(_slot)) _slot++;
            Windows[Window] = this;
        }
        SystemParametersInfo(0x0030, 0, out var area, 0); // Work area: without the taskbar.
        int width = Px(Width), height = Px(Height), gap = Px(12);
        SetWindowPos(Window, -1, area.Right - width - gap, area.Bottom - (height + gap) * (_slot + 1), width, height, 0x0010);
    }

    private void AddButton(string text, int id, int x, int width) =>
        // CHILD | VISIBLE | TABSTOP | OWNERDRAW
        SendMessage(CreateWindowEx(0, "BUTTON", text, 0x5001000B, Px(x), Px(ButtonTop), Px(width), Px(ButtonHeight), Window, id, GetModuleHandle(null), 0),
            0x0030, _strong, 0);

    private static nint Handle(nint window, uint message, nuint wparam, nint lparam)
    {
        if (Windows.TryGetValue(window, out var call))
            try
            {
                switch (message)
                {
                    case 0x000F: call.Paint(window); return 0;
                    case 0x0014: return 1; // The background is painted with the rest, without flicker.
                    case 0x002B: call.PaintButton(Marshal.PtrToStructure<DrawItem>(lparam)); return 1;
                    case 0x0021: return 3; // MA_NOACTIVATE: the click works and the keyboard stays where it was.
                    case 0x0111 when (int)(wparam & 0xFFFF) is var id && (id is AnswerId or DeclineId) && (wparam >> 16 & 0xFFFF) == 0:
                        if (Interlocked.Exchange(ref call._answered, 1) == 0) { ShowWindow(window, 0); _ = Task.Run(() => call._answer(id == AnswerId)); }
                        return 0;
                    case 0x0002: PostQuitMessage(0); return 0;
                }
            }
            catch (Exception ex) { WebUi.WebUiServer.LogEvent("[NOTIFICATIONS] Ventana de llamada: " + ex.Message); }
        return DefWindowProc(window, message, wparam, lparam);
    }

    private void Paint(nint window)
    {
        nint target = BeginPaint(window, out var paint);
        int width = Px(Width), height = Px(Height), avatar = Px(Avatar), margin = Px(Margin);
        nint canvas = CreateCompatibleDC(target), bitmap = CreateCompatibleBitmap(target, width, height), previous = SelectObject(canvas, bitmap);
        try
        {
            var all = new TrayMenuTheme.Rect { Right = width, Bottom = height };
            FillRect(canvas, ref all, _surface);
            Draw(canvas, graphics =>
            {
                GdipSetInterpolationMode(graphics, 7);
                if (_photo != 0 && GdipDrawImageRectI(graphics, _photo, margin, margin, avatar, avatar) == 0) return;
                TrayMenuTheme.FillRounded(graphics, margin, margin, avatar, avatar, avatar / 2f - 0.5f, _palette.Hover);
                float icon = Px(22);
                TrayMenuTheme.Stroke(graphics, TrayMenuIcons.Contact, margin + (avatar - icon) / 2, margin + (avatar - icon) / 2, icon, _palette.Accent);
            });
            int left = margin + avatar + Px(12), right = width - margin;
            Write(canvas, _title, _name, _palette.Text, new() { Left = left, Right = right, Top = margin, Bottom = margin + Px(24) }, 0);
            Write(canvas, _message, _text, _palette.Muted, new() { Left = left, Right = right, Top = margin + Px(24), Bottom = margin + avatar }, 0);
            BitBlt(target, 0, 0, width, height, canvas, 0, 0, 0x00CC0020);
        }
        finally { SelectObject(canvas, previous); DeleteObject(bitmap); DeleteDC(canvas); EndPaint(window, ref paint); }
    }

    private void PaintButton(DrawItem item)
    {
        bool answer = item.Id == AnswerId, pressed = (item.State & 1) != 0, focused = (item.State & 0x10) != 0;
        int width = item.Area.Right - item.Area.Left, height = item.Area.Bottom - item.Area.Top;
        FillRect(item.Context, ref item.Area, _surface);
        string text = answer ? "Contestar" : "Rechazar";
        nint font = SelectObject(item.Context, _strong);
        var size = new TrayMenuTheme.Rect();
        DrawText(item.Context, text, -1, ref size, 0x20 | 0x400);
        SelectObject(item.Context, font);
        int icon = Px(18), start = (width - icon - Px(8) - size.Right) / 2;
        uint color = answer ? AnswerColor : DeclineColor;
        Draw(item.Context, graphics =>
        {
            if (focused) TrayMenuTheme.FillRounded(graphics, 0, 0, width, height, Px(Radius), _palette.Text);
            int edge = focused ? Px(2) : 0;
            // A darker shade while it is held down.
            TrayMenuTheme.FillRounded(graphics, edge, edge, width - 2 * edge, height - 2 * edge, Px(Radius), pressed ? color >> 1 & 0x7F7F7F : color);
            TrayMenuTheme.Stroke(graphics, answer ? TrayMenuIcons.Call : TrayMenuIcons.HangUp, start, (height - icon) / 2f, icon, 0xFFFFFF);
        });
        Write(item.Context, text, _strong, 0xFFFFFF, new() { Left = start + icon + Px(8), Right = width, Bottom = height }, 0);
    }

    private static void Write(nint canvas, string text, nint font, uint color, TrayMenuTheme.Rect bounds, uint format)
    {
        nint previous = SelectObject(canvas, font);
        SetBkMode(canvas, 1);
        SetTextColor(canvas, TrayMenuTheme.ColorRef(color));
        DrawText(canvas, WindowsNotificationIcon.CleanText(text), -1, ref bounds, format | 0x20 | 0x4 | 0x800 | 0x8000); // One line, centred, with an ellipsis.
        SelectObject(canvas, previous);
    }

    private static void Draw(nint canvas, Action<nint> paint)
    {
        if (GdipCreateFromHDC(canvas, out nint graphics) != 0) return;
        try { GdipSetSmoothingMode(graphics, 4); paint(graphics); }
        finally { GdipDeleteGraphics(graphics); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WndProc(nint window, uint message, nuint wparam, nint lparam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass { public uint Size, Style; public nint Procedure; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Background; public string? Menu; public string Name; public nint SmallIcon; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nuint Wparam; public nint Lparam; public uint Time; public Point Point; public uint Private; }
    [StructLayout(LayoutKind.Sequential)] private struct DrawItem { public uint Type, Id, Item, Action, State; public nint Window, Context; public TrayMenuTheme.Rect Area; public nuint Data; }
    [StructLayout(LayoutKind.Sequential)] private unsafe struct PaintData { public nint Context; public int Erase; public TrayMenuTheme.Rect Area; public int Restore, Update; public fixed byte Reserved[32]; }

    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, uint attribute, ref uint value, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern ushort RegisterClassEx(ref WindowClass cls);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW", ExactSpelling = true)] private static extern nint DefWindowProc(nint window, uint message, nuint wparam, nint lparam);
    [DllImport("user32.dll", EntryPoint = "LoadCursorW", ExactSpelling = true)] private static extern nint LoadCursor(nint instance, nint name);
    [DllImport("user32.dll", EntryPoint = "GetMessageW", ExactSpelling = true)] private static extern int GetMessage(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll", EntryPoint = "IsDialogMessageW", ExactSpelling = true)] private static extern bool IsDialogMessage(nint window, ref Message message);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW", ExactSpelling = true)] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true)] private static extern bool PostMessage(nint window, uint message, nuint wparam, nint lparam);
    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)] private static extern nint SendMessage(nint window, uint message, nint wparam, nint lparam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", ExactSpelling = true)] private static extern bool SystemParametersInfo(uint action, uint size, out TrayMenuTheme.Rect value, uint change);
    [DllImport("user32.dll")] private static extern nint BeginPaint(nint window, out PaintData paint);
    [DllImport("user32.dll")] private static extern bool EndPaint(nint window, ref PaintData paint);
    [DllImport("user32.dll")] private static extern int FillRect(nint context, ref TrayMenuTheme.Rect area, nint brush);
    [DllImport("user32.dll", EntryPoint = "DrawTextW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int DrawText(nint context, string text, int length, ref TrayMenuTheme.Rect bounds, uint format);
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
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint context, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint context, uint color);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateFromHDC(nint context, out nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(nint graphics);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipLoadImageFromFile(string path, out nint image);
    [DllImport("gdiplus.dll")] private static extern int GdipDisposeImage(nint image);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawImageRectI(nint graphics, nint image, int x, int y, int width, int height);
    [DllImport("gdiplus.dll")] private static extern int GdipSetInterpolationMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetSmoothingMode(nint graphics, int mode);
}
