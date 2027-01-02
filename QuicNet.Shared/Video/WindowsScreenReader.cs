using System.Runtime.InteropServices;
using System.Diagnostics;
using QuicNet.Protocols;
using QuicPunch.Helpers;

namespace QuicNet.Video;

internal sealed class WindowsScreenReader : IAdjustableScreenReader
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Region(int Index, int X, int Y, int Width, int Height);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FrameTimings(long CaptureUs, long ComposeUs, long EncodeUs, long Captured);

    private const string Library = "nettt_media";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint qpv_screen_open([In] Region[] displays, int count, int codec, int width, int height,
        int fps, int bitrate, int gop, int bufferMs, [MarshalAs(UnmanagedType.LPUTF8Str)] string preset, int vbr, int quality, int backend);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int qpv_screen_read(nint handle, [Out] byte[] data, int capacity, out long pts, out int key,
        int forceKey, int bitrate, int fps, int bufferMs, out FrameTimings timings);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void qpv_screen_close(nint handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint qpv_screen_error();

    private readonly ScreenEncoderOptions _options;
    private readonly Region[] _regions;
    private readonly string _encoder;
    private readonly Action? _entering;
    private readonly NativeCapturePacketizer _packetizer;
    private readonly ScreenCaptureMetrics? _metrics;
    private readonly Func<bool>? _periodicKeys;
    private readonly Func<bool>? _ready;
    private sealed record Rate(int Bitrate, int Fps, int BufferMs);
    private Rate _rate;
    private int _forceKey;
    public int Width { get; }
    public int Height { get; }
    public string WebCodecString() => _packetizer.Codec;
    public string? WebDescription => _packetizer.Description;

    internal WindowsScreenReader(ScreenEncoderOptions options, Region[] regions, int width, int height, long generation,
        ScreenCaptureMetrics? metrics = null, Func<bool>? periodicKeys = null, Func<bool>? ready = null, string? encoder = null, Action? entering = null)
    {
        _entering = entering;
        _encoder = encoder ?? options.Encoder; // What was really chosen, when the options leave it open.
        _periodicKeys = periodicKeys;
        _ready = ready;
        (_options, _regions, Width, Height) = (options, regions, width, height);
        _packetizer = new(options.CodecId, width, height, generation);
        _metrics = metrics;
        _rate = new(options.Bitrate, options.Fps, options.BufferMs);
    }

    internal static (int Width, int Height) Fit(int width, int height, ScreenEncoderOptions options)
    {
        int w = (int)Math.Min(width, Math.Min(options.Width, (long)options.Height * width / height));
        int h = (int)Math.Min(height, Math.Min(options.Height, (long)options.Width * height / width));
        return (w & ~1, h & ~1);
    }

    public void RequestKeyFrame() => Interlocked.Exchange(ref _forceKey, 1);
    public void SetRate(int bitrate, int fps, int bufferMs)
    {
        var current = Volatile.Read(ref _rate);
        if (current.Bitrate != bitrate || current.Fps != fps || current.BufferMs != bufferMs)
            Volatile.Write(ref _rate, new(bitrate, fps, bufferMs));
    }

    public byte[] BuildWirePacket(EncodedScreenFrame frame, long generation) =>
        _packetizer.Packet(frame.Data, frame.TimestampUs, frame.KeyFrame, updateConfiguration: false)
        ?? throw new InvalidDataException("El codificador no ha entregado la configuración del vídeo.");

    /// <summary>NVENC, or the encoder that the driver of another graphics card offers to Windows.</summary>
    internal static bool Supports(string encoder) => encoder is "h264_nvenc" or "hevc_nvenc" || UsesMediaFoundation(encoder);
    private static bool UsesMediaFoundation(string encoder) => encoder is "h264_mf" or "hevc_mf";

    public Task ReadAsync(Func<EncodedScreenFrame, Task> output, CancellationToken ct) => CaptureThread.RunAsync(() =>
    {
        _entering?.Invoke(); // Windows only captures the desktop of the calling thread.
        Read(output, ct);
    });

    private void Read(Func<EncodedScreenFrame, Task> output, CancellationToken ct)
    {
        bool foundation = UsesMediaFoundation(_encoder);
        string preset = foundation ? _options.Preset : _options.PresetFor("h264_nvenc")!;
        // The hardware-only smoke test supplies no displays and generates its own GPU surface.
        var handle = qpv_screen_open(_regions, _regions.Length, _options.CodecId, Width, Height, _options.Fps,
            _options.Bitrate, _options.KeyFrameIntervalMs, _options.BufferMs, preset, _options.RateControl == "cbr" ? 0 : 1,
            _options.RateControl == "crf" ? Math.Max(1, _options.Quality) : 0, // Zero leaves the quality to NVENC.
            foundation ? 1 : 0);
        if (handle == 0) throw new IOException(Error());
        using var clock = new PreciseWait();
        try
        {
            // Leave room for the common screen frame header and codec configuration.
            byte[] buffer = new byte[VoiceCallHandler.MaxMediaUnitBytes - 4096];
            long lastKey = 0;
            while (!ct.IsCancellationRequested)
            {
                // The first picture opens the transmission, so nothing can be queued before it.
                if (lastKey != 0 && _ready?.Invoke() == false)
                {
                    _metrics?.Pause();
                    while (!clock.Wait(ct.WaitHandle, 2) && !_ready()) { }
                    continue;
                }
                if (_options.KeyFrameIntervalMs == 0 && lastKey != 0 && _periodicKeys?.Invoke() == true &&
                    Stopwatch.GetElapsedTime(lastKey).TotalMilliseconds >= ScreenEncoderOptions.FallbackKeyFrameMs) RequestKeyFrame();
                bool force = (lastKey == 0 || Stopwatch.GetElapsedTime(lastKey).TotalMilliseconds >= 250) &&
                    Interlocked.Exchange(ref _forceKey, 0) != 0;
                var rate = Volatile.Read(ref _rate);
                int size = qpv_screen_read(handle, buffer, buffer.Length, out long pts, out int key,
                    force ? 1 : 0, rate.Bitrate, rate.Fps, rate.BufferMs, out var timings);
                if (size < 0) throw new IOException(Error());
                if (timings.Captured != 0) _metrics?.Capture(timings.CaptureUs, rate.Bitrate, rate.Fps);
                if (size == 0)
                {
                    if (force) RequestKeyFrame();
                    if (timings.Captured == 0) { clock.Wait(ct.WaitHandle, 1); ct.ThrowIfCancellationRequested(); }
                    continue;
                }
                byte[] encoded = buffer.AsSpan(0, size).ToArray();
                bool keyFrame = key != 0;
                if (keyFrame) lastKey = Stopwatch.GetTimestamp();
                if (WebDescription == null)
                {
                    if (!keyFrame) continue;
                    keyFrame = _packetizer.Configure(encoded, keyFrame);
                    if (WebDescription == null) throw new InvalidDataException("El codificador no ha entregado los parámetros AVC/HEVC.");
                }
                output(new(encoded, keyFrame, pts, timings)).GetAwaiter().GetResult();
            }
        }
        finally { qpv_screen_close(handle); }
    }

    private static string Error() => Marshal.PtrToStringUTF8(qpv_screen_error()) ?? "Error de captura D3D11.";
}
