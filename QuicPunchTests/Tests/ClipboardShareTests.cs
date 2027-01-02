// The clipboard of a connection: consent of both sides, what never leaves, echoes, recovery and the clipboard of the system.
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using QuicNet;
using QuicNet.Protocols;
using QuicNet.Video;
using QuicPunch.Helpers;
using QuicPunch.Permissions;
using QuicPunchTests.Fixtures;
using static QuicPunchTests.Fixtures.CallPair;

namespace QuicPunchTests.Tests;

public static class ClipboardShareTests
{
    private sealed class Clipboard(string? text = null, bool canWatch = true) : IRemoteSessionClipboard
    {
        private readonly Lock _gate = new();
        private ClipboardContent _content = ClipboardContent.Of(1, text);
        public readonly ConcurrentQueue<string> Written = new();
        public int Busy;
        /// <summary>As GTK does with the lines of Windows.</summary>
        public bool ChangesLines;
        public bool CanWatch => canWatch;
        public string? Text { get { lock (_gate) return _content.Text; } }
        public void Copy(string value) { lock (_gate) _content = ClipboardContent.Of(_content.Sequence + 1, value); }
        public void CopyPrivate() { lock (_gate) _content = new(_content.Sequence + 1, Private: true); }
        public Task<ClipboardContent?> ReadAsync(long known)
        {
            lock (_gate) return Task.FromResult<ClipboardContent?>(_content.Sequence == known ? new(known) : _content);
        }
        public Task<long?> WriteAsync(string value, Func<bool> permitted)
        {
            if (!permitted() || Interlocked.Decrement(ref Busy) >= 0) return Task.FromResult<long?>(null);
            Copy(ChangesLines ? value.ReplaceLineEndings("\n") : value);
            Written.Enqueue(value);
            lock (_gate) return Task.FromResult<long?>(_content.Sequence);
        }
    }

    public static async Task RunAsync()
    {
        await using var call = await CallPair.CreateAsync();
        var (ana, luis, anaPeer, luisPeer, store) = (call.Ana, call.Luis, call.AnaPeer, call.LuisPeer, call.Store);
        Clipboard anaCopies = new("lo que tenía Ana"), luisCopies = new("lo que tenía Luis");
        ana.ClipboardInterval = luis.ClipboardInterval = TimeSpan.FromMilliseconds(40);
        ana.RemoteSessionClipboard = anaCopies;
        luis.RemoteSessionClipboard = luisCopies;
        var questions = new ConcurrentQueue<HandshakeRequest>();
        TaskCompletionSource<HandshakeDecision> answer = Answer();
        call.Qcc.Manager.HandshakeRequested += (request, ct) => { questions.Enqueue(request); return answer.Task.WaitAsync(ct); };
        ConcurrentQueue<string> taken = new();
        ana.ClipboardTaken += (_, text) => taken.Enqueue(text);
        luis.ClipboardTaken += (_, text) => taken.Enqueue(text);
        await call.ConnectAsync();
        ClipboardShareStatus Ana() => ana.GetShareStatus().peers.Single().clipboard;
        ClipboardShareStatus Luis() => luis.GetShareStatus().peers.Single().clipboard;
        var (anaSide, luisSide) = (call.AnaSide, call.LuisSide);
        static TaskCompletionSource<HandshakeDecision> Answer() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        static Task SendRaw(VoiceCallHandler.VoiceCallSession from, string json) => from.SendFrameAsync(VoiceCallHandler.FrameTypeShare, Encoding.UTF8.GetBytes(json));
        Check(Ana() is { sending: "off", receiving: "off", unavailable: null, manual: false } && ana.GetShareStatus() is { clipboardUnavailable: null, clipboardManual: false },
            "The clipboard is not offered.");

        // Reading the clipboard of another computer asks the person there, and only what is copied afterwards leaves.
        await ana.AskClipboardAsync(luisPeer.Id, sending: false);
        await WaitAsync(() => questions.Count == 1 && Ana().receiving == "waiting", "Nobody was asked.");
        Check(questions.TryPeek(out var question) && question.Capability == PermissionCatalog.ClipboardRead && question.PeerId == anaPeer.Id && question.Detail != null,
            "The question does not say what is being asked.");
        luisCopies.Copy("copiado antes de aceptar");
        answer.SetResult(new(true, null, null));
        await WaitAsync(() => Ana().receiving == "active" && Luis().sending == "active", "Accepting did not start it.");
        Check(Ana().sending == "off" && Luis().receiving == "off" && luis.SendsClipboard && !ana.SendsClipboard, "One direction started the other.");
        await Task.Delay(200);
        Check(anaCopies.Written.IsEmpty, "What was copied before sharing has left the computer.");
        luisCopies.Copy("hola €, «ñ» 🙂\r\n");
        await WaitAsync(() => anaCopies.Text == "hola €, «ñ» 🙂\r\n", "The text did not arrive intact.");

        // The same text copied again arrives again, and a large one in parts.
        luisCopies.Copy("otra cosa");
        await WaitAsync(() => anaCopies.Text == "otra cosa", "The second text did not arrive.");
        string large = string.Concat(Enumerable.Repeat("ñandú-", ClipboardContent.MaxBytes / 8));
        luisCopies.Copy(large);
        await WaitAsync(() => anaCopies.Text == large, "A large text did not arrive complete.");

        // What must not leave, with a reason only for whoever copied it.
        int before = anaCopies.Written.Count;
        luisCopies.CopyPrivate();
        await WaitAsync(() => Luis().sendReason?.Contains("privado") == true, "A password looks like it was sent.");
        luisCopies.Copy(new('x', ClipboardContent.MaxBytes + 1));
        await WaitAsync(() => Luis().sendReason?.Contains("1 MB") == true, "A text that is too large looks like it was sent.");
        await Task.Delay(100);
        Check(anaCopies.Written.Count == before && Ana().reason == null, "Something that had to stay has left, or the contact was told about it.");
        luisCopies.Copy("normal");
        await WaitAsync(() => anaCopies.Text == "normal" && Luis().sendReason == null, "The flow did not go on after something private.");

        // The other direction is a different permission. What arrives is not sent back.
        answer = Answer();
        await ana.AskClipboardAsync(luisPeer.Id, sending: true);
        await WaitAsync(() => questions.Count == 2 && questions.Last().Capability == PermissionCatalog.ClipboardWrite, "Writing in a clipboard asked for the wrong permission.");
        answer.SetResult(new(false, null, null));
        await WaitAsync(() => Ana() is { sending: "off", sendReason: not null, receiving: "active" }, "A refusal changed the wrong direction.");
        store.Permissions.SetContactRule(anaPeer.CertHash, PermissionCatalog.ClipboardWrite, PermissionEffect.Allow);
        await ana.AskClipboardAsync(luisPeer.Id, sending: true);
        await WaitAsync(() => Ana() is { sending: "active", sendReason: null } && Luis() is { receiving: "active", receiveAutomatic: true } && taken.Count == 1, "The permission did not start it.");
        Check(questions.Count == 2, "An allowed contact was asked about.");
        before = anaCopies.Written.Count;
        anaCopies.Copy("de Ana a Luis");
        await WaitAsync(() => luisCopies.Text == "de Ana a Luis", "The second direction does not work.");
        luisCopies.Copy("de Luis a Ana");
        await WaitAsync(() => anaCopies.Text == "de Luis a Ana", "The first direction stopped working.");
        await Task.Delay(300);
        Check(luisCopies.Written.Count == 1 && anaCopies.Written.Count == before + 1, $"What arrived was sent back ({luisCopies.Written.Count}, {anaCopies.Written.Count - before}).");

        luisCopies.ChangesLines = true;
        anaCopies.Copy("una\r\ndos");
        await WaitAsync(() => luisCopies.Text == "una\ndos", "Two lines did not arrive.");
        luisCopies.Copy(luisCopies.Text!);
        await Task.Delay(200);
        Check(anaCopies.Text == "una\r\ndos" && anaCopies.Written.Count == before + 1, "A system that changes the ends of the lines sent the text back.");

        // A program that keeps the clipboard open only delays it.
        anaCopies.Busy = 3;
        luisCopies.Copy("con espera");
        await WaitAsync(() => anaCopies.Text == "con espera", "A busy clipboard lost the text.");

        // Frames that nobody agreed on, or that are wrong, change nothing.
        before = anaCopies.Written.Count;
        string valid = Convert.ToBase64String("intruso"u8), id = luisSide.ClipOut.Id.ToString();
        await SendRaw(luisSide, $"{{\"action\":\"content\",\"kind\":\"clipboard\",\"id\":\"{Guid.NewGuid()}\",\"data\":\"{valid}\",\"parts\":1}}");
        await SendRaw(luisSide, $"{{\"action\":\"content\",\"kind\":\"clipboard\",\"id\":\"{id}\",\"data\":\"/////w==\",\"parts\":1}}");
        await SendRaw(luisSide, $"{{\"action\":\"content\",\"kind\":\"clipboard\",\"id\":\"{id}\",\"data\":\"{valid}\",\"part\":1,\"parts\":2}}");
        await SendRaw(luisSide, $"{{\"action\":\"content\",\"kind\":\"clipboard\",\"id\":\"{id}\",\"data\":\"{valid}\",\"parts\":100000}}");
        await SendRaw(luisSide, $"{{\"action\":\"content\",\"kind\":\"clipboard\",\"id\":\"{id}\",\"data\":\"AGEA\",\"parts\":1}}");
        await SendRaw(luisSide, $"{{\"action\":\"reply\",\"kind\":\"clipboard\",\"id\":\"{Guid.NewGuid()}\",\"status\":\"active\"}}");
        await Task.Delay(200);
        Check(anaCopies.Written.Count == before, "A wrong frame reached the clipboard.");

        // Withdrawing a permission cuts its direction at once, and not the other.
        store.Permissions.SetContactRule(anaPeer.CertHash, PermissionCatalog.ClipboardWrite, PermissionEffect.Deny);
        luis.RefreshShares();
        await WaitAsync(() => Luis().receiving == "off" && Ana() is { sending: "off", sendReason: not null, receiving: "active" }, "Withdrawing the permission did not cut it.");
        anaCopies.Copy("ya no");
        await Task.Delay(200);
        Check(luisCopies.Text != "ya no", "Text was written after withdrawing the permission.");
        await ana.AskClipboardAsync(luisPeer.Id, sending: true);
        await WaitAsync(() => Ana() is { sending: "off", sendReason: not null }, "A forbidden request was not refused.");
        Check(questions.Count == 2, "A forbidden request still asked the person.");

        // The connection is recovered: both keep what they had agreed, and what was copied meanwhile arrives.
        luisSide.ClipOut.Active = anaSide.ClipIn.Active = false;
        luisSide.ClipOut.Id = anaSide.ClipIn.Id = Guid.Empty;
        luisCopies.Copy("durante el corte");
        luisSide.RemoteShareVersion = 0;
        await SendRaw(anaSide, "{\"action\":\"hello\",\"version\":1,\"kinds\":{\"audio\":\"unsupported\",\"clipboard\":\"available\"}}");
        await WaitAsync(() => Ana().receiving == "active" && anaCopies.Text == "durante el corte", "The clipboard did not come back with the connection.");
        Check(questions.Count == 2, "Recovering the connection asked again.");

        // Whoever receives can end it, and then a recovered connection does not bring it back.
        await ana.StopClipboardAsync(luisPeer.Id, sending: false);
        await WaitAsync(() => Luis() is { sending: "off", sendReason: not null } && Ana() is { receiving: "off", reason: null }, "Stopping from the other side did not work.");
        await SendRaw(luisSide, $"{{\"action\":\"offer\",\"kind\":\"clipboard\",\"id\":\"{Guid.NewGuid()}\",\"status\":\"resume\"}}");
        await Task.Delay(150);
        Check(Ana().receiving == "off" && questions.Count == 2, "A contact brought back something that had been ended.");

        // Both ask for the same thing at the same time: nobody has to answer.
        for (int i = 0; i < 20; i++)
        {
            await Task.WhenAll(Task.Run(() => ana.AskClipboardAsync(luisPeer.Id, sending: false)), Task.Run(() => luis.AskClipboardAsync(anaPeer.Id, sending: true)));
            if (anaSide.ClipIn.Question.Pending != null || luisSide.ClipOut.Question.Pending != null) break;
            await WaitAsync(() => Ana().receiving == "active" && Luis().sending == "active" && anaSide.ClipIn.Id == luisSide.ClipOut.Id, $"Two simultaneous requests did not agree ({i}).");
            await luis.StopClipboardAsync(anaPeer.Id, sending: true);
            await WaitAsync(() => Ana().receiving == "off" && Luis().sending == "off", "It did not end.");
            luisSide.ClipOut.Question.Next = anaSide.ClipIn.Question.Next = 0;
        }

        // While the question is open, doing what is asked answers it.
        await luis.StopClipboardAsync(anaPeer.Id, sending: true);
        await ana.StopClipboardAsync(luisPeer.Id, sending: false);
        await WaitAsync(() => luisSide.ClipOut.Question.Pending == null && anaSide.ClipIn.Question.Pending == null, "A question stayed open.");
        luisSide.ClipOut.Question.Next = 0;
        answer = Answer();
        int asked = questions.Count;
        await ana.AskClipboardAsync(luisPeer.Id, sending: false);
        await WaitAsync(() => questions.Count == asked + 1, "The next question did not arrive.");
        await luis.AskClipboardAsync(anaPeer.Id, sending: true);
        await WaitAsync(() => Ana().receiving == "active" && Luis().sending == "active", "Sending did not answer the question.");

        // A new window finds things copied before it: they are not new.
        luis.RemoteSessionClipboard = null;
        await WaitAsync(() => Ana().unavailable != null && luis.GetShareStatus().clipboardUnavailable != null, "The contact does not know that the clipboard is gone.");
        luisCopies.Copy("con la ventana cerrada");
        luis.RemoteSessionClipboard = luisCopies;
        await Task.Delay(200);
        Check(anaCopies.Text != "con la ventana cerrada", "A new window sent what it found.");
        luisCopies.Copy("con la ventana abierta");
        await WaitAsync(() => anaCopies.Text == "con la ventana abierta", "The clipboard did not come back with the window.");

        // A phone cannot watch its clipboard: only what its owner sends leaves.
        Clipboard phone = new("texto del móvil", canWatch: false);
        luis.RemoteSessionClipboard = phone;
        await WaitAsync(() => Ana().manual && luis.GetShareStatus().clipboardManual, "The contact does not know that it is sent by hand.");
        phone.Copy("sin enviar");
        await Task.Delay(200);
        Check(anaCopies.Text != "sin enviar", "A phone sent what was copied by itself.");
        await luis.SendCopiedNowAsync(anaPeer.Id);
        await WaitAsync(() => anaCopies.Text == "sin enviar", "Sending by hand does not work.");
        phone.CopyPrivate();
        try { await luis.SendCopiedNowAsync(anaPeer.Id); throw new Exception("A password was sent by hand."); }
        catch (ArgumentException ex) { Check(ex.Message.Contains("privado"), "The reason does not mention that it is private."); }

        // Older versions never mention the clipboard.
        await SendRaw(anaSide, "{\"action\":\"hello\",\"version\":1,\"kinds\":{\"audio\":\"available\"}}");
        await WaitAsync(() => Luis().unavailable != null, "An older version looks able to share the clipboard.");
        try { await luis.AskClipboardAsync(anaPeer.Id, sending: false); throw new Exception("An older version was asked for its clipboard."); }
        catch (ArgumentException ex) { Check(ex.Message.Contains("actualizar"), "The reason does not mention the update."); }
        luis.Hangup(anaPeer.Id);
        await WaitAsync(() => VoiceCallHandler.ActiveCalls.IsEmpty, "The call did not end.");
        Check(!luis.SendsClipboard, "The clipboard is still shared without a call.");
        Console.WriteLine("PASS Shared clipboard: consent of both sides, private and old content, echoes, limits, recovery, windows and phones.");
    }

    /// <summary>The real clipboard: always a separate one, so that what somebody has copied is not touched.</summary>
    public static async Task RunSystemAsync()
    {
        nint previous = 0, station = 0;
        if (OperatingSystem.IsWindows())
        {
            previous = GetProcessWindowStation();
            station = CreateWindowStation(null, 0, 0x37F, 0);
            Check(station != 0 && SetProcessWindowStation(station), "A separate clipboard could not be created.");
        }
        else if (Environment.GetEnvironmentVariable("GDK_BACKEND") != "broadway" || !GtkInitCheck(0, 0))
        {
            Console.WriteLine("SKIP System clipboard: start broadwayd and set GDK_BACKEND=broadway, so that the clipboard in use is not replaced.");
            return;
        }
        try
        {
            var clipboard = new DesktopSessionClipboard(null, 0);
            async Task<ClipboardContent> Read(long known = -1)
            {
                if (OperatingSystem.IsLinux()) for (int i = 0; i < 200 && GtkEventsPending(); i++) GtkMainIteration();
                return await clipboard.ReadAsync(known) ?? throw new Exception("The clipboard could not be read.");
            }
            // Windows numbers it again when it is closed, so a reader may see a later sequence with the same text.
            long first = await clipboard.WriteAsync("línea 1\r\n«dos» 🙂", () => true) ?? throw new Exception("The clipboard could not be written.");
            var read = await Read();
            Check(read.Text?.ReplaceLineEndings("\n") == "línea 1\n«dos» 🙂", $"The text changed in the clipboard: {System.Text.Json.JsonSerializer.Serialize(read.Text)}");
            Check(read.Sequence >= first, "Writing returns a sequence from the future: the next copy would be lost.");
            Check(await Read(read.Sequence) is { Text: null } same && same.Sequence == read.Sequence, "An unchanged clipboard was read again.");
            Check(await clipboard.WriteAsync("prohibido", () => false) == null && (await Read()).Text == read.Text, "The clipboard was written without permission.");
            await clipboard.WriteAsync("otro", () => true);
            Check(await Read(read.Sequence) is { Text: "otro" }, "A change was not noticed.");
            string largest = new('a', ClipboardContent.MaxBytes);
            await clipboard.WriteAsync(largest, () => true);
            Check((await Read()).Text == largest, "The largest text was cut.");
            await clipboard.WriteAsync(largest + "a", () => true);
            Check(await Read() is { Text: null, TooLarge: true }, "A text that is too large was read.");
            if (OperatingSystem.IsWindows())
                foreach (var (format, value, secret) in new[] { ("ExcludeClipboardContentFromMonitorProcessing", 1, true), ("Clipboard Viewer Ignore", 1, true),
                    ("CanUploadToCloudClipboard", 0, true), ("CanIncludeInClipboardHistory", 0, true), ("CanUploadToCloudClipboard", 1, false) })
                {
                    await clipboard.WriteAsync("contraseña", () => true);
                    Mark(format, value);
                    read = await Read();
                    Check(read.Private == secret && (read.Text == null) == secret, $"The mark {format}={value} was not respected.");
                }
            Console.WriteLine("PASS System clipboard: text, limits, changes and what other programs mark as private.");
        }
        finally { if (station != 0) { SetProcessWindowStation(previous); CloseWindowStation(station); } }
    }

    private static void Mark(string format, int value)
    {
        Check(OpenClipboard(0), "The clipboard is busy.");
        nint data = Marshal.AllocHGlobal(4);
        Marshal.WriteInt32(data, value);
        Check(SetClipboardData(RegisterClipboardFormat(format), data) != 0, "The mark could not be set.");
        CloseClipboard();
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowStationW", CharSet = CharSet.Unicode)] private static extern nint CreateWindowStation(string? name, int flags, int access, nint security);
    [DllImport("user32.dll")] private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")] private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll")] private static extern bool CloseWindowStation(nint station);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_init_check")] private static extern bool GtkInitCheck(nint count, nint values);
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_events_pending")] private static extern bool GtkEventsPending();
    [DllImport("libgtk-3.so.0", EntryPoint = "gtk_main_iteration")] private static extern bool GtkMainIteration();
}
