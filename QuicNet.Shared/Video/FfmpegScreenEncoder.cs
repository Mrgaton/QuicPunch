using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace QuicNet.Video;

internal sealed record ScreenEncoderOptions
{
    public string Codec { get; init; } = "h264";
    public string Encoder { get; init; } = "auto";
    public string Source { get; init; } = "desktop";
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public int Fps { get; init; } = 60;
    public int Bitrate { get; init; } = 12_000_000;
    public string Preset { get; init; } = "balanced";
    public string? EncoderPreset { get; init; }
    public string RateControl { get; init; } = "vbr";
    public int Quality { get; init; } = 23;
    /// <summary>Zero sends key frames only on demand. Encoders that cannot be asked for one use <see cref="FallbackKeyFrameMs"/>.</summary>
    public int KeyFrameIntervalMs { get; init; }
    public int BufferMs { get; init; } = 100;
    public Guid? TargetPeerId { get; init; }
    public bool ShareAudio { get; init; }
    /// <summary>The rate was recommended, not chosen by a person: it may go back to 60 when somebody cannot follow it.</summary>
    public bool AutomaticFps { get; init; }
    /// <summary>False when the person who shares does not want to receive requests to control this screen.</summary>
    public bool AllowControl { get; init; } = true;
    internal Guid? VirtualDeviceSession { get; init; }

    public byte CodecId => CodecIdFor(Codec);
    internal static byte CodecIdFor(string codec) => codec switch
    {
        "h264" => 1, "hevc" => 5, "vp9" => 3, "av1" => 4,
        _ => throw new ArgumentException("Unsupported native codec.")
    };
    internal const int FallbackKeyFrameMs = 2000;
    internal static bool ValidKeyFrameInterval(int value) => value is 0 or >= 250 and <= 5000;
    public void Validate()
    {
        _ = CodecId;
        if (Width < 128 || Width > 7680 || Height < 128 || Height > 4320 || Width % 2 != 0 || Height % 2 != 0 ||
            Fps < 5 || Fps > 144 || Bitrate < 500_000 || Bitrate > 100_000_000 ||
            !ValidKeyFrameInterval(KeyFrameIntervalMs) || BufferMs < 16 || BufferMs > 250 || Quality < 0 || Quality > 51)
            throw new ArgumentException("Invalid video dimensions, FPS, bitrate or latency settings.");
        if (Preset is not ("speed" or "balanced" or "quality") || !RateControls.Contains(RateControl))
            throw new ArgumentException("Invalid encoder tuning.");
        if (Encoder != "auto" && !Candidates.Contains(Encoder)) throw new ArgumentException("Unknown video encoder.");
        if (Encoder != "auto" && CodecForEncoder(Encoder) != Codec)
            throw new ArgumentException("Encoder and codec do not match.");
        if (!string.IsNullOrEmpty(EncoderPreset) && !PresetsFor(Encoder).Contains(EncoderPreset))
            throw new ArgumentException("Preset is not supported by the selected encoder.");
    }
    internal static readonly string[] Candidates = ["h264_nvenc", "hevc_nvenc", "av1_nvenc", "h264_amf", "hevc_amf", "av1_amf", "h264_mf", "hevc_mf", "libx264", "libx265", "libvpx-vp9", "libsvtav1", "h264_mediacodec", "hevc_mediacodec", "av1_mediacodec"];
    /// <summary>cbr keeps the bitrate; vbr spends less on still images; crf keeps the quality. The bitrate is always the ceiling.</summary>
    internal static readonly string[] RateControls = ["cbr", "vbr", "crf"];
    // Only the encoders that keep the ceiling while holding a constant quality offer crf.
    internal static string[] RateControlsFor(string encoder) =>
        encoder is "libx264" or "libx265" || encoder.EndsWith("_nvenc", StringComparison.Ordinal) ? RateControls : ["cbr", "vbr"];
    internal static string CodecForEncoder(string encoder) => encoder switch
    {
        "libx264" => "h264", "libx265" => "hevc", "libvpx-vp9" => "vp9", "libsvtav1" => "av1",
        _ => encoder.Split('_')[0]
    };
    internal static bool IsHardware(string encoder) => !encoder.StartsWith("lib", StringComparison.Ordinal);
    internal static string[] PresetsFor(string encoder) => encoder switch
    {
        "libx264" or "libx265" => ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow"],
        "libvpx-vp9" => ["8", "7", "6", "5", "4"],
        "libsvtav1" => ["12", "11", "10", "9", "8", "7", "6"],
        _ when encoder.EndsWith("_nvenc", StringComparison.Ordinal) => ["p1", "p2", "p3", "p4", "p5", "p6", "p7"],
        _ when encoder.EndsWith("_amf", StringComparison.Ordinal) => ["speed", "balanced", "quality"],
        _ => []
    };
    /// <summary>The preset this encoder works with: the chosen one, or the one that stands for the general level. automaticPreset
    /// in call-codecs.js has the same table.</summary>
    internal string? PresetFor(string encoder) => EncoderPreset is { Length: > 0 } chosen && PresetsFor(encoder).Contains(chosen) ? chosen : encoder switch
    {
        "libx264" => Preset switch { "speed" => "ultrafast", "quality" => "fast", _ => "veryfast" },
        "libx265" => Preset == "quality" ? "fast" : "ultrafast",
        "libvpx-vp9" => Preset == "quality" ? "6" : "8",
        "libsvtav1" => Preset switch { "speed" => "12", "quality" => "8", _ => "10" },
        _ when encoder.EndsWith("_nvenc", StringComparison.Ordinal) => Preset switch { "speed" => "p1", "quality" => "p5", _ => "p3" },
        _ when encoder.EndsWith("_amf", StringComparison.Ordinal) => Preset,
        _ => null
    };
}

internal sealed record ScreenEncoderCapability(string Id, string Codec, bool Available, string? Reason)
{
    public bool Hardware => ScreenEncoderOptions.IsHardware(Id);
    public string[] Presets => ScreenEncoderOptions.PresetsFor(Id);
    public string[] RateControls => ScreenEncoderOptions.RateControlsFor(Id);
    /// <summary>Pixels per second it encodes at 1080p, or null while it has not been measured.</summary>
    public double? PixelRate { get; init; }
}
internal sealed record ScreenCaptureSource(string Id, string Name, int? Width = null, int? Height = null, int? RefreshRate = null, string Kind = "display");
internal sealed record NativeScreenProfile(string Encoder, byte CodecId, int Width, int Height, int Fps, string Codec, string? Description, long Generation, string CaptureMode = "web");

internal sealed partial class FfmpegScreenEncoder : IDisposable
{
    private readonly Func<ScreenEncoderOptions, string, List<string>> _captureArguments;
    private readonly bool _usesDefaultCapture;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private Process? _process;
    private Process? _portalSource;
    private Task? _portalInput;
    private CancellationTokenSource? _captureCts;
    private IAdjustableScreenReader? _windowsReader;
    private ScreenCaptureMetrics? _statistics;
    private Task? _pump;
    private ScreenEncoderCapability[]? _capabilities;
    private int _disposed;
    private bool _showsVirtualScreen;
    private static long _generation = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public NativeScreenProfile? Profile { get; private set; }
    public NativeScreenProfile? PendingProfile { get; private set; }
    internal ScreenCaptureStatistics? Statistics => Volatile.Read(ref _statistics)?.Snapshot();
    internal void RequestKeyFrame() => Volatile.Read(ref _windowsReader)?.RequestKeyFrame();
    /// <summary>True while a receiver cannot ask for key frames, so they have to be sent periodically.</summary>
    internal Func<bool>? NeedsPeriodicKeyFrames { get; init; }
    /// <summary>Asked before each picture; false while the connection should drain first. Only the native capture can wait.</summary>
    internal Func<bool>? Ready { get; set; }
    internal void SetRealtimeRate(int bitrate, int fps, int bufferMs) => Volatile.Read(ref _windowsReader)?.SetRate(bitrate, fps, bufferMs);
    /// <summary>Captures the lock screen and the Windows confirmations. Null when the guard cannot, or for who may not use it.</summary>
    internal Func<ScreenEncoderOptions, string, long, SecureDesktopReader?>? OpenSecureDesktop { get; set; }
    internal Func<bool> DesktopLocked { get; set; } = () => DisplayWake.DesktopLocked;
    public event Action<string>? Failed;
    public static string Executable => ResolveExecutable();

    internal static string ResolveExecutable() => FfmpegInstallation.ResolveExecutable();

    // Windows capture uses the CLI. Android uses FFmpeg libraries with MediaProjection/Camera2.
    public static bool CaptureAvailable => OperatingSystem.IsWindows() || X11RemoteInput.CaptureArea("desktop", requireInput: false) != null;

    public FfmpegScreenEncoder() : this(CaptureArguments) { _usesDefaultCapture = true; }
    internal FfmpegScreenEncoder(Func<ScreenEncoderOptions, string, List<string>> captureArguments) => _captureArguments = captureArguments;

    public static IReadOnlyList<ScreenCaptureSource> Sources(IReadOnlyList<CaptureDisplay>? displays = null)
    {
        var result = new List<ScreenCaptureSource>();
        if (!CaptureAvailable) return result;
        displays ??= ScreenCaptureInventory.Displays();
        // DXGI output indices do not share Win32 display ordering. Only associate
        // a mode when there is a single display; never label another monitor's mode as exact.
        // Named physical monitors are unambiguous; legacy DXGI IDs remain accepted by the encoder.
        result.Add(new("desktop", "Escritorio completo (todos los monitores)",
            displays.Count == 0 ? null : displays.Max(d => d.X + d.Width) - displays.Min(d => d.X),
            displays.Count == 0 ? null : displays.Max(d => d.Y + d.Height) - displays.Min(d => d.Y),
            displays is [{ RefreshRate: > 0 } only] ? only.RefreshRate : null));
        foreach (var display in displays)
            result.Add(new("display:" + display.Id, $"Pantalla {displays.ToList().IndexOf(display) + 1}" +
                (display.Primary ? " · principal" : "") + $" · {display.Name}", display.Width, display.Height, display.RefreshRate));
        foreach (var window in ScreenCaptureInventory.Windows())
            result.Add(new($"hwnd:{window.Handle}", window.Title, window.Width, window.Height, Kind: "window"));
        return result;
    }

    public async Task<ScreenEncoderCapability[]> CapabilitiesAsync(CancellationToken ct, bool refresh = false, bool portal = false)
    {
        if (_capabilities != null && !refresh) return _capabilities;
        await _probeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_capabilities != null && !refresh) return _capabilities;
            if (refresh) Volatile.Write(ref _speeds, null);
            if (!portal && !CaptureAvailable) return _capabilities = [];
            var capabilities = new List<ScreenEncoderCapability>();
            string listing;
            try
            {
                if (X11RemoteInput.IsSession)
                {
                    var devices = await RunAsync(["-hide_banner", "-devices"], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                    if (!Regex.IsMatch(devices.Output, @"\bx11grab\b"))
                        return _capabilities = ScreenEncoderOptions.Candidates.Select(e => new ScreenEncoderCapability(e, ScreenEncoderOptions.CodecForEncoder(e), false, "Este FFmpeg no admite la captura X11.")).ToArray();
                }
                listing = (await RunAsync(["-hide_banner", "-encoders"], TimeSpan.FromSeconds(8), ct)).Output;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return _capabilities = ScreenEncoderOptions.Candidates.Select(e => new ScreenEncoderCapability(e, ScreenEncoderOptions.CodecForEncoder(e), false, ex.Message)).ToArray();
            }
            var startup = new Dictionary<string, TimeSpan>();
            foreach (string encoder in ScreenEncoderOptions.Candidates)
            {
                if (!Regex.IsMatch(listing, @"\b" + encoder + @"\b"))
                {
                    capabilities.Add(new(encoder, ScreenEncoderOptions.CodecForEncoder(encoder), false, "No incluido en esta compilación de FFmpeg."));
                    continue;
                }
                try
                {
                    var options = new ScreenEncoderOptions { Codec = ScreenEncoderOptions.CodecForEncoder(encoder), Encoder = encoder, Width = 320, Height = 180, Fps = 30, Bitrate = 1_000_000 };
                    var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30" };
                    args.AddRange(EncodingArguments(options, encoder));
                    args.AddRange(["-frames:v", "2"]);
                    args.AddRange(ContainerArguments(options.Codec));
                    args.Add("pipe:1");
                    long began = Stopwatch.GetTimestamp();
                    await VerifyEncoderOutputAsync(args, options.Codec, ct).ConfigureAwait(false);
                    startup[encoder] = Stopwatch.GetElapsedTime(began);
                    capabilities.Add(new(encoder, options.Codec, true, null));
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { capabilities.Add(new(encoder, ScreenEncoderOptions.CodecForEncoder(encoder), false, ex.Message)); }
            }
            _capabilities = capabilities.ToArray();
            StartMeasuring(startup);
            return _capabilities;
        }
        finally { _probeGate.Release(); }
    }

    internal static List<string> EncodingArguments(ScreenEncoderOptions options, string encoder)
    {
        options.Validate();
        string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
        // An automatic or remote choice can end in an encoder without constant quality.
        string rateControl = ScreenEncoderOptions.RateControlsFor(encoder).Contains(options.RateControl) ? options.RateControl : "vbr";
        bool software = !ScreenEncoderOptions.IsHardware(encoder);
        // The FFmpeg process cannot be asked for a key frame, so automatic becomes periodic here. A larger buffer
        // lets those frames look like the image they replace instead of blurring it at every interval.
        bool automaticKeys = options.KeyFrameIntervalMs == 0;
        int keyFrameMs = automaticKeys ? ScreenEncoderOptions.FallbackKeyFrameMs : options.KeyFrameIntervalMs;
        int bufferMs = automaticKeys ? Math.Max(options.BufferMs, 200) : options.BufferMs;
        // Software encoders need an average below the ceiling to vary; hardware ones already drop on still images.
        long average = rateControl == "vbr" && software ? options.Bitrate * 3L / 4 : options.Bitrate;
        var args = new List<string> { "-an", "-c:v", encoder, "-pix_fmt", "yuv420p",
            // Without these the viewer guesses the matrix from the size and the colours shift.
            "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv", "-g", Number(Math.Max(1, options.Fps * keyFrameMs / 1000)),
            "-b:v", Number(average), "-maxrate", Number(options.Bitrate), "-bufsize", Number(Math.Max(options.Bitrate / options.Fps, (long)options.Bitrate * bufferMs / 1000)), "-bf", "0" };
        if (options.Codec == "h264") args.AddRange(["-profile:v", "high"]);
        if (options.Codec == "hevc") args.AddRange(["-profile:v", "main"]);
        if (options.Codec is "h264" or "hevc")
            args.AddRange(["-force_key_frames", FormattableString.Invariant($"expr:if(isnan(prev_forced_t),1,gte(t,prev_forced_t+{keyFrameMs / 1000.0}))")]);
        if (encoder.EndsWith("_nvenc", StringComparison.Ordinal))
        {
            args.AddRange(["-preset", options.PresetFor(encoder)!,
                "-tune", "ull", "-rc", rateControl == "cbr" ? "cbr" : "vbr", "-rc-lookahead", "0", "-zerolatency", "1", "-forced-idr", "1"]);
            if (rateControl == "crf") args.AddRange(["-cq", Number(Math.Max(1, options.Quality))]); // Zero means automatic.
        }
        else if (encoder == "libx264")
        {
            args.AddRange(["-preset", options.PresetFor(encoder)!,
                "-tune", "zerolatency"]);
            if (rateControl == "crf") args.AddRange(["-crf", Number(options.Quality)]);
        }
        else if (encoder == "libx265")
        {
            args.AddRange(["-preset", options.PresetFor(encoder)!, "-tune", "zerolatency",
                "-x265-params", "log-level=error:pools=2:frame-threads=1"]);
            if (rateControl == "crf") args.AddRange(["-crf", Number(options.Quality)]);
        }
        else if (encoder == "libvpx-vp9")
            args.AddRange(["-deadline", "realtime", "-cpu-used", options.PresetFor(encoder)!, "-row-mt", "1", "-lag-in-frames", "0",
                // libvpx only keeps a constant rate when the minimum matches the maximum.
                .. rateControl == "cbr" ? new[] { "-minrate", Number(options.Bitrate) } : []]);
        else if (encoder == "libsvtav1")
        {
            // SVT-AV1 rejects a ceiling with a variable rate.
            if (rateControl != "cbr") args.RemoveRange(args.IndexOf("-maxrate"), 4);
            args.AddRange(["-preset", options.PresetFor(encoder)!, "-svtav1-params", rateControl == "cbr" ? "lp=2:rc=2:pred-struct=1" : "lp=2:rc=1:pred-struct=2"]);
        }
        else if (encoder.EndsWith("_amf", StringComparison.Ordinal))
        {
            args.AddRange(["-usage", "ultralowlatency", "-quality", options.PresetFor(encoder)!, "-rc", rateControl == "cbr" ? "cbr" : "vbr_latency", "-preanalysis", "0"]);
            if (options.Codec == "hevc") args.AddRange(["-header_insertion_mode", "idr"]);
        }
        else if (encoder.EndsWith("_mf", StringComparison.Ordinal))
        {
            // Without hw_encoding Windows answers with its own software encoder. It has no names for the profiles.
            args.AddRange(["-hw_encoding", "1", "-scenario", "display_remoting", "-rate_control", rateControl == "cbr" ? "cbr" : "pc_vbr"]);
            args[args.IndexOf("-pix_fmt") + 1] = "nv12";
            args[args.IndexOf("-profile:v") + 1] = options.Codec == "h264" ? "100" : "1";
        }
        return args;
    }

    internal static List<string> CaptureArguments(ScreenEncoderOptions options, string encoder)
    {
        // A camera does not depend on the kind of desktop.
        if (OperatingSystem.IsLinux() && options.Source.StartsWith("camera:", StringComparison.Ordinal)) return LinuxCameraArguments(options, encoder);
        if (!CaptureAvailable) throw new PlatformNotSupportedException("La captura requiere el adaptador FFmpeg nativo de este dispositivo.");
        if (X11RemoteInput.IsSession) return X11CaptureArguments(options, encoder);
        if (options.Source.StartsWith("camera:", StringComparison.Ordinal))
        {
            string name = options.Source[7..];
            if (string.IsNullOrWhiteSpace(name) || name.Length > 2048 || name.Contains('\0')) throw new ArgumentException("Cámara inválida.");
            var camera = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostdin", "-f", "dshow", "-i", "video=" + name,
                "-vf", ScaleFilter(options), "-r", options.Fps.ToString(CultureInfo.InvariantCulture) };
            camera.AddRange(EncodingArguments(options, encoder)); camera.AddRange(ContainerArguments(options.Codec)); camera.Add("pipe:1"); return camera;
        }
        if (options.Source == "dxgi:0") return DxgiCaptureArguments(options, encoder, 0, direct: false);
        string source = "desktop";
        CaptureDisplay? display = null;
        if (options.Source.StartsWith("window:", StringComparison.Ordinal) && int.TryParse(options.Source[7..], out int pid))
        {
            using var process = Process.GetProcessById(pid);
            if (process.MainWindowHandle == IntPtr.Zero) throw new ArgumentException("La ventana seleccionada ya no está disponible.");
            source = $"hwnd={process.MainWindowHandle.ToInt64()}";
        }
        else if (options.Source.StartsWith("hwnd:", StringComparison.Ordinal) &&
                 long.TryParse(options.Source[5..], out long hwnd) &&
                 ScreenCaptureInventory.Windows().Any(w => w.Handle == hwnd))
            source = $"hwnd={hwnd}";
        else if (options.Source.StartsWith("display:", StringComparison.Ordinal))
            display = ScreenCaptureInventory.Displays().FirstOrDefault(d => "display:" + d.Id == options.Source)
                ?? throw new ArgumentException("El monitor seleccionado ya no está disponible.");
        else if (options.Source != "desktop") throw new ArgumentException("Fuente de captura desconocida.");
        var args = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostdin", "-f", "gdigrab", "-framerate", options.Fps.ToString(CultureInfo.InvariantCulture),
            "-draw_mouse", "1", "-i", source, "-vf", ScaleFilter(options) };
        if (display != null)
            args.InsertRange(args.IndexOf("-i"), ["-offset_x", display.X.ToString(CultureInfo.InvariantCulture),
                "-offset_y", display.Y.ToString(CultureInfo.InvariantCulture), "-video_size", $"{display.Width}x{display.Height}"]);
        args.AddRange(EncodingArguments(options, encoder));
        // Each cluster is flushed as soon as possible. Container overhead stays
        // local: only demuxed packets travel over the existing P2P protocol.
        args.AddRange(ContainerArguments(options.Codec));
        args.Add("pipe:1");
        return args;
    }

    internal static async Task<NativeCamera[]> CamerasAsync()
    {
        if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()) return await Task.Run(() => LinuxCamera.List()).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows()) return [];
        var start=new ProcessStartInfo(Executable){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true};
        foreach(string arg in new[]{"-hide_banner","-list_devices","true","-f","dshow","-i","dummy"})start.ArgumentList.Add(arg);
        using var process=Process.Start(start)!;using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var stderr=process.StandardError.ReadToEndAsync(timeout.Token);var stdout=process.StandardOutput.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token),stderr,stdout).ConfigureAwait(false);
            var result=new List<NativeCamera>();string? label=null;
            foreach(string line in (await stderr).Split('\n'))
            {
                var video=Regex.Match(line,"\"(.*)\" \\(video\\)");
                if(video.Success){label=video.Groups[1].Value;continue;}
                if(label!=null){var alternative=Regex.Match(line,"Alternative name \"(.*)\"");if(alternative.Success){result.Add(new("camera:"+alternative.Groups[1].Value,label));label=null;}}
            }
            return result.ToArray();
        }
        finally{try{if(!process.HasExited)process.Kill();}catch{}}
    }

    internal static string[] ContainerArguments(string codec) => codec == "av1"
        ? ["-f", "ivf", "-flush_packets", "1"]
        : ["-f", "matroska", "-cluster_time_limit", "1", "-flush_packets", "1"];

    internal static IScreenVideoReader CreateReader(string codec, Stream stream, int frameRate = 30) => codec == "av1" ? new Av1IvfVideoReader(stream) : new MatroskaVideoReader(stream, frameRate);

    internal static List<string> DxgiCaptureArguments(ScreenEncoderOptions options, string encoder, int outputIndex, bool direct)
        => DxgiCaptureArguments(options, encoder, DesktopDuplicationSource(outputIndex, options.Fps), direct);

    private static string DesktopDuplicationSource(int index, int fps)
        => FormattableString.Invariant($"ddagrab=output_idx={index}:framerate={fps}:draw_mouse=1:output_fmt=bgra");

    internal static List<string> PortalArguments(ScreenEncoderOptions options, string encoder)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostdin", "-f", "yuv4mpegpipe",
            "-i", "pipe:0", "-vf", ScaleFilter(options) };
        args.AddRange(EncodingArguments(options, encoder));
        args.AddRange(ContainerArguments(options.Codec));
        args.Add("pipe:1");
        return args;
    }

    private static List<string> DxgiCaptureArguments(ScreenEncoderOptions options, string encoder, string source, bool direct, bool composed = false)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostdin", "-f", "lavfi", "-i", source };
        if (!direct) args.AddRange(["-vf", (composed ? "" : "hwdownload,format=bgra,") + ScaleFilter(options)]);
        args.AddRange(EncodingArguments(options, encoder));
        if (direct) args[args.IndexOf("-pix_fmt") + 1] = "d3d11";
        args.AddRange(ContainerArguments(options.Codec));
        args.Add("pipe:1");
        return args;
    }

    internal static string? DxgiDesktopGraph(IReadOnlyList<CaptureDisplay> displays, int fps,
        Func<CaptureDisplay, int?> outputIndex)
    {
        if (displays.Count < 2) return null;
        int left = displays.Min(d => d.X), top = displays.Min(d => d.Y);
        var inputs = new StringBuilder();
        var labels = new StringBuilder();
        var layout = new List<string>();
        var indices = new HashSet<int>();
        foreach (var display in displays.OrderByDescending(d => d.Primary))
        {
            if (outputIndex(display) is not int index || !indices.Add(index)) return null;
            // xstack requires non-overlapping input rectangles.
            if (displays.Any(other => other.Id != display.Id && display.X < other.X + other.Width &&
                other.X < display.X + display.Width && display.Y < other.Y + other.Height && other.Y < display.Y + display.Height))
                return null;
            string label = FormattableString.Invariant($"[screen{index}]");
            inputs.Append(DesktopDuplicationSource(index, fps)).Append(",hwdownload,format=bgra").Append(label).Append(';');
            labels.Append(label);
            layout.Add(FormattableString.Invariant($"{display.X - left}_{display.Y - top}"));
        }
        return FormattableString.Invariant($"{inputs}{labels}xstack=inputs={displays.Count}:layout={string.Join('|', layout)}:fill=black");
    }

    private static string CapturedMonitors(string source) => !OperatingSystem.IsWindows() ? "" : string.Join('|', ScreenCaptureInventory.Displays()
        .Where(display => source == "desktop" || source == "display:" + display.Id)
        .Select(display => FormattableString.Invariant($"{display.Id} {display.X} {display.Y} {display.Width} {display.Height} {ScreenCaptureInventory.DxgiOutputIndex(display)}")));

    private sealed record CaptureAttempt(string Encoder, string Mode, Func<List<string>>? Arguments,
        WindowsScreenReader.Region[]? Regions = null, int Width = 0, int Height = 0);

    private IEnumerable<CaptureAttempt> CaptureAttempts(
        ScreenEncoderOptions options, IEnumerable<string> encoders)
    {
        CaptureDisplay? display = null;
        int? dxgiOutput = null;
        string? desktopGraph = null;
        WindowsScreenReader.Region[]? regions = null;
        if (_usesDefaultCapture && OperatingSystem.IsWindows())
        {
            if (options.Source == "dxgi:0") dxgiOutput = 0;
            else if (options.Source == "desktop" || options.Source.StartsWith("display:", StringComparison.Ordinal))
            {
                var displays = ScreenCaptureInventory.Displays();
                if (options.Source == "desktop")
                {
                    if (displays.Count == 1) display = displays[0];
                    else
                    {
                        var indices = displays.ToDictionary(d => d, ScreenCaptureInventory.DxgiOutputIndex);
                        desktopGraph = DxgiDesktopGraph(displays, options.Fps, d => indices[d]);
                        if (desktopGraph != null)
                            regions = displays.OrderByDescending(d => d.Primary).Select(d => Region(d, indices[d]!.Value)).ToArray();
                    }
                }
                else display = displays.FirstOrDefault(d => "display:" + d.Id == options.Source);
                if (display != null)
                {
                    dxgiOutput = ScreenCaptureInventory.DxgiOutputIndex(display);
                    if (dxgiOutput is int index) regions = [Region(display, index)];
                }
            }
        }
        foreach (string encoder in encoders)
        {
            if (regions is { Length: > 0 and <= 16 } && WindowsScreenReader.Supports(encoder))
            {
                var (width, height) = WindowsScreenReader.Fit(regions.Max(r => r.X + r.Width) - regions.Min(r => r.X),
                    regions.Max(r => r.Y + r.Height) - regions.Min(r => r.Y), options);
                if (width >= 128 && height >= 128)
                    yield return new(encoder, encoder.EndsWith("_mf", StringComparison.Ordinal) ? "D3D11 + Media Foundation nativo" : "D3D11 + NVENC nativo", null, regions, width, height);
            }
            if (desktopGraph != null)
                yield return new(encoder, "DXGI + composición de monitores", () => DxgiCaptureArguments(options, encoder, desktopGraph, direct: false, composed: true));
            if (dxgiOutput is int outputIndex)
            {
                if (encoder.EndsWith("_nvenc", StringComparison.Ordinal) && display is { } monitor &&
                    monitor.Width <= options.Width && monitor.Height <= options.Height && (monitor.Width | monitor.Height) % 2 == 0)
                    yield return new(encoder, "DXGI + NVENC directo", () => DxgiCaptureArguments(options, encoder, outputIndex, direct: true));
                yield return new(encoder, "DXGI + CPU scaling", () => DxgiCaptureArguments(options, encoder, outputIndex, direct: false));
                if (options.Source == "dxgi:0") continue;
            }
            string mode = !_usesDefaultCapture ? "FFmpeg" :
                options.Source.StartsWith("camera:", StringComparison.Ordinal) ? OperatingSystem.IsWindows() ? "DirectShow capture" : "V4L2 capture" :
                X11RemoteInput.IsSession ? "X11 capture + CPU scaling" : "GDI capture + CPU scaling";
            yield return new(encoder, mode, () => _captureArguments(options, encoder));
        }
        static WindowsScreenReader.Region Region(CaptureDisplay d, int index) => new(index, d.X, d.Y, d.Width, d.Height);
    }

    internal static string ScaleFilter(ScreenEncoderOptions options) =>
        $"scale=w='trunc(min(iw,min({options.Width},{options.Height}*iw/ih))/2)*2':h='trunc(min(ih,min({options.Height},{options.Width}*ih/iw))/2)*2':out_color_matrix=bt709:out_range=tv";

    public async Task<NativeScreenProfile> StartAsync(ScreenEncoderOptions options,
        Func<NativeScreenProfile, Task<bool>> approve,
        Func<byte, byte[], Task> output, CancellationToken ct)
    {
        options.Validate();
        bool portal = options.Source == LinuxScreenPortal.Source;
        if (portal && (!LinuxScreenPortal.IsWayland || !_usesDefaultCapture))
            throw new InvalidOperationException("El portal de captura solo está disponible en una sesión Wayland.");
        var encoders = ScreenEncoderOptions.Candidates.Where(id => !id.EndsWith("_mediacodec", StringComparison.Ordinal) &&
            (OperatingSystem.IsWindows() || !id.EndsWith("_mf", StringComparison.Ordinal)) &&
            ScreenEncoderOptions.CodecForEncoder(id) == options.Codec && (options.Encoder == "auto" || id == options.Encoder)).ToArray();
        if (_capabilities is { Length: > 0 } known && options.Encoder == "auto")
            encoders = encoders.OrderByDescending(id => known.Any(e => e.Id == id && e.Available)).ToArray();
        if (encoders.Length == 0) throw new InvalidOperationException("No hay un codificador FFmpeg para este formato en esta plataforma.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            await StopCoreAsync().ConfigureAwait(false);
            if (ScreenShape.TryParse(options.Source, out var shape))
            {
                _showsVirtualScreen = true;
                options = ForShape(options, shape) with { Source = await Task.Run(() => VirtualScreen.Shared.Show(shape), ct).ConfigureAwait(false) };
            }
            else await HideVirtualScreenAsync().ConfigureAwait(false);
            Exception? last = null;
            var attempts = portal
                ? encoders.Take(1).Select(encoder => new CaptureAttempt(encoder, "Wayland · PipeWire", () => PortalArguments(options, encoder)))
                : CaptureAttempts(options, encoders);
            foreach (var attempt in attempts)
            {
                var encoder = attempt.Encoder;
                bool approvalStarted = false;
                try
                {
                    var captureCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    _captureCts = captureCts;
                    var ready = new TaskCompletionSource<NativeScreenProfile>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    long generation = Math.Max(Interlocked.Increment(ref _generation), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    Interlocked.Exchange(ref _generation, generation);
                    var statistics = new ScreenCaptureMetrics(attempt.Mode);
                    IScreenVideoReader reader;
                    string captured = CapturedMonitors(options.Source);
                    if (attempt.Regions != null)
                        reader = new ReopeningScreenReader(OpenWindows(), OpenWindows, DesktopLocked);
                    else if (_usesDefaultCapture && (options.Source == "desktop" || options.Source.StartsWith("display:", StringComparison.Ordinal)) && OpenSecure() is { } locked)
                        reader = new ReopeningScreenReader(locked, RestartProcess, DesktopLocked);
                    else
                    {
                        _process = StartProcess(attempt.Arguments!(), portal);
                        if (portal) _portalSource = LinuxScreenPortal.Start(options.Fps, options.AllowControl);
                        reader = CreateReader(options.Codec, _process.StandardOutput.BaseStream, options.Fps);
                        if (_usesDefaultCapture && OperatingSystem.IsWindows() && (options.Source == "desktop" || options.Source.StartsWith("display:", StringComparison.Ordinal)))
                            reader = new ReopeningScreenReader(reader, RestartProcess, DesktopLocked);
                    }
                    SecureDesktopReader? OpenSecure()
                    {
                        if (OpenSecureDesktop is not { } open || !DesktopLocked() || open(options, encoder, generation) is not { } secure) return null;
                        _windowsReader = secure;
                        return secure;
                    }
                    IScreenVideoReader OpenWindows() => OpenSecure() ??
                        (_windowsReader = new WindowsScreenReader(options, attempt.Regions!, attempt.Width, attempt.Height, generation, statistics, NeedsPeriodicKeyFrames, Ready, encoder));
                    IScreenVideoReader RestartProcess()
                    {
                        captureCts.Token.ThrowIfCancellationRequested();
                        if (OpenSecure() is { } secure) return secure;
                        _windowsReader = null;
                        // FFmpeg takes a monitor by its number, which can be another one now. Nobody chose to share that one.
                        if (CapturedMonitors(options.Source) != captured) throw new IOException("El monitor que se compartía ya no está disponible.");
                        var next = StartProcess(attempt.Arguments!());
                        Kill(_process);
                        _process = next;
                        // The capture may be ending at this very moment, with only the previous process in sight.
                        captureCts.Token.Register(() => Kill(next));
                        _ = ReadErrorsAsync(next, captureCts.Token);
                        return CreateReader(options.Codec, next.StandardOutput.BaseStream, options.Fps);
                    }
                    var process = _process;
                    var portalSource = _portalSource;
                    if (portalSource != null) _portalInput = CopyPortalInputAsync(portalSource, process!, captureCts.Token);
                    Task<string> errors = ReadCaptureErrorsAsync(process, portalSource, captureCts.Token);
                    _statistics = statistics;
                    _pump = Task.Run(async () =>
                    {
                        bool started = false;
                        // Allow about 50 ms of frames at the requested rate. The muxer
                        // can deliver several frames together even with a ready sender.
                        var queue = new RealtimeScreenFrameQueue(Math.Max(2, (options.Fps + 19) / 20), statistics, RequestKeyFrame);
                        var sender = Task.Run(async () =>
                        {
                            try
                            {
                                await resume.Task.WaitAsync(captureCts.Token).ConfigureAwait(false);
                                await queue.DrainAsync(frame => output(options.CodecId, reader.BuildWirePacket(frame, generation)).WaitAsync(captureCts.Token), captureCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (captureCts.IsCancellationRequested) { }
                            catch (Exception ex)
                            {
                                Profile = null;
                                Failed?.Invoke(ex.Message);
                                captureCts.Cancel();
                                Kill(process);
                                LinuxScreenPortal.Stop(portalSource);
                            }
                        });
                        try
                        {
                            await reader.ReadAsync(async frame =>
                            {
                                statistics.Encode(frame);
                                if (!started)
                                {
                                    if (!frame.KeyFrame) return;
                                    started = true;
                                    ready.TrySetResult(new(encoder, options.CodecId, reader.Width, reader.Height, options.Fps, reader.WebCodecString(), reader.WebDescription, generation, attempt.Mode));
                                    await resume.Task.WaitAsync(captureCts.Token).ConfigureAwait(false);
                                }
                                queue.Enqueue(frame);
                            }, captureCts.Token).ConfigureAwait(false);
                            if (!captureCts.IsCancellationRequested)
                            {
                                LinuxScreenPortal.Stop(portalSource);
                                throw new IOException("FFmpeg dejó de producir vídeo. " + await errors.ConfigureAwait(false));
                            }
                        }
                        catch (Exception ex)
                        {
                            if (!started && !captureCts.IsCancellationRequested)
                            {
                                Kill(process);
                                LinuxScreenPortal.Stop(portalSource);
                                string diagnostic = Tail(await errors.ConfigureAwait(false));
                                ready.TrySetException(new IOException($"{encoder}: {ex.Message} {diagnostic}".Trim(), ex));
                            }
                            else ready.TrySetException(ex);
                            if (!captureCts.IsCancellationRequested && resume.Task.IsCompletedSuccessfully)
                            {
                                Profile = null;
                                Failed?.Invoke(ex.Message);
                            }
                        }
                        finally
                        {
                            queue.Complete();
                            captureCts.Cancel();
                            try { await sender.ConfigureAwait(false); } catch { }
                        }
                    });
                    using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct, captureCts.Token);
                    // Use the request token for the first-frame wait so a failed encoder's
                    // teardown cannot mask its stderr with an OperationCanceledException.
                    var profile = await ready.Task.WaitAsync(TimeSpan.FromSeconds(portal ? 90 : 12), ct).ConfigureAwait(false);
                    PendingProfile = profile;
                    approvalStarted = true;
                    if (!await approve(profile).WaitAsync(startupCts.Token).ConfigureAwait(false)) throw new InvalidOperationException("No se ha autorizado el inicio de esta captura.");
                    Profile = profile;
                    PendingProfile = null;
                    resume.TrySetResult();
                    return profile;
                }
                catch (Exception ex)
                {
                    last = ex;
                    await StopCoreAsync().ConfigureAwait(false);
                    if (ct.IsCancellationRequested || approvalStarted) throw;
                }
            }
            throw new InvalidOperationException("No se pudo iniciar la captura FFmpeg: " + last?.Message, last);
        }
        catch
        {
            await HideVirtualScreenAsync().ConfigureAwait(false);
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            await HideVirtualScreenAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>The box of a transmission lies on its side. An upright screen fills it upright.</summary>
    internal static ScreenEncoderOptions ForShape(ScreenEncoderOptions options, ScreenShape shape) => shape.Height <= shape.Width
        ? options : options with { Width = options.Height, Height = Math.Min(options.Width, 4320) };

    // The monitors come back with the end of the capture that turned them off, whatever ends it.
    private async Task HideVirtualScreenAsync()
    {
        if (!_showsVirtualScreen) return;
        try
        {
            await Task.Run(VirtualScreen.Shared.Hide).ConfigureAwait(false);
            _showsVirtualScreen = false;
        }
        catch (Exception ex) { VirtualScreen.Log(ex.Message); }
    }

    private async Task StopCoreAsync()
    {
        Profile = null;
        PendingProfile = null;
        _windowsReader = null;
        _statistics = null;
        _captureCts?.Cancel();
        Kill(_process);
        LinuxScreenPortal.Stop(_portalSource);
        if (_pump != null) { try { await _pump.ConfigureAwait(false); } catch { } }
        if (_portalInput != null) { await _portalInput.ConfigureAwait(false); _portalInput = null; }
        _portalSource?.Dispose(); _portalSource = null; _portalStream = null;
        _process?.Dispose(); _process = null;
        _captureCts?.Dispose(); _captureCts = null;
        _pump = null;
    }

    private static Process StartProcess(IEnumerable<string> args, bool pipeInput = false)
    {
        var info = new ProcessStartInfo(Executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = pipeInput };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("No se pudo ejecutar FFmpeg.");
    }

    private static async Task CopyPortalInputAsync(Process portal, Process encoder, CancellationToken token)
    {
        try
        {
            await using var input = encoder.StandardInput.BaseStream;
            await portal.StandardOutput.BaseStream.CopyToAsync(input, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task<string> ReadCaptureErrorsAsync(Process? encoder, Process? portal, CancellationToken token)
    {
        if (encoder == null) return "";
        var encoderErrors = ReadErrorsAsync(encoder, token);
        if (portal == null) return await encoderErrors.ConfigureAwait(false);
        var portalErrors = ReadPortalErrorsAsync(portal, token);
        return (await encoderErrors.ConfigureAwait(false)) + " " + (await portalErrors.ConfigureAwait(false));
    }

    private static async Task<string> ReadErrorsAsync(Process process, CancellationToken ct, Func<string, bool>? consume = null)
    {
        var tail = new StringBuilder();
        try
        {
            while (await process.StandardError.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (consume?.Invoke(line) == true) continue;
                tail.AppendLine(line);
                if (tail.Length > 8192) tail.Remove(0, tail.Length - 4096);
            }
        }
        catch (OperationCanceledException) { }
        return tail.ToString();
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        using var process = StartProcess(args);
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).WaitAsync(timeout, ct).ConfigureAwait(false);
            return (process.ExitCode, await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false));
        }
        finally { Kill(process); }
    }

    // Verify the same muxer, parser and codec metadata used for transmission.
    // A successful encode to the null muxer does not establish a usable stream.
    private static async Task VerifyEncoderOutputAsync(IEnumerable<string> args, string codec, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var process = StartProcess(args);
        var errors = ReadErrorsAsync(process, timeout.Token);
        try
        {
            var reader = CreateReader(codec, process.StandardOutput.BaseStream);
            bool keyFrame = false;
            await reader.ReadAsync(frame =>
            {
                if (frame.KeyFrame)
                {
                    _ = reader.BuildWirePacket(frame, 0);
                    keyFrame = true;
                }
                return Task.CompletedTask;
            }, timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (process.ExitCode != 0 || !keyFrame || reader.Width != 320 || reader.Height != 180)
                throw new IOException("FFmpeg no produjo vídeo utilizable. " + Tail(await errors.ConfigureAwait(false)));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("El codificador FFmpeg no respondió en ocho segundos.");
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException)
        {
            // IVF can fail before its header exists when a driver rejects the
            // encoder. Preserve FFmpeg's actual reason in the capability table.
            Kill(process);
            string diagnostic = "";
            try { diagnostic = Tail(await errors.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false)); }
            catch (TimeoutException) { }
            throw new IOException(ex.Message + " " + diagnostic, ex);
        }
        finally
        {
            Kill(process);
            timeout.Cancel();
            try { await errors.ConfigureAwait(false); } catch { }
        }
    }

    private static void Kill(Process? process) { try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { } }
    private static string Tail(string text) => text.Length > 1500 ? text[^1500..] : text.Trim();
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        Kill(_process);
        LinuxScreenPortal.Stop(_portalSource);
        // Shutdown cancellation unblocks demuxing and negotiation. Cleanup owns
        // the same gate as start/stop, preventing a surviving capture process.
        _ = StopAsync();
    }
}
