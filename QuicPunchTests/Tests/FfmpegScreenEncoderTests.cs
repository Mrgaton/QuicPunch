using System.Diagnostics;
using System.Text.Json;
using QuicNet.Video;

namespace QuicPunchTests.Tests;

public static class FfmpegScreenEncoderTests
{
    private static readonly List<object> BrowserFixtures = [];
    public static async Task RunAsync()
    {
        TestValidationAndTuning();
        TestBandwidthController(); TestQueueMonitor(); TestPlayoutClock();
        string resolvedExecutable = FfmpegScreenEncoder.Executable;
        // En Linux solo se garantizan las carpetas estándar: una propia de quien prueba sí depende de su PATH.
        if (Path.IsPathRooted(resolvedExecutable) && (OperatingSystem.IsWindows() ||
            Path.GetDirectoryName(resolvedExecutable) is "/usr/bin" or "/usr/local/bin" or "/snap/bin"))
        {
            string? oldPath = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", "");
                Assert(FfmpegScreenEncoder.Executable == resolvedExecutable && File.Exists(resolvedExecutable),
                    "FFmpeg resolution must not depend on the desktop inheriting an updated PATH.");
            }
            finally { Environment.SetEnvironmentVariable("PATH", oldPath); }
        }
        foreach (var display in ScreenCaptureInventory.Displays())
        {
            Assert(display.Width > 0 && display.Height > 0 && display.RefreshRate >= 0, "Invalid active display mode.");
            Console.WriteLine($"[DISPLAY] {display.Width}x{display.Height} @ {display.RefreshRate} Hz");
            var source = FfmpegScreenEncoder.Sources().Single(s => s.Id == "display:" + display.Id);
            Assert(source.Width == display.Width && source.Height == display.Height, "Monitor source lost its physical bounds.");
            var args = FfmpegScreenEncoder.CaptureArguments(new() { Source = source.Id }, "h264_nvenc");
            Assert(args[args.IndexOf("-video_size") + 1] == $"{display.Width}x{display.Height}" &&
                args.IndexOf("-offset_x") < args.IndexOf("-i"), "Monitor capture must use input bounds before opening the desktop.");
            Assert(ScreenCaptureInventory.DxgiOutputIndex(display with { Id = display.Id + "_different" }) == null,
                "A display with the same bounds and a different identity must not use this DXGI output.");
        }
        await TestNoUpscalingAsync();
        await TestRealPacketsAsync("libvpx-vp9", ["-deadline", "realtime", "-cpu-used", "8", "-lag-in-frames", "0"], "vp09.", 2560, 1440, 15);
        await TestMalformedContainerAsync();
        await TestBoundedQueueAsync();
        // Synthetic frames only: these tests never capture the user's screen.
        await TestRealPacketsAsync("libx264", ["-preset", "ultrafast", "-tune", "zerolatency", "-bf", "0"], "avc1.");
        var manualTuning = FfmpegScreenEncoder.EncodingArguments(new() { Encoder = "libx264", EncoderPreset = "medium" }, "libx264");
        manualTuning.RemoveRange(manualTuning.IndexOf("-c:v"), 2);
        manualTuning[manualTuning.IndexOf("-g") + 1] = "4";
        await TestRealPacketsAsync("libx264", manualTuning.ToArray(), "avc1.");
        await TestRealPacketsAsync("libx265", ["-preset", "ultrafast", "-tune", "zerolatency", "-x265-params", "log-level=error:pools=1:frame-threads=1", "-bf", "0"], "hvc1.");
        await TestRealPacketsAsync("libaom-av1", ["-cpu-used", "8", "-lag-in-frames", "0"], "av01.");
        using var encoder = new FfmpegScreenEncoder();
        var capabilities = await encoder.CapabilitiesAsync(CancellationToken.None);
        if (capabilities.FirstOrDefault(item => item is { Available: true, Hardware: true }) is { } fast)
        {
            double rate = await FfmpegScreenEncoder.MeasureEncoderAsync(fast.Id, TimeSpan.Zero, CancellationToken.None);
            // No graphics card is outside of this, so a mistake in the units would show.
            if (rate is < 1920d * 1080 * 20 or > 1920d * 1080 * 5000) throw new Exception($"{fast.Id} cannot encode {rate} pixels per second.");
            Console.WriteLine($"PASS: {fast.Id} measured at {rate / (1920 * 1080):0} pictures of 1080p per second, start included");
        }
        foreach (var capability in capabilities)
        {
            Console.WriteLine($"[ENCODER] {capability.Id}: {capability.Available} {capability.Reason}");
            if (capability.Available)
            {
                var settings = new ScreenEncoderOptions { Codec = capability.Codec, Encoder = capability.Id };
                var tuning = FfmpegScreenEncoder.EncodingArguments(settings, capability.Id);
                // Remove -c:v: TestRealPackets already supplies the chosen encoder.
                int codecIndex = tuning.IndexOf("-c:v"); tuning.RemoveRange(codecIndex, 2);
                tuning[tuning.IndexOf("-g") + 1] = "4";
                await TestRealPacketsAsync(capability.Id, tuning.ToArray(), capability.Codec switch { "h264" => "avc1.", "hevc" => "hvc1.", "vp9" => "vp09.", _ => "av01." });
            }
        }
        foreach (string implementation in new[] { "libx264", "h264_nvenc" })
            if (capabilities.Any(c => c.Id == implementation && c.Available)) await TestCaptureLifecycleAsync(implementation);
        if (OperatingSystem.IsWindows())
            foreach (string implementation in new[] { "h264_nvenc", "hevc_nvenc", "h264_mf", "hevc_mf" })
                if (capabilities.Any(c => c.Id == implementation && c.Available)) await Task.WhenAll(TestNativeWindowsEncodeAsync(implementation), TestNativeWindowsEncodeAsync(implementation, legacyReceiver: true));
        if (capabilities.Any(c => c.Id == "libx264" && c.Available)) await NativeWindowCaptureTests.RunAsync();
        if (Environment.GetEnvironmentVariable("QUICNET_SCREEN_TEST_FIXTURES") is { Length: > 0 } fixturePath)
            await File.WriteAllTextAsync(fixturePath, JsonSerializer.Serialize(BrowserFixtures));
        Console.WriteLine("FFmpeg screen encoder tests passed.");
    }

    private static void TestValidationAndTuning()
    {
        var dxgiOptions = new ScreenEncoderOptions { Encoder = "h264_nvenc", Fps = 144 };
        var direct = FfmpegScreenEncoder.DxgiCaptureArguments(dxgiOptions, dxgiOptions.Encoder, 2, direct: true);
        Assert(direct[direct.IndexOf("-i") + 1].StartsWith("ddagrab=output_idx=2:framerate=144:") &&
            direct[direct.IndexOf("-pix_fmt") + 1] == "d3d11" && !direct.Contains("-vf"),
            "Native-size NVENC capture must pass DXGI textures directly from the selected output.");
        var scaled = FfmpegScreenEncoder.DxgiCaptureArguments(dxgiOptions, dxgiOptions.Encoder, 2, direct: false);
        Assert(scaled[scaled.IndexOf("-vf") + 1] == "hwdownload,format=bgra," + FfmpegScreenEncoder.ScaleFilter(dxgiOptions),
            "Resizing must download the captured frames before scaling.");
        CaptureDisplay left = new("left", "Left", 1920, 1080, 60, -1920, 151);
        CaptureDisplay main = new("main", "Main", 1920, 1080, 144, 0, 0, Primary: true);
        int? OutputIndex(CaptureDisplay display) => display.Id == main.Id ? 2 : 1;
        Assert(FfmpegScreenEncoder.DxgiDesktopGraph([left, main], 144, OutputIndex)?
            .EndsWith("[screen2][screen1]xstack=inputs=2:layout=1920_0|0_151:fill=black") == true,
            "Desktop capture must retain the offset and gaps between all screens.");
        Assert(FfmpegScreenEncoder.DxgiDesktopGraph([left, main], 144, d => d.Id == main.Id ? 2 : null) == null &&
            FfmpegScreenEncoder.DxgiDesktopGraph([left with { X = -100 }, main], 144, OutputIndex) == null,
            "Desktop composition requires all outputs and a non-overlapping layout.");
        foreach (var (bitrate, bufferMs) in new[] { (12_000_000, 250), (30_000_000, 100), (100_000_000, 250) })
        {
            var largeBuffer = FfmpegScreenEncoder.EncodingArguments(new() { Bitrate = bitrate, BufferMs = bufferMs, KeyFrameIntervalMs = 1000 }, "libx264");
            Assert(long.Parse(largeBuffer[largeBuffer.IndexOf("-bufsize") + 1]) == (long)bitrate * bufferMs / 1000,
                "VBV size overflowed at a supported bitrate/latency setting.");
        }
        var onDemand = FfmpegScreenEncoder.EncodingArguments(new() { Fps = 30, Bitrate = 8_000_000, BufferMs = 50 }, "libx264");
        Assert(onDemand[onDemand.IndexOf("-g") + 1] == "60" && onDemand[onDemand.IndexOf("-bufsize") + 1] == "1600000",
            "A process that cannot be asked for key frames must send them periodically, with room to keep a still image sharp.");
        new ScreenEncoderOptions { KeyFrameIntervalMs = 0 }.Validate();
        try { new ScreenEncoderOptions { KeyFrameIntervalMs = 100 }.Validate(); throw new Exception("An unusable key frame interval was accepted."); }
        catch (ArgumentException) { }
        TestAutomaticChoice();
        foreach (var (encoder, codec) in new[] { ("libx264", "h264"), ("libx265", "hevc"), ("libvpx-vp9", "vp9"), ("libsvtav1", "av1") })
        {
            var cpu = new ScreenEncoderOptions { Encoder = encoder, Codec = codec };
            cpu.Validate();
            Assert(!ScreenEncoderOptions.IsHardware(encoder) && ScreenEncoderOptions.CodecForEncoder(encoder) == codec, "CPU encoder mapping is invalid.");
            Assert(FfmpegScreenEncoder.EncodingArguments(cpu, encoder).Contains(encoder), "CPU encoder was not selected.");
        }
        var options = new ScreenEncoderOptions { Codec = "av1", Encoder = "av1_nvenc", RateControl = "crf", Quality = 19, Preset = "quality" };
        var args = FfmpegScreenEncoder.EncodingArguments(options, options.Encoder);
        Assert(args.Contains("ull") && args.Contains("p5") && args.Contains("-cq"), "NVENC realtime tuning missing.");
        args = FfmpegScreenEncoder.EncodingArguments(options with { Encoder = "av1_amf" }, "av1_amf");
        Assert(args.Contains("ultralowlatency") && args.Contains("vbr_latency") && !args.Contains("-cq"), "AMF tuning must differ from NVENC.");
        args = FfmpegScreenEncoder.EncodingArguments(new() { Encoder = "h264_mf" }, "h264_mf");
        Assert(args[args.IndexOf("-hw_encoding") + 1] == "1" && args[args.IndexOf("-pix_fmt") + 1] == "nv12" && !args.Contains("high") &&
            WindowsScreenReader.Supports("hevc_mf") && !WindowsScreenReader.Supports("h264_amf"), "Media Foundation must only be used with the graphics card.");
        string Argument(string encoder, string rateControl, string name)
        {
            var values = FfmpegScreenEncoder.EncodingArguments(new() { Codec = ScreenEncoderOptions.CodecForEncoder(encoder), Encoder = encoder,
                RateControl = rateControl, Bitrate = 8_000_000, Quality = 19 }, encoder);
            int index = values.IndexOf(name);
            return index < 0 ? "" : values[index + 1];
        }
        Assert(Argument("h264_nvenc", "vbr", "-rc") == "vbr" && Argument("h264_nvenc", "vbr", "-cq") == "" &&
            Argument("h264_nvenc", "crf", "-cq") == "19" && Argument("h264_nvenc", "cbr", "-rc") == "cbr" &&
            Argument("libx264", "crf", "-crf") == "19" && Argument("libx264", "vbr", "-crf") == "" &&
            Argument("libx264", "vbr", "-b:v") == "6000000" && Argument("libx264", "vbr", "-maxrate") == "8000000" &&
            Argument("libvpx-vp9", "cbr", "-minrate") == "8000000" && Argument("libvpx-vp9", "vbr", "-minrate") == "" &&
            Argument("libsvtav1", "vbr", "-maxrate") == "" && Argument("libsvtav1", "crf", "-svtav1-params").Contains("rc=1"),
            "Constant bitrate, variable bitrate and constant quality must reach each encoder as distinct settings.");
        foreach (var (encoder, codec, preset, flag) in new[] {
            ("h264_nvenc", "h264", "p7", "-preset"), ("hevc_nvenc", "hevc", "p2", "-preset"),
            ("libx264", "h264", "medium", "-preset"), ("libx265", "hevc", "slow", "-preset"),
            ("libvpx-vp9", "vp9", "4", "-cpu-used"), ("libsvtav1", "av1", "6", "-preset"),
            ("av1_amf", "av1", "quality", "-quality") })
        {
            var manual = new ScreenEncoderOptions { Encoder = encoder, Codec = codec, EncoderPreset = preset };
            var manualArgs = FfmpegScreenEncoder.EncodingArguments(manual, encoder);
            Assert(manualArgs[manualArgs.IndexOf(flag) + 1] == preset, "The chosen encoder preset was not applied.");
            foreach (string invalidPreset in new[] { "-i", "unknown", encoder.EndsWith("_nvenc") ? "medium" : "p7" })
            {
                try { (manual with { EncoderPreset = invalidPreset }).Validate(); throw new Exception("Invalid preset accepted."); }
                catch (ArgumentException) { }
            }
        }
        foreach (var invalid in new[] { options with { Width = 1919 }, options with { Encoder = "h264_nvenc" }, options with { BufferMs = 1000 }, options with { Preset = "-i" } })
        {
            try { invalid.Validate(); throw new Exception("Invalid settings accepted."); }
            catch (ArgumentException) { }
        }
    }

    private static async Task TestNoUpscalingAsync()
    {
        foreach (var (width, height, expectedWidth, expectedHeight) in new[] { (800, 600, 800, 600), (720, 1280, 606, 1080), (3440, 1440, 1920, 802) })
        {
            var info = new ProcessStartInfo(FfmpegScreenEncoder.Executable)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i",
                $"testsrc2=size={width}x{height}:rate=1", "-frames:v", "1", "-vf", FfmpegScreenEncoder.ScaleFilter(new()),
                "-c:v", "libx264", "-preset", "ultrafast", "-f", "matroska", "pipe:1" }) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new Exception("FFmpeg missing.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                var reader = FfmpegScreenEncoder.CreateReader("h264", process.StandardOutput.BaseStream);
                await reader.ReadAsync(_ => Task.CompletedTask, timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                Assert(process.ExitCode == 0, await stderr);
                Assert(reader.Width == expectedWidth && reader.Height == expectedHeight,
                    $"Source {width}x{height} became {reader.Width}x{reader.Height}; preserve aspect and never upscale.");
            }
            finally { try { if (!process.HasExited) process.Kill(true); } catch { } }
        }
        Console.WriteLine("[SCALING] Small, portrait and ultrawide sources preserve dimensions/aspect without upscaling.");
    }

    private static async Task TestMalformedContainerAsync()
    {
        try
        {
            await new MatroskaVideoReader(new MemoryStream([0])).ReadAsync(_ => Task.CompletedTask, CancellationToken.None);
            throw new Exception("Invalid EBML accepted.");
        }
        catch (InvalidDataException) { }
    }

    private static async Task TestBoundedQueueAsync()
    {
        var queue = new RealtimeScreenFrameQueue();
        queue.Enqueue(new([1], true, 0));
        queue.Enqueue(new([2], false, 1));
        queue.Enqueue(new([3], false, 2)); // overflow clears dependent frames
        queue.Enqueue(new([4], false, 3)); // wait for random access
        queue.Enqueue(new([5], true, 4));
        queue.Enqueue(new([6], false, 5));
        queue.Complete();
        var received = new List<byte>();
        await queue.DrainAsync(frame => { received.Add(frame.Data[0]); return Task.CompletedTask; }, CancellationToken.None);
        Assert(received.SequenceEqual(new byte[] { 5, 6 }), "Queue must recover at a fresh keyframe after overflow.");
    }

    private static void TestBandwidthController()
    {
        // A connection of a given capacity: what does not fit waits in its queue.
        var controller = new ScreenBandwidthController(12_000_000, 60);
        var peer = Guid.NewGuid();
        long now = 0, sent = 0, lost = 0;
        double queuedBits = 0, delivered = 0;
        (int Bitrate, int Fps) Run(double seconds, double capacity, int lostPerSecond = 0)
        {
            for (int step = 0; step < seconds * 20; step++)
            {
                var (bitrate, fps) = controller.Current;
                now += 50;
                sent += 3;
                if (lostPerSecond > 0 && step % 20 == 0) lost += lostPerSecond;
                double carried = Math.Min(capacity / 20, queuedBits += bitrate * (fps / 60.0) / 20);
                queuedBits = Math.Min(queuedBits - carried, capacity * 0.3); // The capture stops while the queue is long.
                delivered += carried / 8;
                controller.Observe(now, [new(peer, sent, lost, (long)delivered, queuedBits * 1000 / capacity, 40)]);
            }
            return controller.Current;
        }
        double Network((int Bitrate, int Fps) rate) => rate.Bitrate * (rate.Fps / 60.0);

        Assert(Run(3, 50e6) == (12_000_000, 60), "A wide connection must keep the requested profile.");
        var narrow = Run(1.5, 6e6);
        Assert(Network(narrow) is < 6.2e6 and > 3e6 && narrow.Fps >= 50, $"The rate must follow the connection in about a second: {narrow}.");
        for (int second = 0; second < 20; second++)
            Assert(Network(Run(1, 6e6)) is < 7e6 and > 3.4e6, $"The rate must stay close to the capacity: {controller.Current}.");
        var slow = Run(4, 1.2e6);
        Assert(Network(slow) < 1.4e6 && slow.Fps is >= 15 and < 60 && slow.Bitrate <= 4_000_000, $"A slow connection needs fewer frames: {slow}.");
        var slowest = Run(6, 0.2e6);
        Assert(slowest == (1_500_000, 15), $"The slowest profile is an eighth of the bitrate at the lowest cadence: {slowest}.");
        Assert(Run(40, 50e6) == (12_000_000, 60), "A connection that recovers must return to the requested profile.");
        Assert(Run(3, 50e6, lostPerSecond: 1) == (12_000_000, 60), "An isolated expired unit must not lower the rate.");
        Assert(Run(3, 50e6, lostPerSecond: 20).Bitrate < 9_000_000, "Units that keep expiring must lower the rate.");
    }

    private static void TestQueueMonitor()
    {
        static long At(double ms) => (long)(ms * Stopwatch.Frequency / 1000) + 1;
        double budget = VideoQueueMonitor.BudgetMs(1000.0 / 60);
        // Frames every 16 ms over a route of 40 ms.
        var monitor = new VideoQueueMonitor();
        uint sequence = 0;
        double time = 0;
        void Steady(int frames, double route)
        {
            for (int i = 0; i < frames; i++, time += 16)
            {
                monitor.Sent(++sequence, 20_000, At(time));
                uint arrived = sequence - (uint)Math.Ceiling(route / 16);
                if (arrived > 0 && arrived < sequence) monitor.Acknowledged(arrived, At(time));
            }
        }
        Steady(30, 40);
        Assert(monitor.QueueMs(At(time), 40) < budget, "A route without a queue must not hold the capture.");
        // One lost unit is acknowledged late, but the following ones are not.
        uint missing = sequence - 2;
        for (int i = 0; i < 4; i++, time += 16)
        {
            monitor.Sent(++sequence, 20_000, At(time));
            monitor.Acknowledged(missing + 1 + (uint)i, At(time));
            Assert(monitor.QueueMs(At(time), 40) < budget, "A lost packet was mistaken for a queue.");
        }
        monitor.Acknowledged(missing, At(time));
        // Nothing is acknowledged any more: the connection is holding everything.
        for (int i = 0; i < 6; i++, time += 16) monitor.Sent(++sequence, 20_000, At(time));
        Assert(monitor.QueueMs(At(time), 40) > budget, "A stopped connection must be noticed before anything expires.");
        for (uint unit = sequence - 8; unit <= sequence; unit++) monitor.Acknowledged(unit, At(time + 60));
        Assert(monitor.QueueMs(At(time + 60), 40) == 0, "An empty connection has no queue.");
        // The route becomes slower. A unit that travels alone shows it.
        time += 100;
        monitor.Sent(++sequence, 2_000, At(time));
        monitor.Acknowledged(sequence, At(time + 140));
        time += 150;
        Steady(20, 140);
        Assert(monitor.QueueMs(At(time), 40) < budget, "A longer route must not look like a queue for ever.");
    }

    private static void TestPlayoutClock()
    {
        const double frame = 1000.0 / 60;
        var clock = new VideoPlayoutClock();
        double capture = 0;
        double Show(double late, int margin) => clock.Schedule(capture += frame, capture + 5_000 + late, margin) - capture - 5_000;
        // The first picture, a large key frame, takes 90 ms longer than the rest.
        Show(90, 80);
        for (int i = 0; i < 5; i++) Show(0, 80);
        Assert(Show(0, 80) <= 80, "The slow first picture became the reference.");
        double shown = 0;
        for (int i = 0; i < 300; i++) shown = Show(0, 80);
        Assert(shown < 6, $"A regular network must not add a delay ({shown:F1} ms).");
        // Every tenth picture is 30 ms late: the margin has to cover it.
        for (int i = 0; i < 120; i++) shown = Show(i % 10 == 0 ? 30 : 0, 80);
        Assert(shown is >= 30 and < 40, $"The margin must cover the variation of the network ({shown:F1} ms).");
        for (int i = 0; i < 40; i++) shown = Show(i < 12 ? 300 : 0, 80);
        Assert(shown <= 80, "A cut exceeded the margin that the viewer accepts.");
        for (int i = 0; i < 400; i++) shown = Show(0, 80);
        Assert(shown < 6, $"The delay after a cut must be given back ({shown:F1} ms).");
        Assert(Math.Abs(Show(20, 0)) < 0.001 && Math.Abs(Show(0, 350) - 350) < 1, "No margin and a fixed margin must be exact.");
        // The route becomes 60 ms longer: the reference follows it.
        for (int i = 0; i < 1500; i++) shown = Show(60, 80);
        Assert(shown is >= 60 and < 66, $"The reference must follow a new route ({shown:F1} ms).");
    }

    private static void TestAutomaticChoice()
    {
        static uint Mask(params string[] codecs) => codecs.Aggregate(0u, (mask, codec) => mask | 1u << ScreenEncoderOptions.CodecIdFor(codec));
        ScreenEncoderCapability[] turing = [new("h264_nvenc", "h264", true, null), new("hevc_nvenc", "hevc", true, null),
            new("av1_nvenc", "av1", false, "unsupported"), new("libsvtav1", "av1", true, null)];
        uint all = Mask("h264", "hevc", "vp9", "av1");
        string Order(uint mask, uint? hardware) => string.Join(',', VoiceCallHandler.AutomaticScreenCodecs(turing, mask, hardware).Select(item => item.Codec));
        Assert(Order(all, all) == "hevc,h264", "The most efficient codec with a GPU on both sides goes first: " + Order(all, all));
        Assert(Order(all, Mask("h264")) == "h264" && Order(all, null) == "h264" && Order(0, null) == "h264", "Without a hardware decoder, H.264 is the safe choice.");
        Assert(Order(Mask("vp9"), all) == "vp9" && Order(Mask("av1"), all) == "av1", "A receiver that takes a single codec must get it.");
        CaptureDisplay left = new("a", "A", 1920, 1080, 60, -1920, 0), main = new("b", "B", 2560, 1440, 144, 0, 0, Primary: true);
        Assert(VoiceCallHandler.DefaultScreenSource([left, main]) == "display:b" && VoiceCallHandler.DefaultScreenSource([main]) == "desktop" &&
            VoiceCallHandler.DefaultScreenSource([]) == "desktop", "Several monitors must start with the main one.");
    }

    private static async Task TestNativeWindowsEncodeAsync(string implementation, bool legacyReceiver = false)
    {
        var options = new ScreenEncoderOptions { Encoder = implementation, Codec = ScreenEncoderOptions.CodecForEncoder(implementation),
            Width = 320, Height = 180, Fps = 60 };
        var reader = new WindowsScreenReader(options, [], options.Width, options.Height, 7, periodicKeys: () => legacyReceiver);
        // Longer than the interval of a receiver that cannot ask.
        const int frames = 150;
        int count = 0, keyFrames = 0;
        nint decoder = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await reader.ReadAsync(frame =>
            {
                var packet = NativeVideoRuntime.Parse(reader.BuildWirePacket(frame, 7));
                Assert(packet.Generation == 7 && packet.Width == options.Width && packet.Height == options.Height,
                    "Native output must use the existing screen-share packet contract.");
                if (decoder == 0)
                    decoder = NativeMedia.qpv_open(options.CodecId, 1, packet.Width, packet.Height, packet.Extra,
                        packet.Extra?.Length ?? 0, 0, null);
                Assert(decoder != 0 && NativeMedia.Decode(decoder, frame.Data, packet.Timestamp, packet.Key, false) >= 0,
                    "D3D11VA must decode the direct output of the encoder.");
                if (packet.Key) ++keyFrames;
                if (++count == 24 && !legacyReceiver) reader.RequestKeyFrame();
                if (count == frames) timeout.Cancel();
                return Task.CompletedTask;
            }, timeout.Token);
            NativeMedia.qpv_stats(decoder, out var stats);
            Assert(count == frames && stats.HardwareFrames >= frames - 1 && keyFrames == 2,
                $"{implementation} must send the first key frame and only one more: on demand, or by interval for old receivers ({count} frames, {keyFrames} keys).");
            Console.WriteLine($"[D3D11] {implementation}: {stats.HardwareFrames} decoded, {keyFrames} keyframes.");
        }
        finally { if (decoder != 0) NativeMedia.qpv_close(decoder); }
    }

    private static async Task TestCaptureLifecycleAsync(string implementation)
    {
        using var encoder = new FfmpegScreenEncoder((options, selected) =>
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-re", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30" };
            args.AddRange(FfmpegScreenEncoder.EncodingArguments(options, selected));
            args.AddRange(FfmpegScreenEncoder.ContainerArguments(options.Codec)); args.Add("pipe:1"); return args;
        });
        var options = new ScreenEncoderOptions { Width = 320, Height = 180, Fps = 30, Codec = "h264", Encoder = implementation, KeyFrameIntervalMs = 5000 };
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startup = Stopwatch.StartNew();
        long timeToProfile = 0;
        var profile = await encoder.StartAsync(options, async _ =>
        {
            timeToProfile = startup.ElapsedMilliseconds;
            await Task.Delay(250);
            Assert(!received.Task.IsCompleted, "A frame was sent before the receiver approved the stream.");
            return true;
        }, (_, _) => { received.TrySetResult(); return Task.CompletedTask; }, CancellationToken.None);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Console.WriteLine($"[STARTUP] {implementation}: profile {timeToProfile} ms, first emitted frame {startup.ElapsedMilliseconds} ms (including 250 ms synthetic negotiation).");
        Assert(profile.Codec.StartsWith("avc1.") && profile.Width == 320, "Invalid capture profile.");
        await encoder.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert(encoder.Profile == null, "Stop must reset the capture state.");
        try
        {
            await encoder.StartAsync(options, _ => Task.FromResult(false), (_, _) => throw new Exception("Unapproved video leaked."), CancellationToken.None);
            throw new Exception("Unapproved configuration accepted.");
        }
        catch (InvalidOperationException) { }
        Assert(encoder.Profile == null, "Rejected capture must release process and state.");
        using var cancelled = new CancellationTokenSource();
        var negotiating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = encoder.StartAsync(options, _ => { negotiating.TrySetResult(); return new TaskCompletionSource<bool>().Task; },
            (_, _) => throw new Exception("Unapproved video leaked."), cancelled.Token);
        await negotiating.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancelled.Cancel();
        try { await start.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Cancelled negotiation completed."); }
        catch (OperationCanceledException) { }
        Assert(encoder.Profile == null && encoder.PendingProfile == null, "Cancelled negotiation retained capture state.");
        Console.WriteLine($"[LIFECYCLE] Synthetic {implementation} capture, stop, decoder rejection and cancellation passed.");
    }

    private static async Task TestRealPacketsAsync(string encoder, string[] tuning, string prefix, int width = 320, int height = 180, int frameRate = 30)
    {
        var info = new ProcessStartInfo(FfmpegScreenEncoder.Executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        string codec = prefix == "av01." ? "av1" : prefix == "hvc1." ? "hevc" : prefix == "vp09." ? "vp9" : "h264";
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i", $"testsrc2=size={width}x{height}:rate={frameRate}", "-frames:v", "8", "-c:v", encoder, "-g", "4" }.Concat(tuning)
            .Concat(FfmpegScreenEncoder.ContainerArguments(codec)).Append("pipe:1")) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new Exception("FFmpeg missing.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            var reader = FfmpegScreenEncoder.CreateReader(codec, new FragmentedReadStream(process.StandardOutput.BaseStream), frameRate);
            var frames = new List<EncodedScreenFrame>();
            await reader.ReadAsync(frame => { frames.Add(frame); return Task.CompletedTask; }, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert(process.ExitCode == 0, await stderr);
            Assert(frames.Count == 8 && frames[0].KeyFrame && frames.Count(f => f.KeyFrame) >= 2 && frames.Any(f => !f.KeyFrame), "Lost frame boundaries or key flags.");
            Assert(frames.Select(f => f.TimestampUs).SequenceEqual(frames.Select(f => f.TimestampUs).Order()), "Invalid timestamps.");
            Assert(reader.Width == width && reader.Height == height && reader.WebCodecString().StartsWith(prefix), "Invalid decoder configuration.");
            if (encoder == "libvpx-vp9" && width == 2560) Assert(reader.WebCodecString() == "vp09.00.50.08", "1440p15 VP9 must signal a level supporting the whole frame.");
            var packet = reader.BuildWirePacket(frames[0], 123);
            int metadataLength = (packet[1] << 8) | packet[2];
            using var metadata = JsonDocument.Parse(packet.AsMemory(3, metadataLength));
            Assert(metadata.RootElement.GetProperty("g").GetInt64() == 123 && packet.AsSpan(3 + metadataLength).SequenceEqual(frames[0].Data), "Wire packet corrupted.");
            BrowserFixtures.Add(new { encoder, codecId = codec == "av1" ? 4 : codec == "hevc" ? 5 : codec == "vp9" ? 3 : 1, codec = reader.WebCodecString(), width = reader.Width, height = reader.Height,
                description = reader.WebDescription, packets = frames.Select(frame => Convert.ToBase64String(reader.BuildWirePacket(frame, 123))).ToArray() });
            Console.WriteLine($"[PACKETS] {encoder}: {frames.Count} frames, {reader.WebCodecString()}");
        }
        finally { try { if (!process.HasExited) process.Kill(true); } catch { } }
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class FragmentedReadStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(count, 7));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer[..Math.Min(buffer.Length, 7)], ct);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
