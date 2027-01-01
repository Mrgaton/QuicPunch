namespace QuicNet.Video;

internal readonly record struct RemoteInputArea(int X, int Y, int Width, int Height);
internal sealed record RemoteInputMonitor(string name, double x, double y, double width, double height);

internal interface IRemoteInputDevice : IDisposable
{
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
