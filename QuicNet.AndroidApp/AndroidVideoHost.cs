using Android.Graphics;
using Android.Media;
using Android.Views;
using Android.Widget;
using QuicNet.Video;

namespace QuicNet.AndroidApp;

internal sealed class AndroidVideoHost(MainActivity activity, FrameLayout root) : INativeVideoHost
{
    // TextureView is above the WebView. Cut out the individual controls instead
    // of clipping the entire width of the video to the bottom of the toolbar.
    private sealed class VideoLayer(MainActivity owner) : FrameLayout(owner)
    {
        private NativeVideoOverlay[]? _overlays;
        private CursorView? _cursor;
        private double _cursorTime = double.MinValue;
        private float _scale;
        private int _left, _top;

        internal void SetOverlays(NativeVideoLayout layout, int left, int top)
        {
            var controls = layout.overlays?.Where(o => !o.cursor).ToArray();
            bool moved = _scale != (float)layout.scale || _left != left || _top != top;
            (_scale, _left, _top) = ((float)layout.scale, left, top);
            if (moved || !(_overlays ?? []).SequenceEqual(controls ?? []))
            {
                _overlays = controls;
                Invalidate();
            }
            // A layout waits its turn, so the pointer may already be further on.
            if (layout.cursorTime < _cursorTime) return;
            _cursorTime = layout.cursorTime;
            var pointer = layout.overlays?.Cast<NativeVideoOverlay?>().LastOrDefault(o => o!.Value.cursor);
            if (pointer is { } o) Place(o.x, o.y, o.width, o.height, o.outside);
            else if (_cursor != null) _cursor.Visibility = ViewStates.Gone;
        }

        internal void MoveCursor(NativeVideoCursor cursor)
        {
            // The layout decides whether there is a pointer at all.
            if (cursor.time < _cursorTime || _cursor is not { Visibility: ViewStates.Visible }) return;
            _cursorTime = cursor.time;
            Place(cursor.x, cursor.y, cursor.width, cursor.height, cursor.outside);
        }

        private void Place(double x, double y, double width, double height, bool outside)
        {
            if (_cursor == null) AddView(_cursor = new CursorView(owner), new LayoutParams(1, 1));
            int w = Math.Max(1, (int)Math.Ceiling(width * _scale)), h = Math.Max(1, (int)Math.Ceiling(height * _scale));
            if (_cursor.LayoutParameters is not { } size || size.Width != w || size.Height != h)
                _cursor.LayoutParameters = new LayoutParams(w, h);
            _cursor.SetOutside(outside);
            // Only moves what is already drawn: neither the video nor the page is painted again.
            _cursor.TranslationX = (float)x * _scale - _left;
            _cursor.TranslationY = (float)y * _scale - _top;
            _cursor.Visibility = ViewStates.Visible;
        }

        protected override void DispatchDraw(Canvas canvas)
        {
            if (_overlays is not { Length: > 0 } overlays)
            {
                base.DispatchDraw(canvas);
                return;
            }
            int saved = canvas.Save();
            foreach (var o in overlays)
                canvas.ClipOutRect((float)o.x * _scale - _left, (float)o.y * _scale - _top,
                    (float)(o.x + o.width) * _scale - _left, (float)(o.y + o.height) * _scale - _top);
            base.DispatchDraw(canvas);
            canvas.RestoreToCount(saved);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _cursor?.Dispose();
            base.Dispose(disposing);
        }
    }

    // The arrow of remote-gestures.js, with its tip in the top left corner.
    private sealed class CursorView : View
    {
        private static readonly float[] ArrowPoints = [.7f, 19.3f, 5.1f, 15.2f, 8, 22, 11.3f, 20.6f, 8.4f, 13.9f, 14.4f, 13.9f];
        private readonly Paint _paint = new(PaintFlags.AntiAlias) { StrokeJoin = Paint.Join.Round };
        private readonly Android.Graphics.Path _arrow = new();
        private bool _outside;

        internal CursorView(MainActivity owner) : base(owner)
        {
            Clickable = Focusable = false;
            ImportantForAccessibility = ImportantForAccessibility.No;
            _arrow.MoveTo(.7f, .7f);
            for (int i = 0; i < ArrowPoints.Length; i += 2) _arrow.LineTo(ArrowPoints[i], ArrowPoints[i + 1]);
            _arrow.Close();
        }

        internal void SetOutside(bool outside)
        {
            if (_outside == outside) return;
            _outside = outside;
            Invalidate();
        }

        protected override void OnDraw(Canvas canvas)
        {
            canvas.Scale(Width / 16f, Height / 24f);
            _paint.SetStyle(Paint.Style.Fill!);
            _paint.Color = _outside ? Color.Yellow : Color.White;
            canvas.DrawPath(_arrow, _paint);
            _paint.SetStyle(Paint.Style.Stroke!);
            _paint.Color = Color.Black;
            _paint.StrokeWidth = 1.4f;
            canvas.DrawPath(_arrow, _paint);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _paint.Dispose(); _arrow.Dispose(); }
            base.Dispose(disposing);
        }
    }

    // One object for every movement. Creating one each time leaves the garbage collector of Android work that is noticed.
    private sealed class CursorMover(AndroidVideoHost host) : Java.Lang.Object, Java.Lang.IRunnable
    {
        private NativeVideoCursor? _next;
        private int _queued;

        internal void Move(NativeVideoCursor cursor)
        {
            Volatile.Write(ref _next, cursor);
            if (Interlocked.Exchange(ref _queued, 1) == 0) host.PostCursor(this);
        }

        public void Run()
        {
            Interlocked.Exchange(ref _queued, 0);
            if (Interlocked.Exchange(ref _next, null) is { } cursor && host._slots.TryGetValue(cursor.peerId, out var slot))
                slot.Container?.MoveCursor(cursor);
        }
    }

    private sealed class Slot
    {
        internal TextureView? View;
        internal VideoLayer? Container;
        internal Surface? Surface;
        internal SurfaceTexture? Texture;
        internal Callback? Callback;
        internal TaskCompletionSource<nint> Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    // What the panel can reach, not what it is doing now: Android slows it down while nothing moves.
    public Task<int> DisplayFpsAsync() => Task.FromResult((int)Math.Round(
        activity.WindowManager?.DefaultDisplay?.GetSupportedModes()?.Select(mode => mode.RefreshRate).DefaultIfEmpty().Max() ?? 0));

    private sealed class Callback(string id, Slot slot) : Java.Lang.Object, TextureView.ISurfaceTextureListener
    {
        public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height)
        {
            slot.Surface = new Surface(surface);
            slot.Ready.TrySetResult(slot.Surface.Handle);
        }
        public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height) { }
        public void OnSurfaceTextureUpdated(SurfaceTexture surface) { }
        public bool OnSurfaceTextureDestroyed(SurfaceTexture surface)
        {
            NativeVideoRuntime.Instance.StopDecoder(id);
            slot.Surface?.Release();
            slot.Surface?.Dispose();
            slot.Surface = null;
            _ = NativeVideoRuntime.Instance.StopAsync(id);
            return true;
        }
    }
    private readonly Dictionary<string,Slot> _slots=[];
    private bool _nativeInitialized;
    private CursorMover? _mover;

    private void PostCursor(CursorMover mover) => root.Post(mover);

    public void MoveCursor(NativeVideoCursor cursor) =>
        LazyInitializer.EnsureInitialized(ref _mover, () => new CursorMover(this)).Move(cursor);
    private Task<T> UI<T>(Func<T> action)
    {
        var done=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.RunOnUiThread(()=>{try{done.TrySetResult(action());}catch(Exception ex){done.TrySetException(ex);}});return done.Task;
    }
    public async Task<nint> SurfaceAsync(string peerId,bool probe=false)
    {
        var slot=await UI(()=>
        {
            if (!_nativeInitialized)
            {
                NativeMedia.qpv_android_init(Android.Runtime.JNIEnv.Handle);
                _nativeInitialized = true;
            }
            if(_slots.TryGetValue(peerId,out var found))return found;
            var item=new Slot();_slots[peerId]=item;
            if(probe){item.Texture=new SurfaceTexture(false);item.Texture.SetDefaultBufferSize(320,180);item.Surface=new Surface(item.Texture);item.Ready.TrySetResult(item.Surface.Handle);}
            else {
                // A TextureView obeys the container's clip when the zoomed video extends
                // past the viewport or the controls, and leaves input to the WebView.
                item.View = new TextureView(activity) { PivotX = 0, PivotY = 0, Clickable = false, Focusable = false };
                item.Callback = new Callback(peerId, item);
                item.View.SurfaceTextureListener = item.Callback;
                item.Container=new VideoLayer(activity);item.Container.SetClipChildren(true);item.Container.SetClipToPadding(true);
                item.Container.AddView(item.View,new FrameLayout.LayoutParams(1,1));
                root.AddView(item.Container,new FrameLayout.LayoutParams(1,1));
            }
            return item;
        });
        return await slot.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
    public async Task LayoutAsync(NativeVideoLayout layout)=>await UI(()=>
    {
        if (!_slots.TryGetValue(layout.peerId, out var slot) || slot.View is not { } view)
            return true;
        var container = slot.Container!;
        // Hiding keeps the decoder surface attached and avoids a buffer resize.
        container.TranslationX = layout.visible ? 0 : -100000;
        if (!layout.visible) return true;

        // Both the WebView and the native video use the same inset-adjusted root.
        double scale = layout.scale;
        int left = (int)Math.Round((layout.x + Math.Clamp(layout.clipX, 0, layout.width)) * scale);
        int top = (int)Math.Round((layout.y + Math.Clamp(layout.clipY, 0, layout.height)) * scale);
        int cw = Math.Max(1, (int)Math.Round((layout.clipWidth < 0 ? layout.width : Math.Clamp(layout.clipWidth, 0, layout.width)) * scale));
        int ch = Math.Max(1, (int)Math.Round((layout.clipHeight < 0 ? layout.height : Math.Clamp(layout.clipHeight, 0, layout.height)) * scale));
        container.SetOverlays(layout, left, top);
        if (container.LayoutParameters is not FrameLayout.LayoutParams bounds ||
            bounds.Width != cw || bounds.Height != ch || bounds.LeftMargin != left || bounds.TopMargin != top)
            container.LayoutParameters = new FrameLayout.LayoutParams(cw, ch) { LeftMargin = left, TopMargin = top };

        int width = Math.Max(1, (int)Math.Round(layout.width * scale / layout.zoom));
        int height = Math.Max(1, (int)Math.Round(layout.height * scale / layout.zoom));
        if (view.LayoutParameters!.Width != width || view.LayoutParameters.Height != height)
            view.LayoutParameters = new FrameLayout.LayoutParams(width, height);
        view.TranslationX = (float)(layout.x * scale - left);
        view.TranslationY = (float)(layout.y * scale - top);
        view.ScaleX = (float)(layout.width * scale / width);
        view.ScaleY = (float)(layout.height * scale / height);
        return true;
    });
    public async Task ReleaseAsync(string peerId)=>await UI(()=>
    {
        if(_slots.Remove(peerId,out var slot)){
            if (slot.View is { } view)
            {
                view.SurfaceTextureListener = null;
                root.RemoveView(slot.Container);
                view.Dispose();
                slot.Container?.Dispose();
                slot.Callback?.Dispose();
            }
            slot.Surface?.Release();
            slot.Surface?.Dispose();
            slot.Texture?.Release();
            slot.Texture?.Dispose();
        }return true;
    });
    public string? HardwareComponent(int codecId,int width,int height) => FindComponent(codecId,width,height,false);

    public VideoPerformanceProfile[] DecoderPerformanceProfiles()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29)) return [];
        using var codecs = new MediaCodecList(MediaCodecListKind.RegularCodecs);
        var profiles = new Dictionary<(byte Codec, int Width, int Height), VideoPerformanceProfile>();
        foreach (var codec in codecs.GetCodecInfos() ?? [])
        {
            if (codec.IsEncoder || !codec.IsHardwareAccelerated) continue;
            var types = codec.GetSupportedTypes() ?? [];
            foreach (byte id in new byte[] { 1, 3, 4, 5 })
            {
                string mime = Mime(id);
                if (!types.Contains(mime)) continue;
                try
                {
                    var video = codec.GetCapabilitiesForType(mime)?.VideoCapabilities;
                    if (video?.SupportedPerformancePoints is not { Count: > 0 } points) continue;
                    foreach ((int width, int height) in new[] { (640, 360), (854, 480), (1280, 720), (1920, 1080), (2560, 1440), (3840, 2160), (7680, 4320) })
                    {
                        var key = (id, width, height);
                        int previous = profiles.TryGetValue(key, out var profile) ? profile.fps : 0;
                        foreach (int fps in new[] { 144, 120, 90, 60, 30, 24, 15 })
                        {
                            if (fps <= previous) break;
                            using var requested = new MediaCodecInfo.VideoCapabilities.PerformancePoint(width, height, fps);
                            if (!video.AreSizeAndRateSupported(width, height, fps) || !points.Any(point => point.Covers(requested))) continue;
                            profiles[key] = new(id, width, height, fps, "hardware", "mediacodec");
                            break;
                        }
                    }
                }
                catch (Java.Lang.Exception) { }
            }
        }
        return profiles.Values.ToArray();
    }

    public bool SupportsLowLatency(string component, int codecId)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30)) return false;
        using var list = new MediaCodecList(MediaCodecListKind.AllCodecs);
        foreach (var codec in list.GetCodecInfos() ?? [])
        {
            if (codec.IsEncoder || codec.Name != component) continue;
            try { return codec.GetCapabilitiesForType(Mime(codecId))?.IsFeatureSupported("low-latency") == true; }
            catch (Java.Lang.Exception) { return false; }
        }
        return false;
    }
    private static string Mime(int codecId) => codecId switch
    {
        1 => "video/avc", 3 => "video/x-vnd.on2.vp9", 4 => "video/av01", 5 => "video/hevc", _ => ""
    };

    internal static string? FindComponent(int codecId,int width,int height,bool encoder)
    {
        string mime = Mime(codecId);
        using var list=new MediaCodecList(MediaCodecListKind.AllCodecs);
        string? fallback = null;
        foreach(var codec in list.GetCodecInfos() ?? [])
        {
            if(codec.IsEncoder!=encoder||!codec.IsHardwareAccelerated||!(codec.GetSupportedTypes() ?? []).Contains(mime))continue;
            try
            {
                var caps = codec.GetCapabilitiesForType(mime);
                if (caps?.VideoCapabilities?.IsSizeSupported(width, height) != true) continue;
                if (encoder || !OperatingSystem.IsAndroidVersionAtLeast(30) || caps.IsFeatureSupported("low-latency")) return codec.Name;
                fallback ??= codec.Name;
            }
            catch (Java.Lang.Exception) { }
        }
        return fallback;
    }

    internal sealed record ScreenEncoderProfile(string Component, int Width, int Height, int Fps, int Bitrate);

    internal static ScreenEncoderProfile? FindScreenEncoder(int codecId, int width, int height, int fps, int bitrate)
    {
        string mime = Mime(codecId);
        using var list = new MediaCodecList(MediaCodecListKind.RegularCodecs);
        var candidates = new List<ScreenEncoderProfile>();
        foreach (var codec in list.GetCodecInfos() ?? [])
        {
            if (!codec.IsEncoder || !codec.IsHardwareAccelerated || !(codec.GetSupportedTypes() ?? []).Contains(mime)) continue;
            try
            {
                var video = codec.GetCapabilitiesForType(mime)?.VideoCapabilities;
                if (video == null) continue;
                foreach (double scale in new[] { 1.0, 0.75, 0.5, 0.375 })
                {
                    int w = (int)(width * scale) / video.WidthAlignment * video.WidthAlignment;
                    int h = (int)(height * scale) / video.HeightAlignment * video.HeightAlignment;
                    if (w < 128 || h < 128 || !video.IsSizeSupported(w, h)) continue;
                    int rate = new[] { fps, 60, 30, 24, 15, 5 }.FirstOrDefault(f =>
                        f <= fps && video.AreSizeAndRateSupported(w, h, f));
                    if (rate == 0) continue;
                    int min = video.BitrateRange?.Lower is Java.Lang.Integer lo ? Math.Max(500_000, lo.IntValue()) : 500_000;
                    int max = video.BitrateRange?.Upper is Java.Lang.Integer hi ? Math.Min(100_000_000, hi.IntValue()) : 100_000_000;
                    if (min <= max) candidates.Add(new(codec.Name!, w, h, rate, Math.Clamp(bitrate, min, max)));
                    if (rate == fps) break;
                }
            }
            catch (Java.Lang.Exception) { }
        }
        return candidates.OrderByDescending(c => c.Fps).ThenByDescending(c => c.Width * c.Height).FirstOrDefault();
    }
}
