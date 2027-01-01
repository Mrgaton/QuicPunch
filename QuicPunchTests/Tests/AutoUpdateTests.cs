using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuicNet.Updates;

namespace QuicPunchTests.Tests;

internal static class AutoUpdateTests
{
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Reject(Action action, string message)
    {
        try { action(); } catch (InvalidDataException) { return; }
        throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        await CompressedUpdateTests.RunAsync();
        await VersionPinTests.RunAsync();
        using var signer = new UpdateSigner();
        var publicKey = signer.Keys;
        byte[] binary = Enumerable.Range(0, 150000).Select(i => (byte)i).ToArray();
        string hash = Convert.ToHexString(SHA256.HashData(binary));
        var feed = new Uri(ReleaseIdentity.FeedUrl);
        byte[] Envelope(long build, string? url = null, string? digest = null, string? channel = null)
        {
            var content = new Dictionary<string, object> { ["schema"] = 1, ["signaturePolicy"] = "rsa+mldsa65-v2", ["legacyBridge"] = true, ["version"] = "9.2.1", ["build"] = build,
                ["artifacts"] = new Dictionary<string, object> { ["win-x64"] = new { url = url ?? "releases/9.2.1-99/QuicNet.exe", sha256 = digest ?? hash, sha3_384 = UpdateSigner.Digest(binary), size = binary.Length } } };
            content["channel"] = channel ?? "stable";
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(content);
            return signer.Sign(payload);
        }
        signer.VerifyPreviousReader(Envelope(99, channel: "beta"), "beta", "win-x64");
        var artifact = UpdateSigner.Parse(Envelope(ReleaseIdentity.Build + 1), feed, "win-x64", publicKey);
        Require(artifact.Size == binary.Length && artifact.Url.Scheme == "https", "Valid signed manifest rejected");
        Require(artifact.Channel == "stable", "Stable bridge lost its channel");
        var betaFeed = new Uri(ReleaseIdentity.GetFeedUrl("beta"));
        Require(UpdateSigner.Parse(Envelope(99, channel: "beta"), betaFeed, "win-x64", publicKey, "beta").Channel == "beta", "Beta manifest rejected");
        Reject(() => UpdateSigner.Parse(Envelope(99, channel: "beta"), feed, "win-x64", publicKey), "Stable accepted a beta manifest");
        Reject(() => UpdateSigner.Parse(Envelope(99), betaFeed, "win-x64", publicKey, "beta"), "Beta accepted a stable manifest");
        Reject(() => UpdateSigner.Parse(Envelope(99, channel: "nightly"), feed, "win-x64", publicKey), "Unknown channel accepted");
        using (var wrong = RSA.Create(2048))
            Reject(() => UpdateSigner.Parse(Envelope(99), feed, "win-x64", publicKey with { RsaPem = wrong.ExportSubjectPublicKeyInfoPem() }), "Wrong signing key accepted");
        foreach (string url in new[] { "http://cdn.gato.ovh/QuicNet/evil.exe", "https://evil.test/QuicNet/evil.exe",
            "../evil.exe", "/outside/evil.exe", "releases/update.exe?redirect=evil", "releases/evil.apk", "releases/%2e%2e%2f%2e%2e%2fevil.exe" })
            Reject(() => UpdateSigner.Parse(Envelope(99, url), feed, "win-x64", publicKey), "Unsafe URL accepted: " + url);
        Reject(() => UpdateSigner.Parse(Envelope(99, digest: "abc"), feed, "win-x64", publicKey), "Invalid SHA accepted");
        var envelopeObject = JsonDocument.Parse(Envelope(99)).RootElement;
        byte[] stripped = JsonSerializer.SerializeToUtf8Bytes(new { payload = envelopeObject.GetProperty("payload"),
            signature = envelopeObject.GetProperty("signature") });
        Reject(() => UpdateSigner.Parse(stripped, feed, "win-x64", publicKey), "RSA-only downgrade accepted");
        Reject(() => UpdateManifest.Parse(Envelope(99), feed, "win-x64", publicKey.RsaPem), "Replaced the built-in release anchor");
        byte[] tampered = JsonSerializer.SerializeToUtf8Bytes(new { payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{}")),
            signature = envelopeObject.GetProperty("signature").GetString() });
        Reject(() => UpdateSigner.Parse(tampered, feed, "win-x64", publicKey), "Modified payload accepted");
        string directory = Path.Combine(Path.GetTempPath(), "QuicNet-updates-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string file = Path.Combine(directory, "package.exe");
            await File.WriteAllBytesAsync(file, binary);
            await UpdateManifest.VerifyFileAsync(file, artifact);
            binary[8] ^= 1;
            await File.WriteAllBytesAsync(file, binary);
            try { await UpdateManifest.VerifyFileAsync(file, artifact); throw new Exception("Corrupt file accepted"); }
            catch (InvalidDataException) { }
            binary[8] ^= 1;
            using (var manualOnly = new AutoUpdateService(Path.Combine(directory, "manual-only"), "win-x64",
                (_, _, _) => throw new Exception("Manual-only build attempted automatic installation"),
                new FakeHandler(Envelope(ReleaseIdentity.Build + 1), binary), publicKey,
                getIdleTime: () => TimeSpan.FromMinutes(5), canStartAutomaticInstallation: _ => false,
                manualInstallationMessage: "Instala la versión de escritorio."))
            {
                await manualOnly.CheckAsync(true);
                Require(manualOnly.Status.Stage == "ready" && manualOnly.Status.Message == "Instala la versión de escritorio.",
                    "Manual-only build did not explain how to install the release");
            }
            var handler = new FakeHandler(Envelope(ReleaseIdentity.Build + 1), binary);
            int installs = 0;
            bool callsEnded = false;
            using (var updater = new AutoUpdateService(directory, "win-x64", async (path, release, automatic) =>
            {
                await UpdateManifest.VerifyFileAsync(path, release);
                Require(!File.Exists(path + ".partial"), "Partial download exposed to installer");
                Require(callsEnded, "The approved call termination must precede the installer");
                installs++; return true;
            }, handler, publicKey))
            {
                await updater.CheckAsync();
                Require(updater.Status.Stage == "available" && installs == 0, "Manual check installed automatically");
                await updater.InstallManualAsync(() =>
                {
                    Require(updater.ReadyPath != null, "Call termination ran before the package was ready");
                    callsEnded = true;
                });
                Require(updater.Status.Stage == "installing" && installs == 1 && handler.Downloads == 1, "Verified update did not install");
                try { await updater.SetChannelAsync("beta"); throw new Exception("Channel changed during installation"); }
                catch (InvalidOperationException) { }
                Require(updater.Status.Channel == "stable", "Installing channel was modified");
                updater.SetAutomatic(false);
            }
            using (var updater = new AutoUpdateService(directory, "win-x64", (_, _, _) => Task.FromResult(false), new FakeHandler(Envelope(99), binary), publicKey))
                Require(!updater.Status.Automatic, "Automatic preference was not persisted");
            var downgrade = new FakeHandler(Envelope(ReleaseIdentity.Build), binary);
            using (var updater = new AutoUpdateService(Path.Combine(directory, "old"), "win-x64",
                (_, _, _) => throw new Exception("Downgrade installer invoked"), downgrade, publicKey))
            {
                await updater.CheckAsync(true);
                Require(updater.Status.Stage == "current" && downgrade.Downloads == 0, "Downgrade was downloaded");
            }
            string failedDirectory = Path.Combine(directory, "failed");
            Directory.CreateDirectory(Path.Combine(failedDirectory, "updates"));
            File.WriteAllText(Path.Combine(failedDirectory, "updates", "release-" + (ReleaseIdentity.Build + 1) + ".exe.failed"), "fixture");
            var failedHandler = new FakeHandler(Envelope(ReleaseIdentity.Build + 1), binary);
            using (var updater = new AutoUpdateService(failedDirectory, "win-x64", (_, _, _) => Task.FromResult(true), failedHandler, publicKey))
            {
                await updater.CheckAsync(true);
                Require(updater.Status.Stage == "error" && failedHandler.Downloads == 0, "Failed release was installed automatically again");
                await updater.InstallAsync();
                Require(updater.Status.Stage == "installing", "An explicit retry of a failed release was blocked");
            }
            byte[] corrupted = (byte[])binary.Clone(); corrupted[99] ^= 1;
            using (var updater = new AutoUpdateService(Path.Combine(directory, "corrupt"), "win-x64",
                (_, _, _) => throw new Exception("Corrupt installer invoked"), new FakeHandler(Envelope(ReleaseIdentity.Build + 2), corrupted), publicKey,
                getIdleTime: () => TimeSpan.FromMinutes(5)))
            {
                await updater.CheckAsync(true);
                Require(updater.Status.Stage == "error" && updater.Status.ErrorKind == "verification" && updater.ReadyPath == null, "Corrupt update was staged");
                Require(!Directory.EnumerateFiles(Path.Combine(directory, "corrupt"), "*.partial", SearchOption.AllDirectories).Any(), "Partial file leaked");
                bool callEnded = false;
                await updater.InstallManualAsync(() => callEnded = true);
                Require(!callEnded, "A bad download must leave calls running even after confirmation");
            }
            using (var updater = new AutoUpdateService(Path.Combine(directory, "offline"), "win-x64",
                (_, _, _) => throw new Exception("Offline installer invoked"), new FakeHandler([], binary) { Offline = true }, publicKey))
            {
                await updater.CheckAsync(true);
                Require(updater.Status.Stage == "error", "Offline failure not shown");
            }
            var cutHandler = new FakeHandler(Envelope(ReleaseIdentity.Build + 1), binary) { CutAt = binary.Length / 2 };
            using (var updater = new AutoUpdateService(Path.Combine(directory, "cut"), "win-x64", (_, _, _) => Task.FromResult(true), cutHandler, publicKey))
            {
                await updater.CheckAsync();
                await updater.InstallAsync();
                Require(updater.Status.Stage == "error" && updater.ReadyPath == null, "An interrupted download was staged");
                await updater.CheckAsync();
                await updater.InstallAsync();
                Require(updater.ReadyPath != null && cutHandler.ResumedAt == binary.Length / 2, "The download did not continue where it stopped");
                Require(!Directory.EnumerateFiles(Path.Combine(directory, "cut"), "*.partial*", SearchOption.AllDirectories).Any(), "The finished download left its partial file");
            }
            // A valid signature does not make a redirect or oversized response acceptable.
            using (var updater = new AutoUpdateService(Path.Combine(directory, "redirect"), "win-x64",
                (_, _, _) => throw new Exception("Redirect installer invoked"), new FakeHandler(Envelope(99), binary) { Redirect = true }, publicKey))
            {
                await updater.CheckAsync(true);
                Require(updater.Status.Stage == "error", "Redirect accepted");
            }
            string channelDirectory = Path.Combine(directory, "channels");
            var channels = new FakeHandler(Envelope(ReleaseIdentity.Build + 1, channel: "stable"), binary)
            { BetaManifest = Envelope(ReleaseIdentity.Build + 2, channel: "beta") };
            using (var updater = new AutoUpdateService(channelDirectory, "win-x64", (_, _, _) => Task.FromResult(false), channels, publicKey))
            {
                Require(updater.Status.Channel == ReleaseIdentity.Channel, "Build channel default ignored");
                await updater.SetChannelAsync("stable");
                await updater.CheckAsync();
                Require(channels.LastFeed == "/QuicNet/latest-v2.json", "Stable used the wrong feed");
                await updater.InstallAsync();
                Require(updater.ReadyPath != null, "Stable fixture was not staged");
                await updater.SetChannelAsync("beta");
                Require(updater.ReadyPath == null && updater.Status.LatestBuild == null, "Switch left a stable package ready to install");
                await updater.InstallAsync();
                Require(channels.Downloads == 1 && updater.ReadyPath == null, "Installed stale package after channel switch");
                await updater.CheckAsync();
                Require(channels.Feeds.Contains("/QuicNet/latest-v2.json") && channels.Feeds.Contains("/QuicNet/latest-v2-beta.json") && updater.Status.LatestBuild == ReleaseIdentity.Build + 2, "Beta used the wrong feeds");
                await updater.InstallAsync();
                Require(updater.ReadyPath != null && updater.Status.Channel == "beta", "Beta did not download");
                try { await updater.SetChannelAsync("nightly"); throw new Exception("Unknown channel was saved"); }
                catch (ArgumentException) { }
                await updater.SetChannelAsync("beta");
                Require(updater.ReadyPath != null, "Selecting the same channel discarded a ready package");
            }
            using (var updater = new AutoUpdateService(channelDirectory, "win-x64", (_, _, _) => Task.FromResult(false), channels, publicKey))
            {
                Require(updater.Status.Channel == "beta", "Channel preference did not survive restart");
                await updater.SetChannelAsync("stable");
                channels.Manifest = Envelope(ReleaseIdentity.Build, channel: "stable");
                int before = channels.Downloads;
                await updater.CheckAsync(true);
                Require(updater.Status.Stage == "current" && channels.Downloads == before, "Returning to stable caused a downgrade");
                await updater.SetChannelAsync("beta");
                channels.BetaManifest = Envelope(ReleaseIdentity.Build + 3, channel: "stable");
                await updater.CheckAsync(true);
                Require(updater.Status.Stage == "current" && !updater.Status.FeedCheckComplete &&
                    updater.Status.LatestChannel == "stable" && channels.Downloads == before,
                    "Invalid beta manifest must preserve the stable fallback and mark the comparison incomplete");
            }
            using (var updater = new AutoUpdateService(Path.Combine(directory, "empty-beta"), "win-x64", (_, _, _) => Task.FromResult(false),
                new FakeHandler([], binary) { Missing = true }, publicKey))
            {
                await updater.SetChannelAsync("beta"); await updater.CheckAsync(true);
                Require(updater.Status.Stage == "current" && updater.Status.FeedCheckComplete &&
                    updater.Status.LatestBuild == null, "A verified empty beta feed is a complete comparison");
            }
            async Task Audience(string name, string channel, long stableBuild, long betaBuild, string expected, bool automatic = true, bool missingBeta = false, bool stableOffline = false, bool missingStable = false)
            {
                var feeds = new FakeHandler(Envelope(stableBuild, channel: "stable"), binary)
                { BetaManifest = Envelope(betaBuild, channel: "beta"), MissingBeta = missingBeta, StableOffline = stableOffline, MissingStable = missingStable };
                int installed = 0;
                using var updater = new AutoUpdateService(Path.Combine(directory, name), "win-x64", (_, release, isAutomatic) =>
                {
                    Require(release.Channel == expected && release.Build == (expected == "stable" ? stableBuild : betaBuild) && isAutomatic,
                        "Installed the wrong audience, build or automatic mode: " + name);
                    installed++; return Task.FromResult(true);
                }, feeds, publicKey, getIdleTime: () => TimeSpan.FromMinutes(5));
                Require(File.ReadAllText(Path.Combine(directory, name, "updates", "channel.txt")) == ReleaseIdentity.Channel, "Default enrollment was not persisted");
                await updater.SetChannelAsync(channel); updater.SetAutomatic(automatic);
                await updater.CheckAsync(true);
                Require(updater.Status.LatestChannel == expected && updater.Status.Channel == channel, "A stable promotion changed beta enrollment: " + name);
                Require(installed == (automatic ? 1 : 0) && feeds.Downloads == (automatic ? 1 : 0), "Automatic preference ignored: " + name);
                if (channel == "stable") Require(!feeds.Feeds.Contains("/QuicNet/latest-v2-beta.json"), "Stable queried beta");
                else Require(feeds.Feeds.Contains("/QuicNet/latest-v2.json") && feeds.Feeds.Contains("/QuicNet/latest-v2-beta.json"), "Beta did not query both channels");
                Require(File.ReadAllText(Path.Combine(directory, name, "updates", "channel.txt")) == channel, "Installing a release lost channel enrollment");
            }
            await Audience("stable-only", "stable", ReleaseIdentity.Build + 5, ReleaseIdentity.Build + 6, "stable");
            await Audience("beta-newer", "beta", ReleaseIdentity.Build + 5, ReleaseIdentity.Build + 6, "beta");
            await Audience("release-newer", "beta", ReleaseIdentity.Build + 7, ReleaseIdentity.Build + 6, "stable");
            await Audience("release-tie", "beta", ReleaseIdentity.Build + 7, ReleaseIdentity.Build + 7, "stable");
            await Audience("release-no-beta", "beta", ReleaseIdentity.Build + 7, ReleaseIdentity.Build + 8, "stable", missingBeta: true);
            await Audience("beta-no-stable", "beta", ReleaseIdentity.Build + 7, ReleaseIdentity.Build + 8, "beta", stableOffline: true);
            await Audience("beta-before-stable", "beta", ReleaseIdentity.Build + 7, ReleaseIdentity.Build + 8, "beta", missingStable: true);
            await Audience("beta-manual", "beta", ReleaseIdentity.Build + 9, ReleaseIdentity.Build + 8, "stable", automatic: false);
            var pendingFeeds = new FakeHandler(Envelope(ReleaseIdentity.Build + 5, channel: "stable"), binary)
            { BetaManifest = Envelope(ReleaseIdentity.Build + 6, channel: "beta") };
            using (var updater = new AutoUpdateService(Path.Combine(directory, "pending-promotion"), "win-x64", (_, _, _) => Task.FromResult(false), pendingFeeds, publicKey,
                getIdleTime: () => TimeSpan.FromMinutes(5)))
            {
                await updater.SetChannelAsync("beta"); await updater.CheckAsync(true);
                Require(updater.ReadyPath != null && updater.Status.LatestChannel == "beta", "Pending beta was not prepared");
                pendingFeeds.Manifest = Envelope(ReleaseIdentity.Build + 7, channel: "stable");
                await updater.CheckAsync(true);
                Require(updater.Status.LatestChannel == "stable" && updater.Status.LatestBuild == ReleaseIdentity.Build + 7 && pendingFeeds.Downloads == 2,
                    "A pending beta prevented a newer stable release");
                pendingFeeds.Offline = true; string? ready = updater.ReadyPath;
                await updater.CheckAsync();
                Require(updater.ReadyPath == ready && updater.Status.Stage == "ready", "Offline feed discarded a verified release");
            }
            TimeSpan? idleTime = null;
            var idleFeed = new FakeHandler(Envelope(ReleaseIdentity.Build + 1), binary)
                { OnDownload = () => idleTime = TimeSpan.Zero };
            int idleInstalls = 0;
            using (var updater = new AutoUpdateService(Path.Combine(directory, "idle"), "win-x64", (_, _, automatic) =>
            {
                Require(automatic, "An automatic retry was passed to the manual installer");
                idleInstalls++;
                return Task.FromResult(true);
            }, idleFeed, publicKey, getIdleTime: () => idleTime))
            {
                await updater.CheckAsync(true);
                Require(updater.Status.Stage == "available" && idleFeed.Downloads == 0, "Unknown idle time triggered a download");
                int feedChecks = idleFeed.Feeds.Count;
                idleTime = TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1);
                await updater.TryInstallAutomaticallyAsync();
                Require(idleFeed.Downloads == 0 && idleInstalls == 0, "Downloaded before 5 idle minutes");
                idleTime = TimeSpan.FromMinutes(5);
                await updater.TryInstallAutomaticallyAsync();
                Require(updater.Status.Stage == "ready" && idleFeed.Downloads == 1 && idleInstalls == 0, "Returning during download should leave a verified package ready");
                updater.SetAutomatic(false);
                idleTime = TimeSpan.FromMinutes(5);
                await updater.TryInstallAutomaticallyAsync();
                Require(idleInstalls == 0, "Installed after automatic updates were disabled");
                updater.SetAutomatic(true);
                await updater.TryInstallAutomaticallyAsync();
                await updater.TryInstallAutomaticallyAsync();
                Require(updater.Status.Stage == "installing" && idleInstalls == 1 && idleFeed.Downloads == 1 && idleFeed.Feeds.Count == feedChecks,
                    "Idle retry did not install exactly once from the existing download and feed check");
            }
            int preventedInstalls = 0;
            using (var updater = new AutoUpdateService(Path.Combine(directory, "automatic-preference"), "win-x64",
                (_, _, _) => { preventedInstalls++; return Task.FromResult(true); },
                new FakeHandler(Envelope(ReleaseIdentity.Build + 1), binary), publicKey, () => TimeSpan.FromMinutes(5)))
            {
                bool verifiedAfterDownload = false;
                updater.StatusChanged += () =>
                {
                    if (updater.Status.DownloadPhase == "verifying") verifiedAfterDownload = true;
                    if (updater.Status.Automatic && updater.Status.Message?.Contains("Preparando instalación", StringComparison.Ordinal) == true)
                        updater.SetAutomatic(false);
                };
                await updater.CheckAsync(true);
                Require(!verifiedAfterDownload && updater.Status.DownloadPhase == null && updater.Status.Stage == "ready" &&
                    updater.Status.Downloaded == binary.Length &&
                    !updater.Status.Automatic && preventedInstalls == 0 && File.Exists(updater.ReadyPath),
                    "A confirmed disable at installer handoff lost the verified package or started installation");
                await updater.InstallAsync();
                Require(preventedInstalls == 1, "Manual installation from the prepared package failed");
            }
            await TestStartupUpdateAsync(Path.Combine(directory, "startup"), publicKey, () => new FakeHandler(Envelope(ReleaseIdentity.Build + 1), binary));
            await TestChannelApiAsync(Path.Combine(directory, "api"), publicKey, channels);
        }
        finally { Directory.Delete(directory, true); }
        Console.WriteLine("Signed manifests, channel isolation/persistence/switching, no downgrade, SHA/size, atomic downloads and network failure passed.");
    }

    private static async Task TestStartupUpdateAsync(string directory, AutoUpdateService.TrustedKeys publicKey, Func<FakeHandler> feed)
    {
        // The user is at the keyboard in every case: only the startup offer may install.
        async Task<(List<bool> Installs, List<int> Seconds, AutoUpdateService Updater)> Offer(string name,
            Action<AutoUpdateService, int>? during = null, bool canInstall = true, Func<TimeSpan?>? idle = null,
            Action<AutoUpdateService>? downloading = null, bool expireAtHandoff = false)
        {
            var installs = new List<bool>();
            var seconds = new List<int>();
            var handler = feed();
            var updater = new AutoUpdateService(Path.Combine(directory, name), "win-x64", (_, _, automatic) =>
            {
                installs.Add(automatic);
                return Task.FromResult(true);
            }, handler, publicKey, idle ?? (() => TimeSpan.Zero), _ => canInstall) { CountdownTick = TimeSpan.FromMilliseconds(5) };
            handler.OnDownload = () => downloading?.Invoke(updater);
            updater.StatusChanged += () =>
            {
                if (expireAtHandoff && updater.Status.Message.Contains("Preparando instalación", StringComparison.Ordinal))
                    AdvanceFourMinutes(updater);
                if (updater.Status.RestartInSeconds is not { } left || seconds.LastOrDefault() == left) return;
                seconds.Add(left);
                during?.Invoke(updater, left);
            };
            await updater.CheckAsync();
            Require(await updater.TryStartupUpdateAsync(), "The startup offer was not decided: " + name);
            Require(updater.Status.RestartInSeconds == null, "The countdown stayed on screen: " + name);
            return (installs, seconds, updater);
        }

        var accepted = await Offer("accepted");
        using (accepted.Updater)
            Require(accepted.Installs.SequenceEqual([true]) && accepted.Seconds.SequenceEqual(Enumerable.Range(1, 10).Reverse()),
                "A new release was not installed after counting down from ten");

        static void AdvanceFourMinutes(AutoUpdateService updater) => updater.StartupTimestamp -= 240 * System.Diagnostics.Stopwatch.Frequency;
        TimeSpan idleTime = TimeSpan.Zero;
        var slow = await Offer("slow", idle: () => idleTime, downloading: AdvanceFourMinutes);
        using (slow.Updater)
        {
            Require(slow.Seconds.Count == 0 && slow.Installs.Count == 0 && slow.Updater.ReadyPath != null &&
                slow.Updater.Status.Stage == "ready", "A long download must retain the package and wait for inactivity");
            idleTime = TimeSpan.FromMinutes(5);
            await slow.Updater.TryInstallAutomaticallyAsync();
            Require(slow.Installs.SequenceEqual([true]), "A slow update should install after inactivity");
        }
        var late = await Offer("late", (updater, left) => { if (left == 1) AdvanceFourMinutes(updater); });
        using (late.Updater)
            Require(late.Seconds.Count == 10 && late.Installs.Count == 0 && late.Updater.Status.Stage == "ready",
                "The last countdown tick must not bypass the startup deadline");
        var handoff = await Offer("handoff", expireAtHandoff: true);
        using (handoff.Updater)
            Require(handoff.Seconds.Count == 10 && handoff.Installs.Count == 0 && handoff.Updater.ReadyPath != null,
                "The installer must check the startup deadline again after verification");

        TimeSpan? away = TimeSpan.Zero;
        var postponed = await Offer("postponed", (updater, left) => { if (left == 7) updater.PostponeStartupUpdate(); }, idle: () => away);
        using (postponed.Updater)
        {
            await postponed.Updater.TryInstallAutomaticallyAsync();
            Require(postponed.Installs.Count == 0 && postponed.Seconds.Last() == 7 && postponed.Updater.Status.Stage == "ready" &&
                postponed.Updater.ReadyPath != null, "A postponed update was installed while the user was working");
            away = TimeSpan.FromMinutes(5);
            await postponed.Updater.TryInstallAutomaticallyAsync();
            Require(postponed.Installs.SequenceEqual([true]), "A postponed update did not install once the user was away");
        }

        Task? manual = null;
        var byHand = await Offer("manual", (updater, left) => { if (left == 8) manual = updater.InstallAsync(); });
        using (byHand.Updater)
        {
            await manual!;
            Require(byHand.Installs.SequenceEqual([false]), "Installing by hand during the countdown did not install exactly once");
        }

        var disabled = await Offer("disabled", (updater, left) => { if (left == 9) updater.SetAutomatic(false); });
        using (disabled.Updater) Require(disabled.Installs.Count == 0, "Installed after disabling automatic updates in the countdown");

        var confirmation = await Offer("confirmation", canInstall: false);
        using (confirmation.Updater)
            Require(confirmation.Installs.Count == 0 && confirmation.Seconds.Count == 0 && confirmation.Updater.ReadyPath == null,
                "Counted down to an installation that cannot happen by itself");

        // The background loop offers it without anyone asking.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = new CancellationTokenSource();
        using var running = new AutoUpdateService(Path.Combine(directory, "loop"), "win-x64",
            (_, _, _) => { started.TrySetResult(); return Task.FromResult(true); }, feed(), publicKey, () => TimeSpan.Zero)
            { CountdownTick = TimeSpan.FromMilliseconds(5) };
        running.Start(lifetime.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        lifetime.Cancel();
    }

    private static async Task TestChannelApiAsync(string directory, AutoUpdateService.TrustedKeys publicKey, FakeHandler handler)
    {
        using var node = new QuicPunch.QuicPunch(appDataPath: directory);
        using var voice = new QuicNet.Protocols.VoiceCallHandler(node);
        using var speed = new QuicNet.Protocols.SpeedTestHandler();
        using var cts = new CancellationTokenSource();
        using var updater = new AutoUpdateService(directory, "win-x64", (_, _, _) => Task.FromResult(false), handler, publicKey);
        var reservation = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var server = new QuicNet.WebUi.WebUiServer(node, new QuicNet.Protocols.ChatHandler(), voice, speed,
            new QuicNet.Settings.AppPreferencesStore(Path.Combine(directory, "settings.json")), cts, port: port) { Updates = updater };
        server.Start();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.Url) }.SignIn(server);
            async Task<HttpResponseMessage> Post(string json) => await client.PostAsync("api/updates/channel", new StringContent(json, Encoding.UTF8, "application/json"));
            using (var denied = await Post("{\"channel\":\"beta\"}")) Require(denied.StatusCode == HttpStatusCode.Forbidden, "Channel API bypassed CSRF");
            client.DefaultRequestHeaders.Add("X-QuicPunch-CSRF", server.CsrfToken);
            foreach (string invalid in new[] { "{}", "[]", "{\"channel\":1}", "{\"channel\":\"nightly\"}" })
                using (var response = await Post(invalid)) Require(response.StatusCode == HttpStatusCode.BadRequest, "Invalid channel API request accepted");
            using (var changed = await Post("{\"channel\":\"beta\"}")) Require(changed.IsSuccessStatusCode, "Channel API switch failed");
            using var status = JsonDocument.Parse(await client.GetStringAsync("api/updates"));
            Require(status.RootElement.GetProperty("Channel").GetString() == "beta", "Channel API status did not persist");
            await TestUpdateSocketAsync(server, updater);
        }
        finally { server.Stop(); cts.Cancel(); }
    }

    private static async Task TestUpdateSocketAsync(QuicNet.WebUi.WebUiServer server, AutoUpdateService updater)
    {
        using var socket = new System.Net.WebSockets.ClientWebSocket().SignIn(server);
        var uri = new Uri(server.Url.Replace("http:", "ws:") + "ws?csrf=" + server.CsrfToken);
        await socket.ConnectAsync(uri, CancellationToken.None);
        async Task<JsonElement> Receive(System.Net.WebSockets.ClientWebSocket connection, Func<JsonElement, bool> predicate)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            byte[] buffer = new byte[8192];
            while (true)
            {
                using var message = new MemoryStream();
                System.Net.WebSockets.WebSocketReceiveResult result;
                do
                {
                    result = await connection.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                    Require(result.MessageType == System.Net.WebSockets.WebSocketMessageType.Text, "Unexpected socket frame");
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                using var json = JsonDocument.Parse(message.ToArray());
                if (predicate(json.RootElement)) return json.RootElement.Clone();
            }
        }
        static Task Send(System.Net.WebSockets.ClientWebSocket connection, object message)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message);
            return connection.SendAsync(new ArraySegment<byte>(bytes), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
        }
        async Task<JsonElement> Command(string id, string command, object data)
        {
            await Send(socket, new { type = "request", id, command, data });
            return await Receive(socket, root => root.GetProperty("type").GetString() == "response" && root.GetProperty("id").GetString() == id);
        }
        async Task<JsonElement[]> LiveBatch(System.Net.WebSockets.ClientWebSocket connection, int id, bool refresh)
        {
            await Send(connection, new { type = "live_request", id, refresh });
            var batch = await Receive(connection, root => root.GetProperty("type").GetString() == "live_updates");
            Require(batch.GetProperty("id").GetInt32() == id, "Socket sent a batch without a matching request");
            return batch.GetProperty("events").EnumerateArray().ToArray();
        }
        static JsonElement UpdateState(JsonElement[] events) =>
            events.Single(message => message.GetProperty("type").GetString() == "update_status").GetProperty("data");

        var initial = await LiveBatch(socket, 1, refresh: true);
        Require(initial.Any(message => message.GetProperty("type").GetString() == "status_updated") &&
            UpdateState(initial).GetProperty("Channel").GetString() == "beta", "Socket did not send both initial snapshots");
        var general = await Command("status", "status.get", new { });
        Require(general.GetProperty("success").GetBoolean() && general.GetProperty("data").TryGetProperty("peers", out _), "Socket status request failed");
        var invalid = await Command("bad", "updates.channel", new { channel = "nightly" });
        Require(!invalid.GetProperty("success").GetBoolean(), "Socket accepted an invalid channel");
        var unknown = await Command("unknown", "delete-files", new { });
        Require(!unknown.GetProperty("success").GetBoolean(), "Socket accepted an unknown command");
        var changed = await Command("automatic", "updates.automatic", new { enabled = false });
        Require(changed.GetProperty("success").GetBoolean() && !updater.Status.Automatic, "Socket automatic preference failed");
        for (int i = 0; i < 20; i++) updater.SetAutomatic(i % 2 == 0);
        long revision = updater.Status.Revision;
        var pushed = UpdateState(await LiveBatch(socket, 2, refresh: false));
        Require(!pushed.GetProperty("Automatic").GetBoolean() && pushed.GetProperty("Revision").GetInt64() >= revision,
            "Update batch lost the latest state or replayed historical progress");
        await socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "reconnect", CancellationToken.None);
        using var reconnect = new System.Net.WebSockets.ClientWebSocket().SignIn(server);
        await reconnect.ConnectAsync(uri, CancellationToken.None);
        var resumed = UpdateState(await LiveBatch(reconnect, 1, refresh: true));
        Require(resumed.GetProperty("Revision").GetInt64() >= revision, "Reconnect did not retrieve the latest updater state");
        await reconnect.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        Console.WriteLine("PASS update/status WebSocket: initial snapshot, commands, validation, coalesced live updates and reconnect");
    }

    private sealed class FakeHandler(byte[] manifest, byte[] binary) : HttpMessageHandler
    {
        public int Downloads;
        public byte[] Manifest = manifest;
        public byte[]? BetaManifest;
        public string? LastFeed;
        public readonly System.Collections.Concurrent.ConcurrentBag<string> Feeds = new();
        public bool Offline, Redirect, Missing, MissingBeta, StableOffline;
        public bool MissingStable;
        public Action? OnDownload;
        public int CutAt;
        public long ResumedAt;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Offline) throw new HttpRequestException("Offline test");
            if (Redirect) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect));
            if (Missing) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            bool beta = request.RequestUri!.AbsolutePath.EndsWith("/latest-v2-beta.json");
            bool isManifest = beta || request.RequestUri.AbsolutePath.EndsWith("/latest-v2.json");
            if (isManifest) { LastFeed = request.RequestUri.AbsolutePath; Feeds.Add(LastFeed); }
            if (isManifest && !beta && StableOffline) throw new HttpRequestException("Stable feed offline test");
            if (isManifest && (beta ? MissingBeta : MissingStable)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (isManifest) { Require(request.RequestUri.Query.StartsWith("?check="), "Manifest requests must avoid immutable CDN cache"); Require(request.Headers.CacheControl == null, "Cache-Control triggers a CDN challenge"); }
            if (!isManifest) { Downloads++; OnDownload?.Invoke(); }
            if (!isManifest && request.Headers.Range?.Ranges.Single().From is long from)
            {
                ResumedAt = from;
                var rest = new ByteArrayContent(binary[(int)from..]);
                rest.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, binary.Length - 1, binary.Length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = rest });
            }
            if (!isManifest && CutAt > 0)
            {
                var cut = new ByteArrayContent(binary[..CutAt]);
                cut.Headers.ContentLength = binary.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = cut });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(isManifest ? (beta ? BetaManifest ?? Manifest : Manifest) : binary) });
        }
    }
}
