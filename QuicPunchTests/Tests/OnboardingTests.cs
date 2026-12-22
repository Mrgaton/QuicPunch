using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using QuicNet.Notifications;

namespace QuicPunchTests.Tests;

internal static class OnboardingTests
{
    private sealed class Platform : IAppPlatform
    {
        public bool StartupSupported => true;
        public string Description => "Onboarding test";
        public bool Startup { get; private set; }
        public bool RejectStartup { get; set; }
        public void SetStartWithSystem(bool enabled)
        {
            if (RejectStartup) throw new IOException("Startup registration failed");
            Startup = enabled;
        }
        public Task NotifyAsync(AppNotice notice, bool desktop, CancellationToken ct) => Task.CompletedTask;
        public Task PlayRingtoneAsync(int volume, CancellationToken ct) => Task.CompletedTask;
    }

    internal static async Task RunAsync()
    {
        string directory = Directory.CreateTempSubdirectory("quicnet-onboarding-").FullName;
        try
        {
            string fresh = Path.Combine(directory, "fresh");
            await VerifyFirstRunAsync(fresh);
            await VerifyReopenAsync(fresh);

            string legacy = Path.Combine(directory, "legacy");
            Directory.CreateDirectory(legacy);
            string legacySettings = Path.Combine(legacy, "ui-settings.json");
            const string legacyJson = """{"DisplayName":"Perfil anterior","WanEnabled":false,"TorEnabled":true,"StartWithSystem":false,"RunInBackground":true}""";
            await File.WriteAllTextAsync(legacySettings, legacyJson);
            var previous = AppPreferencesStore.OpenForApp(legacy).Snapshot();
            Check(previous.OnboardingCompleted && previous.TorEnabled && !previous.WanEnabled &&
                !previous.StartWithSystem && previous.RunInBackground && previous.SendErrorReports == null && previous.WanDiscoveryChoice == null && !previous.WanNostrDiscoveryEnabled && previous.DisplayName == "Perfil anterior",
                "Existing profile and preferences changed");
            Check(await File.ReadAllTextAsync(legacySettings) == legacyJson, "Legacy file rewritten on open");

            string identityOnly = Path.Combine(directory, "identity-only");
            await using var node = new QuicPunch.QuicPunch(CancellationToken.None, true, appDataPath: identityOnly);
            Check(AppPreferencesStore.OpenForApp(identityOnly).Snapshot().OnboardingCompleted,
                "An existing identity without a settings file was treated as a fresh install");
            await VerifyPrivacyMigrationAsync(legacySettings);
            await VerifySeparateProfileAsync(Path.Combine(directory, "installed"));
            Console.WriteLine("PASS first run, privacy choices, persistence, transport selection and legacy migration");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task VerifySeparateProfileAsync(string root)
    {
        Check(AppProfile.Resolve(root).PreviousDirectory == null, "A fresh install reported previous data");
        // The same files the first bridge left in the original directory, v2 identity included.
        await using (var bridged = new QuicPunch.QuicPunch(CancellationToken.None, true, appDataPath: root)) { }
        Check(File.Exists(Path.Combine(root, "identity-v2.approved")), "The bridge fixture has no v2 identity");
        string oldUpdates = Directory.CreateDirectory(Path.Combine(root, "updates")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root, "chat-history.db"), "conversations");
        await File.WriteAllTextAsync(Path.Combine(root, "ui-settings.json"),
            """{"OnboardingCompleted":true,"DisplayName":"Ada","WanEnabled":true,"TorEnabled":true,"RunInBackground":true,"PresenceIdleMinutes":17,"ReviewedUntrustedPeers":["AB"]}""");
        Directory.CreateDirectory(Path.Combine(root, "avatars"));
        await File.WriteAllTextAsync(Path.Combine(root, "avatars", "local.avif"), "photo");
        await File.WriteAllTextAsync(Path.Combine(root, "avatars", "0123456789abcdef0123456789abcdef.avif"), "contact");
        await File.WriteAllTextAsync(Path.Combine(oldUpdates, "automatic.txt"), "true");
        await File.WriteAllTextAsync(Path.Combine(oldUpdates, "channel.txt"), "beta");

        var profile = AppProfile.Resolve(root);
        Check(profile.PreviousDirectory == root && profile.Directory == Path.Combine(root, "profile-v2"),
            "A bridged installation kept using the original directory");
        string[] Snapshot() => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(file => !file.StartsWith(profile.Directory, StringComparison.Ordinal) &&
                file != Path.Combine(oldUpdates, "automatic.txt")).Order(StringComparer.Ordinal)
            .Select(file => file + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))).ToArray();
        string[] before = Snapshot();

        profile.SeparateUpdates();
        Check(await File.ReadAllTextAsync(Path.Combine(oldUpdates, "automatic.txt")) == "false",
            "The previous version would still replace itself");
        profile.ImportUser();
        var settings = AppPreferencesStore.OpenForApp(profile.Directory);
        var imported = settings.Snapshot();
        Check(!imported.OnboardingCompleted && !imported.PreviousProfileReviewed, "The new profile skipped the notice");
        Check(imported.DisplayName == "Ada" && imported.WanEnabled && imported.TorEnabled && imported.PresenceIdleMinutes == 17 &&
            imported.ReviewedUntrustedPeers.Length == 0, "User settings were not imported correctly");
        Check(Directory.GetFiles(profile.Directory, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal)
            .SequenceEqual(["automatic.txt", "channel.txt", "local.avif", "ui-settings.json"]), "More than the user and settings was imported");
        settings.Update(p => { p.PreviousProfileReviewed = true; p.DisplayName = "Grace"; });
        profile.ImportUser();
        Check(AppPreferencesStore.OpenForApp(profile.Directory).Snapshot().DisplayName == "Grace", "A later start overwrote the new profile");
        await using (var node = new QuicPunch.QuicPunch(CancellationToken.None, true, appDataPath: profile.Directory)) { }
        using (var updater = new QuicNet.Updates.AutoUpdateService(profile.Directory, "win-x64", (_, _, _) => Task.FromResult(false)))
        {
            Check(updater.Status.Automatic && updater.Status.Channel == "beta", "Update choices were not carried over");
            updater.SetAutomatic(false);
        }
        await File.WriteAllTextAsync(Path.Combine(oldUpdates, "automatic.txt"), "true");
        profile.SeparateUpdates();
        Check(await File.ReadAllTextAsync(Path.Combine(profile.Directory, "updates", "automatic.txt")) == "false" &&
            await File.ReadAllTextAsync(Path.Combine(oldUpdates, "automatic.txt")) == "true",
            "A later start overwrote an update choice");
        Check(Snapshot().SequenceEqual(before), "The new version modified the previous profile");
        Console.WriteLine("PASS separate profile leaves previous data untouched and stops only its automatic updates");
    }

    private static async Task VerifyPrivacyMigrationAsync(string path)
    {
        const string destination = "https://example.invalid/logs/post";
        await File.WriteAllTextAsync(path, """{"SendErrorReports":true,"WanNostrDiscoveryEnabled":true}""");
        var legacy = new AppPreferencesStore(path).Snapshot();
        Check(legacy.SendErrorReports == null && legacy.WanDiscoveryChoice == null && !legacy.WanNostrDiscoveryEnabled,
            "Legacy defaults must become pending");
        await File.WriteAllTextAsync(path, """{"SendErrorReports":false,"NostrDiscoveryEnabled":false}""");
        var store = new AppPreferencesStore(path);
        var declined = store.Snapshot();
        Check(declined.SendErrorReports == false && declined.WanDiscoveryChoice == false,
            "Migration lost a legacy rejection");
        store.Update(p => p.ChooseErrorReporting(true, destination));
        var accepted = new AppPreferencesStore(path).Snapshot();
        Check(accepted.ErrorReportingChoice(destination) == true &&
            accepted.ErrorReportingChoice("https://another.invalid/logs/post") == null && accepted.PrivacyNoticeVersionSeen == 0,
            "The saved opt-in must cover only the disclosed destination and never mark the notice seen");
    }

    private static async Task VerifyFirstRunAsync(string directory)
    {
        var initial = AppPreferencesStore.OpenForApp(directory);
        var defaults = initial.Snapshot();
        Check(!defaults.OnboardingCompleted && !defaults.WanEnabled, "Fresh install enabled WAN");
        Check(defaults.SendErrorReports == null && !defaults.WanNostrDiscoveryEnabled, "Optional features started before a decision");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var node = new QuicPunch.QuicPunch(lifetime.Token, true, appDataPath: directory)
        {
            WanEnabled = false,
            EnableUpnp = false,
            DefaultTorRuntimeOptions = new QuicPunch.TorRuntimeOptions { ExecutablePath = Path.Combine(directory, "unavailable-tor") }
        };
        var settings = AppPreferencesStore.OpenForApp(directory);
        Check(!settings.Snapshot().OnboardingCompleted, "Reopening with generated identities skipped the unfinished onboarding");
        string? torName = node.TorCurrentPeer.Name;
        var platform = new Platform();
        int starts = 0;
        using var voice = new VoiceCallHandler(node);
        using var speed = new SpeedTestHandler();
        var server = new WebUiServer(node, new ChatHandler(), null, voice, speed, settings, lifetime,
            port: AvailablePort(), startAfterOnboarding: async selected =>
            {
                starts++;
                var saved = AppPreferencesStore.OpenForApp(directory).Snapshot();
                Check(saved.OnboardingCompleted && saved.TorEnabled && !saved.WanEnabled && saved.DisplayName == "Ada" && saved.SendErrorReports == null,
                    "The mode and profile must be durable and reporting pending when the node starts");
                if (starts == 1) throw new IOException("Temporary startup failure");
                LocalUserProfile.Apply(node, selected);
                node.WanEnabled = selected.WanEnabled;
                await node.StartAsync(lifetime.Token);
            }) { AppPlatform = platform };
        server.Start();
        try
        {
            int startupConfirmations = 0;
            server.ArmUpdateStartup(() => startupConfirmations++);
            using var http = Client(server);
            using var firstPage = await http.GetAsync("settings.html?section=connection");
            Check(firstPage.StatusCode == HttpStatusCode.Redirect &&
                firstPage.Headers.Location?.OriginalString == "/onboarding.html", "First run did not open onboarding");
            string page = await http.GetStringAsync("onboarding.html");
            Check(page.Contains("¿Cómo quieres conectar?") && page.Contains("X-QuicPunch-CSRF"), "Onboarding or CSRF bootstrap missing");
            var startupToken = System.Text.RegularExpressions.Regex.Match(page, "const updateStartup=\"([0-9A-F]{32})\";").Groups[1].Value;
            Check(startupToken.Length == 32, "The new version needs an authenticated confirmation even when redirected to onboarding");
            using var onboard = JsonDocument.Parse(await http.GetStringAsync("api/onboarding"));
            Check(onboard.RootElement.GetProperty("required").GetBoolean() &&
                onboard.RootElement.GetProperty("mode").ValueKind == JsonValueKind.Null, "Initial mode was preselected");
            Check(onboard.RootElement.GetProperty("reportingDestination").ValueKind == JsonValueKind.Null &&
                onboard.RootElement.GetProperty("sendErrorReports").ValueKind == JsonValueKind.Null,
                "Onboarding must distinguish the pending preference from a configured destination.");
            using var noCsrf = await PostJsonAsync(http, "api/onboarding", new { mode = "wan" });
            Check(noCsrf.StatusCode == HttpStatusCode.Forbidden, "Onboarding accepted a write without CSRF");
            http.DefaultRequestHeaders.Add("X-QuicPunch-CSRF", server.CsrfToken);
            using var missingStartup = await PostJsonAsync(http, "api/updates/startup-ready", new { });
            Check(missingStartup.StatusCode == HttpStatusCode.NotFound && startupConfirmations == 0, "Startup accepted an unauthenticated acknowledgement");
            http.DefaultRequestHeaders.Add("X-QuicNet-Update", startupToken);
            using var confirmedStartup = await PostJsonAsync(http, "api/updates/startup-ready", new { });
            using var replayStartup = await PostJsonAsync(http, "api/updates/startup-ready", new { });
            http.DefaultRequestHeaders.Remove("X-QuicNet-Update");
            Check(confirmedStartup.StatusCode == HttpStatusCode.NoContent && replayStartup.StatusCode == HttpStatusCode.NotFound && startupConfirmations == 1,
                "The first-run interface must be able to confirm startup exactly once");
            using var earlyMode = await PostJsonAsync(http, "api/connection-mode", new { mode = "wan" });
            Check(earlyMode.StatusCode == HttpStatusCode.Conflict, $"Expected the first-run guard to reject a peer route, got {earlyMode.StatusCode}");
            using var incomplete = await PostJsonAsync(http, "api/onboarding", new { displayName = "Ada" });
            Check(incomplete.StatusCode == HttpStatusCode.BadRequest && !node.IsStarted && starts == 0,
                "Incomplete choices started the node");
            var choices = new { mode = "tor", displayName = "  Ada  ", startWithSystem = true, runInBackground = false, sendErrorReports = false };
            platform.RejectStartup = true;
            using var failed = await PostJsonAsync(http, "api/onboarding", choices);
            Check(!failed.IsSuccessStatusCode && !settings.Snapshot().OnboardingCompleted && !node.IsStarted,
                "Failed platform registration completed onboarding");
            platform.RejectStartup = false;
            using var startupFailed = await PostJsonAsync(http, "api/onboarding", choices);
            Check(!startupFailed.IsSuccessStatusCode && settings.Snapshot().OnboardingCompleted && !node.IsStarted,
                "A failed node startup lost its saved selection");
            using var complete = await PostJsonAsync(http, "api/onboarding", new { mode = "wan" });
            complete.EnsureSuccessStatusCode();
            Check(node.IsStarted && !node.IsWanStarted && !node.WanEnabled, "Tor selection started WAN");
            Check(platform.Startup && !settings.Snapshot().RunInBackground, "Startup and background choices were not independent");
            Check(node.CurrentPeer.Name == "Ada" && node.TorCurrentPeer.Name == torName, "Profile did not retain the separate Tor identity");
            using var retry = await PostJsonAsync(http, "api/onboarding", new { mode = "wan" });
            retry.EnsureSuccessStatusCode();
            Check(starts == 2 && !settings.Snapshot().WanEnabled, "Retry changed an already completed onboarding");
            using var notice = JsonDocument.Parse(await http.GetStringAsync("api/onboarding"));
            Check(notice.RootElement.GetProperty("reportsPending").GetBoolean() &&
                notice.RootElement.GetProperty("torDiscoveryPending").GetBoolean() &&
                !notice.RootElement.GetProperty("wanDiscoveryPending").GetBoolean() &&
                settings.Snapshot().PrivacyNoticeVersionSeen == 0, "Reading the notice must leave choices and progress pending");
            using var reports = await PostJsonAsync(http, "api/onboarding", new
            {
                privacyVersion = AppPreferencesStore.PrivacyNoticeVersion, sendErrorReports = false
            });
            reports.EnsureSuccessStatusCode();
            Check(settings.Snapshot().SendErrorReports == false && !settings.Snapshot().TorDiscoveryChoiceMade &&
                settings.Snapshot().PrivacyNoticeVersionSeen == 0, "Reports and discovery must be independent");
            using var unacknowledged = await PostJsonAsync(http, "api/onboarding", new
            {
                privacyVersion = AppPreferencesStore.PrivacyNoticeVersion, torDiscovery = true
            });
            Check(unacknowledged.StatusCode == HttpStatusCode.BadRequest && !settings.Snapshot().TorNostrDiscoveryEnabled,
                "Onboarding enabled Tor publication before the separate warning was accepted");
            using var torChoice = await PostJsonAsync(http, "api/onboarding", new
            {
                privacyVersion = AppPreferencesStore.PrivacyNoticeVersion, torDiscovery = false
            });
            torChoice.EnsureSuccessStatusCode();
            Check(settings.Snapshot().TorDiscoveryChoiceMade &&
                settings.Snapshot().PrivacyNoticeVersionSeen == AppPreferencesStore.PrivacyNoticeVersion,
                "Finishing the notice must record its version separately");

            using var status = JsonDocument.Parse(await http.GetStringAsync("api/profile"));
            Check(status.RootElement.GetProperty("customName").GetString() == "Ada", "Profile API lost the display name");
            while (node.TorLastError == null) await Task.Delay(25, lifetime.Token);
            Check(!node.IsWanStarted && settings.Snapshot().TorEnabled, "Unavailable Tor caused direct fallback");
            using var switchMode = await PostJsonAsync(http, "api/connection-mode", new { mode = "wan" }, lifetime.Token);
            Check(switchMode.StatusCode == HttpStatusCode.Accepted, "WAN switch was not accepted");
            using var receipt = JsonDocument.Parse(await switchMode.Content.ReadAsStringAsync(lifetime.Token));
            long transitionId = receipt.RootElement.GetProperty("id").GetInt64();
            string? phase;
            do
            {
                using var snapshot = JsonDocument.Parse(await http.GetStringAsync("api/status", lifetime.Token));
                var transition = snapshot.RootElement.GetProperty("connectionMode");
                Check(transition.GetProperty("id").GetInt64() == transitionId, "The status reported a different transition");
                phase = transition.GetProperty("phase").GetString();
                Check(phase is "applying" or "canceling-tor" or "ready", $"WAN switch did not complete: {transition}");
                if (phase != "ready") await Task.Delay(25, lifetime.Token);
            }
            while (phase != "ready");
            Check(node.IsWanStarted && !settings.Snapshot().TorEnabled, "Changing to WAN after onboarding failed");
            using var wanWithoutNotice = await PostJsonAsync(http, "api/discovery", new { type = "wan", enabled = true });
            Check(wanWithoutNotice.StatusCode == HttpStatusCode.Conflict, "WAN discovery started without acknowledgement");
            using var wanChoice = await PostJsonAsync(http, "api/onboarding", new
            {
                privacyVersion = AppPreferencesStore.PrivacyNoticeVersion, wanDiscovery = false
            });
            wanChoice.EnsureSuccessStatusCode();
            Check(settings.Snapshot().WanDiscoveryChoice == false && !node.Discovery.WanNostrDiscoveryEnabled &&
                node.GetToken().Length > 0, "WAN invitations must be available with public discovery off");
        }
        finally { await lifetime.CancelAsync(); server.Stop(); }
    }

    private static async Task VerifyReopenAsync(string directory)
    {
        var preferences = AppPreferencesStore.OpenForApp(directory);
        var saved = preferences.Snapshot();
        Check(saved.OnboardingCompleted && saved.WanEnabled && saved.DisplayName == "Ada" &&
            saved.StartWithSystem && !saved.RunInBackground && saved.SendErrorReports == false && saved.WanDiscoveryChoice == false, "Preferences were not loaded after restarting");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var node = new QuicPunch.QuicPunch(lifetime.Token, true, appDataPath: directory);
        using var voice = new VoiceCallHandler(node);
        using var speed = new SpeedTestHandler();
        var server = new WebUiServer(node, new ChatHandler(), null, voice, speed, preferences, lifetime,
            port: AvailablePort(), startAfterOnboarding: _ => throw new InvalidOperationException("Onboarding ran on restart"));
        server.Start();
        try
        {
            using var http = Client(server);
            Check((await http.GetStringAsync("")).Contains("spaContainer"), "Reopen did not load the usual UI");
            using var wizard = await http.GetAsync("onboarding.html");
            Check(wizard.StatusCode == HttpStatusCode.Redirect && wizard.Headers.Location?.OriginalString == "/",
                "Completed installation reopened the wizard directly");
        }
        finally { await lifetime.CancelAsync(); server.Stop(); }
    }

    private static HttpClient Client(WebUiServer server) => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = new Uri(server.Url),
        Timeout = TimeSpan.FromSeconds(20)
    }.SignIn(server);

    private static async Task<HttpResponseMessage> PostJsonAsync(
        HttpClient client, string path, object body, CancellationToken token = default)
    {
        using var json = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return await client.PostAsync(path, json, token);
    }

    private static int AvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
