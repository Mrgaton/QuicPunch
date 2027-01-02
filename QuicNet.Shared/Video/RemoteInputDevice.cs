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

internal interface IRemoteSessionClipboard
{
    Task<string?> ReadAsync();
    Task<bool> WriteAsync(string text, Func<bool> permitted);
}
