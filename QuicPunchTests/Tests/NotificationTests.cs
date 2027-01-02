using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using QuicNet.Notifications;
using QuicNet.Settings;
using QuicNet.Protocols;
using QuicNet.WebUi;

namespace QuicPunchTests.Tests;

internal static partial class NotificationTests
{
    [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostWindowMessage(nint window, uint message, nuint wparam, nint lparam);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessage(string name);

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private sealed class Platform : IAppPlatform
    {
        public bool StartupSupported => true;
        public string Description => "Test host";
        public bool Startup;
        public bool Elevated;
        public string? ElevatedStartupHelp { get; set; }
        public Task ChangeStartupAsync(bool enabled, bool elevated, bool wasElevated)
        {
            Check(wasElevated == Elevated, "Incorrect previous startup mode");
            SetStartWithSystem(enabled);
            Elevated = elevated;
            return Task.CompletedTask;
        }
        public bool Reject, FailDelivery;
        public NotificationPlatformStatus? NotificationStatus;
        public int SettingsOpened;
        public bool OpenNotificationSettings() { SettingsOpened++; return true; }
        public NotificationPlatformStatus? GetNotificationStatus(string category = "system") => NotificationStatus;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Dismissed = new();
        public void DismissNotification(string id) => Dismissed.Enqueue(id);
        public TimeSpan? Idle;
        public TimeSpan? GetUserIdleTime() => Idle;
        public int RingCount, ActiveRings, MaxRings, RingVolume;
        public int OutgoingTones, ActiveOutgoingTones;
        public bool HoldRing;
        public bool HoldOutgoingTone;
        public TaskCompletionSource<AppNotice> Received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void SetStartWithSystem(bool enabled) { if (Reject) throw new IOException("Test startup failure"); Startup = enabled; }
        public Task NotifyAsync(AppNotice notice, bool desktop, CancellationToken ct) { if (FailDelivery) throw new IOException("Fixture"); Received.TrySetResult(notice); return Task.CompletedTask; }
        public async Task PlayRingtoneAsync(int volume, CancellationToken ct)
        {
            RingVolume = volume;
            int active = Interlocked.Increment(ref ActiveRings);
            MaxRings = Math.Max(MaxRings, active); Interlocked.Increment(ref RingCount);
            try { await Task.Delay(HoldRing ? Timeout.Infinite : 60, ct); }
            finally { Interlocked.Decrement(ref ActiveRings); }
        }

        public async Task PlayOutgoingCallToneAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref ActiveOutgoingTones);
            Interlocked.Increment(ref OutgoingTones);
            try { if (HoldOutgoingTone) await Task.Delay(Timeout.Infinite, ct); }
            finally { Interlocked.Decrement(ref ActiveOutgoingTones); }
        }
    }
    private sealed class AutomaticCall : QuicPunch.QuicPunch.IProtocolHandler
    {
        public Guid ProtocolId => Guid.Parse("00000000-0000-0000-0000-000000000003");
        public string ProtocolName => "Automatic call fixture";
        public bool? IncomingSessionPolicy(QuicPunch.PeerInfo peer) => true;
        public Task HandleAsync(QuicPunch.QuicConnection connection, Stream stream, QuicPunch.PeerInfo peer, CancellationToken ct) => Task.CompletedTask;
        public Task DeniedAsync(QuicPunch.PeerInfo peer, CancellationToken ct) => Task.CompletedTask;
    }
    public static async Task RunAsync()
    {
        Check(QuicNet.DesktopIntegration.IsDevelopment(true, "Release"), "JIT builds must not register desktop integration");
        Check(QuicNet.DesktopIntegration.IsDevelopment(false, "Debug"), "AOT Debug builds must not register desktop integration");
        Check(!QuicNet.DesktopIntegration.IsDevelopment(false, "Release"), "AOT Release must retain desktop integration");
        Check(QuicNet.ElevatedStartup.Help == null && QuicNet.ElevatedStartup.ConfigureSystem(
            [QuicNet.ElevatedStartup.Configure, "enable", "test"]) == 2, "Development builds must reject startup installation");
        var xml = System.Xml.Linq.XDocument.Parse(QuicNet.ElevatedStartup.TaskXml("S-1-5-21-1", @"C:\A & B\QuicNet.exe"));
        var ns = xml.Root!.Name.Namespace;
        Check(xml.Descendants(ns + "UserId").Select(e => e.Value).SequenceEqual(["S-1-5-21-1", "S-1-5-21-1"])
            && xml.Descendants(ns + "LogonType").Single().Value == "InteractiveToken"
            && xml.Descendants(ns + "RunLevel").Single().Value == "HighestAvailable"
            && xml.Descendants(ns + "Command").Single().Value == @"C:\A & B\QuicNet.exe"
            && xml.Descendants(ns + "Arguments").Single().Value == QuicNet.ElevatedStartup.Launch,
            "Task must be an interactive login for the selected user and a fixed action");
        string unit = QuicNet.ElevatedStartup.ServiceUnit(1001, "/home/qp/100% QuicNet");
        Check(unit.Contains("User=1001") && unit.Contains("AmbientCapabilities=CAP_NET_ADMIN")
            && unit.Contains("100%% QuicNet") && unit.Contains(QuicNet.ElevatedStartup.Launch)
            && QuicNet.ElevatedStartup.PathUnit(1001).Contains("PathChanged=/run/user/1001/quicnet-login"),
            "Linux startup must preserve the desktop UID and escape specifiers");
        try { QuicNet.ElevatedStartup.ServiceUnit(1001, "/app\nUser=0"); throw new Exception("Invalid unit path accepted"); }
        catch (InvalidDataException) { }
        Check(!new AppPreferences { OnboardingCompleted = false }.CanResumeInBackground
            && !new AppPreferences { RunInBackground = false }.CanResumeInBackground
            && new AppPreferences { StartWithSystem = false }.CanResumeInBackground,
            "Background service recovery must respect onboarding and be independent of boot registration");
        if (OperatingSystem.IsWindows())
        {
            using var startupBeforeKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            object? startupBefore = startupBeforeKey?.GetValue("QuicNet");
            QuicNet.DesktopAppPlatform.ApplyStartWithSystem(true);
            QuicNet.DesktopAppPlatform.ApplyStartWithSystem(false);
            using var startupAfterKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            Check(Equals(startupBefore, startupAfterKey?.GetValue("QuicNet")), "Development build changed installed startup");
            using var beforeKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\qp\shell\open\command");
            object? before = beforeKey?.GetValue("");
            QuicNet.Program.TryRegisterProtocolHandler();
            using var afterKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\qp\shell\open\command");
            Check(Equals(before, afterKey?.GetValue("")), "Development build changed the installed protocol handler");
        }
        TestContactReviewPresence();
        TestContactReviewNoticeOnce();
        var presencePrefs = new AppPreferences();
        var presenceNow = DateTimeOffset.Now;
        var available = QuicNet.Presence.UserPresenceService.Evaluate(presencePrefs, TimeSpan.FromMinutes(4.99), presenceNow, "system");
        Check(!available.isAfk && available.acceptsNotifications, "Active user must accept notifications by default");
        var away = QuicNet.Presence.UserPresenceService.Evaluate(presencePrefs, TimeSpan.FromMinutes(5), presenceNow, "system");
        Check(away.isAfk && away.acceptsNotifications, "AFK must not silence notifications");
        presencePrefs.Notifications.DoNotDisturb = true;
        var quietAway = QuicNet.Presence.UserPresenceService.Evaluate(presencePrefs, TimeSpan.FromMinutes(5), presenceNow, "system");
        Check(quietAway.isAfk && !quietAway.acceptsNotifications, "AFK and DND must remain independent");
        var quietActive = QuicNet.Presence.UserPresenceService.Evaluate(presencePrefs, TimeSpan.Zero, presenceNow, "system");
        Check(!quietActive.isAfk && !quietActive.acceptsNotifications, "Returning to computer must preserve manual DND");
        var prefs = new NotificationPreferences();
        string hash = new('A', 64);
        var now = new DateTimeOffset(2026, 10, 18, 12, 0, 0, TimeSpan.FromHours(2));
        AppNotice? Decide(bool focused = false) => AppNotificationService.Decide(prefs, "messages", "Alice", "Private", "/chat.html", hash, focused, now, "test");
        Check(Decide() is { Popup: true, Sound: true }, "Default delivery failed");
        prefs.ContactDefaults = new() { Enabled = false, Popup = false, Sound = false };
        Check(Decide() == null, "A new contact did not inherit disabled defaults");
        prefs.Contacts[hash] = new() { Enabled = true };
        Check(Decide() is { Popup: false, Sound: false }, "Partial override did not inherit the remaining defaults");
        prefs.Contacts[hash] = new() { Enabled = true, Popup = true, Sound = true };
        Check(Decide() is { Popup: true, Sound: true }, "An allowed contact could not override disabled defaults");
        Check(AppNotificationService.Decide(prefs, "messages", "Other", "", "/", new string('B', 64), false, now, "other") == null,
            "A contact exception enabled other contacts");
        Check(AppNotificationService.Decide(prefs, "system", "QuicNet", "", "/", null, false, now, "system") is { Popup: true, Sound: true },
            "Contact defaults silenced application notices without a contact");
        prefs.DoNotDisturb = true; Check(Decide() == null, "Contact override bypassed DND"); prefs.DoNotDisturb = false;
        prefs.Enabled = false; Check(Decide() == null, "Contact override bypassed global notifications"); prefs.Enabled = true;
        prefs.Sound = false; Check(Decide() is { Sound: false }, "Contact override bypassed global sound"); prefs.Sound = true;
        prefs.Features["messages"] = new() { Enabled = false }; Check(Decide() == null, "Contact override bypassed feature mute");
        prefs.Features.Clear();
        prefs.Contacts[hash].Popup = null;
        Check(Decide() is { Popup: false, Sound: true }, "Returning one field to inheritance changed another override");
        prefs.ContactDefaults.Popup = true;
        Check(Decide() is { Popup: true, Sound: true }, "Inherited field did not follow a later default change");
        prefs.Contacts.Clear(); Check(Decide() == null, "Resetting a contact did not restore inheritance");
        prefs.ContactDefaults = new();
        prefs.DoNotDisturb = true; Check(Decide() == null, "DND did not block notifications");
        prefs.DoNotDisturbUntil = now.AddMinutes(-1); Check(Decide() != null, "Expired DND did not clear");
        prefs.DoNotDisturbUntil = now.AddHours(1); Check(Decide() == null, "Temporary DND ignored");
        prefs.DoNotDisturb = false; prefs.QuietHours = true;
        Check(prefs.IsQuiet(now.AddHours(11)) && prefs.IsQuiet(now.AddHours(-5)) && !prefs.IsQuiet(now), "Overnight quiet hours failed");
        prefs.QuietStart = 9 * 60; prefs.QuietEnd = 17 * 60; Check(Decide() == null, "Daytime quiet hours failed");
        prefs.QuietHours = false; prefs.WhileFocused = false; Check(Decide(true) == null && Decide(false) != null, "Focus suppression failed");
        prefs.Features["messages"] = new() { Sound = false }; Check(Decide() is { Sound: false, Popup: true }, "Feature sound mute failed");
        prefs.Contacts[hash] = new() { Enabled = false }; Check(Decide() == null, "Contact mute ignored");
        prefs.Contacts[hash] = new() { Popup = false }; Check(Decide() is { Popup: false, Sound: false }, "Contact and feature rules did not combine");
        prefs.Contacts.Clear(); prefs.Features.Clear(); prefs.Preview = false;
        Check(Decide() is { Title: "QuicNet" } result && !result.Message.Contains("Private"), "Private preview leaked");
        prefs.Volume = 0; Check(Decide() is { Sound: false }, "Zero volume was not silent");
        Check(NotificationAudio.Wave("soft", 0).AsSpan(44).ToArray().All(b => b == 0), "Silent waveform contains audio");
        var signals = new[] { "messages", "files", "screen", "system" }.Select(category => NotificationAudio.Wave("soft", 100, category)).ToArray();
        Check(signals.Select(bytes => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))).Distinct().Count() == 4,
            "Notification categories must have distinct audible signals");
        foreach (string category in new[] { "messages", "files", "screen", "system", "calls" })
        {
            var resource = File.ReadAllBytes(Path.Combine("QuicNet.Shared", "Notifications", "Sounds", category + ".wav"));
            var expected = category == "calls" ? NotificationAudio.Ringtone(100) : NotificationAudio.Wave("soft", 100, category);
            Check(resource.Length == expected.Length && resource.AsSpan(0, 44).SequenceEqual(expected.AsSpan(0, 44)), "Android sound resource header differs: " + category);
            for (int offset = 44; offset < expected.Length; offset += 2)
                Check(Math.Abs(BitConverter.ToInt16(resource, offset) - BitConverter.ToInt16(expected, offset)) <= 1, "Android waveform differs: " + category);
        }
        Check(NotificationAudio.Ringtone(0).AsSpan(44).ToArray().All(b => b == 0), "Zero-volume ringtone contains audio");
        var ring = NotificationAudio.Ringtone(100);
        Check(BitConverter.ToInt32(ring, 40) == ring.Length - 44 && ring.Length > NotificationAudio.Wave("soft", 100).Length * 3, "Ringtone WAV duration/header invalid");
        Check(NotificationAudio.RingtoneDurationMs is > 3000 and < 15000 && NotificationAudio.OutgoingCallToneDurationMs is > 500 and < 5000,
            "The players wait for the duration of these sounds");
        foreach (var sound in signals.Append(ring).Append(NotificationAudio.OutgoingCallTone()).Append(NotificationAudio.Wave("bell", 100)).Append(NotificationAudio.Wave("digital", 100)))
        {
            Check(BitConverter.ToInt32(sound, 24) * 2 == BitConverter.ToInt32(sound, 28) && BitConverter.ToInt32(sound, 40) == sound.Length - 44, "A sound is not plain 16-bit mono audio");
            int loudest = Enumerable.Range(0, (sound.Length - 44) / 2).Max(i => Math.Abs((int)BitConverter.ToInt16(sound, 44 + i * 2)));
            Check(loudest is > 5000 and < 32000, "A sound clips or cannot be heard");
        }
        string directory = Path.Combine(Path.GetTempPath(), "qp-notifications-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var opened = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var tray = new QuicNet.WindowsNotificationIcon(directory, route => opened.TrySetResult(route), () => { });
                Check(tray.IsReady, "Windows notification icon did not initialize");
                const string target = "/chat.html?peer=00000000-0000-0000-0000-000000000001";
                tray.Notify("QuicNet", "Prueba de apertura de notificaciones", target);
                const uint trayCallback = 0x8001;
                const int balloonUserClick = 0x0405;
                Check(PostWindowMessage(tray.WindowHandle, trayCallback, 1, balloonUserClick), "Could not post the tray activation");
                Check(await opened.Task.WaitAsync(TimeSpan.FromSeconds(3)) == target,
                    "A Windows notification click must pass the in-app route to the window opener");
                Check(PostWindowMessage(tray.WindowHandle, RegisterWindowMessage("TaskbarCreated"), 0, 0), "Could not announce a new taskbar");
                opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Check(PostWindowMessage(tray.WindowHandle, trayCallback, 1, balloonUserClick), "Could not post the second tray activation");
                Check(await opened.Task.WaitAsync(TimeSpan.FromSeconds(3)) == target && tray.IsReady,
                    "The tray icon must survive a taskbar restart");
            }
            var store = new AppPreferencesStore(Path.Combine(directory, "ui-settings.json"));
            string original = Path.Combine(directory, "original.exe"), managed = Path.Combine(directory, "QuicNet.exe");
            string record = Path.Combine(directory, "original-path.txt");
            File.WriteAllText(original, "");
            File.WriteAllText(record, original);
            Check(QuicNet.ElevatedStartup.NormalWindowsExecutable(managed, directory) == original,
                "Switching off administrative startup did not restore the original location");
            File.WriteAllText(record, original + "\" --managed-startup");
            Check(QuicNet.ElevatedStartup.NormalWindowsExecutable(managed, directory) == managed,
                "Only a single existing executable path is allowed");
            Check(QuicNet.WindowsAutoUpdate.EscapeDesktopExecutable("/home/user/100% QP").EndsWith("100%% QP"),
                "XDG autostart must escape desktop field codes");
            Check(store.Snapshot().StartWithSystem && store.Snapshot().RunInBackground, "Startup and background defaults must be enabled");
            Check(!store.Snapshot().TorEnabled && !store.Snapshot().TorNostrDiscoveryEnabled, "Tor and its discovery must be off on a fresh installation");
            string legacyPath = Path.Combine(directory, "legacy-settings.json");
            File.WriteAllText(legacyPath, "{}");
            Check(!new AppPreferencesStore(legacyPath).Snapshot().TorEnabled && !new AppPreferencesStore(legacyPath).Snapshot().TorNostrDiscoveryEnabled, "Missing Tor preferences must default to off");
            File.WriteAllText(legacyPath, "{\"TorEnabled\":true,\"TorNostrDiscoveryEnabled\":true}");
            var migratedTor = new AppPreferencesStore(legacyPath).Snapshot();
            Check(migratedTor.TorEnabled && !migratedTor.TorNostrDiscoveryEnabled && !migratedTor.TorDiscoveryRiskAcknowledged,
                "Legacy discovery opt-ins without the privacy warning must migrate to off without disabling Tor itself");
            var torStore = new AppPreferencesStore(Path.Combine(directory, "tor-settings.json"));
            torStore.Update(p => { p.TorEnabled = true; p.TorDiscoveryRiskAcknowledged = true; p.TorNostrDiscoveryEnabled = true; });
            var torReload = new AppPreferencesStore(Path.Combine(directory, "tor-settings.json")).Snapshot();
            Check(torReload.TorEnabled && torReload.TorNostrDiscoveryEnabled && torReload.TorDiscoveryRiskAcknowledged, "An acknowledged Tor discovery opt-in must survive reload");
            torStore.Update(p => p.TorNostrDiscoveryEnabled = false);
            Check(!torStore.Snapshot().TorDiscoveryRiskAcknowledged, "Disabling discovery must require a fresh acknowledgement next time");
            store.Update(p => { p.Notifications.Contacts[hash] = new() { Sound = false }; p.RunInBackground = true; p.StartWithSystem = false; });
            Check(!new AppPreferencesStore(Path.Combine(directory, "ui-settings.json")).Snapshot().StartWithSystem, "Explicit startup opt-out was overwritten by defaults");
            var snapshot = store.Snapshot(); snapshot.Notifications.Contacts[hash].Sound = true;
            Check(store.Snapshot().Notifications.Contacts[hash].Sound == false, "Snapshot mutated stored rules");
            string inheritancePath = Path.Combine(directory, "contact-defaults.json");
            var inheritanceStore = new AppPreferencesStore(inheritancePath);
            inheritanceStore.Update(p => {
                p.Notifications.ContactDefaults = new() { Enabled = false, Sound = false };
                p.Notifications.Contacts[hash] = new() { Enabled = true, Sound = true };
            });
            var restoredRules = new AppPreferencesStore(inheritancePath).Snapshot().Notifications;
            Check(!restoredRules.ContactDefaults.Enabled && restoredRules.Contacts[hash] is { Enabled: true, Sound: true, Popup: null },
                "Persistence lost explicit true or inherited fields");
            var isolatedRules = inheritanceStore.Snapshot().Notifications; isolatedRules.ContactDefaults.Enabled = true;
            Check(!inheritanceStore.Snapshot().Notifications.ContactDefaults.Enabled, "Snapshot mutated stored contact defaults");
            File.WriteAllText(inheritancePath, "{\"Notifications\":{\"Contacts\":{\"" + hash + "\":{\"Enabled\":true,\"Popup\":false,\"Sound\":true}}}}");
            var legacyRules = new AppPreferencesStore(inheritancePath).Snapshot().Notifications;
            Check(legacyRules.ContactDefaults is { Enabled: true, Popup: true, Sound: true } &&
                legacyRules.Contacts[hash] is { Enabled: true, Popup: false, Sound: true }, "Legacy contact preferences changed during migration");
            try { store.Update(p => p.Notifications.Volume = 999); throw new Exception("Invalid settings accepted"); }
            catch (InvalidDataException) { }
            Check(store.Snapshot().Notifications.Volume == 60, "Failed update changed live settings");
            Check(new AppPreferencesStore(Path.Combine(directory, "ui-settings.json")).Snapshot().RunInBackground, "Settings not persisted");
            await TestRingingAsync(store, hash);
            TestVideoNews();
            await TestNoticeFlowAsync(store, hash);
            await TestNoticePicturesAsync(store, hash);
            await TestDesktopCallAsync();
            using var cts = new CancellationTokenSource();
            using var node = new QuicPunch.QuicPunch(appDataPath: directory);
            using var voice = new VoiceCallHandler(node); using var speed = new SpeedTestHandler();
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            var server = new WebUiServer(node, new ChatHandler(), voice, speed, store, cts, port: port);
            var platform = new Platform(); server.AppPlatform = platform; server.Start();
            try
            {
                using var http = new HttpClient { BaseAddress = new(server.Url) };
                http.SignIn(server);
                using var get = await http.GetAsync("api/app/preferences");
                using var body = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
                Check(body.RootElement.GetProperty("settings").GetProperty("runInBackground").GetBoolean(), "GET contract mismatch");
                var config = new QuicNet.WebUi.Modules.AppBehaviorSettings(true, true, new());
                string json = JsonSerializer.Serialize(config, QuicNet.Serialization.SharedJson.WithOptions(new(JsonSerializerDefaults.Web)));
                using var denied = await http.PostAsync("api/app/preferences", new StringContent(json));
                Check(denied.StatusCode == HttpStatusCode.Forbidden && !platform.Startup, "Settings bypassed CSRF");
                http.DefaultRequestHeaders.Add("X-QuicPunch-CSRF", server.CsrfToken);
                foreach (string risk in new[] { "", ",\"acknowledgeTorPrivacyRisk\":false", ",\"acknowledgeTorPrivacyRisk\":\"true\"" })
                {
                    using var deniedDiscovery = await http.PostAsync("api/discovery", new StringContent("{\"enabled\":true,\"type\":\"tor\"" + risk + "}", Encoding.UTF8, "application/json"));
                    Check(deniedDiscovery.StatusCode == HttpStatusCode.Conflict && !node.Discovery.TorNostrDiscoveryEnabled &&
                        !store.Snapshot().TorNostrDiscoveryEnabled, "The Tor discovery API bypassed explicit privacy acknowledgement");
                }
                using (var enableDiscovery = await http.PostAsync("api/discovery", new StringContent("{\"enabled\":true,\"type\":\"tor\",\"acknowledgeTorPrivacyRisk\":true}", Encoding.UTF8, "application/json")))
                    Check(enableDiscovery.IsSuccessStatusCode && node.Discovery.TorNostrDiscoveryEnabled && store.Snapshot().TorDiscoveryRiskAcknowledged,
                        "Acknowledged discovery did not persist consent and the requested state");
                var discoveryReload = new AppPreferencesStore(Path.Combine(directory, "ui-settings.json")).Snapshot();
                Check(discoveryReload.TorNostrDiscoveryEnabled && discoveryReload.TorDiscoveryRiskAcknowledged, "Discovery consent was lost on reload");
                using (var disableDiscovery = await http.PostAsync("api/discovery", new StringContent("{\"enabled\":false,\"type\":\"tor\"}", Encoding.UTF8, "application/json")))
                    Check(disableDiscovery.IsSuccessStatusCode && !node.Discovery.TorNostrDiscoveryEnabled && !store.Snapshot().TorDiscoveryRiskAcknowledged,
                        "Disabling discovery must be immediate and clear acknowledgement");
                using (var unauthenticated = new HttpClient { BaseAddress = new(server.Url) }.SignIn(server))
                using (var deniedPresence = await unauthenticated.PostAsync("api/profile/presence", new StringContent("{\"doNotDisturb\":true,\"idleAfterMinutes\":2}", Encoding.UTF8, "application/json")))
                    Check(deniedPresence.StatusCode == HttpStatusCode.Forbidden, "Presence write bypassed CSRF");
                platform.Idle = TimeSpan.FromMinutes(3);
                using (var presenceEdit = await http.PostAsync("api/profile/presence", new StringContent("{\"doNotDisturb\":true,\"idleAfterMinutes\":2}", Encoding.UTF8, "application/json")))
                {
                    presenceEdit.EnsureSuccessStatusCode();
                    using var state = JsonDocument.Parse(await presenceEdit.Content.ReadAsStringAsync());
                    Check(state.RootElement.GetProperty("isAfk").GetBoolean() && !state.RootElement.GetProperty("acceptsNotifications").GetBoolean() &&
                        state.RootElement.GetProperty("activitySource").GetString() == "system", "System idle and DND missing from presence response");
                }
                var persistedPresence = new AppPreferencesStore(Path.Combine(directory, "ui-settings.json")).Snapshot();
                Check(persistedPresence.PresenceIdleMinutes == 2 && persistedPresence.Notifications.DoNotDisturb, "Presence settings did not survive reload");
                platform.Idle = TimeSpan.Zero;
                using (var currentPresence = JsonDocument.Parse(await http.GetStringAsync("api/profile/presence")))
                    Check(!currentPresence.RootElement.GetProperty("isAfk").GetBoolean() && !currentPresence.RootElement.GetProperty("acceptsNotifications").GetBoolean(), "Activity must restore AFK without changing DND");
                using (var invalidPresence = await http.PostAsync("api/profile/presence", new StringContent("{\"doNotDisturb\":false,\"idleAfterMinutes\":0}", Encoding.UTF8, "application/json")))
                    Check(!invalidPresence.IsSuccessStatusCode && store.Snapshot().Notifications.DoNotDisturb, "Invalid presence update mutated settings");
                using (var restoredPresence = await http.PostAsync("api/profile/presence", new StringContent("{\"doNotDisturb\":false,\"idleAfterMinutes\":5}", Encoding.UTF8, "application/json")))
                    restoredPresence.EnsureSuccessStatusCode();
                platform.Idle = null;
                using var saved = await http.PostAsync("api/app/preferences", new StringContent(json, Encoding.UTF8, "application/json"));
                Check(saved.IsSuccessStatusCode && platform.Startup && store.Snapshot().StartWithSystem, "Startup integration did not persist");
                Check(!store.Snapshot().ElevatedStartup, "Privilege must be opt-in");
                var elevatedJson = JsonSerializer.Serialize(config with { ElevatedStartup = true },
                    QuicNet.Serialization.SharedJson.WithOptions(new(JsonSerializerDefaults.Web)));
                using (var unsupported = await http.PostAsync("api/app/preferences", new StringContent(elevatedJson, Encoding.UTF8, "application/json")))
                    Check(unsupported.StatusCode == HttpStatusCode.BadRequest && !platform.Elevated, "Unsupported elevation accepted");
                platform.ElevatedStartupHelp = "Test";
                platform.Reject = true;
                using (var cancelled = await http.PostAsync("api/app/preferences", new StringContent(elevatedJson, Encoding.UTF8, "application/json")))
                    Check(!cancelled.IsSuccessStatusCode && !store.Snapshot().ElevatedStartup, "Cancelled elevation was persisted");
                platform.Reject = false;
                using (var elevate = await http.PostAsync("api/app/preferences", new StringContent(elevatedJson, Encoding.UTF8, "application/json")))
                    Check(elevate.IsSuccessStatusCode && platform.Elevated &&
                        new AppPreferencesStore(Path.Combine(directory, "ui-settings.json")).Snapshot().ElevatedStartup,
                        "Changing just the startup mode did not persist");
                using (var legacy = await http.PostAsync("api/app/preferences", new StringContent(json, Encoding.UTF8, "application/json")))
                    Check(legacy.IsSuccessStatusCode && platform.Elevated, "Legacy save reset startup mode");
                using (var off = await http.PostAsync("api/app/preferences", new StringContent(
                    elevatedJson.Replace("\"startWithSystem\":true", "\"startWithSystem\":false"), Encoding.UTF8, "application/json")))
                    Check(off.IsSuccessStatusCode && !platform.Elevated && !platform.Startup && !store.Snapshot().ElevatedStartup,
                        "Disabling startup left privileged login enabled");
                using (var normal = await http.PostAsync("api/app/preferences", new StringContent(json, Encoding.UTF8, "application/json")))
                    Check(normal.IsSuccessStatusCode && platform.Startup && !platform.Elevated, "Unexpected elevation on re-enable");
                var contactConfig = new QuicNet.WebUi.Modules.AppBehaviorSettings(true, true, new()
                {
                    ContactDefaults = new() { Enabled = false, Sound = false },
                    Contacts = new() { [hash] = new() { Enabled = true, Sound = true } }
                });
                string contactJson = JsonSerializer.Serialize(contactConfig, QuicNet.Serialization.SharedJson.WithOptions(new(JsonSerializerDefaults.Web)));
                using (var contactSave = await http.PostAsync("api/app/preferences", new StringContent(contactJson, Encoding.UTF8, "application/json")))
                    Check(contactSave.IsSuccessStatusCode, "API rejected inherited contact preferences");
                using (var contactGet = JsonDocument.Parse(await http.GetStringAsync("api/app/preferences")))
                {
                    var actual = contactGet.RootElement.GetProperty("settings").GetProperty("notifications");
                    Check(!actual.GetProperty("contactDefaults").GetProperty("enabled").GetBoolean() &&
                        actual.GetProperty("contacts").GetProperty(hash).GetProperty("sound").GetBoolean(), "API lost contact defaults or explicit allow");
                    Check(store.Snapshot().Notifications.Contacts[hash].Popup == null, "API materialized an inherited field");
                }
                using (var restoreConfig = await http.PostAsync("api/app/preferences", new StringContent(json, Encoding.UTF8, "application/json")))
                    restoreConfig.EnsureSuccessStatusCode();
                platform.Reject = true;
                json = json.Replace("\"startWithSystem\":true", "\"startWithSystem\":false");
                using var rejected = await http.PostAsync("api/app/preferences", new StringContent(json));
                Check(!rejected.IsSuccessStatusCode && store.Snapshot().StartWithSystem, "Rejected host action changed preference");
                using var test = await http.PostAsync("api/notifications/test", null);
                Check(test.IsSuccessStatusCode && (await platform.Received.Task.WaitAsync(TimeSpan.FromSeconds(3))).Category == "system", "Native delivery did not run");
                using (var testResult = JsonDocument.Parse(await test.Content.ReadAsStringAsync()))
                    Check(testResult.RootElement.GetProperty("sent").GetBoolean(), "Successful notification test did not report its result.");
                platform.FailDelivery = true;
                using (var failed = await http.PostAsync("api/notifications/test", null))
                using (var failedDelivery = JsonDocument.Parse(await failed.Content.ReadAsStringAsync()))
                    Check(!failedDelivery.RootElement.GetProperty("sent").GetBoolean() &&
                        failedDelivery.RootElement.GetProperty("reason").GetString() == "delivery_failed", "Native delivery failure was hidden.");
                platform.FailDelivery = false;
                platform.NotificationStatus = new(false, false, true, true, "Android tiene bloqueadas estas notificaciones.");
                using (var state = JsonDocument.Parse(await http.GetStringAsync("api/notifications/status")))
                    Check(!state.RootElement.GetProperty("enabled").GetBoolean() && state.RootElement.GetProperty("canOpenSettings").GetBoolean(), "Notification status must use the browser's camelCase contract");
                using (var noToken = new HttpClient { BaseAddress = new(server.Url) }.SignIn(server))
                using (var deniedSettings = await noToken.PostAsync("api/notifications/system-settings", null))
                    Check(deniedSettings.StatusCode == HttpStatusCode.Forbidden && platform.SettingsOpened == 0, "System settings opened without CSRF");
                using (var openSettings = await http.PostAsync("api/notifications/system-settings", null))
                    Check(openSettings.StatusCode == HttpStatusCode.NoContent && platform.SettingsOpened == 1, "Native notification settings action failed");
                using (var blocked = await http.PostAsync("api/notifications/test", null))
                using (var blockedResult = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync()))
                    Check(!blockedResult.RootElement.GetProperty("sent").GetBoolean() && blockedResult.RootElement.GetProperty("reason").GetString() == "system_blocked", "System-denied notifications reported delivery");
                platform.NotificationStatus = null;
                store.Update(p => p.Notifications.DoNotDisturb = true);
                platform.Received = new(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var suppressed = await http.PostAsync("api/notifications/test", null))
                using (var suppressedResult = JsonDocument.Parse(await suppressed.Content.ReadAsStringAsync()))
                    Check(!suppressedResult.RootElement.GetProperty("sent").GetBoolean() && suppressedResult.RootElement.GetProperty("reason").GetString() == "do_not_disturb" &&
                        suppressedResult.RootElement.GetProperty("message").GetString()!.Contains("No molestar"), "DND test silently reported success instead of explaining suppression.");
                using (var preview = await http.GetAsync("api/notifications/ringtone?volume=37"))
                {
                    Check(preview.IsSuccessStatusCode && preview.Content.Headers.ContentType?.MediaType == "audio/wav", "Ringtone preview did not return playable audio.");
                    Check((await preview.Content.ReadAsByteArrayAsync()).SequenceEqual(NotificationAudio.Ringtone(37)), "Preview differs from the real incoming-call ringtone or ignores volume.");
                }
                Check(store.Snapshot().Notifications.DoNotDisturb && !platform.Received.Task.IsCompleted && platform.ActiveRings == 0,
                    "Explicit ringtone preview changed DND, emitted a notification or started a real ringing call.");
                using (var invalid = await http.GetAsync("api/notifications/ringtone?volume=101"))
                    Check(invalid.StatusCode == HttpStatusCode.BadRequest, "Invalid preview volume was accepted.");
                store.Update(p => p.Notifications.DoNotDisturb = false);
                platform.Received = new(TaskCreationOptions.RunContinuationsAsynchronously);
                using var caller = new QuicPunch.PeerInfo().SetCertificateHash(Convert.FromHexString(hash));
                typeof(QuicPunch.QuicPunch).GetProperty(nameof(node.PeerStore))!.SetValue(node,
                    new QuicPunch.Helpers.PeerStore(Path.Combine(directory, "peers.db"), watch: false));
                node.TrustPeer(caller.CertHash); node.RegisterProtocol(new AutomaticCall());
                Check(await node.AuthorizeIncomingSessionAsync(caller, voice.ProtocolId, QuicPunch.QuicPunch.TransportType.Wan, cts.Token), "Automatic fixture was not accepted");
                Check((await platform.Received.Task.WaitAsync(TimeSpan.FromSeconds(3))).Category == "calls", "Automatic calls bypassed notifications");
                node.PeerStore!.AddOrUpdate([IPAddress.Loopback], [1], caller.CertHash, save: true);
                node.TrustPeer(caller.CertHash); // A new contact is saved untrusted.
                node.PeerStore.GrantAdministrator(caller.CertHash);
                platform.Received = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Check(await node.AuthorizeIncomingSessionAsync(caller, voice.ProtocolId, QuicPunch.QuicPunch.TransportType.Wan, cts.Token), "Administrator call was not accepted");
                // Delivery is ordered, so the marker arrives first only when the call published nothing.
                server.Notifications!.Publish("system", "Marker", "Marker");
                Check((await platform.Received.Task.WaitAsync(TimeSpan.FromSeconds(3))).Category == "system", "An administrator call raised a notification");
                node.PeerStore.RevokeAdministrator(caller.CertHash);
                node.RegisterProtocol(voice); node.AvailablePeers[caller.Id] = caller;
                var manualRequest = new QuicPunch.Helpers.HandshakeRequest(Guid.NewGuid(), voice.ProtocolId,
                    new IPEndPoint(IPAddress.Loopback, 1), caller.Id, caller.CertHash);
                var pendingCall = node.Manager.WaitForDecisionAsync(manualRequest, TimeSpan.FromSeconds(5), true, cts.Token);
                await UntilAsync(() => Volatile.Read(ref platform.RingCount) > 0, "Manual call did not start native ringing");
                using var decline = await http.PostAsync("api/respond-petition", new StringContent(JsonSerializer.Serialize(new { requestId = manualRequest.Id, accept = false }), Encoding.UTF8, "application/json"));
                Check(decline.IsSuccessStatusCode && !(await pendingCall).Accepted, "Manual call rejection failed");
                await UntilAsync(() => Volatile.Read(ref platform.ActiveRings) == 0, "Rejected call kept ringing");
                int shown = 0;
                using var untrusted = new QuicPunch.PeerInfo { SessionNonce = new byte[32] };
                untrusted.SetDevice(node.CertManager.ExportPublicDevice(), node.CurrentPeer.CertHash, 1);
                untrusted.InitSession();
                node.AvailablePeers[untrusted.Id] = untrusted;
                node.RaisePeerAvailable(untrusted);
                string reviewJson = JsonSerializer.Serialize(new { peerId = untrusted.Id, certHash = untrusted.CertHash, trust = false });
                for (int i = 0; i < 2; i++)
                {
                    using var review = await http.PostAsync("api/peer/trust", new StringContent(reviewJson, Encoding.UTF8, "application/json"));
                    Check(review.IsSuccessStatusCode, "Declining trust failed");
                }
                string reviewedHash = Convert.ToBase64String(untrusted.CertHash);
                Check(!node.IsTrustedPeer(untrusted) && node.AvailablePeers.ContainsKey(untrusted.Id), "Review granted trust or removed the peer");
                using var typingDenied = await http.PostAsync("api/chat/typing", new StringContent(JsonSerializer.Serialize(new { peerId = untrusted.Id, isTyping = true }), Encoding.UTF8, "application/json"));
                Check(typingDenied.StatusCode == HttpStatusCode.Conflict, "Typing was accepted without a trusted chat session");
                Check(store.Snapshot().ReviewedUntrustedPeers.SequenceEqual([reviewedHash]), "Repeated review duplicated acknowledgement");
                Check(new AppPreferencesStore(Path.Combine(directory, "ui-settings.json")).Snapshot().ReviewedUntrustedPeers.Contains(reviewedHash), "Review acknowledgement was not persisted");
                var reviewSnapshot = store.Snapshot(); reviewSnapshot.ReviewedUntrustedPeers[0] = "changed";
                Check(store.Snapshot().ReviewedUntrustedPeers[0] == reviewedHash, "Snapshot mutated review acknowledgement");
                using var reviewedStatus = JsonDocument.Parse(await http.GetStringAsync("api/status"));
                Check(reviewedStatus.RootElement.GetProperty("preferences").GetProperty("ReviewedUntrustedPeers")[0].GetString() == reviewedHash, "Review state missing from status");
                node.AvailablePeers.TryRemove(untrusted.Id, out _);
                using var offline = JsonDocument.Parse(await http.GetStringAsync("api/status"));
                Check(offline.RootElement.GetProperty("verifiedContacts").EnumerateArray().Any(p => p.GetProperty("certHash").GetString() == reviewedHash),
                    "Verified identity lost on disconnect");
                async Task<bool> DecideAsync(object body)
                {
                    using var response = await http.PostAsync("api/peer/trust", new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
                    return response.IsSuccessStatusCode;
                }
                Check(!await DecideAsync(new { peerId = untrusted.Id, certHash = reviewedHash }) &&
                    !await DecideAsync(new { peerId = untrusted.Id, certHash = caller.CertHash, trust = true }), "Missing decision or wrong identity accepted");
                Check(await DecideAsync(new { peerId = untrusted.Id, certHash = reviewedHash, trust = true }) && node.IsTrustedPeer(untrusted),
                    "Cannot explicitly trust verified offline identity");
                Check(await DecideAsync(new { peerId = untrusted.Id, certHash = reviewedHash, trust = false }) && !node.IsTrustedPeer(untrusted),
                    "Cannot decline offline identity");
                using var notifications = new AppNotificationService(store, _ => shown++);
                notifications.Publish("messages", "Alice", "Hi", certHash: hash, id: "repeat");
                notifications.Publish("messages", "Alice", "Hi", certHash: hash, id: "repeat");
                Check(shown == 1, "Duplicate message alert");
                store.Update(p => p.Notifications.DoNotDisturb = true);
                notifications.Publish("calls", "Alice", "Call"); Check(shown == 1, "DND allowed an in-app alert");
            }
            finally { server.Stop(); cts.Cancel(); }
        }
        finally { try { Directory.Delete(directory, true); } catch { } }
        Console.WriteLine("PASS notification policy, privacy, persisted rules, CSRF, startup rollback and native dispatch");
    }

    private static void TestContactReviewPresence()
    {
        using var originalTransport = new CancellationTokenSource();
        using var restartedTransport = new CancellationTokenSource();
        var nonce = new byte[] { 1 };
        var restartedNonce = new byte[] { 2 };
        QuicPunch.PeerInfo.AvailabilityConfirmation Proof(int seconds, byte[]? sessionNonce = null) =>
            new(seconds * Stopwatch.Frequency, QuicPunch.QuicPunch.TransportType.Wan, sessionNonce ?? nonce);

        var brief = new ContactReviewNotifier.PresenceWindow();
        Check(!brief.Confirm(Proof(0), originalTransport.Token), "Initial Hello was enough to notify");
        Check(!brief.Confirm(Proof(20), originalTransport.Token), "A brief connection was enough to notify");
        Check(!brief.Confirm(Proof(20), originalTransport.Token), "A cached confirmation advanced presence");
        Check(!brief.Confirm(Proof(66), originalTransport.Token), "Silence longer than one missed probe did not reset presence");
        Check(!brief.Confirm(Proof(119), originalTransport.Token), "Separate visits were counted as continuous presence");

        var sustained = new ContactReviewNotifier.PresenceWindow();
        Check(!sustained.Confirm(Proof(0), originalTransport.Token), "Presence began qualified");
        for (int seconds = 20; seconds <= 280; seconds += 20)
            Check(!sustained.Confirm(Proof(seconds), originalTransport.Token), "A peer qualified before five minutes");
        Check(!sustained.Confirm(Proof(299), originalTransport.Token), "A peer qualified one second early");
        var qualifyingProof = Proof(300);
        Check(sustained.Confirm(qualifyingProof, originalTransport.Token), "At five minutes, a fresh reply did not qualify");
        Check(sustained.IsQualified(qualifyingProof, originalTransport.Token), "A qualified session should remain eligible between probes");
        Check(sustained.Presence == TimeSpan.FromMinutes(5) && sustained.Presence < ContactReviewNotifier.NoticePresence,
            "Being listed for review was enough to interrupt with a notice");
        Check(!sustained.Confirm(qualifyingProof, originalTransport.Token), "A cached confirmation advanced presence");
        Check(!sustained.Confirm(Proof(299), originalTransport.Token), "An out-of-order proof qualified");
        Check(!sustained.IsQualified(qualifyingProof, restartedTransport.Token), "A local restart inherited the old session");
        Check(!sustained.Confirm(Proof(346), originalTransport.Token), "An expired session kept its eligibility");

        var lasting = new ContactReviewNotifier.PresenceWindow();
        for (int seconds = 0; seconds <= 880; seconds += 20) lasting.Confirm(Proof(seconds), originalTransport.Token);
        Check(lasting.Presence < ContactReviewNotifier.NoticePresence, "A notice did not wait for fifteen minutes");
        lasting.Confirm(Proof(900), originalTransport.Token);
        Check(lasting.Presence >= ContactReviewNotifier.NoticePresence, "Fifteen minutes were not enough for a notice");
        lasting.Confirm(Proof(960), originalTransport.Token);
        Check(lasting.Presence == TimeSpan.Zero, "A reconnection kept the time of the previous visit");

        var reconnecting = new ContactReviewNotifier.PresenceWindow();
        Check(!reconnecting.Confirm(Proof(40), originalTransport.Token), "Reconnect fixture began qualified");
        Check(!reconnecting.Confirm(Proof(65, restartedNonce), originalTransport.Token), "Remote restart did not reset presence");
        Check(!reconnecting.Confirm(Proof(95, restartedNonce), originalTransport.Token), "Remote restart inherited previous presence");
        Check(!reconnecting.Confirm(Proof(126, restartedNonce), restartedTransport.Token), "Local transport restart did not reset presence");
        for (int seconds = 146; seconds <= 406; seconds += 20)
            Check(!reconnecting.Confirm(Proof(seconds, restartedNonce), restartedTransport.Token), "Local restart inherited previous presence");
        Check(reconnecting.Confirm(Proof(426, restartedNonce), restartedTransport.Token), "Reconnected peer never qualified again");
        Console.WriteLine("PASS contact review presence: minimum duration, fresh proof, missed probe, and reconnection");
    }

    private static void TestContactReviewNoticeOnce()
    {
        string directory = Path.Combine(Path.GetTempPath(), "quicnet-review-notice-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "ui-settings.json");
        byte[] certHash = Enumerable.Repeat((byte)7, 32).ToArray();
        using var peer = new QuicPunch.PeerInfo { Name = "Laura" };
        try
        {
            int shown = 0;
            void Start(Action<AppPreferencesStore> change)
            {
                // A new store and service, as after restarting the application.
                var store = new AppPreferencesStore(path);
                change(store);
                using var notifications = new AppNotificationService(store, _ => shown++);
                ContactReviewNotifier.Announce(store, notifications, peer, certHash);
            }

            Start(store => store.Update(p => p.Notifications.DoNotDisturb = true));
            Check(shown == 0, "Do not disturb showed the review notice");
            Start(store => store.Update(p => p.Notifications.DoNotDisturb = false));
            Check(shown == 1, "A silenced review notice was lost");
            Start(_ => { });
            Start(_ => { });
            Check(shown == 1, "The review notice came back after a restart");
            Check(new AppPreferencesStore(path).Snapshot().ReviewedUntrustedPeers.Length == 0,
                "Showing the notice marked the contact as reviewed");
        }
        finally { try { Directory.Delete(directory, true); } catch { } }
        Console.WriteLine("PASS contact review notice: once per identity, also after restarting");
    }

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try { while (!condition()) await Task.Delay(10, deadline.Token); }
        catch (OperationCanceledException) { throw new Exception(message); }
    }

    private static async Task TestRingingAsync(AppPreferencesStore store, string hash)
    {
        store.Update(p => p.Notifications = new());
        var platform = new Platform();
        using var notifications = new AppNotificationService(store, _ => { }) { Platform = platform };
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstId = Guid.NewGuid();
        notifications.RingIncomingCall(firstId, "Alice", hash, first.Task);
        await UntilAsync(() => Volatile.Read(ref platform.RingCount) >= 2, "Call did not ring repeatedly");
        platform.HoldRing = true;
        var secondId = Guid.NewGuid();
        notifications.RingIncomingCall(secondId, "Bob", new string('B', 64), second.Task);
        await UntilAsync(() => Volatile.Read(ref platform.ActiveRings) == 1, "Second pending call did not preserve ringing");
        store.Update(p => p.Notifications.DoNotDisturb = true);
        await UntilAsync(() => Volatile.Read(ref platform.ActiveRings) == 0, "DND did not cancel playing ringtone");
        int count = platform.RingCount; await Task.Delay(550);
        Check(platform.RingCount == count, "Muted ringtone restarted");
        store.Update(p => { p.Notifications.DoNotDisturb = false; p.Notifications.Volume = 24; p.Notifications.Contacts[hash] = new() { Sound = false }; });
        await UntilAsync(() => Volatile.Read(ref platform.ActiveRings) == 1, "Other unmuted contact did not ring");
        Check(platform.RingVolume == 24 && platform.MaxRings == 1, "Ringtone ignored volume or overlapped calls");
        second.SetResult();
        await UntilAsync(() => Volatile.Read(ref platform.ActiveRings) == 0, "Muted remaining contact rang after other call ended");
        store.Update(p => p.Notifications.Contacts.Clear());
        await UntilAsync(() => Volatile.Read(ref platform.ActiveRings) == 1, "Unmuting pending call did not resume ringing");
        notifications.Presence("ringer-test", true);
        await UntilAsync(() => Volatile.Read(ref platform.ActiveRings) == 1, "Opening QuicNet silenced the call");
        await Task.Delay(100);
        count = platform.RingCount;
        for (int beat = 0; beat < 5; beat++) { notifications.Presence("ringer-test", true); await Task.Delay(30); }
        Check(platform.RingCount == count && platform.ActiveRings == 1, "The presence of the page started the melody again");
        store.Update(p => p.Notifications.WhileFocused = false);
        await UntilAsync(() => Volatile.Read(ref platform.ActiveRings) == 0, "Focus suppression did not stop ringtone");
        notifications.Presence("ringer-test", false);
        await UntilAsync(() => Volatile.Read(ref platform.ActiveRings) == 1, "Background call did not ring");
        first.SetCanceled();
        await UntilAsync(() => Volatile.Read(ref platform.ActiveRings) == 0, "Cancelled/expired request kept ringing");
        count = platform.RingCount; await Task.Delay(150);
        Check(platform.RingCount == count, "Completed call restarted ringing");
        Check(platform.Dismissed.Contains(firstId.ToString("N")) && platform.Dismissed.Contains(secondId.ToString("N")),
            "Resolved calls left stale system notifications");
        using var attempt = new CancellationTokenSource();
        platform.HoldOutgoingTone = true;
        Task<bool> outgoing = notifications.PlayOutgoingToneAsync(preview: false, attempt.Token);
        await UntilAsync(() => Volatile.Read(ref platform.ActiveOutgoingTones) == 1, "The outgoing call tone never started");
        Check(!await notifications.PlayOutgoingToneAsync(preview: false, CancellationToken.None) && platform.OutgoingTones == 1,
            "Two call attempts played the local tone at the same time");
        attempt.Cancel();
        Check(!await outgoing && platform.ActiveOutgoingTones == 0, "The outgoing tone kept playing after cancellation");
        notifications.SetOutgoingTone(false);
        Check(!store.Snapshot().OutgoingCallTone && !await notifications.PlayOutgoingToneAsync(preview: false, CancellationToken.None),
            "Disabling the outgoing tone did not persist or suppress playback");
        platform.HoldOutgoingTone = false;
        Check(await notifications.PlayOutgoingToneAsync(preview: true, CancellationToken.None) && platform.OutgoingTones == 2,
            "Previewing the outgoing tone while disabled must play one sample");
        notifications.SetOutgoingTone(true);
        store.Update(p => p.Notifications = new());
        Console.WriteLine("PASS recurring native ringtone: cadence, single playback, live DND/contact/focus/volume rules and cancellation");
    }
}
