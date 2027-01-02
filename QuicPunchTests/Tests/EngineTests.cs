using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuicNet;
using QuicNet.Hosting;
using QuicNet.Updates;
using QuicNet.Video;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

/// <summary>El núcleo: órdenes por el canal local, la ventana en otro proceso y la actualización de un servidor.</summary>
internal static class EngineTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
    }

    private static string Folder() => Path.Combine(Path.GetTempPath(), "qp-engine-" + Guid.NewGuid().ToString("N")[..8]);

    private static async Task Until(Func<bool> condition, string message)
    {
        for (int i = 0; i < 400 && !condition(); i++) await Task.Delay(25);
        Check(condition(), message);
    }

    public static async Task RunAsync()
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        Arguments();
        await Link();
        await Windows();
        await Update();
        await Orders();
    }

    private static void Arguments()
    {
        var options = new EngineOptions(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "a b"))) { Browser = true, Startup = true, Show = true, UpdateHealth = "/x/y.healthy" };
        Check(EngineOptions.Parse([.. options.Arguments(EngineOptions.Core)]) == options, "the guardian passes the core exactly what it received");
        foreach (string order in new[] { "status", "setup", "invite", "remote", "help", "engine" }) Check(EngineLauncher.IsOrder(order), "order: " + order);
        foreach (string other in new[] { "qp://abc", "--startup", "abc", "" }) Check(!EngineLauncher.IsOrder(other), "not an order: " + other);
    }

    private static (WindowLink Here, WindowLink There, IDisposable Sockets) Pair()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        var server = listener.AcceptTcpClient();
        return (new(client.GetStream()), new(server.GetStream()), client);
    }

    private static async Task Link()
    {
        var (here, there, sockets) = Pair();
        using var closing = sockets;
        var video = new List<(Guid, byte, byte[])>();
        using var stop = new CancellationTokenSource();
        Task receiving = there.RunAsync(message => _ = there.AnswerAsync(message, async () =>
        {
            await Task.Yield();
            return message.Text switch { "wrong" => throw new ArgumentException("bad position"), "broken" => throw new IOException("no surface"), var text => (text + "!", null) };
        }), (peer, codec, packet) => { lock (video) video.Add((peer, codec, packet)); }, default);
        Task sending = here.RunAsync(_ => { }, null, stop.Token);

        var answers = await Task.WhenAll(Enumerable.Range(0, 50).Select(i => here.RequestAsync("x", i.ToString())));
        Check(answers.Select((answer, i) => answer.Text == i + "!").All(ok => ok), "each request gets its own answer");
        string? argument = null, failure = null;
        try { await here.RequestAsync("x", "wrong"); } catch (ArgumentException ex) { argument = ex.Message; }
        try { await here.RequestAsync("x", "broken"); } catch (InvalidOperationException ex) { failure = ex.Message; }
        Check(argument == "bad position" && failure == "no surface", "a failure arrives as the same kind of failure");

        var peer = Guid.NewGuid();
        byte[] frame = RandomNumberGenerator.GetBytes(300_000);
        Check(here.SendVideo(peer, 5, frame), "a video frame is sent");
        await Until(() => { lock (video) return video.Count == 1; }, "and arrives");
        Check(video[0].Item1 == peer && video[0].Item2 == 5 && video[0].Item3.AsSpan().SequenceEqual(frame), "without changing a byte");
        Check(!here.SendVideo(peer, 5, new byte[5 * 1024 * 1024]), "an impossible frame is not sent");

        here.Send("last words");
        stop.Cancel();
        await sending.WaitAsync(TimeSpan.FromSeconds(5));
        here.Dispose();
        await receiving.WaitAsync(TimeSpan.FromSeconds(5));
        bool ended = false;
        try { await here.RequestAsync("x", "late").WaitAsync(TimeSpan.FromSeconds(5)); } catch (IOException) { ended = true; }
        Check(ended, "nobody waits for a window that is gone");

        // Una ventana que no lee nada no puede llenar la memoria del núcleo.
        var (fast, _, slow) = Pair();
        using var closingSlow = slow;
        using var end = new CancellationTokenSource();
        Task blocked = fast.RunAsync(_ => { }, null, end.Token);
        int sent = 0;
        while (sent < 2000 && fast.SendVideo(peer, 5, new byte[256 * 1024])) sent++;
        Check(sent is > 8 and < 200, $"a stuck window stops receiving video ({sent} frames of 256 KB)");
        end.Cancel();
        fast.Dispose();
        await blocked.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class FakeWindow
    {
        internal readonly TaskCompletionSource<int> Exit = new();
        internal readonly List<WindowMessage> Messages = [];
        internal WindowLink Link = null!;
        private IDisposable _sockets = null!;
        private Task _engine = null!;
        // The worst text that fits: written as JSON it would take six times as much as the link admits.
        internal static readonly string Largest = new('"', ClipboardContent.MaxBytes);
        internal void Connect(EngineWindows windows)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            client.Connect((IPEndPoint)listener.LocalEndpoint);
            var server = listener.AcceptTcpClient();
            (Link, _sockets) = (new(client.GetStream()), client);
            _engine = windows.AttachAsync(server.GetStream());
            _ = Link.RunAsync(message =>
            {
                lock (Messages) Messages.Add(message);
                if (message.Id != 0) _ = Link.AnswerAsync(message, () => Task.FromResult<(string?, JsonElement?)>(message.Type == WindowMessages.ReadClipboard
                    ? (null, JsonSerializer.SerializeToElement(new WindowClipboard(7, Encoding.UTF8.GetBytes(Largest), false, false), WindowJsonContext.Default.WindowClipboard)) : ("1", null)));
            }, (_, _, packet) => { lock (Messages) Messages.Add(new("video", packet.Length.ToString())); }, default);
        }
        internal bool Got(string type, string? text = null) { lock (Messages) return Messages.Any(message => message.Type == type && (text == null || message.Text == text)); }
        internal async Task EndAsync(bool closed)
        {
            if (closed) { Link.Send(WindowMessages.Closing); await Task.Delay(100); }
            _sockets.Dispose();
            Exit.TrySetResult(closed ? 0 : 139);
            await _engine.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task Windows()
    {
        using var stop = new CancellationTokenSource();
        var opened = new List<FakeWindow>();
        int closed = 0, failing = 0;
        string? failed = null;
        var changes = new List<bool>();
        var windows = new EngineWindows(route => "http://local" + (route ?? "/"), (_, _) => { opened.Add(new()); return opened[^1].Exit.Task; }, stop.Token)
        {
            Changed = open => changes.Add(open), Closed = () => closed++, Failing = () => failing++, Failed = hint => failed = hint
        };
        Check(windows is { IsOpen: false, InBackground: true }, "the core starts without a window");
        windows.Open("/chat");
        windows.Open(null);
        Check(opened.Count == 1 && windows.IsOpen, "opening twice while it starts opens one window");
        opened[0].Connect(windows);
        await Until(() => opened[0].Got(WindowMessages.Load, "http://local/chat"), "the window receives the page that was asked for");
        windows.Open("/calls");
        await Until(() => opened[0].Got(WindowMessages.Show, "/calls"), "an open window is reused");
        Check(opened.Count == 1 && !windows.InBackground, "without a second process");
        opened[0].Link.Send(WindowMessages.Background, "1");
        await Until(() => windows.InBackground, "a minimized window counts as background");

        // El vídeo llega sin descodificar y, si se pierde un fotograma, espera al siguiente completo.
        var peer = Guid.NewGuid();
        int wanted = 0;
        void Wanted(Guid id) { if (id == peer) Interlocked.Increment(ref wanted); }
        NativeVideoRuntime.Instance.KeyFrameNeeded += Wanted;
        NativeVideoRuntime.Instance.Enqueue(peer, 5, [1, 2, 3]);
        await Until(() => opened[0].Got("video", "3"), "video frames go to the window");
        NativeVideoRuntime.Instance.Enqueue(peer, 5, [1, .. new byte[5 * 1024 * 1024]]);
        Check(wanted == 1, "a frame that cannot be delivered asks for a complete one");
        NativeVideoRuntime.Instance.Enqueue(peer, 5, [0, 2, 3, 4]);
        NativeVideoRuntime.Instance.Enqueue(peer, 5, [1, 2, 3, 4, 5]);
        await Until(() => opened[0].Got("video", "5"), "the next complete frame resumes it");
        Check(!opened[0].Got("video", "4"), "and those that depended on the lost one are not sent");
        NativeVideoRuntime.Instance.KeyFrameNeeded -= Wanted;
        Check(await windows.ReadAsync() is { Sequence: 7 } copied && copied.Text == FakeWindow.Largest && await windows.WriteAsync(FakeWindow.Largest, () => true) == 1 && await windows.WriteAsync("x", () => false) == null, "the clipboard goes through the window, with permission");

        await opened[0].EndAsync(closed: true);
        Check(closed == 1 && !windows.IsOpen && opened.Count == 1, "closing the window leaves the core without one");
        windows.Open("/again");
        opened[1].Connect(windows);
        await Until(() => opened[1].Got(WindowMessages.Load), "and it opens again in a new process");
        await opened[1].EndAsync(closed: false);
        Check(opened.Count == 3 && closed == 1 && failing == 0, "a window that crashes is opened again");
        opened[2].Connect(windows);
        await opened[2].EndAsync(closed: false);
        Check(opened.Count == 3 && failing == 1, "if it happens again at once it only says so");
        windows.Open(null);
        opened[3].Exit.SetResult(1);
        await Until(() => failing == 2 && !windows.IsOpen, "a window that never connects does not block the next one");
        windows.Open(null);
        opened[4].Connect(windows);
        opened[4].Link.Send(WindowMessages.Failed, "Falta una biblioteca");
        await Until(() => failed == "Falta una biblioteca", "the reason why it could not open reaches the user");
        await opened[4].EndAsync(closed: true);

        // Tras reiniciarse, el núcleo recibe a la ventana que seguía abierta aunque no la abrió él.
        var survivor = new FakeWindow();
        survivor.Connect(windows);
        await Until(() => survivor.Got(WindowMessages.Load) && windows.IsOpen, "a window that outlived the core gets the new address");
        stop.Cancel();
        Task closing = windows.CloseAsync(TimeSpan.FromSeconds(5));
        await Until(() => survivor.Got(WindowMessages.Close), "before an update the core asks the window to close");
        await survivor.EndAsync(closed: true);
        await closing;
        Check(!windows.IsOpen, "and knows when it has");
    }

    private static async Task Update()
    {
        string folder = Directory.CreateDirectory(Folder()).FullName, target = Path.Combine(folder, "QuicNet"), package = Path.Combine(folder, "package.bin");
        byte[] old = "old version"u8.ToArray(), fresh = RandomNumberGenerator.GetBytes(700_000);
        File.WriteAllBytes(target, old);
        File.WriteAllBytes(package, fresh);
        var artifact = new UpdateArtifact("9.9", 20, new Uri("https://example.invalid/"), Convert.ToHexString(SHA256.HashData(fresh)), fresh.Length,
            Sha3_384: SHA3_384.IsSupported ? Convert.ToHexString(SHA3_384.HashData(fresh)) : throw new PlatformNotSupportedException());
        int restarts = 0;
        async Task<(string Answer, int Code)> Send(Func<byte[], UpdateArtifact> parse, Func<Task<bool>> restart, long installed = 10)
        {
            restarts = 0;
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var client = new TcpClient();
            client.Connect((IPEndPoint)listener.LocalEndpoint);
            using var server = listener.AcceptTcpClient();
            var stream = server.GetStream();
            Task<int> helper = ServerUpdate.ApplyAsync(stream, stream, target, installed, parse, restart, _ => { });
            string answer = await ServerUpdate.SendAsync(client.GetStream(), "signed"u8.ToArray(), package, default).WaitAsync(TimeSpan.FromSeconds(20));
            return (answer, await helper.WaitAsync(TimeSpan.FromSeconds(20)));
        }
        Task<bool> Works() { restarts++; return Task.FromResult(true); }
        bool IsOld() => File.ReadAllBytes(target).AsSpan().SequenceEqual(old) && !File.Exists(target + ".new");

        var (answer, code) = await Send(_ => throw new InvalidDataException("Firma no válida."), Works);
        Check(answer == "Firma no válida." && code == 1 && restarts == 0 && IsOld(), "the helper rejects a manifest without a valid signature");
        (answer, code) = await Send(_ => artifact, Works, installed: 20);
        Check(answer.Contains("más nueva") && restarts == 0 && IsOld(), "and never goes back to an older version");
        (answer, code) = await Send(_ => artifact with { Sha256 = new string('0', 64) }, Works);
        Check(code == 1 && restarts == 0 && IsOld(), "a package that is not the published one is not installed");
        (answer, code) = await Send(_ => artifact with { Sha3_384 = null }, Works);
        Check(code == 1 && IsOld(), "both hashes are required");
        (answer, code) = await Send(_ => artifact, () => Task.FromResult(++restarts == 2));
        Check(answer == "ok" && code == 1 && restarts == 2 && IsOld(), "a version that does not start is replaced by the previous one");
        (answer, code) = await Send(envelope => envelope.AsSpan().SequenceEqual("signed"u8) ? artifact : throw new InvalidDataException(), Works);
        Check(answer == "ok" && code == 0 && restarts == 1 && File.ReadAllBytes(target).AsSpan().SequenceEqual(fresh), "a good one is installed and the service restarts");
        if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(target).HasFlag(UnixFileMode.UserExecute | UnixFileMode.OtherExecute) && !File.GetUnixFileMode(target).HasFlag(UnixFileMode.OtherWrite), "with the right permissions");
        Directory.Delete(folder, recursive: true);
    }

    /// <summary>El núcleo de verdad sin pantalla, manejado solo con órdenes.</summary>
    private static async Task Orders()
    {
        string data = Folder();
        using var stop = new CancellationTokenSource();
        Check(await ControlChannel.SendAsync(data, new(["status"])) == null, "without the core the command knows it is not running");
        var log = new List<string>();
        Task running = EngineCore.RunAsync(new(data) { Foreground = true }, stop.Token, line => { lock (log) log.Add(line); });
        async Task<ControlReply> Send(params string[] args) => await ControlChannel.SendAsync(data, new(args)) ?? throw new Exception("the core did not answer");
        try
        {
            for (int i = 0; i < 200 && !running.IsCompleted && await ControlChannel.SendAsync(data, new(["status"])) == null; i++) await Task.Delay(25);
            if (running.IsCompleted) await running;
            Check((await Send("status")).Text.Contains("quicnet setup") && (await Send("invite")).Code == 1, "before the setup it waits and asks for it");
            Check(!Directory.EnumerateFiles(data, "*identity.bin.v2").Any(), "and has not created an identity");
            if (!OperatingSystem.IsWindows())
                Check(File.GetUnixFileMode(Path.Combine(data, "control.sock")) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "only its owner can use the control socket");
            Check(NodeHost.TryLock(data) == null, "two cores cannot share one identity");
            Check((await Send("ping")).Code == 0, "the guardian knows that it responds");
            string link = (await Send("url")).Text.Split('\n')[0];
            using (var browser = new HttpClient())
            {
                Check((await browser.GetAsync(link)).IsSuccessStatusCode && (await new HttpClient().GetAsync(link)).StatusCode == HttpStatusCode.Unauthorized, "the address for a browser works once");
            }
            Check(!File.Exists(Path.Combine(data, "desktop-url.txt")), "and the key of the interface is not written to disk");
            Check((await Send("setup", "--name", "a\nb")).Code == 1 && (await Send("setup", "--wrong")).Code == 2, "a wrong setup changes nothing");
            // Solo Tor y sin descargarlo: nada puede salir de este equipo durante la prueba.
            Check((await Send("setup", "--name", "Servidor", "--tor")).Code == 0, "it is set up without an interface");
            Check((await Send("setup")).Code == 1, "only once");
            var json = System.Text.Json.JsonDocument.Parse((await Send("status", "--json")).Text).RootElement;
            Check(json.GetProperty("configured").GetBoolean() && json.GetProperty("name").GetString() == "Servidor" && json.GetProperty("health").GetProperty("responsive").GetBoolean(), "its state can be read by another program");
            Check((await Send("contacts")).Code == 0 && (await Send("trust", "nobody")).Code == 1 && (await Send("nonsense")).Code == 2, "contacts can be managed");

            await using var friend = SystemAdminTests.Node();
            await friend.StartAsync();
            friend.CurrentPeer.Name = "Por\u001b[31mtátil";
            friend.CurrentPeer.Addresses = [IPAddress.Parse("93.184.216.34")];
            friend.CurrentPeer.PortArray = [41500];
            string pin = Convert.ToHexString(friend.CertManager.Device.Pin);
            var added = await Send("add", "qp://" + Utilities.EncodeEndpointToken(friend.CurrentPeer));
            Check(added.Code == 0 && added.Text.Contains(pin) && (await Send("contacts")).Text.Contains("sin confianza"), "a code saves the contact without trusting it" + (added.Code == 0 ? "" : ": " + added.Text));
            Check(!(await Send("contacts")).Text.Contains('\u001b'), "a name cannot write control codes in the terminal");
            Check((await Send("trust", pin[..8])).Code == 0 && (await Send("profile", pin[..8], "admin")).Code == 0 && (await Send("contacts")).Text.Contains("administrador"), "then it is trusted and made administrator");
            Check((await Send("permissions", pin[..8])).Text.Contains("system.manage     con código"), "its permissions are shown");
            Check((await Send("permit", pin[..8], "system.view", "ask")).Code == 1 && (await Send("permit", pin[..8], "system.view", "allow", "--minutes", "5")).Code == 0 &&
                (await Send("permissions", pin[..8])).Text.Contains("system.view       permitido"), "and changed, never to a question nobody would answer");
            var setup = await Send("code", pin[..8]);
            string secret = setup.Text.Split('\n')[1].Trim();
            Check(Totp.TryParseSecret(secret, out var bytes) == null, "a two-step key is offered");
            var codes = await Send("code", pin[..8], Totp.Code(bytes, Totp.Step(DateTime.UtcNow), 6));
            Check(codes.Code == 0 && codes.Text.Split('\n').Length == 9, "and confirmed with its first code");
            Check((await Send("remote", pin[..8], "status")) is { Code: 1 } offline && offline.Text.Contains("conectado"), "a contact that is not connected is an answer, not a failure");
            Check((await Send("remove", pin[..8])).Code == 0 && (await Send("contacts")).Text.Contains("No hay contactos"), "and it can be removed");
        }
        finally
        {
            stop.Cancel();
            try { await running.WaitAsync(TimeSpan.FromSeconds(15)); } catch (OperationCanceledException) { }
        }
        Check(!File.Exists(ControlChannel.PathFor(data)), "it leaves nothing behind when it stops");
        using (var again = NodeHost.TryLock(data)) Check(again != null, "and frees the identity");
        await using (var back = new HeadlessNode(data, default)) Check(back.Configured && back.Preferences.Snapshot().DisplayName == "Servidor", "the setup is still there after a restart");
        Directory.Delete(data, recursive: true);

        string unit = SystemService.Service(admin: false);
        Check(!unit.Contains("systemd-journal") && SystemService.Service(admin: true).Contains("SupplementaryGroups=systemd-journal\nEnvironment=HOME="), "the service only reads the journal when administration is installed");
    }
}
