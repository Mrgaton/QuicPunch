using Photino.NET;
using System.Runtime.InteropServices;
using QuicNet.Video;

namespace QuicNet;

internal sealed class WindowsVideoHost(PhotinoWindow window) : INativeVideoHost
{
    private readonly Dictionary<string,nint> _surfaces = new();
    private volatile bool _closed;

    // La ventana va a dejar de existir y una llamada posterior a window.Invoke no volvería nunca.
    internal void Close()
    {
        _closed = true;
        foreach (var surface in _surfaces.Values) NativeMedia.qpv_surface_destroy(surface);
        _surfaces.Clear();
    }

    private Task<T> Invoke<T>(Func<T> action)
    {
        if (_closed) return Task.FromResult(default(T)!);
        var done=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Invoke(()=>{try{done.SetResult(action());}catch(Exception ex){done.SetException(ex);}});
        return done.Task;
    }
    public Task<nint> SurfaceAsync(string peerId,bool probe=false) => Invoke(()=>
    {
        if(probe)return (nint)0; // D3D11 probes do not need a visible swap chain.
        if(_surfaces.TryGetValue(peerId,out var existing))return existing;
        nint surface=NativeMedia.qpv_surface_create(window.WindowHandle);
        if(surface==0)throw new InvalidOperationException("No se pudo crear la superficie nativa de vídeo.");
        _surfaces[peerId]=surface;return surface;
    });
    public async Task LayoutAsync(NativeVideoLayout layout) => await Invoke(()=>
    {
        if(_surfaces.TryGetValue(layout.peerId,out var surface))
        {
            if (!layout.visible || window.Minimized)
                NativeMedia.qpv_surface_layout(surface, 0, 0, 1, 1, 0);
            else
            {
                var area = layout.Viewport();
                NativeMedia.qpv_desktop_surface_crop(surface, area.X, area.Y, area.Width, area.Height, 1,
                    area.Left, area.Top, area.Right, area.Bottom);
                ShowControls(surface, layout, area);
            }
        }
        return true;
    });
    public Task<int> DisplayFpsAsync() => Invoke(() => ScreenCaptureInventory.RefreshRateAt(window.WindowHandle));
    private static void ShowControls(nint surface, NativeVideoLayout layout, NativeVideoViewport area)
    {
        nint region = 0;
        foreach (var control in layout.Controls(area))
        {
            if (region == 0) region = CreateRectRgn(0, 0, area.Width, area.Height);
            nint hole = CreateRectRgn(control.Left, control.Top, control.Right, control.Bottom);
            CombineRgn(region, region, hole, 4); // RGN_DIFF
            DeleteObject(hole);
        }
        // On success the window owns the region. A null region restores the full image.
        if (SetWindowRgn(surface, region, true) == 0 && region != 0) DeleteObject(region);
    }

    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint result, nint first, nint second, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, bool redraw);
    public async Task ReleaseAsync(string peerId) => await Invoke(()=>{if(_surfaces.Remove(peerId,out var surface))NativeMedia.qpv_surface_destroy(surface);return true;});
    public string? HardwareComponent(int codecId,int width,int height) => "D3D11VA";
}
