// The lock screen that the guard lends to the core. Nothing here locks the computer, moves its pointer or asks for permissions:
// the system account is replaced by this one, and the lock screen by a desktop that only exists in the test.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using QuicNet;
using QuicNet.Video;

namespace QuicPunchTests.Tests;

internal static class SecureDesktopTests
{
    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    internal static async Task RunAsync(string[] args)
    {
        int screen = Array.IndexOf(args, "screen");
        if (screen >= 0) Environment.Exit(await EngineGuard.RunSecureDesktopAsync(args[screen..], new FakeDesktop { StopAfter = args.Contains("stop") ? 1 : 0 }));
        Check(SecureDesktopSession.CleanName("  Ana\n\u202E ") == "Ana" && SecureDesktopSession.CleanName(null) == "Un contacto", "The notice cannot be disguised with the name");
        await VerifySessionAsync();
        if (OperatingSystem.IsWindows()) await VerifyGuardAsync();
        else Console.WriteLine("SKIP: only Windows hides its lock screen from the core.");
    }

    /// <summary>A pair of connected streams.</summary>
    internal static async Task<(Stream Client, Stream Server)> PipesAsync()
    {
        string name = "quicnet-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync(5000));
        return (client, server);
    }

    internal static readonly ScreenEncoderOptions Options = new() { Codec = "h264", Source = "desktop", Width = 1280, Height = 720 };

    private static async Task VerifySessionAsync()
    {
        async Task<(FakeDesktop Desktop, Stream Stream, Task<SecureDesktopEnd> Session, Task Reading, ConcurrentQueue<EncodedScreenFrame> Frames, SecureDesktopReader Reader)>
            OpenAsync(ScreenEncoderOptions? options = null)
        {
            var (client, server) = await PipesAsync();
            var desktop = new FakeDesktop();
            var session = Task.Run(() => new SecureDesktopSession(server, desktop).RunAsync(CancellationToken.None));
            var reader = new SecureDesktopReader(options ?? Options, "libx264", 1, "Ana", _ => Task.FromResult(client), _ => { }, (_, _) => { });
            var frames = new ConcurrentQueue<EncodedScreenFrame>();
            var reading = Task.Run(() => reader.ReadAsync(frame => { frames.Enqueue(frame); return Task.CompletedTask; }, CancellationToken.None));
            return (desktop, client, session, reading, frames, reader);
        }
        static async Task<SecureDesktopEndedException> FailureAsync(Task reading)
        {
            try { await reading.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (SecureDesktopEndedException error) { return error; }
            throw new Exception("The reader ended without a reason.");
        }

        var format = await OpenAsync(Options with { Codec = "av1" });
        Check((await FailureAsync(format.Reading)).End == SecureDesktopEnd.Refused && format.Desktop.Opened == 0, "Other formats are refused");
        var window = await OpenAsync(Options with { Source = "window:1" });
        Check((await FailureAsync(window.Reading)).End == SecureDesktopEnd.Refused && window.Desktop.Opened == 0, "Only whole monitors are captured");

        var (desktop, _, session, reading, frames, reader) = await OpenAsync();
        await Until(() => frames.Count > 2, "No pictures arrived.");
        Check(frames.First().KeyFrame && reader.Width == 1280 && reader.Height == 720 && reader.WebCodecString() == "avc1.64001F" && reader.WebDescription != null,
            "The pictures arrive with their format");
        Check(reader.BuildWirePacket(frames.First(), 0).Length > 20 && desktop.Notice == "Ana", "They are ready to send, and the computer shows who is there");
        void Send(params RemoteDesktopInput[] inputs) => reader.SendInput(inputs);
        Send(new("move", .5, .5), new("down", .5, .5));
        Send(new RemoteDesktopInput("text", text: "1234"));
        await Until(() => desktop.Input.Count >= 3, "The input did not arrive.");
        Check(string.Join(' ', desktop.Input) == "move down text", "The mouse and the keyboard reach the locked desktop in order");
        Send(new RemoteDesktopInput("move", 7, 7));
        reader.ReleaseInput();
        await Until(() => desktop.Input.Contains("release"), "The input was not released.");
        Check(string.Join(' ', desktop.Input) == "move down text release", "Impossible input is ignored, and everything can be let go");
        reader.SetRate(3_000_000, 30, 50);
        reader.RequestKeyFrame();
        await Until(() => desktop.Keys > 0 && desktop.Rate == 3_000_000, "The picture was not adjusted.");
        desktop.LosePicture = true;
        await Until(() => desktop.Opened > 1, "The capture was not opened again.");
        int before = frames.Count;
        await Until(() => frames.Count > before + 2, "The pictures did not come back.");
        Check(frames.Last().TimestampUs > frames.First().TimestampUs, "Changing from the lock screen to the password is only a pause");
        desktop.Finished = true;
        Check((await FailureAsync(reading)).End == SecureDesktopEnd.Unlocked && await session == SecureDesktopEnd.Unlocked && desktop.Released && desktop.NoticeClosed,
            "Unlocking the computer ends it and nothing stays pressed");

        var stopped = await OpenAsync();
        await Until(() => stopped.Frames.Count > 0, "No pictures arrived.");
        stopped.Desktop.StopRequested = true;
        Check((await FailureAsync(stopped.Reading)).End == SecureDesktopEnd.Stopped && stopped.Desktop.Released, "Whoever is in front of the computer can stop it");

        var abandoned = await OpenAsync();
        await Until(() => abandoned.Frames.Count > 0, "No pictures arrived.");
        abandoned.Stream.Dispose();
        Check(await abandoned.Session.WaitAsync(TimeSpan.FromSeconds(10)) is SecureDesktopEnd.Closed or SecureDesktopEnd.Failed && abandoned.Desktop.Released, "Without QuicNet the helper ends");
        try { await abandoned.Reading; } catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    private static async Task VerifyGuardAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var stop = new CancellationTokenSource();
        using var identity = WindowsIdentity.GetCurrent();
        bool allowed = false, byPerson = false;
        string channel = EngineGuard.ChannelName();
        using var pipe = EngineGuard.CreatePipe(channel, identity.User!);
        var guard = Task.Run(() => EngineGuard.LendSecureDesktopAsync(pipe, id => allowed && id == Environment.ProcessId,
            name => Launch(["--test-secure-desktop", .. byPerson ? new[] { "stop" } : [], "screen", name]), stop.Token));
        async Task<(Exception Error, int Frames)> UseAsync()
        {
            int frames = 0;
            try
            {
                await new SecureDesktopReader(Options, "h264_nvenc", 1, "Ana", ct => EngineGuard.ConnectAsync(channel, ct), _ => { }, (_, _) => { }).ReadAsync(_ =>
                    ++frames == 5 && !byPerson ? throw new OperationCanceledException() : Task.CompletedTask, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (Exception error) { return (error, frames); }
            throw new Exception("The reader did not end.");
        }
        Check(await UseAsync() is { Error: IOException, Frames: 0 }, "The guard only serves the core that it started");
        allowed = true;
        Check((await UseAsync()).Frames == 5 && (await UseAsync()).Frames == 5, "The guard lends the lock screen, one time after another");
        byPerson = true;
        Check((await UseAsync()).Error is SecureDesktopEndedException { End: SecureDesktopEnd.Stopped }, "The reason of the end reaches the core");
        Check((await UseAsync()) is { Error: SecureDesktopEndedException { End: SecureDesktopEnd.Refused }, Frames: 0 }, "After being stopped at the computer it does not come back at once");
        stop.Cancel();
        try { await guard.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
        string impostor = $"QuicNet.Guard.{Environment.ProcessId + 1}.{Guid.NewGuid():N}";
        using var fake = EngineGuard.CreatePipe(impostor, identity.User!);
        try { using var _ = await EngineGuard.ConnectAsync(impostor, CancellationToken.None); throw new Exception("Another process was taken for the guard."); }
        catch (IOException) { Console.WriteLine("PASS The core does not take another process for the guard"); }

        // The same start that the guard uses, here with this account and in this session.
        using var child = WindowsSessionProcess.StartAsSelf(Process.GetCurrentProcess().SessionId, "--help");
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Check(child.ExitCode == 0, "A process started in the session of the person tells how it ended");
        var options = EngineOptions.Parse([.. (new EngineOptions { Startup = true, GuardChannel = channel }).Arguments(EngineOptions.Core)]);
        Check(options is { Startup: true } && options.GuardChannel == channel, "The core receives the channel of the guard");
        Check(!ElevatedStartup.StartsAsSystem(Environment.ProcessPath!) && !ElevatedStartup.TryStartAsSystem(), "A development build does not use the task of the installed one");
    }

    private static Process Launch(string[] arguments)
    {
        string[] command = [.. TestCommand(), .. arguments];
        var start = new ProcessStartInfo(command[0]) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in command[1..]) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    private static string[] TestCommand() => Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        ? [Environment.ProcessPath!, typeof(SecureDesktopTests).Assembly.Location] : [Environment.ProcessPath!];

    internal static async Task Until(Func<bool> condition, string message)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new Exception(message);
            await Task.Delay(10);
        }
    }

    /// <summary>Captures this desktop through the whole path, with the notice on the screen for a moment. It sends no input.</summary>
    internal static async Task RunLiveAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("SKIP: only for Windows."); return; }
        foreach (string codec in new[] { "h264", "hevc" })
        {
            var (client, server) = await PipesAsync();
            var session = Task.Run(() => new SecureDesktopSession(server, new WindowsSecureDesktop(ordinary: true)).RunAsync(CancellationToken.None));
            var clock = Stopwatch.StartNew();
            double first = 0;
            int frames = 0;
            var reader = new SecureDesktopReader(Options with { Codec = codec, Source = args.Contains("--all") ? "desktop" : "display:" + ScreenCaptureInventory.Displays().First(d => d.Primary).Id },
                codec + "_nvenc", 1, "Ana", _ => Task.FromResult(client), _ => { }, (_, _) => { });
            using var enough = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await reader.ReadAsync(_ => { if (frames++ == 0) first = clock.Elapsed.TotalMilliseconds; return Task.CompletedTask; }, enough.Token); }
            catch (OperationCanceledException) { }
            client.Dispose();
            await session.WaitAsync(TimeSpan.FromSeconds(10));
            Check(frames > 0, $"{codec}: {frames} pictures of {reader.Width}x{reader.Height}, {reader.WebCodecString()}, the first one after {first:0} ms");
        }
    }

    internal sealed class FakeDesktop : ISecureDesktop
    {
        internal readonly ConcurrentQueue<string> Input = new();
        internal volatile int Opened, Keys, Rate, StopAfter;
        internal volatile bool LosePicture, StopRequested, Released, NoticeClosed;
        internal volatile string? Notice;
        private volatile bool _finished;
        public bool Finished { get => _finished; set => _finished = value; }
        public void Enter() { }
        public void Wake(CancellationToken ct) { }
        public RemoteInputArea Area(string source) => new(0, 0, 1280, 720);
        public (int Width, int Height) Size(ScreenEncoderOptions options) => (options.Width, options.Height);
        public IAdjustableScreenReader Open(ScreenEncoderOptions options, string encoder) { Opened++; return new Reader(this, options); }
        public IRemoteInputDevice CreateInput() => new Device(this);
        public IDisposable ShowNotice(string contact) { Notice = contact; return new Closing(this); }

        private sealed class Closing(FakeDesktop desktop) : IDisposable { public void Dispose() => desktop.NoticeClosed = true; }

        private sealed class Device(FakeDesktop desktop) : IRemoteInputDevice
        {
            public void Apply(RemoteInputArea area, RemoteDesktopInput input) => desktop.Input.Enqueue(input.kind);
            public void Release() => desktop.Released = true;
            public bool StopRequested => desktop.StopRequested;
            public void Dispose() => Release();
        }

        private sealed class Reader(FakeDesktop desktop, ScreenEncoderOptions options) : IAdjustableScreenReader
        {
            private static readonly byte[] Key = [0, 0, 0, 1, 0x67, 0x64, 0, 0x1F, 1, 0, 0, 0, 1, 0x68, 1, 0, 0, 0, 1, 0x65, 1, 2, 3], Other = [0, 0, 0, 1, 0x41, 1, 2, 3];
            public int Width => options.Width;
            public int Height => options.Height;
            public string WebCodecString() => "";
            public string? WebDescription => null;
            public byte[] BuildWirePacket(EncodedScreenFrame frame, long generation) => throw new NotSupportedException();
            public void RequestKeyFrame() => desktop.Keys++;
            public void SetRate(int bitrate, int fps, int bufferMs) => desktop.Rate = bitrate;
            public async Task ReadAsync(Func<EncodedScreenFrame, Task> output, CancellationToken ct)
            {
                for (int index = 0; ; index++)
                {
                    await Task.Delay(10, ct);
                    if (desktop.LosePicture) { desktop.LosePicture = false; throw new IOException("Lost."); }
                    await output(new(index == 0 ? Key : Other, index == 0, index * 10_000));
                    if (desktop.StopAfter > 0 && index >= desktop.StopAfter) desktop.StopRequested = true;
                }
            }
        }
    }
}
