using System.Diagnostics;
using System.Security.Cryptography;
using System.Xml.Linq;
using QuicNet.Video;
using QuicNet.WebUi.Modules;

namespace QuicPunchTests.Tests;

internal static class VirtualScreenTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    internal sealed class FakeDriver : IVirtualScreenDriver
    {
        internal readonly List<string> Calls = [];
        internal bool Fail;
        internal int Refusals;
        internal string Source = "display:virtual";
        internal string Current = "ready";
        public string? Status => Current;
        public Task<VirtualDeviceInstallResult> InstallAsync()
        {
            Calls.Add("install");
            Current = "ready";
            return Task.FromResult(new VirtualDeviceInstallResult(true, "ok"));
        }
        public string Snapshot() => "before";
        public string Show(ScreenShape shape)
        {
            Calls.Add(shape.ToString());
            return Fail ? throw new InvalidOperationException("no") : Source;
        }
        public void Restore(string snapshot)
        {
            if (Refusals > 0) { Refusals--; throw new InvalidOperationException("locked"); }
            Calls.Add("restore " + snapshot);
        }
    }

    private sealed class FakeReader(int width, int frames, bool ends) : IScreenVideoReader
    {
        public int Width => width;
        public int Height => 1080;
        public string? WebDescription => null;
        public string WebCodecString() => "codec";
        public byte[] BuildWirePacket(EncodedScreenFrame frame, long generation) => frame.Data;
        public async Task ReadAsync(Func<EncodedScreenFrame, Task> output, CancellationToken ct)
        {
            for (int index = 0; index < frames; index++) await output(new([(byte)index], index == 0, index * 1000));
            if (!ends) await Task.Delay(Timeout.Infinite, ct);
            throw new IOException("access lost");
        }
    }

    // Windows takes the picture away for a moment. The transmission goes on, with its clock always forward.
    private static async Task ReopenAsync()
    {
        using var stop = new CancellationTokenSource();
        var frames = new List<EncodedScreenFrame>();
        int opened = 0;
        var reader = new ReopeningScreenReader(new FakeReader(1920, 3, ends: true), () => ++opened switch
        {
            1 => throw new IOException("the question is still there"),
            2 => new FakeReader(1920, 0, ends: true),
            _ => new FakeReader(1920, 2, ends: false)
        }, () => false);
        try
        {
            await reader.ReadAsync(frame => { frames.Add(frame); if (frames.Count == 5) stop.Cancel(); return Task.CompletedTask; }, stop.Token);
        }
        catch (OperationCanceledException) { }
        Check(opened == 3 && frames.Count == 5 && frames[3].KeyFrame && frames.Zip(frames.Skip(1)).All(pair => pair.Second.TimestampUs > pair.First.TimestampUs),
            "The capture did not come back as the same transmission.");

        async Task<string> Failure(IScreenVideoReader first, Func<IScreenVideoReader> next, Func<EncodedScreenFrame, Task>? output = null)
        {
            try { await new ReopeningScreenReader(first, next, () => false, TimeSpan.FromMilliseconds(600)).ReadAsync(output ?? (_ => Task.CompletedTask), CancellationToken.None); }
            catch (Exception error) { return error.Message; }
            return "";
        }
        Check(await Failure(new FakeReader(1920, 0, ends: true), () => throw new Exception("reopened")) == "access lost", "A capture that never started was retried.");
        Check(await Failure(new FakeReader(1920, 1, ends: true), () => throw new IOException("gone")) == "gone", "A screen that is gone was waited for without end.");
        Check((await Failure(new FakeReader(1920, 1, ends: true), () => new FakeReader(1280, 1, ends: false))).Contains("tamaño"), "Another size cannot be the same transmission.");
        Check(await Failure(new FakeReader(1920, 1, ends: true), () => throw new Exception("reopened"), _ => throw new IOException("network")) == "network", "A failure of the receiver was taken for one of the capture.");
    }

    // A viewer asks, the person at the computer answers, and Windows has the last word.
    private static async Task InstallAsync()
    {
        foreach (bool accepted in new[] { false, true })
        {
            var driver = new FakeDriver { Current = "missing" };
            var screen = new VirtualScreen(driver);
            var answer = new TaskCompletionSource<bool>();
            Check(screen.RequestInstall(() => answer.Task) && screen.Status == "asking", "The question is not pending.");
            Check(!screen.RequestInstall(() => throw new Exception("Two questions at once.")), "A second question was accepted.");
            answer.SetResult(accepted);
            for (int attempt = 0; attempt < 100 && screen.Status == "asking"; attempt++) await Task.Delay(10);
            Check(screen.Status == (accepted ? "ready" : "missing") && driver.Calls.Count == (accepted ? 1 : 0), "The answer was not respected.");
            Check(!accepted || !screen.RequestInstall(() => answer.Task), "It was installed twice.");
        }
    }

    // Windows refuses every change while it shows its lock screen. The monitors come back as soon as it can be done.
    private static async Task StubbornAsync()
    {
        var shape = new ScreenShape(1080, 2400);
        var driver = new FakeDriver();
        var screen = new VirtualScreen(driver) { RetryDelay = TimeSpan.FromMilliseconds(50) };
        async Task Hidden(string message)
        {
            for (int attempt = 0; attempt < 100 && screen.Shown; attempt++) await Task.Delay(20);
            Check(!screen.Shown && driver.Calls.Count(call => call == "restore before") == 1, message);
        }
        screen.Show(shape);
        driver.Refusals = 6;
        screen.Hide();
        Check(screen.Shown, "The refusal was taken for a success.");
        await Hidden("The monitors stayed off after the first refusals.");

        // Asked for again in the meantime: the pending restoration must not take it away.
        driver.Calls.Clear();
        screen.Show(shape);
        driver.Refusals = 3;
        screen.Hide();
        screen.Show(shape);
        await Task.Delay(200);
        Check(screen.Shown && !driver.Calls.Contains("restore before"), "An old restoration turned off the screen that is in use.");
        screen.Hide();
        await Hidden("The monitors did not come back.");
    }

    // Once the screen is off Windows cannot put its scale back, and failing to do it must not leave anybody without monitors.
    private static void Leaving()
    {
        var driver = new FakeDriver();
        var screen = new VirtualScreen(driver, leaving: () =>
        {
            driver.Calls.Add("scale");
            throw new IOException("no scale");
        });
        screen.Hide();
        Check(driver.Calls.Count == 0, "Something was put back without a virtual screen.");
        screen.Show(new(1080, 2400));
        screen.Hide();
        Check(!screen.Shown && driver.Calls[1..] is ["scale", "restore before"], "The scale has to go back before the screen is turned off.");
    }

    private static void Presence()
    {
        var meter = new LocalPresenceMeter();
        Check(!meter.Moved(200, 0) && !meter.Moved(200, 400) && !meter.Moved(200, 5000), "A bump on the desk is not a person.");
        Check(!meter.Moved(200, 5300) && meter.Moved(200, 5600), "Somebody shaking the mouse was not noticed.");
        Check(new LocalPresenceMeter().Moved(5000, 0), "A fast movement was not noticed.");
    }

    // Turning the phone, changing the codec or a recovered call are the same video for whoever is watching it.
    private static void News()
    {
        long now = 0;
        var news = new VideoNews(() => now);
        Guid ana = Guid.NewGuid(), luis = Guid.NewGuid();
        Check(news.Started(ana, "screen", requested: false), "A new video was not announced.");
        news.Stopped(ana);
        now += 5000;
        Check(!news.Started(ana, "screen", requested: false) && news.Started(luis, "screen", requested: false), "A restart was announced as another video.");
        news.Stopped(ana);
        Check(news.Started(ana, "camera", requested: false), "A camera after a screen is another video.");
        news.Stopped(ana);
        now += 60_000;
        Check(news.Started(ana, "camera", requested: false), "A video of another moment was not announced.");
        news.Forget(ana);
        Check(!news.Started(ana, "camera", requested: true), "What this device asks for needs no announcement.");
        news.Forget(ana);
        Check(news.Started(ana, "camera", requested: false), "The next call starts from nothing.");
    }

    public static async Task RunAsync()
    {
        Leaving();
        Presence();
        News();
        await StubbornAsync();

        Check(ScreenShape.TryParse("virtual:1080x2400", out var phone) && phone == new ScreenShape(1080, 2400) && phone.ToString() == "virtual:1080x2400",
            "The shape did not survive the source.");
        foreach (string? wrong in new[] { null, "", "desktop", "virtual:", "virtual:1080", "virtual:1080x2400x1", "virtual:-1080x2400", "virtual:100x100", "virtual:1000x9000", "virtual:400x2000" })
            Check(!ScreenShape.TryParse(wrong, out _), "An unusable shape was accepted: " + wrong);

        // Phones, tablets and foldables, upright and on their side.
        foreach (var (width, height) in new[] { (1080, 2400), (1080, 2340), (1440, 3088), (1440, 3120), (1179, 2556), (1600, 2560), (1968, 2184), (1080, 1920), (1812, 2176) })
            foreach (var wanted in new ScreenShape[] { new(width, height), new(height, width) })
            {
                var found = wanted.Closest(ScreenShape.Catalogue) ?? throw new Exception("No shape for " + wanted);
                double error = Math.Abs((double)found.Width / found.Height * wanted.Height / wanted.Width - 1);
                Check(error < 0.013 && Math.Min(found.Width, found.Height) == 1080, $"{wanted} became {found}.");
            }
        Check(new ScreenShape(1080, 2400).Closest([new(1920, 1080), new(1080, 1920)]) == null, "A different shape was taken for the requested one.");
        Check(ScreenShape.Catalogue.Distinct().Count() == ScreenShape.Catalogue.Length && ScreenShape.Catalogue.Length <= 100 &&
            ScreenShape.Catalogue.All(shape => shape.Width % 2 == 0 && shape.Height % 2 == 0), "The catalogue has unusable sizes.");
        Check(XDocument.Parse(WindowsVirtualScreenDriver.Settings(ScreenShape.Catalogue)).Descendants("resolution").Count() == ScreenShape.Catalogue.Length,
            "The driver would not read its sizes.");

        Check(FfmpegScreenEncoder.ForShape(new() { Width = 2560, Height = 1440 }, phone) is { Width: 1440, Height: 2560 } &&
            FfmpegScreenEncoder.ForShape(new() { Width = 7680, Height = 4320 }, phone) is { Width: 4320, Height: 4320 } &&
            FfmpegScreenEncoder.ForShape(new() { Width = 2560, Height = 1440 }, new(2400, 1080)) is { Width: 2560, Height: 1440 },
            "An upright screen does not use the whole picture.");
        const string x11 = "4480 1440 1185 381|64 0 0 73 1 66 65536,0,0,0,65536,0,0,0,65536 |65 2560 -72 74 2 67,68 131072,0,0,0,65536,0,0,0,65536 bilinear";
        Check(X11VirtualScreen.Normalize(x11) == x11, "The arrangement of X11 changes on its way to the guard.");

        var driver = new FakeDriver();
        var screen = new VirtualScreen(driver);
        Check(screen.Resolve("desktop") == "desktop" && screen.Resolve("virtual:1080x2400") == "virtual:1080x2400" && !screen.Shown, "Nothing is shown yet.");
        Check(screen.Show(phone) == "display:virtual" && screen.Shown && screen.Resolve("virtual:1080x2400") == "display:virtual", "The capture was not redirected.");
        screen.Show(new(2400, 1080));
        screen.Hide();
        screen.Hide();
        Check(driver.Calls.SequenceEqual(["virtual:1080x2400", "virtual:2400x1080", "restore before"]), "Turning the device must not bring the monitors back in between.");
        driver.Calls.Clear();
        driver.Fail = true;
        try { screen.Show(phone); throw new Exception("The failure was hidden."); }
        catch (InvalidOperationException) { }
        Check(!screen.Shown && driver.Calls[^1] == "restore before", "A failure left the computer without its monitors.");

        // The second process puts the monitors back unless it hears that it is done.
        foreach (var (input, calls) in new[] { ("before\ndone\n", 0), ("before\n", 1), ("", 0) })
        {
            driver.Calls.Clear();
            var output = new StringWriter();
            VirtualScreen.RunGuard(driver, new StringReader(input), output);
            Check(driver.Calls.Count == calls && (input == "" || output.ToString().Trim() == "ready"), "The guard misread the end of QuicNet.");
        }

        await InstallAsync();
        await ReopenAsync();

        if (OperatingSystem.IsWindows())
        {
            // The package is the signed one, byte for byte: Windows refuses anything else.
            foreach (var (name, hash) in new[] { ("MttVDD.inf", "2cb2bbf71a3174bc37e5e12be245eb8b767b6b3aac0ab2b36da55ccc61f943b9"),
                ("MttVDD.cat", "ee3501e3120210e16cf198b57cac55b23f4ad41a58f597199d99c47d6a5f5ac8"), ("MttVDD.dll", "b0e39e6ea01171f1dca7b047d09100400f40883ce6a4fe1b37eb80ac095d7828") })
            {
                using var stream = typeof(VirtualScreen).Assembly.GetManifestResourceStream("QuicNet.VirtualScreen." + name) ?? throw new Exception("Missing " + name);
                Check(Convert.ToHexStringLower(SHA256.HashData(stream)) == hash, name + " changed.");
            }
        }
        Console.WriteLine("Virtual screen tests passed. This computer: " + (VirtualScreen.Shared.Status ?? "unsupported"));
    }

    /// <summary>Asks Windows for permission and installs or removes the driver on this computer.</summary>
    public static async Task RunSetupAsync(string[] args)
    {
        // Whoever asks for it is looking at this screen, and Windows restarts part of its graphics meanwhile.
        using var encoder = new FfmpegScreenEncoder();
        long last = Stopwatch.GetTimestamp(), longest = 0, frames = 0;
        string? failure = null;
        encoder.Failed += reason => failure = reason;
        void Mark()
        {
            long now = Stopwatch.GetTimestamp();
            longest = Math.Max(longest, now - Interlocked.Exchange(ref last, now));
        }
        var primary = ScreenCaptureInventory.Displays().First(display => display.Primary);
        string codec = args.Contains("--ffmpeg") ? "libx264" : "auto";
        await encoder.StartAsync(new() { Source = "display:" + primary.Id, Encoder = codec }, _ => Task.FromResult(true), (_, _) => { Mark(); frames++; return Task.CompletedTask; }, CancellationToken.None);
        await Task.Delay(1000);
        longest = 0;
        var result = args.Contains("--remove") ? await WindowsVirtualScreenDriver.RemoveAsync() : await WindowsVirtualScreenDriver.InstallAsync();
        await Task.Delay(2000);
        Mark();
        Console.WriteLine($"{result.success}: {result.message} Status: {VirtualScreen.Shared.Status}. Shared screen: {frames} pictures, longest pause {longest * 1000 / Stopwatch.Frequency} ms, {failure ?? "never failed"}");
        Console.WriteLine(string.Join("\n", ScreenCaptureInventory.Displays()));
        if (!result.success) throw new Exception(result.message);
    }

    /// <summary>Moves the real desktop to the virtual screen for a few seconds and checks that everything comes back.</summary>
    public static async Task RunLiveAsync(string[] args)
    {
        string Layout() => string.Join(" ", ScreenCaptureInventory.Displays().OrderBy(display => display.Id));
        if (VirtualScreen.Shared.Status != "ready") throw new Exception("The virtual screen is not installed: " + VirtualScreen.Shared.Status);
        string before = Layout();
        Console.WriteLine("before " + before);
        try
        {
            foreach (var shape in new ScreenShape[] { new(1080, 2400), new(2400, 1080) })
            {
                var clock = Stopwatch.StartNew();
                string source = VirtualScreen.Shared.Show(shape);
                long shown = clock.ElapsedMilliseconds;
                var display = ScreenCaptureInventory.Displays().Single();
                Check(source == (OperatingSystem.IsWindows() ? "display:" + display.Id : "desktop"), "Another screen is on: " + Layout());
                if (DisplayScaleGuard.Shared.Read(shape, source) is { } scaling) Console.WriteLine($"text sizes {string.Join(", ", scaling.percents ?? [])}, now {scaling.level}");
                using var encoder = new FfmpegScreenEncoder();
                var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int frames = 0;
                var options = new ScreenEncoderOptions { Source = source, Codec = "h264", Width = shape.Width > shape.Height ? 2560 : 1440, Height = shape.Width > shape.Height ? 1440 : 2560 };
                var profile = await encoder.StartAsync(options, _ => Task.FromResult(true), (_, _) =>
                {
                    if (Interlocked.Increment(ref frames) == 30) first.TrySetResult();
                    return Task.CompletedTask;
                }, CancellationToken.None);
                await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Console.WriteLine($"{shape}: {display.Width}x{display.Height} in {shown} ms; {profile.CaptureMode} {profile.Width}x{profile.Height}, first pictures after {clock.ElapsedMilliseconds} ms");
                await encoder.StopAsync();
                Check(profile.Width == display.Width && profile.Height == display.Height &&
                    Math.Abs((double)profile.Width / profile.Height * shape.Height / shape.Width - 1) < 0.015, "The picture does not have the shape of the device.");
            }
            if (args.Contains("--crash")) Environment.FailFast("The guard has to bring the monitors back.");
        }
        finally { VirtualScreen.Shared.Hide(); }
        await Task.Delay(1500);
        Console.WriteLine("after  " + Layout());
        Check(Layout() == before, "The monitors did not come back as they were.");
        if (OperatingSystem.IsWindows())
            foreach (string encoder in new[] { "auto", "libx264" }) await InterruptedAsync(encoder);
        Check(Layout() == before, "The monitors did not come back as they were.");
    }

    // Somebody is watching a monitor that goes away for a moment. Their transmission has to go on.
    private static async Task InterruptedAsync(string codec)
    {
        using var encoder = new FfmpegScreenEncoder();
        int frames = 0;
        string? failure = null;
        encoder.Failed += reason => failure = reason;
        var primary = ScreenCaptureInventory.Displays().First(display => display.Primary);
        var profile = await encoder.StartAsync(new() { Source = "display:" + primary.Id, Encoder = codec }, _ => Task.FromResult(true),
            (_, _) => { Interlocked.Increment(ref frames); return Task.CompletedTask; }, CancellationToken.None);
        await Task.Delay(1000);
        int before = frames;
        try { VirtualScreen.Shared.Show(new(1080, 2400)); await Task.Delay(2000); }
        finally { VirtualScreen.Shared.Hide(); }
        int during = frames;
        await Task.Delay(5000);
        Console.WriteLine($"{profile.CaptureMode}: {before} pictures before, {during - before} during, {frames - during} after; {failure ?? "never failed"}");
        Check(failure == null && before > 0 && frames - during > 30, "The transmission did not survive.");
    }
}
