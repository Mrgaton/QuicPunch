using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuicNet.Serialization;
using QuicPunch.Helpers;

namespace QuicNet.Video;

internal sealed record NativePlaybackOptions(int bufferMs = 80, int maxQueueFrames = 16, string decoder = "auto")
{
    // Network pacing stays capped at 500 ms. The film delay is a local compressed queue.
    internal const int MaxBufferMs = 500;
    // Without a delay the pictures only wait while they arrive together after a cut, and discarding them would prolong it.
    internal int QueueLimit => bufferMs > MaxBufferMs ? Math.Max(maxQueueFrames, 32 + bufferMs * 120 / 1000) :
        bufferMs == 0 ? Math.Max(maxQueueFrames, 48) : maxQueueFrames;
    internal void Validate() { if ((bufferMs is < 0 or > MaxBufferMs && bufferMs != 5000) || maxQueueFrames is < 2 or > 96 || decoder is not ("auto" or "hardware" or "software")) throw new ArgumentException("Opciones de recepción inválidas."); }
}
// Local presentation geometry only. Overlays never travel to a peer.
internal readonly record struct NativeVideoOverlay(double x, double y, double width, double height, bool cursor, bool outside);
/// <summary>
/// The pointer drawn over a video, in the same coordinates as the overlays. It moves with every touch, so it does not go
/// through the layout, which has to redraw the video. The time orders it with the one that a layout brings.
/// </summary>
internal sealed record NativeVideoCursor(string peerId, double x, double y, double width, double height, bool outside, double time);
internal sealed record NativeVideoLayout(string peerId, double x, double y, double width, double height, bool visible, double scale = 1, double clipX = 0, double clipY = 0, double clipWidth = -1, double clipHeight = -1, double zoom = 1, bool fullScreen = false, bool keepDecoding = false, NativeVideoOverlay[]? overlays = null, bool camera = false, double cursorTime = 0)
{
    // Clip controls to the native child window, in physical pixels.
    internal IEnumerable<(int Left, int Top, int Right, int Bottom)> Controls(NativeVideoViewport area)
    {
        if (overlays == null) yield break;
        foreach (var o in overlays)
        {
            if (o.cursor) continue;
            int left = Math.Max(0, (int)Math.Floor(o.x * scale) - area.X);
            int top = Math.Max(0, (int)Math.Floor(o.y * scale) - area.Y);
            int right = Math.Min(area.Width, (int)Math.Ceiling((o.x + o.width) * scale) - area.X);
            int bottom = Math.Min(area.Height, (int)Math.Ceiling((o.y + o.height) * scale) - area.Y);
            if (right > left && bottom > top) yield return (left, top, right, bottom);
        }
    }

    internal NativeVideoViewport Viewport()
    {
        double left = Math.Clamp(clipX, 0, width);
        double top = Math.Clamp(clipY, 0, height);
        double right = clipWidth < 0 ? width : Math.Clamp(left + clipWidth, left, width);
        double bottom = clipHeight < 0 ? height : Math.Clamp(top + clipHeight, top, height);
        int pixelX = (int)Math.Round((x + left) * scale);
        int pixelY = (int)Math.Round((y + top) * scale);
        return new(pixelX, pixelY, (int)Math.Round((x + right) * scale) - pixelX,
            (int)Math.Round((y + bottom) * scale) - pixelY,
            left / width, top / height, right / width, bottom / height);
    }
}
internal readonly record struct NativeVideoViewport(int X, int Y, int Width, int Height, double Left, double Top, double Right, double Bottom);
internal sealed record NativeDecoderCapability(int codecId, string codec, bool? hardware, bool? software, string status, string reason, int testWidth, int testHeight, string? component = null);
internal sealed record VideoPerformanceProfile(byte codecId, int width, int height, int fps, string mode, string source);
internal sealed record NativeVideoCapabilities(bool available, string engine, uint decoderMask, uint hardwareMask, NativeDecoderCapability[] decoders,
    VideoPerformanceProfile[]? profiles = null, int receiveReportVersion = 0, int displayFps = 0, int timingReportVersion = 0);
internal sealed record VideoReceiverView(int width, int height, bool fullScreen);
internal sealed record NativeVideoState(string peerId, string mode, int width, int height, long decoded, long presented,
    long dropped, double decodeMs, string? error, byte codecId = 0, double fps = 0, long bitrate = 0,
    ScreenReceiveStatistics? timing = null, long generation = 0, VideoReceiverView? view = null, bool bufferLimited = false, double? playoutDelayMs = null);
internal sealed record NativeVideoFixture(int codecId, string codec, int width, int height, string? description, string[] packets);

internal interface INativeVideoHost
{
    Task<nint> SurfaceAsync(string peerId, bool probe = false);
    Task LayoutAsync(NativeVideoLayout layout);
    Task ReleaseAsync(string peerId);
    /// <summary>Only where the pointer is drawn above the page. It must return at once: a newer position is already on its way.</summary>
    void MoveCursor(NativeVideoCursor cursor) { }
    string? HardwareComponent(int codecId, int width, int height);
    bool SupportsLowLatency(string component, int codecId) => false;
    VideoPerformanceProfile[] DecoderPerformanceProfiles() => [];
    /// <summary>How often the screen that shows the video refreshes, or 0 when it is unknown.</summary>
    Task<int> DisplayFpsAsync() => Task.FromResult(0);
}

internal static unsafe class NativeMedia
{
    private const string Library = "nettt_media";
    private static readonly Lazy<nint> LinuxMedia = new(ResolveLinuxMedia);
    static NativeMedia()
    {
        if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            NativeLibrary.SetDllImportResolver(typeof(NativeMedia).Assembly, (name, _, _) => name == Library ? LinuxMedia.Value : 0);
    }

    private static nint ResolveLinuxMedia()
    {
        if (!Environment.IsPrivilegedProcess &&
            Environment.GetEnvironmentVariable("QUICNET_MEDIA_LIBRARY_DIRECTORY") is { Length: > 0 } mediaOverride)
            return LoadLinuxMedia(Path.GetFullPath(mediaOverride));
        // Una ventana no carga MsQuic: las bibliotecas incluidas en el ejecutable se buscan por su cuenta.
        string? directory = Path.GetDirectoryName(QuicPunch.Helpers.MsQuicNativeLoader.LoadedPath) ?? QuicPunch.Helpers.NativeAssetBundle.Prepare();
        if (!string.IsNullOrEmpty(directory) && File.Exists(Path.Combine(directory, "libnettt_media.so")))
            return LoadLinuxMedia(directory);
        return File.Exists(Path.Combine(AppContext.BaseDirectory, "libnettt_media.so")) ? LoadLinuxMedia(AppContext.BaseDirectory) : 0;
    }

    private static nint LoadLinuxMedia(string directory)
    {
        // Preload by absolute path so indirect ELF dependencies also resolve to
        // the selected FFmpeg ABI, regardless of the host's library search path.
        foreach (string name in new[] { "libavutil.so.60", "libavcodec.so.62", "libswscale.so.9" })
        {
            string library = Path.Combine(directory, name);
            if (File.Exists(library)) NativeLibrary.Load(library);
        }
        return NativeLibrary.Load(Path.Combine(directory, "libnettt_media.so"));
    }
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern nint qpv_version();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern nint qpv_error();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern nint qpv_open(int codec, int hardware, int width, int height, byte[]? extra, int length, nint surface, [MarshalAs(UnmanagedType.LPUTF8Str)] string? component);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void qpv_close(nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int qpv_decode(nint decoder, byte* data, int size, long pts, int key, int render);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int qpv_stats(nint decoder, out Statistics stats);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int qpv_present_stats(nint decoder, out long presentUs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int qpv_present_pending(nint decoder, int render);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern nint qpv_surface_create(nint parent);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void qpv_surface_layout(nint surface, int x, int y, int width, int height, int visible);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void qpv_surface_destroy(nint surface);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void qpv_x11_surface_layout(nint surface,
        int x, int y, int width, int height, int visible, int clipX, int clipY, int clipWidth, int clipHeight);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void qpv_x11_exclude(nint surface,
        int x, int y, int width, int height);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void qpv_desktop_surface_crop(nint surface,
        int x, int y, int width, int height, int visible, double left, double top, double right, double bottom);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void qpv_android_init(nint env);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern nint qpv_encoder_open(int codec, int width, int height, int fps, int bitrate, int gop, nint surface, [MarshalAs(UnmanagedType.LPUTF8Str)] string? component, int vbr, int bufferMs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int qpv_encoder_read(nint encoder, byte[] output, int capacity, out long pts, out int key);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int qpv_encoder_request_key(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void qpv_encoder_close(nint encoder);
    internal static string Error => Marshal.PtrToStringUTF8(qpv_error()) ?? "Error del motor FFmpeg";
    private static bool _legacyPresentation;
    internal static bool PresentationState(nint decoder, out long presentUs)
    {
        if (!Volatile.Read(ref _legacyPresentation))
        {
            try { return qpv_present_stats(decoder, out presentUs) != 0; }
            catch (EntryPointNotFoundException) { Volatile.Write(ref _legacyPresentation, true); }
        }
        presentUs = -1;
        return false;
    }
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int qpv_present_again(nint decoder);
    private static bool _legacyRedraw;
    // Draws the last picture again after the surface changed. Libraries without it wait for the next frame.
    internal static int PresentAgain(nint decoder)
    {
        if (OperatingSystem.IsAndroid() || Volatile.Read(ref _legacyRedraw)) return 0;
        try { return qpv_present_again(decoder); }
        catch (EntryPointNotFoundException) { Volatile.Write(ref _legacyRedraw, true); return 0; }
    }
    [StructLayout(LayoutKind.Sequential)] internal struct Statistics
    {
        public int Width, Height, Hardware, Reserved;
        public long Decoded, Presented, Dropped, HardwareFrames, DecodeUs;
    }
    internal static int Decode(nint decoder, ReadOnlySpan<byte> bytes, long pts, bool key, bool render)
    { fixed (byte* data = bytes) return qpv_decode(decoder, data, bytes.Length, pts, key ? 1 : 0, render ? 1 : 0); }
}

// All C/FFmpeg operations for one stream run on one worker, including destruction.
// In particular Android EGL contexts never migrate with async continuations.
internal sealed partial class NativeVideoRuntime : IDisposable
{
    internal static NativeVideoRuntime Instance { get; } = new();
    // All packet producers are serialized by _streamGate. Decoders release memory independently.
    private const int CompressedBudget = 64 * 1024 * 1024;
    private int _queuedBytes;
    private readonly ConcurrentDictionary<string, Receiver> _receivers = new();
    private readonly SemaphoreSlim _probeGate = new(1);
    private readonly object _capabilityGate = new();
    private Task<NativeVideoCapabilities>? _capabilityTask;
    private INativeVideoHost? _host;
    private readonly SemaphoreSlim _lifecycle = new(1);
    private readonly object _streamGate = new();
    private readonly Dictionary<string, StartupFrames> _startupFrames = new();
    private NativePlaybackOptions _playback = new();
    internal NativePlaybackOptions Playback => Volatile.Read(ref _playback);
    internal bool Configure(NativePlaybackOptions value)
    {
        value.Validate();
        var previous = Interlocked.Exchange(ref _playback, value);
        if (previous != value)
        {
            foreach (var receiver in _receivers.Values) receiver.DefaultChanged(previous, value);
            _relay?.Configure(value);
        }
        return previous.bufferMs != value.bufferMs;
    }
    private string? _controlledPeer;
    /// <summary>The computer that this one is controlling. Its screen is shown as soon as it arrives, whatever the margin.</summary>
    internal void SetControlledPeer(Guid? peer)
    {
        string? value = peer?.ToString();
        string? previous = Interlocked.Exchange(ref _controlledPeer, value);
        if (previous == value) return;
        _relay?.SetControlledPeer(peer);
        foreach (string? changed in new[] { previous, value })
            if (changed != null && _receivers.TryGetValue(changed, out var receiver)) receiver.Wake();
    }
    internal bool ConfigureStream(string peer, NativePlaybackOptions? options)
    {
        options?.Validate();
        if (_relay is { } relay) return relay.ConfigureStream(peer, options);
        if (!_receivers.TryGetValue(peer, out var receiver)) return false;
        receiver.ConfigureStream(options);
        return true;
    }

    internal void Detach() { Dispose(); _host = null; }
    internal async Task DetachAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { Detach(); }
        finally { _lifecycle.Release(); }
    }
    internal void StopDecoder(string peer) { if(_receivers.TryRemove(peer,out var receiver))receiver.Dispose(); }
    internal NativeVideoCapabilities Capabilities { get; private set; } = new(false, "FFmpeg nativo", 0, 0, []);
    internal event Action<NativeVideoCapabilities>? CapabilitiesChanged;
    internal event Action<NativeVideoState>? StateChanged;
    internal event Action<Guid>? KeyFrameNeeded;
    internal INativeVideoHost? Host => _host;
    internal void Attach(INativeVideoHost host, bool warmCapabilities = true)
    {
        lock(_capabilityGate) { _host=host; _capabilityTask=null; }
        if (warmCapabilities) _ = EnsureCapabilitiesAsync();
    }

    // Warm once per native host. Joining calls and concurrent readers reuse the same task/result.
    internal Task<NativeVideoCapabilities> EnsureCapabilitiesAsync() => GetCapabilitiesAsync(false);
    internal Task<NativeVideoCapabilities> DetectAsync() => GetCapabilitiesAsync(true);
    private Task<NativeVideoCapabilities> GetCapabilitiesAsync(bool refresh)
    {
        if (_relay is { } relay) return relay.CapabilitiesAsync(refresh);
        lock(_capabilityGate)
        {
            if(_capabilityTask!=null && (!refresh || !_capabilityTask.IsCompleted))return _capabilityTask;
            return _capabilityTask=DetectCoreAsync();
        }
    }

    private async Task<NativeVideoCapabilities> DetectCoreAsync()
    {
        await _probeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var host=_host;
            if (host == null) return Capabilities;
            string version = Marshal.PtrToStringUTF8(NativeMedia.qpv_version()) ?? "";
            using var source = typeof(NativeVideoRuntime).Assembly.GetManifestResourceStream("QuicNet.NativeVideo.Probes.json")
                ?? throw new InvalidDataException("Faltan las muestras de decodificación nativa.");
            var fixtures = JsonSerializer.Deserialize(source, NativeVideoJsonContext.Default.NativeVideoFixtureArray) ?? [];
            var results = new List<NativeDecoderCapability>(); uint mask = 0, hardwareMask = 0;
            foreach (var fixture in fixtures.GroupBy(f => f.codecId).Select(g => g.First()))
            {
                string probeId = "probe-" + fixture.codecId;
                nint surface = await host.SurfaceAsync(probeId, true).ConfigureAwait(false);
                string? component = host.HardwareComponent(fixture.codecId, fixture.width, fixture.height);
                try
                {
                    var hw = await Task.Run(() => Probe(fixture, true, surface, component)).ConfigureAwait(false);
                    var sw = await Task.Run(() => Probe(fixture, false, surface, null)).ConfigureAwait(false);
                    if (hw.Success || sw.Success) mask |= 1u << fixture.codecId;
                    if (hw.Success) hardwareMask |= 1u << fixture.codecId;
                    results.Add(new(fixture.codecId, fixture.codec, hw.Success, sw.Success, hw.Success ? "hardware" : sw.Success ? "software" : "unsupported",
                        hw.Success ? "Fotogramas decodificados por hardware en la muestra indicada; el perfil final se comprueba al iniciar." : sw.Success ? "Decodificación FFmpeg por software comprobada; no garantiza el FPS del perfil final." : hw.Error + " · " + sw.Error,
                        fixture.width, fixture.height, component));
                }
                finally { await host.ReleaseAsync(probeId).ConfigureAwait(false); }
            }
            if(!ReferenceEquals(host,_host))return Capabilities;
            var profiles = host.DecoderPerformanceProfiles().Where(p => (hardwareMask & (1u << p.codecId)) != 0).Take(48).ToArray();
            Capabilities = new(true, "FFmpeg " + version, mask, hardwareMask, results.ToArray(), profiles, receiveReportVersion: 1,
                displayFps: await DisplayFpsAsync(host).ConfigureAwait(false), timingReportVersion: 1);
            CapabilitiesChanged?.Invoke(Capabilities);
        }
        catch (Exception ex)
        {
            Capabilities = new(false, "FFmpeg nativo", 0, 0, [new(0,"runtime",null,null,"unknown",ex.Message,0,0)]);
            CapabilitiesChanged?.Invoke(Capabilities);
        }
        finally { _probeGate.Release(); }
        return Capabilities;
    }

    private long _displayCheckedAt;

    private static async Task<int> DisplayFpsAsync(INativeVideoHost host)
    {
        try { return Math.Clamp(await host.DisplayFpsAsync().ConfigureAwait(false), 0, 1000); }
        catch (Exception ex) { QuicPunch.QuicPunchLog.Info("[NATIVE VIDEO] Display rate: " + ex.Message); return 0; }
    }

    /// <summary>The window may move to a monitor with another rate. The senders choose theirs with it.</summary>
    private async Task RefreshDisplayFpsAsync(INativeVideoHost host)
    {
        long now = Stopwatch.GetTimestamp();
        if (_displayCheckedAt != 0 && Stopwatch.GetElapsedTime(_displayCheckedAt, now).TotalSeconds < 1) return;
        _displayCheckedAt = now;
        int fps = await DisplayFpsAsync(host).ConfigureAwait(false);
        NativeVideoCapabilities changed;
        lock (_capabilityGate)
        {
            if (!ReferenceEquals(host, _host) || _capabilityTask is not { IsCompletedSuccessfully: true } || !Capabilities.available || Capabilities.displayFps == fps) return;
            Capabilities = changed = Capabilities with { displayFps = fps };
            _capabilityTask = Task.FromResult(changed);
        }
        CapabilitiesChanged?.Invoke(changed);
    }

    internal static (bool Success, string Error) Probe(NativeVideoFixture fixture, bool hardware, nint surface, string? component)
    {
        byte[]? extra = fixture.description == null ? null : Convert.FromBase64String(fixture.description);
        nint handle = NativeMedia.qpv_open(fixture.codecId, hardware ? 1 : 0, fixture.width, fixture.height, extra, extra?.Length ?? 0, surface, component);
        if (handle == 0) return (false, NativeMedia.Error);
        try
        {
            foreach (string encoded in fixture.packets)
            {
                byte[] packet = Convert.FromBase64String(encoded); var parsed = Parse(packet);
                if (NativeMedia.Decode(handle, packet.AsSpan(parsed.Offset), parsed.Timestamp, parsed.Key, false) < 0) return (false, NativeMedia.Error);
            }
            for (int i = 0; i < 20; i++)
            {
                NativeMedia.qpv_stats(handle, out var stats);
                if (stats.Decoded > 0) return (!hardware || stats.HardwareFrames > 0, hardware && stats.HardwareFrames == 0 ? "No produjo frames de hardware." : "");
                Thread.Sleep(5);
                if (NativeMedia.Decode(handle, [], 0, false, false) < 0) return (false, NativeMedia.Error);
            }
            return (false, "El decoder no produjo fotogramas dentro del plazo de prueba.");
        }
        finally { NativeMedia.qpv_close(handle); }
    }

    internal void MoveCursor(NativeVideoCursor cursor)
    {
        if (!double.IsFinite(cursor.x + cursor.y + cursor.width + cursor.height + cursor.time) || Math.Abs(cursor.x) > 32768 ||
            Math.Abs(cursor.y) > 32768 || cursor.width is <= 0 or > 256 || cursor.height is <= 0 or > 256) return;
        if (_relay is { } relay) relay.MoveCursor(cursor);
        else if (_receivers.ContainsKey(cursor.peerId)) _host?.MoveCursor(cursor);
    }

    internal async Task LayoutAsync(NativeVideoLayout layout)
    {
        if (_relay is { } relay)
        {
            await relay.LayoutAsync(layout).ConfigureAwait(false);
            return;
        }
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try {
        if (_host == null) return;
        if (layout.peerId != "local" && !Guid.TryParse(layout.peerId, out _)) throw new ArgumentException("Pista inválida.");
        if (!double.IsFinite(layout.x + layout.y + layout.width + layout.height + layout.scale +
                layout.clipX + layout.clipY + layout.clipWidth + layout.clipHeight + layout.zoom + layout.cursorTime) ||
            layout.width < 0 || layout.height < 0 || layout.width > 1e12 || layout.height > 1e12 ||
            Math.Abs(layout.x) > 1e12 || Math.Abs(layout.y) > 1e12 || layout.scale is < .25 or > 8 || layout.zoom < 1)
            throw new ArgumentException("Geometría inválida.");
        if (layout.overlays is { } overlays && (overlays.Length > 16 || overlays.Any(o =>
            !double.IsFinite(o.x + o.y + o.width + o.height) || Math.Abs(o.x) > 32768 || Math.Abs(o.y) > 32768 ||
            o.width is <= 0 or > 32768 || o.height is <= 0 or > 32768)))
            throw new ArgumentException("Superposición de vídeo inválida.");
        if (layout.visible)
        {
            double clipWidth = layout.clipWidth < 0 ? layout.width : layout.clipWidth;
            double clipHeight = layout.clipHeight < 0 ? layout.height : layout.clipHeight;
            if (layout.width < 1 || layout.height < 1 || clipWidth * layout.scale > 16384 || clipHeight * layout.scale > 16384 ||
                Math.Abs(layout.x + Math.Clamp(layout.clipX, 0, layout.width)) * layout.scale > 32768 ||
                Math.Abs(layout.y + Math.Clamp(layout.clipY, 0, layout.height)) * layout.scale > 32768)
                throw new ArgumentException("Área visible de vídeo inválida.");
        }
        if (!_receivers.ContainsKey(layout.peerId) && layout.visible)
        {
            nint surface = await _host.SurfaceAsync(layout.peerId).ConfigureAwait(false);
            await _host.LayoutAsync(layout).ConfigureAwait(false);
            var receiver = new Receiver(this, layout.peerId, surface);
            receiver.SetLayout(layout);
            lock (_streamGate)
            {
                if (_receivers.TryAdd(layout.peerId, receiver))
                {
                    if (_startupFrames.Remove(layout.peerId, out var pending) &&
                        Stopwatch.GetElapsedTime(pending.Time) < TimeSpan.FromSeconds(2))
                        receiver.Prime(pending);
                }
                else receiver.Dispose();
            }
        }
        else
        {
            await _host.LayoutAsync(layout).ConfigureAwait(false);
            if (_receivers.TryGetValue(layout.peerId, out var stream)) stream.SetLayout(layout);
        }
        if (layout.visible) await RefreshDisplayFpsAsync(_host).ConfigureAwait(false);
        } finally { _lifecycle.Release(); }
    }
    internal void Enqueue(Guid peer, byte codec, byte[] packet)
    {
        if (_relay is { } relay)
        {
            relay.Enqueue(peer, codec, packet);
            return;
        }
        string id = peer == Guid.Empty ? "local" : peer.ToString();
        lock (_streamGate)
        {
            if (_receivers.TryGetValue(id, out var receiver)) receiver.Enqueue(codec, packet);
            else if (_host != null && packet.Length is > 0 and <= 2 * 1024 * 1024)
            {
                if ((packet[0] & 1) == 0)
                {
                    if (_startupFrames.TryGetValue(id, out var pending)) pending.Append(packet);
                    return;
                }
                if (_startupFrames.Count >= 16)
                    foreach (var expired in _startupFrames.Where(p => Stopwatch.GetElapsedTime(p.Value.Time) >= TimeSpan.FromSeconds(2)).Select(p => p.Key).ToArray())
                        _startupFrames.Remove(expired);
                if (_startupFrames.Count < 16 || _startupFrames.ContainsKey(id))
                    _startupFrames[id] = new(codec, packet);
            }
        }
    }
    internal async Task StopAsync(string peer)
    {
        if (_relay is { } relay)
        {
            await relay.StopAsync(peer).ConfigureAwait(false);
            return;
        }
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try {
            Receiver? receiver;
            lock (_streamGate)
            {
                _startupFrames.Remove(peer);
                _receivers.TryRemove(peer, out receiver);
            }
            if (receiver != null) await Task.Run(receiver.Dispose).ConfigureAwait(false);
            if (_host != null) await _host.ReleaseAsync(peer).ConfigureAwait(false);
        } finally { _lifecycle.Release(); }
    }
    internal NativeVideoState[] States => _relay is { } relay ? relay.States : _receivers.Values.Select(r => r.State).ToArray();
    // Requests only read the warmed codec inventory. Exact profiles are validated by playback,
    // never by allocating a decoder/surface on another participant's request.
    internal Task<(bool Supported,string Mode,string Reason)> CheckProfileAsync(string codec,int width,int height,string? description)
    {
        int id=codec?.StartsWith("avc",StringComparison.Ordinal)==true?1:codec?.StartsWith("hvc",StringComparison.Ordinal)==true||codec?.StartsWith("hev",StringComparison.Ordinal)==true?5:codec?.StartsWith("vp09",StringComparison.Ordinal)==true?3:codec?.StartsWith("av01",StringComparison.Ordinal)==true?4:0;
        (bool,string,string) result;
        if(id==0||width<2||height<2||width>7680||height>4320||description?.Length>87384)
            result=(false,"invalid","Perfil fuera de los límites del motor.");
        else
        {
            var capability=Capabilities.decoders.FirstOrDefault(c=>c.codecId==id);
            bool supported=capability?.hardware==true||capability?.software==true;
            result=(supported,capability?.hardware==true?"native-hardware":capability?.software==true?"native-software":capability==null?"pending":"unsupported",
                supported?"Códec disponible según la prueba local en caché. El perfil y su rendimiento se confirman al recibir los primeros fotogramas.":capability?.reason??"La detección local todavía no ha terminado.");
        }
        return Task.FromResult(result);
    }
    public void Dispose()
    {
        Receiver[] receivers;
        lock (_streamGate)
        {
            receivers = _receivers.Values.ToArray();
            _receivers.Clear();
            _startupFrames.Clear();
        }
        foreach (var receiver in receivers) receiver.Dispose();
    }

    internal sealed record Packet(int Offset, bool Key, string Codec, byte[]? Extra, int Width, int Height, long Generation, long Timestamp);
    internal static Packet Parse(byte[] bytes)
    {
        if(bytes.Length<4||bytes.Length>2*1024*1024||(bytes[0]&2)==0)throw new InvalidDataException("Falta configuración multimedia.");
        int length=BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(1));
        if(length<2||3+length>=bytes.Length)throw new InvalidDataException("Paquete multimedia truncado.");
        using var json=JsonDocument.Parse(bytes.AsMemory(3,length));var m=json.RootElement;
        int w=m.GetProperty("w").GetInt32(),h=m.GetProperty("h").GetInt32();
        if(w<2||w>7680||h<2||h>4320)throw new InvalidDataException("Dimensiones inválidas.");
        string c=m.GetProperty("c").GetString() ?? "";
        string? d=m.TryGetProperty("d",out var desc)&&desc.ValueKind==JsonValueKind.String?desc.GetString():null;
        byte[]? extra=string.IsNullOrEmpty(d)?null:Convert.FromBase64String(d);
        if(extra?.Length>65536)throw new InvalidDataException("Configuración demasiado grande.");
        return new(3+length,(bytes[0]&1)!=0,c,extra,w,h,m.GetProperty("g").GetInt64(),m.GetProperty("t").GetInt64());
    }

    private sealed class StartupFrames(byte codec, byte[] keyFrame)
    {
        internal byte Codec { get; } = codec;
        internal long Time { get; } = Stopwatch.GetTimestamp();
        internal List<byte[]> Packets { get; } = [keyFrame];
        internal bool HasGap { get; private set; }
        private int _bytes = keyFrame.Length;

        internal void Append(byte[] packet)
        {
            if (HasGap) return;
            if (Packets.Count >= 4 || _bytes + packet.Length > 2 * 1024 * 1024)
            {
                HasGap = true;
                return;
            }
            Packets.Add(packet);
            _bytes += packet.Length;
        }
    }

    private sealed class Receiver : IDisposable
    {
        private readonly NativeVideoRuntime _owner;
        private readonly string _peer;
        private readonly nint _surface;
        private readonly object _gate=new();
        private readonly Queue<(byte Codec, byte[] Data, long Time)> _packets=new();
        private readonly AutoResetEvent _ready=new(false);
        private readonly Thread _worker;
        private bool _stopped, _needsKey=true, _resetDecoder;
        private int _bytes;
        private long _dropped;
        private long _overflow, _expired, _awaitingKey, _lastKeyRequest;
        private readonly RecentVideoTimings _queueTiming = new(), _decodeTiming = new(), _presentationTiming = new();
        private long _sampleTime, _sampleBytes, _lastIngress;
        private int _sampleFrames;
        private double _fps;
        private long _bitrate;
        private volatile bool _visible, _decoding;
        private bool _redraw;
        private (double, double, double, double, double, double, double, double) _shape;
        private volatile VideoReceiverView? _view;
        private volatile bool _bufferLimited, _camera;
        private long _queuedGeneration = -1;
        private double? _playoutDelayMs;
        private NativeVideoState _state = null!;
        internal NativeVideoState State
        {
            get => _state with { bufferLimited = _bufferLimited, playoutDelayMs = _playoutDelayMs };
            private set => _state = value.bufferLimited ? value with { bufferLimited = false } : value;
        }

        private void ClearQueue()
        {
            _packets.Clear();
            Interlocked.Add(ref _owner._queuedBytes, -_bytes);
            _bytes = 0;
        }
        internal Receiver(NativeVideoRuntime owner,string peer,nint surface)
        {
            _owner=owner;_peer=peer;_surface=surface;State=new(peer,"pending",0,0,0,0,0,0,null);
            _worker=new Thread(Run){IsBackground=true,Name="NetTT decode "+peer};_worker.Start();
        }
        private NativePlaybackOptions? _override;
        private static readonly NativePlaybackOptions Live = new();
        private NativePlaybackOptions Playback
        {
            get
            {
                var value = Volatile.Read(ref _override) ?? _owner.Playback;
                if (_camera && value.bufferMs == 5000) value = Live;
                return Volatile.Read(ref _owner._controlledPeer) == _peer && value.bufferMs is > 0 and <= NativePlaybackOptions.MaxBufferMs
                    ? value with { bufferMs = 0 } : value;
            }
        }
        internal void ConfigureStream(NativePlaybackOptions? value)
        {
            lock (_gate)
            {
                _bufferLimited = false;
                var before = Playback;
                Volatile.Write(ref _override, value);
                Wake(before, Playback);
            }
        }
        internal void DefaultChanged(NativePlaybackOptions before, NativePlaybackOptions after)
        {
            lock (_gate) if (_override == null) Wake(before, after);
        }
        private void Wake(NativePlaybackOptions before, NativePlaybackOptions after)
        {
            lock (_gate)
            {
                if (_stopped) return;
                if (before.bufferMs != after.bufferMs && Math.Max(before.bufferMs, after.bufferMs) > NativePlaybackOptions.MaxBufferMs && _peer != "local")
                {
                    ClearQueue();
                    _needsKey = _resetDecoder = true;
                }
                _ready.Set();
            }
        }
        internal void Wake() { lock (_gate) if (!_stopped) _ready.Set(); }
        internal void SetLayout(NativeVideoLayout layout)
        {
            bool visible = layout.visible;
            bool decoding = visible || layout.keepDecoding;
            _view = visible ? new VideoReceiverView(SampleSize(layout.width * layout.scale), SampleSize(layout.height * layout.scale), layout.fullScreen) : null;
            bool resume;
            lock (_gate)
            {
                if (_stopped) return;
                if (_camera != layout.camera)
                {
                    _camera = layout.camera;
                    ClearQueue();
                    _needsKey = _resetDecoder = true;
                    _ready.Set();
                }
                var shape = (layout.width, layout.height, layout.scale, layout.clipX, layout.clipY, layout.clipWidth, layout.clipHeight, layout.zoom);
                if (_visible != visible || shape != _shape)
                {
                    _visible = visible;
                    _shape = shape;
                    _redraw = visible;
                    _ready.Set();
                }
                if (_decoding == decoding) return;
                _decoding = decoding;
                resume = decoding;
                if (!decoding)
                {
                    ClearQueue();
                    _needsKey = _resetDecoder = true;
                }
                _ready.Set();
            }
            if (resume) RequestKeyFrame();

            static int SampleSize(double value) => Math.Clamp((int)Math.Min(16384, Math.Ceiling(value / 64) * 64), 64, 16384);
        }
        internal void Prime(StartupFrames pending)
        {
            lock (_gate)
            {
                int count = Math.Min(pending.Packets.Count, Playback.maxQueueFrames - 1);
                long now = Stopwatch.GetTimestamp();
                _lastIngress = now;
                for (int i = 0; i < count; i++)
                {
                    var packet = pending.Packets[i];
                    if (i == 0 && Playback.bufferMs == 5000)
                    {
                        try { _queuedGeneration = Parse(packet).Generation; }
                        catch (Exception) { _needsKey = true; return; }
                    }
                    if (_stopped || Volatile.Read(ref _owner._queuedBytes) + packet.Length > CompressedBudget)
                    {
                        count = i;
                        break;
                    }
                    Interlocked.Add(ref _owner._queuedBytes, packet.Length);
                    _packets.Enqueue((pending.Codec, packet, now));
                    _bytes += packet.Length;
                }
                _needsKey = pending.HasGap || count < pending.Packets.Count;
                _ready.Set();
            }
        }
        internal void Enqueue(byte codec,byte[] bytes)
        {
            lock(_gate)
            {
                if(_stopped || !_decoding)return;
                long now = Stopwatch.GetTimestamp();
                if (_sampleTime == 0 || Stopwatch.GetElapsedTime(_lastIngress, now).TotalSeconds >= 2)
                {
                    _sampleTime = now;
                    _sampleFrames = 0;
                    _sampleBytes = 0;
                    _fps = _bitrate = 0;
                }
                _lastIngress = now;
                _sampleFrames++;
                _sampleBytes += bytes.Length;
                double elapsed = Stopwatch.GetElapsedTime(_sampleTime, now).TotalSeconds;
                if (elapsed >= 1)
                {
                    _fps = _sampleFrames / elapsed;
                    _bitrate = (long)(_sampleBytes * 8 / elapsed);
                    _sampleTime = now;
                    _sampleFrames = 0;
                    _sampleBytes = 0;
                }
                bool key=bytes.Length>0&&(bytes[0]&1)!=0;
                if(bytes.Length>2*1024*1024){Interlocked.Increment(ref _dropped);return;}
                var playback = Playback;
                if (key && playback.bufferMs == 5000 && _peer != "local")
                {
                    // A source switch must interrupt even a frame already waiting
                    // for its presentation time. Do not drain five seconds of old video.
                    long generation;
                    try { generation = Parse(bytes).Generation; }
                    catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
                    {
                        Interlocked.Increment(ref _dropped);
                        RequestKeyFrame();
                        return;
                    }
                    if (generation < _queuedGeneration) return;
                    if (generation > _queuedGeneration)
                    {
                        ClearQueue();
                        _resetDecoder = true;
                        _queuedGeneration = generation;
                    }
                }
                if (_packets.Count >= playback.QueueLimit || _bytes + bytes.Length > 16 * 1024 * 1024 ||
                    Volatile.Read(ref _owner._queuedBytes) + bytes.Length > CompressedBudget)
                {
                    Interlocked.Add(ref _dropped, _packets.Count);
                    _overflow += _packets.Count;
                    ClearQueue();
                    _needsKey = true;
                    if (playback.bufferMs == 5000 && _peer != "local")
                    {
                        // Do not repeatedly refill a delay the available memory cannot hold.
                        Volatile.Write(ref _override, new NativePlaybackOptions(350, 64));
                        _bufferLimited = _resetDecoder = true;
                        _ready.Set();
                    }
                    if (Volatile.Read(ref _owner._queuedBytes) + bytes.Length > CompressedBudget) return;
                }
                if(_needsKey&&!key){Interlocked.Increment(ref _dropped);Interlocked.Increment(ref _awaitingKey);RequestKeyFrame();return;}
                if(key)_needsKey=false;
                Interlocked.Add(ref _owner._queuedBytes, bytes.Length);
                _packets.Enqueue((codec,bytes,now));_bytes+=bytes.Length;_ready.Set();
            }
        }

        private const double PresentationRetryMs = 2, LongestCatchUpMs = 60;
        private static double Milliseconds(long timestamp) => timestamp * 1000.0 / Stopwatch.Frequency;

        private void RequestKeyFrame()
        {
            long last = Volatile.Read(ref _lastKeyRequest);
            long now = Stopwatch.GetTimestamp();
            if (last != 0 && Stopwatch.GetElapsedTime(last, now).TotalMilliseconds < 400) return;
            Guid peer = Guid.Empty;
            if ((_peer != "local" && !Guid.TryParse(_peer, out peer)) ||
                Interlocked.CompareExchange(ref _lastKeyRequest, now, last) != last) return;
            _owner.KeyFrameNeeded?.Invoke(peer);
        }

        private void Run()
        {
            nint decoder=0;long generation=-1,lastReport=0;string signature="";bool hardware=false,hardwareFailed=false,awaitKey=true;long lastPacket=0;string decoderPreference="";long clockGeneration=-1,lastShown=0;
            var playout = new VideoPlayoutClock();
            using var timer = new PreciseWait();
            bool pendingPresentation = false;
            int bufferMs = -1;
            long lastDecodeProgress = 0;
            int packetsWithoutProgress = 0;
            byte codec = 0;
            long decoded = 0, presented = 0, renderDrops = 0, decodedAtReport = 0, presentedAtReport = 0;
            NativeMedia.Statistics previous = default;
            try
            {
                while(true)
                {
                    var playback=Playback;
                    bufferMs = playback.bufferMs;
                    if (decoderPreference != playback.decoder)
                    {
                        if(decoder!=0){NativeMedia.qpv_close(decoder);decoder=0;}awaitKey=true;pendingPresentation=false;
                        RequestKeyFrame();
                        decoderPreference=playback.decoder;
                    }
                    (byte Codec,byte[] Data,long Time) item=default;
                    double fps;
                    long bitrate;
                    bool reset;
                    lock(_gate){if(_stopped)break;if(_packets.Count>0){item=_packets.Dequeue();_bytes-=item.Data.Length;Interlocked.Add(ref _owner._queuedBytes,-item.Data.Length);}
                        reset = _resetDecoder;
                        _resetDecoder = false;
                        bool idle = Stopwatch.GetElapsedTime(_lastIngress).TotalSeconds >= 2;
                        fps = idle ? 0 : _fps; bitrate = idle ? 0 : _bitrate;}
                    if (reset)
                    {
                        if (decoder != 0) NativeMedia.qpv_close(decoder);
                        decoder = 0;
                        awaitKey = true;
                        pendingPresentation = false;
                        playout.Reset();
                        _playoutDelayMs = null;
                    }
                    if(item.Data==null)
                    {
                        Redraw(fps, bitrate);
                        bool androidDrain = OperatingSystem.IsAndroid() && decoder != 0 && Stopwatch.GetElapsedTime(lastPacket).TotalMilliseconds < 100;
                        if (decoder != 0 && (androidDrain || pendingPresentation))
                            DrainReadyFrames(androidDrain, fps, bitrate);
                        else if (decoder != 0 && _decoding && (State.fps != fps || decoded != decodedAtReport ||
                            presented != presentedAtReport || State.timing?.presentedFps > 0 || State.timing?.decodedFps > 0))
                            UpdateState(fps, bitrate, decodeCall: false);
                        timer.Wait(_ready, pendingPresentation ? PresentationRetryMs : androidDrain ? 8 : decoder != 0 && _decoding ? 1000 : int.MaxValue);
                        continue;
                    }
                    if (!_decoding) continue;
                    try
                    {
                        var p=Parse(item.Data);if(p.Generation<generation)continue;
                        bool local = _peer == "local";
                        if (clockGeneration != p.Generation) { clockGeneration = p.Generation; playout.Reset(); }
                        if (!local)
                        {
                            double due = playout.Schedule(p.Timestamp / 1000.0, Milliseconds(item.Time), bufferMs), remaining;
                            while(_decoding && (remaining=due-Milliseconds(Stopwatch.GetTimestamp()))>0)
                            {
                                lock(_gate){if(_stopped)return;if(_resetDecoder)break;}
                                // The next picture uses the new margin. This one cannot be skipped: the rest depend on it.
                                if (Playback.bufferMs != bufferMs) break;
                                Redraw(fps, bitrate);
                                bool androidDrain = OperatingSystem.IsAndroid() && Stopwatch.GetElapsedTime(lastPacket).TotalMilliseconds < 100;
                                bool drain = decoder != 0 && (pendingPresentation || androidDrain);
                                if (drain) DrainReadyFrames(androidDrain, fps, bitrate);
                                timer.Wait(_ready, Math.Min(remaining, pendingPresentation ? PresentationRetryMs : drain ? 8 : 250));
                            }
                        }
                        else if(Stopwatch.GetElapsedTime(item.Time).TotalMilliseconds>100){Expired();continue;}
                        lock (_gate) if (_resetDecoder || _stopped || !_decoding) continue;
                        _playoutDelayMs = bufferMs == 5000 ? Stopwatch.GetElapsedTime(item.Time).TotalMilliseconds : null;
                        string next=p.Codec+":"+p.Width+":"+p.Height+":"+p.Generation+":"+Convert.ToBase64String(p.Extra??[]);
                        if(next!=signature||decoder==0)
                        {
                            if(!p.Key){WaitForKey();continue;}
                            if(decoder!=0)NativeMedia.qpv_close(decoder);decoder=0;
                            previous = default;
                            pendingPresentation = false;
                            string? component=_owner._host?.HardwareComponent(item.Codec,p.Width,p.Height);
                            if(p.Generation!=generation)hardwareFailed=false;
                            hardware=playback.decoder=="hardware"||(playback.decoder!="software"&&!hardwareFailed&&(_owner.Capabilities.hardwareMask&(1u<<item.Codec))!=0);
                            bool lowLatency = hardware && component != null && _owner._host?.SupportsLowLatency(component, item.Codec) == true;
                            if (lowLatency) decoder = NativeMedia.qpv_open(item.Codec, 2, p.Width, p.Height, p.Extra, p.Extra?.Length ?? 0, _surface, component);
                            if (decoder == 0) decoder=NativeMedia.qpv_open(item.Codec,hardware?1:0,p.Width,p.Height,p.Extra,p.Extra?.Length??0,_surface,component);
                            if(decoder==0 && hardware && playback.decoder=="auto"){hardwareFailed=true;hardware=false;decoder=NativeMedia.qpv_open(item.Codec,0,p.Width,p.Height,p.Extra,p.Extra?.Length??0,_surface,null);}
                            if(decoder==0)throw new InvalidOperationException(NativeMedia.Error);
                            lastDecodeProgress = Stopwatch.GetTimestamp();
                            packetsWithoutProgress = 0;
                            generation=p.Generation;signature=next;awaitKey=false;
                        }
                        if(awaitKey&&!p.Key){WaitForKey();continue;}if(p.Key)awaitKey=false;
                        codec = item.Codec;
                        _queueTiming.Add((long)Stopwatch.GetElapsedTime(item.Time).TotalMicroseconds);
                        lastPacket = Stopwatch.GetTimestamp();
                        bool render = _visible && (local || !NextIsDue() || Stopwatch.GetElapsedTime(lastShown).TotalMilliseconds >= LongestCatchUpMs);
                        if (render) lastShown = Stopwatch.GetTimestamp();
                        int result=NativeMedia.Decode(decoder,item.Data.AsSpan(p.Offset),p.Timestamp,p.Key,render);
                        if(result<0){DecoderFailed();continue;}
                        UpdateState(fps, bitrate, decodeCall: true);
                    }
                    catch(Exception ex)
                    {
                        bool changed = State.error != ex.Message;
                        State = State with { error = ex.Message };
                        if (changed) _owner.StateChanged?.Invoke(State);
                    }
                }
            }
            finally {if(decoder!=0)NativeMedia.qpv_close(decoder);}

            // After a cut several pictures arrive at once. Each one needs the previous ones, but only the last one is
            // worth showing. The previous ones are decoded without taking its turn on the screen.
            bool NextIsDue()
            {
                byte[] next;
                lock (_gate)
                {
                    if (_packets.Count == 0) return false;
                    next = _packets.Peek().Data;
                }
                try { return Parse(next) is var p && p.Generation == clockGeneration && playout.Due(p.Timestamp / 1000.0) <= Milliseconds(Stopwatch.GetTimestamp()); }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException) { return false; }
            }

            void Redraw(double fps, long bitrate)
            {
                lock (_gate)
                {
                    if (!_redraw) return;
                    _redraw = false;
                }
                if (decoder == 0 || !_visible) return;
                if (NativeMedia.PresentAgain(decoder) < 0) DecoderFailed();
                else UpdateState(fps, bitrate, decodeCall: false);
            }

            void DrainReadyFrames(bool androidDrain, double fps, long bitrate)
            {
                int status = androidDrain ? NativeMedia.Decode(decoder, [], 0, false, _visible) :
                    NativeMedia.qpv_present_pending(decoder, _visible ? 1 : 0);
                if (status < 0) DecoderFailed();
                else UpdateState(fps, bitrate, decodeCall: false);
            }

            void Expired()
            {
                ++_expired;
                Interlocked.Increment(ref _dropped);
                awaitKey = true;
                RequestKeyFrame();
            }

            void WaitForKey()
            {
                Interlocked.Increment(ref _awaitingKey);
                Interlocked.Increment(ref _dropped);
                RequestKeyFrame();
            }

            void DecoderFailed(string? reason = null)
            {
                State = State with { error = reason ?? NativeMedia.Error, generation = generation, view = _view };
                if (hardware) hardwareFailed = true;
                NativeMedia.qpv_close(decoder);
                decoder = 0;
                awaitKey = true;
                pendingPresentation = false;
                RequestKeyFrame();
                lastReport = Stopwatch.GetTimestamp();
                _owner.StateChanged?.Invoke(State);
            }

            void UpdateState(double ingressFps, long ingressBitrate, bool decodeCall)
            {
                NativeMedia.qpv_stats(decoder, out var stats);
                long now = Stopwatch.GetTimestamp();
                pendingPresentation = NativeMedia.PresentationState(decoder, out long presentUs);
                if (stats.Decoded > previous.Decoded)
                {
                    lastDecodeProgress = now;
                    packetsWithoutProgress = 0;
                }
                else if (decodeCall && hardware && decoderPreference == "auto" &&
                    ++packetsWithoutProgress >= 24 && Stopwatch.GetElapsedTime(lastDecodeProgress, now).TotalSeconds > 2)
                {
                    DecoderFailed("La aceleración de vídeo dejó de responder. Recuperando la imagen…");
                    return;
                }
                if (decodeCall) _decodeTiming.Add(stats.DecodeUs);
                if (presentUs >= 0 && stats.Presented > previous.Presented) _presentationTiming.Add(presentUs);
                decoded += Math.Max(0, stats.Decoded - previous.Decoded);
                presented += Math.Max(0, stats.Presented - previous.Presented);
                renderDrops += Math.Max(0, stats.Dropped - previous.Dropped);
                bool firstPicture = previous.Presented == 0 && stats.Presented > 0;
                previous = stats;
                double elapsed = lastReport == 0 ? 0 : Stopwatch.GetElapsedTime(lastReport, now).TotalSeconds;
                string mode = stats.HardwareFrames > 0 ? "hardware" : stats.Decoded > 0 ? "software" : "pending";
                long totalDropped = stats.Dropped + Volatile.Read(ref _dropped);
                if (!firstPicture && elapsed < 1 && lastReport != 0)
                {
                    State = new(_peer, mode, stats.Width, stats.Height, stats.Decoded, stats.Presented, totalDropped,
                        stats.DecodeUs / 1000.0, null, codec, ingressFps, ingressBitrate, State.timing, generation, _view);
                    return;
                }
                var timing = new ScreenReceiveStatistics(elapsed > 0 ? (decoded - decodedAtReport) / elapsed : 0,
                    elapsed > 0 ? (presented - presentedAtReport) / elapsed : 0, Volatile.Read(ref _overflow), _expired,
                    Volatile.Read(ref _awaitingKey), renderDrops, _queueTiming.Summary(), _decodeTiming.Summary(), _presentationTiming.Summary());
                (decodedAtReport, presentedAtReport, lastReport) = (decoded, presented, now);
                State = new(_peer, mode, stats.Width, stats.Height, stats.Decoded, stats.Presented, totalDropped, stats.DecodeUs / 1000.0,
                    null, codec, ingressFps, ingressBitrate, timing, generation, _view);
                _owner.StateChanged?.Invoke(State);
            }
        }
        public void Dispose(){lock(_gate){if(_stopped)return;_stopped=true;ClearQueue();}_ready.Set();_worker.Join();_ready.Dispose();}
    }
}

[JsonSerializable(typeof(NativePlaybackOptions))]
[JsonSerializable(typeof(NativeVideoCapabilities))]
[JsonSerializable(typeof(NativeVideoLayout))]
[JsonSerializable(typeof(NativeVideoCursor))]
[JsonSerializable(typeof(NativeVideoState[]))]
[JsonSerializable(typeof(NativeVideoState))]
[JsonSerializable(typeof(NativeVideoFixture[]))]
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive=true)]
internal partial class NativeVideoJsonContext : JsonSerializerContext { }
