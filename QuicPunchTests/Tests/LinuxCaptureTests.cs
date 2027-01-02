// Cameras, windows, system sound and remote input on Linux. Nothing here opens a camera, records or moves the pointer of
// the real desktop: the parts that need a desktop run inside a Sway without screen, when it is installed.
using System.Diagnostics;
using System.Text;
using QuicNet.Video;

namespace QuicPunchTests.Tests;

internal static class LinuxCaptureTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    public static async Task RunAsync(string[] args)
    {
        if (!OperatingSystem.IsLinux()) { Console.WriteLine("SKIP: only for Linux."); return; }
        if (args.Contains("x11")) { LinuxX11MouseTests.Run(); return; }
        if (args.Contains("nested")) { await LinuxNestedDesktopTests.RunAsync(args); return; }
        VerifyCameras();
        VerifyPortalStream();
        VerifyPortalInput();
        VerifyWritingKeyboard();
        VerifyFocus();
        await VerifySoundAsync();
        await LinuxNestedDesktopTests.StartAsync();
    }

    private static void VerifyCameras()
    {
        string root = Directory.CreateTempSubdirectory("quicnet-cameras").FullName;
        try
        {
            string classes = Path.Combine(root, "class"), devices = Path.Combine(root, "dev"), udev = Path.Combine(root, "udev");
            Directory.CreateDirectory(devices);
            Directory.CreateDirectory(udev);
            void Add(int number, string name, string capabilities)
            {
                string entry = Path.Combine(classes, "video" + number);
                Directory.CreateDirectory(entry);
                File.WriteAllText(Path.Combine(entry, "name"), name + "\n");
                File.WriteAllText(Path.Combine(entry, "dev"), $"81:{number}\n");
                File.WriteAllText(Path.Combine(devices, "video" + number), "");
                File.WriteAllText(Path.Combine(udev, "c81:" + number), $"S:v4l/by-id/x\nE:ID_V4L_PRODUCT=x\nE:ID_V4L_CAPABILITIES={capabilities}\n");
            }
            Add(10, "Webcam", ":capture:");
            Add(2, "Webcam", ":capture:");
            Add(1, "Integrated: HD", ":capture:audio:");
            Add(3, "Integrated: HD", ":");
            Add(4, "Encoder", ":video_output:");
            var cameras = LinuxCamera.List(classes, devices, udev);
            Check(string.Join('|', cameras.Select(camera => $"{Path.GetFileName(camera.id)}={camera.name}")) ==
                "video1=Integrated: HD|video2=Webcam (2)|video10=Webcam (10)", "Only the devices that deliver pictures are cameras, in order and told apart");
            Check(LinuxCamera.List(Path.Combine(root, "none")).Length == 0, "A computer without cameras has an empty list");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine($"[CAMERAS] {string.Join(", ", LinuxCamera.List().Select(camera => $"{camera.id} {camera.name}"))}");

        var options = new ScreenEncoderOptions { Source = "camera:/dev/video987", Encoder = "libx264", Fps = 30, Width = 1280, Height = 720 };
        var arguments = FfmpegScreenEncoder.CaptureArguments(options, "libx264");
        Check(string.Join(' ', arguments).Contains("-f v4l2 -framerate 30 -video_size 1280x720 -i /dev/video987 -vf", StringComparison.Ordinal),
            "A camera is opened with V4L2 in any kind of session");
        Check(string.Join(' ', LinuxCamera.InputArguments("/dev/video0", options, motionJpeg: true)).StartsWith("-f v4l2 -input_format mjpeg ", StringComparison.Ordinal),
            "Compressed pictures are asked for when the camera has them");
        foreach (string device in new[] { "/etc/passwd", "/dev/video0\n", "/dev/video", "/dev/../dev/video0", "video0", "" })
            try { LinuxCamera.InputArguments(device, options, false); throw new Exception("Accepted as a camera: " + device); }
            catch (ArgumentException) { }
        Console.WriteLine("PASS Only a V4L2 device is accepted as a camera");
    }

    private static void VerifyPortalStream()
    {
        Check(LinuxPortalStream.Parse("QUICNET-STREAM 1 0 0 2560 1440 0 HDMI-A-1") == new LinuxPortalStream(1, 0, 0, 2560, 1440, 0, "HDMI-A-1") &&
            LinuxPortalStream.Parse("QUICNET-STREAM 1 -1920 0 1920 1080 3 ") == new LinuxPortalStream(1, -1920, 0, 1920, 1080, 3, ""), "The choice of the person is understood");
        Check(LinuxPortalStream.Parse("QUICNET-STREAM 1 0") == null && LinuxPortalStream.Parse("El portal falló con 1 0 0 1 1 0 x") == null, "Other messages are not a choice");

        WlrRemoteInput.Output left = new(1, "DP-1", 0, 0, 1920, 1080, 1920, 1080), right = new(2, "DP-2", 1920, 0, 1920, 1080, 1920, 1080),
            laptop = new(3, "eDP-1", 0, 1080, 1280, 800, 2560, 1600);
        string? Match(LinuxPortalStream stream, params WlrRemoteInput.Output[] outputs) => WlrRemoteInput.Match(stream, outputs)?.Name;
        LinuxPortalStream Shared(uint kind, int x, int y, int width, int height, string name = "") => new(kind, x, y, width, height, 0, name);
        Check(Match(Shared(1, 0, 0, 1920, 1080, "DP-2"), left, right) == "DP-2", "The name of the monitor decides, even with a wrong position");
        Check(Match(Shared(1, 0, 0, 1920, 1080), left, right) == null, "Two equal monitors at an unproven position are not guessed");
        Check(Match(Shared(1, 1920, 0, 1920, 1080), left, right) == "DP-2", "A real position tells two equal monitors apart");
        Check(Match(Shared(1, 0, 0, 2560, 1600), left, right, laptop) == "eDP-1" && Match(Shared(1, 0, 0, 1280, 800), left, laptop) == "eDP-1",
            "The size matches in pixels or in the units of the desktop");
        Check(Match(Shared(2, 0, 0, 1920, 1080), left) == null && Match(Shared(4, 0, 0, 1920, 1080), left) == null &&
            Match(Shared(1, 0, 0, 640, 480), left) == null, "A window or a region does not give control of the monitor");
    }

    private static void VerifyPortalInput()
    {
        var sent = new List<string>();
        var stream = new LinuxPortalStream(1, 0, 0, 1921, 1081, 3, "");
        var area = PortalRemoteInput.Area(stream)!.Value;
        using (var input = new PortalRemoteInput(stream, line => { sent.Add(line); return true; }))
        {
            input.Apply(area, new("down", .5, 1, 2));
            input.Apply(area, new("scroll", 0, 0, delta: -240));
            input.Apply(area, new("scroll", 0, 0, delta: 70, horizontal: true));
            input.Apply(area, new("scroll", 0, 0, delta: 70, horizontal: true));
            input.Apply(area, new("down", 0, 0, 3));
            input.Apply(area, new("keydown", key: "ControlLeft"));
            input.Apply(area, new("key", key: "Enter"));
            input.Apply(area, new("text", text: "ñ€"));
        }
        Check(string.Join('|', sent) == "m 960 1080|b 273 1|m 0 0|s -2|m 0 0|m 0 0|h 1|m 0 0|b 275 1|k 29 1|k 28 1|k 28 0|y 241 1|y 241 0|y 16785580 1|y 16785580 0|k 29 0|b 273 0|b 275 0",
            "The portal receives positions, buttons, keys and text, and nothing stays held");
        Check(PortalRemoteInput.Area(stream with { Devices = 0 }) == null && PortalRemoteInput.Area(stream with { Devices = 1 }) == null &&
            !new PortalRemoteInput(stream with { Devices = 2 }, _ => true).KeyboardAvailable, "What the person does not grant is not offered");
    }

    private static void VerifyWritingKeyboard()
    {
        Check(WlrRemoteInput.Modifiers([29, 42, 30]) == 5 && WlrRemoteInput.Modifiers([100, 125]) == 192 && WlrRemoteInput.Modifiers([]) == 0, "Held keys give their modifiers");
        string keymap = WlrRemoteInput.WritingKeymap(['a', 0x1F600]);
        Check(keymap.Contains("<Q0> = 10; <Q1> = 11;", StringComparison.Ordinal) && keymap.Contains("key <Q0> { [ U0061 ] }; key <Q1> { [ U1F600 ] };", StringComparison.Ordinal),
            "Every character has its own key");
    }

    private static void VerifyFocus()
    {
        Check(LinuxCompositor.ParseHyprlandFocus("""{"id":1,"name":"1","monitor":"eDP-1"}"""u8.ToArray()) == "eDP-1" &&
            LinuxCompositor.ParseHyprlandFocus("[]"u8.ToArray()) == null, "Hyprland says which monitor has the keyboard");
        Check(LinuxCompositor.ParseSwayFocus("""[{"focused":false,"output":"A"},{"focused":true,"output":"B"}]"""u8.ToArray()) == "B" &&
            LinuxCompositor.ParseSwayFocus("[]"u8.ToArray()) == null, "Sway says which monitor has the keyboard");
    }

    private static async Task VerifySoundAsync()
    {
        static Process Fake(string script) => Process.Start(new ProcessStartInfo("sh", ["-c", script])
            { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var received = new List<int>();
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var capture = new LinuxSystemAudioCapture(Fake("head -c 10000 /dev/zero; sleep 0.3; echo 'servidor cerrado' >&2; exit 1"),
            packet => { lock (received) received.Add(packet.Length); return Task.CompletedTask; }))
        {
            capture.Failed += error => failure.TrySetResult(error.Message);
            string message = await failure.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(message == "servidor cerrado", "The end of the capture says the reason");
            Check(received.SequenceEqual([ScreenAudioFormat.FrameBytes, ScreenAudioFormat.FrameBytes]), "Only whole 20 ms packets are sent");
        }
        var silent = new LinuxSystemAudioCapture(Fake("exec cat /dev/zero"), async _ => await Task.Delay(Timeout.Infinite));
        await Task.Delay(100);
        await silent.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Console.WriteLine("PASS Stopping does not wait for a connection that is stuck");
    }
}
