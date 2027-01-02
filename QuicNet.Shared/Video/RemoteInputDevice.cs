namespace QuicNet.Video;

internal readonly record struct RemoteInputArea(int X, int Y, int Width, int Height);
internal sealed record RemoteInputMonitor(string name, double x, double y, double width, double height);

/// <summary>What a computer does with the mouse of whoever controls it. The numbers travel to the other side.</summary>
internal enum RemoteMouse
{
    /// <summary>Three buttons and a vertical wheel, always with a position.</summary>
    Basic = 0,
    /// <summary>Also the side buttons, the horizontal wheel and parts of a wheel step.</summary>
    Full = 1,
    /// <summary>Also movements without a position.</summary>
    Captured = 2
}

/// <summary>Joins the parts of a wheel step, for systems that only know whole ones.</summary>
internal struct WheelSteps
{
    private int _rest;
    internal int Add(int delta)
    {
        if (Math.Sign(delta) != Math.Sign(_rest)) _rest = 0;
        _rest += delta;
        int steps = _rest / 120;
        _rest -= steps * 120;
        return steps;
    }
}

internal interface IRemoteInputDevice : IDisposable
{
    RemoteMouse Mouse => RemoteMouse.Basic;
    void Apply(RemoteInputArea area, RemoteDesktopInput input);
    void Release();
    bool StopRequested => false;
    bool KeyboardAvailable => true;
    /// <summary>Holding Ctrl + Alt + F12 on this computer ends the control.</summary>
    bool StopKeys => true;
    /// <summary>Real pointer of this computer in physical pixels, or null if the system has none.</summary>
    (int X, int Y)? Pointer => null;
    /// <summary>Null where the size of the desktop cannot be changed. Disposing the device puts it back.</summary>
    IRemoteDisplayScale? DisplayScale => null;
}

internal interface IPlatformRemoteInput
{
    bool RemoteInputEnabled => true;
    RemoteInputArea? RemoteInputArea { get; }
    IRemoteInputDevice? CreateRemoteInputDevice();
    bool OpenRemoteInputSettings() => false;
}

/// <param name="Sequence">Changes every time something is copied, also when it is the same text.</param>
/// <param name="Text">Null when there is no text, when it must not leave, or when Sequence is the one already known.</param>
/// <param name="Private">The program it was copied from asks that nobody keeps it, as password managers do.</param>
internal sealed record ClipboardContent(long Sequence, string? Text = null, bool Private = false, bool TooLarge = false)
{
    internal const int MaxBytes = 1024 * 1024;
    internal static ClipboardContent Of(long sequence, string? text) => string.IsNullOrEmpty(text) ? new(sequence) :
        text.Length > MaxBytes || System.Text.Encoding.UTF8.GetByteCount(text) > MaxBytes ? new(sequence, TooLarge: true) : new(sequence, text);
}

internal interface IRemoteSessionClipboard
{
    /// <summary>False where the system only lets the program in front read it: then somebody sends it by hand.</summary>
    bool CanWatch => true;
    /// <summary>Null when it cannot be read right now.</summary>
    Task<ClipboardContent?> ReadAsync(long known = -1);
    /// <summary>The sequence that the text has received, or null if it could not be written.</summary>
    Task<long?> WriteAsync(string text, Func<bool> permitted);
}
