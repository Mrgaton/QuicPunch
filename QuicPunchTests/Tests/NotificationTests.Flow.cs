// Avisos sobre lo mismo y llamadas: un vídeo que se reinicia no avisa otra vez, y una llamada se ofrece donde se pueda contestar.
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using QuicNet.Notifications;
using QuicNet.Settings;
using QuicNet.WebUi.Modules;

namespace QuicPunchTests.Tests;

internal static partial class NotificationTests
{
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetDlgItem(nint window, int id);
    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)] private static extern nint SendWindowMessage(nint window, uint message, nint wparam, nint lparam);

    private sealed class Recorder : IAppPlatform
    {
        internal readonly ConcurrentQueue<(AppNotice Notice, bool Desktop)> Sent = new();
        internal readonly ConcurrentQueue<string> Withdrawn = new(), Dismissed = new();
        internal volatile TaskCompletionSource? Hold;
        public bool StartupSupported => false;
        public string Description => "Test host";
        public void SetStartWithSystem(bool enabled) { }
        public Task NotifyAsync(AppNotice notice, bool desktop, CancellationToken ct) { Sent.Enqueue((notice, desktop)); return Hold?.Task ?? Task.CompletedTask; }
        public Task PlayRingtoneAsync(int volume, CancellationToken ct) => Task.CompletedTask;
        public void WithdrawNotification(string tag) => Withdrawn.Enqueue(tag);
        public void DismissNotification(string id) => Dismissed.Enqueue(id);
        internal int System => Sent.Count(item => item.Desktop);
    }

    private static void TestVideoNews()
    {
        long now = 0;
        var news = new VideoNews(() => now);
        Guid peer = Guid.NewGuid();
        Check(news.Started(peer, "screen", requested: false), "A new video was not announced");
        for (int turn = 0; turn < 50; turn++)
        {
            now += 2000;
            if (turn % 2 == 0) news.Stopped(peer);
            Check(!news.Started(peer, "screen", requested: false), "Turning the phone announced the same screen again");
        }
        news.Stopped(peer);
        now += 60_000;
        Check(news.Started(peer, "screen", requested: false), "A later screen was not announced");
        news.Forget(peer);
        Check(!news.Started(peer, "screen", requested: true), "A screen requested here was announced");
    }

    private static async Task TestNoticeFlowAsync(AppPreferencesStore store, string hash)
    {
        store.Update(p => p.Notifications = new());
        var platform = new Recorder();
        var shown = new ConcurrentQueue<AppNotice>();
        using var notifications = new AppNotificationService(store, shown.Enqueue) { Platform = platform };

        notifications.Publish("screen", "Alice", "Primera", "/call.html", hash);
        notifications.Publish("screen", "Alice", "Segunda", "/call.html", hash);
        notifications.Publish("messages", "Alice", "Hola", "/chat.html", hash);
        await UntilAsync(() => platform.Sent.Count == 3, "Notices were not delivered");
        var sent = platform.Sent.Select(item => item.Notice).ToArray();
        Check(sent[0].Tag == AppNotificationService.VideoTag(hash) && sent[1].Tag == sent[0].Tag, "Notices about one video do not replace each other");
        Check(sent[0].Sound && !sent[1].Sound, "The same video sounded twice in a row");
        Check(sent[2] is { Tag: null, Sound: true }, "Another subject was silenced");

        // Whatever is waiting its turn disappears when it stops being true.
        platform.Sent.Clear();
        platform.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        notifications.Publish("system", "QuicNet", "Ocupa la cola", "/");
        await UntilAsync(() => platform.Sent.Count == 1, "The queue did not start");
        notifications.Publish("system", "Alice", "Pide tu pantalla", "/call.html", hash, tag: "request");
        notifications.Withdraw("request");
        notifications.Publish("system", "Alice", "Lo pide otra vez", "/call.html", hash, tag: "request");
        var hold = platform.Hold; platform.Hold = null; hold.SetResult();
        await UntilAsync(() => platform.Sent.Any(item => item.Notice.Message == "Lo pide otra vez"), "A later notice with the same tag was lost");
        Check(platform.Withdrawn.Contains("request") && platform.Sent.All(item => item.Notice.Message != "Pide tu pantalla"), "A withdrawn notice was shown");

        // Seen in QuicNet: the system only adds the sound.
        platform.Sent.Clear(); shown.Clear();
        notifications.Presence("flow", true);
        notifications.Publish("files", "Alice", "Archivo", "/chat.html", hash);
        await UntilAsync(() => platform.Sent.Count == 1, "A focused notice lost its sound");
        Check(shown.Count == 1 && platform.System == 0 && platform.Sent.Single().Notice.Sound, "A focused notice was shown twice");

        // The call has its card in QuicNet. Leaving with it ringing moves it to the system, once.
        platform.Sent.Clear(); shown.Clear();
        var decision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Guid.NewGuid();
        notifications.RingIncomingCall(request, "Alice", hash, decision.Task);
        await Task.Delay(300);
        Check(platform.System == 0 && shown.IsEmpty, "The call was announced over its own card");
        notifications.Presence("flow", false);
        await UntilAsync(() => platform.System == 1, "Leaving QuicNet hid a ringing call");
        Check(platform.Sent.Single(item => item.Desktop).Notice is { Call: "incoming", Title: "Alice", Message: "Llamada entrante", Sound: false } call &&
            call.Id == request.ToString("N"), "The system cannot offer the answer");
        notifications.Presence("flow", true); notifications.Presence("flow", false);
        await Task.Delay(300);
        Check(platform.System == 1, "One call was shown again");
        decision.SetResult();
        await UntilAsync(() => platform.Dismissed.Contains(request.ToString("N")), "An answered call stayed on the screen");

        platform.Sent.Clear();
        notifications.CallMissed("Alice", hash);
        await UntilAsync(() => platform.System == 1, "A missed call left no trace");
        Check(platform.Sent.Single().Notice is { Call: "missed", Message: "Llamada perdida", Sound: false } missed && missed.Tag == AppNotificationService.MissedCallTag(hash),
            "A missed call sounded or cannot be withdrawn");

        store.Update(p => p.Notifications = new() { Preview = false });
        platform.Sent.Clear();
        decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        notifications.RingIncomingCall(Guid.NewGuid(), "Alice", hash, decision.Task);
        await UntilAsync(() => platform.System == 1, "A private call was not shown");
        Check(!platform.Sent.Single().Notice.Title.Contains("Alice"), "Private notices revealed who calls");
        decision.SetResult();
        store.Update(p => p.Notifications = new());
        Console.WriteLine("PASS notice flow: one notice and one sound for each subject, withdrawal, no duplicates in front, and calls that follow the user");
    }

    private static async Task TestNoticePicturesAsync(AppPreferencesStore store, string hash)
    {
        // A white square of 32 × 32, as the interface would send it.
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAYAAABzenr0AAAAM0lEQVR4nO3QQQ0AAAgDMcC/5xFU8OkM3NJOknrcfMYdIECAAAECBAgQIECAAAECBE5gAU2IBDyWpAjgAAAAAElFTkSuQmCC");
        string directory = Path.Combine(Path.GetTempPath(), "quicnet-notice-pictures-" + Guid.NewGuid().ToString("N"));
        Guid peer = new(System.IO.Hashing.XxHash128.Hash(Convert.FromHexString(hash))), stranger = Guid.NewGuid();
        const string first = "0123456789abcdef", second = "fedcba9876543210";
        bool trusted = true;
        static bool Refused(Action action) { try { action(); return false; } catch (InvalidDataException) { return true; } }
        try
        {
            var pictures = new NoticePictures(directory, id => id == peer && trusted);
            Check(pictures.Find(peer) == null, "A contact without a picture got one");
            pictures.Set(peer, first, png);
            pictures.Set(peer, second, png);
            Check(Directory.GetFiles(directory).Length == 1 && pictures.Find(peer) is { } path && path.Contains(second), "The old picture of a contact was left behind");
            Check(Refused(() => pictures.Set(stranger, first, png)), "A stranger left a picture");
            Check(Refused(() => pictures.Set(peer, "../../escape", png)), "A version reached the file system");
            Check(Refused(() => pictures.Set(peer, first, "no"u8.ToArray())) && Refused(() => pictures.Set(peer, first, new byte[NoticePictures.MaxBytes + 1])), "Something that is not a small PNG was kept");
            pictures = new NoticePictures(directory, id => id == peer && trusted);
            string saved = pictures.Find(peer) ?? throw new Exception("The picture did not survive a restart");

            store.Update(p => p.Notifications = new());
            var platform = new Recorder();
            using var notifications = new AppNotificationService(store, _ => { }) { Platform = platform, PictureOf = pictures.Find };
            notifications.Publish("messages", "Alice", "Hola", "/chat.html", hash);
            notifications.Publish("system", "QuicNet", "Sin contacto", "/");
            await UntilAsync(() => platform.Sent.Count == 2, "Notices with a picture were not delivered");
            var sent = platform.Sent.Select(item => item.Notice).ToArray();
            Check(sent[0].Picture == saved && sent[0].PeerId == peer && sent[1] is { Picture: null, PeerId: null }, "The picture is not that of the contact");

            var decision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            platform.Sent.Clear();
            notifications.RingIncomingCall(Guid.NewGuid(), "Alice", hash, decision.Task);
            await UntilAsync(() => platform.System == 1, "The call was not shown");
            Check(platform.Sent.Single().Notice.Picture == saved, "The call does not show who calls");
            decision.SetResult();

            store.Update(p => p.Notifications = new() { Preview = false });
            platform.Sent.Clear();
            notifications.Publish("messages", "Alice", "Secreto", "/chat.html", hash);
            await UntilAsync(() => platform.Sent.Count == 1, "A private notice was not delivered");
            Check(platform.Sent.Single().Notice is { Picture: null, PeerId: null }, "A private notice revealed the photo of the contact");

            string linux = QuicNet.LinuxNotifications.Arguments("", 0, "Alice", "Hola", markup: false, call: false, [], saved);
            Check(linux.Contains("'image-path'") && !QuicNet.LinuxNotifications.Arguments("", 0, "Alice", "Hola", markup: false, call: false, []).Contains("image-path"), "Linux does not receive the photo");
            if (OperatingSystem.IsWindows())
            {
                nint icon = QuicNet.WindowsNotificationIcon.LoadPicture(saved);
                Check(icon != 0 && QuicNet.WindowsNotificationIcon.LoadPicture(saved + ".missing") == 0, "Windows does not open the picture");
                DestroyIcon(icon);
            }
            pictures.Forget(peer);
            Check(pictures.Find(peer) == null && Directory.GetFiles(directory).Length == 0, "A removed contact left the photo on the disk");
            pictures.Set(peer, first, png);
            trusted = false;
            Check(pictures.Find(peer) == null, "Somebody who is no longer a contact kept the photo");
        }
        finally { store.Update(p => p.Notifications = new()); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        Console.WriteLine("PASS notice pictures: one per contact, only for contacts, hidden without preview, and in messages, calls, Windows and Linux");
    }

    private static async Task TestDesktopCallAsync()
    {
        string linux = QuicNet.LinuxNotifications.Arguments("", 0, "--Alice", "<b>x</b>", markup: true, call: true, QuicNet.DesktopAppPlatform.LinuxCallActions);
        Check(linux.Contains("'answer', 'Contestar', 'decline', 'Rechazar'") && linux.Contains("'--Alice'") && !linux.Contains("<b>"),
            "A call in Linux needs its buttons, and a name must not become markup");
        if (!OperatingSystem.IsWindows()) return;
        var answers = new ConcurrentQueue<string>();
        var windows = new List<QuicNet.WindowsCallWindow>();
        foreach (string name in new[] { "Alice", "Bob", "Carol" })
            windows.Add(await QuicNet.WindowsCallWindow.ShowAsync(name, "Llamada entrante", name == "Bob", accept => answers.Enqueue(name + accept)));
        nint[] handles = windows.Select(window => window.Window).ToArray();
        Check(handles.All(IsWindowVisible) && handles.Distinct().Count() == 3, "Not every call has its window");
        const uint click = 0x00F5;
        for (int press = 0; press < 2; press++) SendWindowMessage(GetDlgItem(handles[0], QuicNet.WindowsCallWindow.AnswerId), click, 0, 0);
        SendWindowMessage(GetDlgItem(handles[1], QuicNet.WindowsCallWindow.DeclineId), click, 0, 0);
        await UntilAsync(() => answers.Count == 2, "The buttons did not answer");
        Check(answers.Order().SequenceEqual(["AliceTrue", "BobFalse"]) && !IsWindowVisible(handles[0]) && IsWindowVisible(handles[2]), "An answer reached another call");
        foreach (var window in windows) window.Close();
        await UntilAsync(() => handles.All(handle => !IsWindow(handle)), "A call window stayed open");
        Console.WriteLine("PASS desktop call: answer and decline once, one window for each call and closing");
    }
}
