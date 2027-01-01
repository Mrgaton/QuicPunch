// Versión fijada y elección de versiones publicadas, con un CDN simulado y claves de prueba en memoria.
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuicNet.Updates;
using QuicNet.WebUi.Modules;

namespace QuicPunchTests.Tests;

internal static class VersionPinTests
{
    private static readonly long Current = ReleaseIdentity.Build;
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class Cdn(byte[] package) : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal);
        public int Downloads;
        public Action? OnDownload;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath["/QuicNet/".Length..];
            if (path.StartsWith("releases/", StringComparison.Ordinal))
            {
                Downloads++;
                OnDownload?.Invoke();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(package) });
            }
            return Task.FromResult(Files.TryGetValue(path, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    public static async Task RunAsync()
    {
        using var signer = new UpdateSigner();
        byte[] package = Enumerable.Range(0, 60000).Select(i => (byte)(i * 7)).ToArray();
        string root = Path.Combine(Path.GetTempPath(), "QuicNet-pin-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            byte[] Release(long build, int? format = 2, string channel = "stable")
            {
                string name = "9.0." + build;
                var artifact = new { url = $"releases/{name}-{build}/QuicNet.exe", sha256 = Convert.ToHexString(SHA256.HashData(package)),
                    sha3_384 = UpdateSigner.Digest(package), size = package.Length };
                var content = new Dictionary<string, object> { ["schema"] = 1, ["signaturePolicy"] = "rsa+mldsa65-v2", ["channel"] = channel,
                    ["version"] = name, ["build"] = build, ["publishedAt"] = "2026-12-30T10:00:00+00:00",
                    ["artifacts"] = new Dictionary<string, object> { ["win-x64"] = artifact,
                        ["android-arm64"] = new { url = $"releases/{name}-{build}/QuicNet.apk", artifact.sha256, artifact.sha3_384, artifact.size } } };
                if (format != null) content["dataFormat"] = format;
                return signer.Sign(JsonSerializer.SerializeToUtf8Bytes(content));
            }
            static byte[] Index(params byte[][] entries) => Encoding.UTF8.GetBytes("{\"schema\":1,\"releases\":[" + string.Join(',', entries.Select(Encoding.UTF8.GetString)) + "]}");
            Cdn Published(long latest) { var cdn = new Cdn(package); cdn.Files["latest-v2.json"] = Release(latest); return cdn; }

            var installed = new List<(long Build, bool Automatic)>();
            bool starts = true;
            AutoUpdateService Open(string name, Cdn cdn, string platform = "win-x64", Func<TimeSpan?>? idle = null)
            {
                var updater = new AutoUpdateService(Path.Combine(root, name), platform, (_, release, automatic) =>
                {
                    installed.Add((release.Build, automatic));
                    return Task.FromResult(starts);
                }, cdn, signer.Keys, idle ?? (() => TimeSpan.FromMinutes(5))) { CountdownTick = TimeSpan.FromMilliseconds(5) };
                updater.SetChannelAsync("stable").GetAwaiter().GetResult();
                return updater;
            }
            async Task Rejected(Func<Task> action, string message)
            {
                try { await action(); } catch (InvalidOperationException) { return; }
                throw new Exception(message);
            }

            // Pinned to the installed version: checking only informs, across restarts.
            var cdn = Published(Current + 1);
            using (var updater = Open("current", cdn))
            {
                await updater.SelectVersionAsync(Current);
                await updater.CheckAsync(true);
                await updater.TryInstallAutomaticallyAsync();
                Require(await updater.TryStartupUpdateAsync(), "The startup offer stayed pending while pinned");
                Require(cdn.Downloads == 0 && installed.Count == 0 && updater.Status.Stage == "current" && updater.Status.PinnedBuild == Current &&
                    updater.Status.LatestBuild == Current + 1 && updater.Status.Automatic, "A pinned installation was updated");
            }
            using (var updater = Open("current", cdn))
            {
                Require(updater.Status.PinnedBuild == Current, "The pin did not survive a restart");
                await updater.CheckAsync(true);
                Require(cdn.Downloads == 0 && installed.Count == 0, "A restart updated a pinned installation");
                await updater.ClearPinAsync();
                await updater.CheckAsync(true);
                Require(updater.Status.PinnedBuild == null && installed.SequenceEqual([(Current + 1, true)]), "Releasing the pin did not resume updates");
            }

            // A package already downloaded is not installed once another version is pinned.
            installed.Clear(); starts = false;
            cdn = Published(Current + 1);
            using (var updater = Open("ready", cdn))
            {
                await updater.CheckAsync(true);
                Require(updater.ReadyPath != null && installed.Count == 1, "Fixture package was not prepared");
                await updater.SelectVersionAsync(Current);
                Require(updater.ReadyPath == null, "The prepared package survived the pin");
                await updater.TryInstallAutomaticallyAsync();
                await updater.InstallAsync();
                Require(installed.Count == 1, "A prepared package replaced the pinned version");
            }

            // Choosing during a countdown or a download stops it.
            installed.Clear(); starts = true;
            cdn = Published(Current + 1);
            using (var updater = Open("countdown", cdn, idle: () => TimeSpan.Zero))
            {
                Task? choice = null;
                updater.StatusChanged += () => { if (choice == null && updater.Status.RestartInSeconds == 7) choice = updater.SelectVersionAsync(Current); };
                await updater.CheckAsync();
                await updater.TryStartupUpdateAsync();
                await choice!;
                Require(installed.Count == 0 && updater.Status.PinnedBuild == Current && updater.Status.RestartInSeconds == null, "The countdown installed over the pin");
            }
            cdn = Published(Current + 1);
            using (var updater = Open("download", cdn))
            {
                Task? choice = null;
                cdn.OnDownload = () => choice ??= updater.SelectVersionAsync(Current);
                await updater.CheckAsync(true);
                await choice!;
                Require(installed.Count == 0 && updater.ReadyPath == null && updater.Status.Stage == "current" && updater.Status.ErrorKind == null,
                    "A download in progress was not stopped by the pin");
            }

            // Published history: only validly signed, recent enough releases of the subscribed channel are offered.
            installed.Clear();
            byte[] legacy = Release(Current - 2), tampered = Release(Current - 4);
            var envelope = JsonDocument.Parse(tampered).RootElement;
            tampered = JsonSerializer.SerializeToUtf8Bytes(new { payload = envelope.GetProperty("payload").GetString(),
                signature = envelope.GetProperty("signature").GetString(), mlDsa65 = Convert.ToBase64String(new byte[3309]) });
            cdn = Published(Current + 1);
            cdn.Files[AutoUpdateService.IndexName] = Index(Release(Current - 3, format: null), legacy, Release(Current - 5, format: 1),
                tampered, Release(ReleaseIdentity.OldestPinnableBuild - 1), Release(Current - 6, channel: "beta"));
            using (var updater = Open("history", cdn))
            {
                // A lower build published on the feed or the index changes nothing by itself.
                cdn.Files["latest-v2.json"] = Release(Current - 3);
                await updater.CheckAsync(true);
                Require(updater.Status.Stage == "current" && cdn.Downloads == 0, "The CDN forced a downgrade");
                cdn.Files["latest-v2.json"] = Release(Current + 1);

                await updater.LoadVersionsAsync();
                var items = updater.Status.Versions!.Items;
                Require(items.Select(item => item.Build).SequenceEqual([Current + 1, Current - 2, Current - 3, Current - 5]),
                    "Wrong list: " + string.Join(',', items.Select(item => item.Build)));
                Require(items[1].Data == "same" && items[2].Data == "unknown" && items[3].Data == "older" && items.All(item => item.Selectable) &&
                    items[2].Warning!.Contains("automática") && items[0].Warning == null, "Data warnings are wrong");
                await updater.SetChannelAsync("beta");
                await updater.LoadVersionsAsync();
                Require(updater.Status.Versions!.Items.Any(item => item.Build == Current - 6), "Beta subscribers did not see beta releases");
                await updater.SetChannelAsync("stable");

                await Rejected(() => updater.SelectVersionAsync(Current - 3), "Downgrade without confirmation");
                await Rejected(() => updater.SelectVersionAsync(Current - 4, true), "A tampered release was selectable");
                await Rejected(() => updater.SelectVersionAsync(ReleaseIdentity.OldestPinnableBuild - 1, true), "A release before the floor was selectable");
                Require(updater.Status.PinnedBuild == null, "A rejected choice pinned something");

                File.WriteAllText(Path.Combine(root, "history", "ui-settings.json"), "{}");
                await updater.SelectVersionAsync(Current - 3, confirmDowngrade: true);
                await updater.CheckAsync(true);
                await updater.TryInstallAutomaticallyAsync();
                Require(cdn.Downloads == 0 && installed.Count == 0 && updater.Status.Stage == "available" && updater.Status.PinnedBuild == Current - 3,
                    "Choosing must not install by itself");
                await updater.InstallAsync();
                Require(installed.SequenceEqual([(Current - 3, false)]), "The chosen version was not installed by hand");
                Require(!updater.Status.Automatic, "A release that cannot pin would update itself again");
                Require(File.Exists(Path.Combine(root, "history", "updates", "backup-" + Current, "ui-settings.json")), "No backup before going back");
            }
            // The installation failed or another copy was opened: still pinned, and releasing restores automatic updates.
            using (var updater = Open("history", cdn))
            {
                Require(updater.Status.PinnedBuild == Current - 3 && !updater.Status.Automatic, "The pending downgrade was forgotten");
                await updater.CheckAsync(true);
                Require(updater.Status.Stage == "available" && installed.Count == 1, "A pending downgrade installed itself after a restart");
                await updater.ClearPinAsync();
                Require(updater.Status.Automatic && updater.Status.PinnedBuild == null, "Releasing the pin lost the automatic preference");
                await updater.SelectVersionAsync(Current - 3, true);
                await updater.InstallAsync();
            }
            // Automatic updates switched on again inside the old release: the pin is over.
            File.WriteAllText(Path.Combine(root, "history", "updates", "automatic.txt"), "true");
            using (var updater = Open("history", cdn))
                Require(updater.Status.PinnedBuild == null && !File.Exists(Path.Combine(root, "history", "updates", "pin.json")), "An abandoned pin stayed");

            // A release that understands pinning keeps the automatic preference.
            installed.Clear();
            using (var updater = Open("aware", cdn))
            {
                await updater.SelectVersionAsync(Current - 2, true);
                await updater.InstallAsync();
                Require(installed.SequenceEqual([(Current - 2, false)]) && updater.Status.Automatic, "A pin-aware release lost the automatic preference");
            }

            // What was seen stays selectable after the feed moves on, without any index.
            cdn = Published(Current + 1);
            using (var updater = Open("seen", cdn))
            {
                await updater.CheckAsync();
                cdn.Files["latest-v2.json"] = Release(Current + 2);
                await updater.CheckAsync();
                await updater.SelectVersionAsync(Current + 1);
                await updater.CheckAsync(true);
                installed.Clear();
                await updater.InstallAsync();
                Require(installed.SequenceEqual([(Current + 1, false)]), "A previously seen release could not be installed");
            }

            // Android cannot go back.
            installed.Clear();
            cdn = Published(Current + 1);
            cdn.Files[AutoUpdateService.IndexName] = Index(Release(Current - 2));
            using (var updater = Open("android", cdn, "android-arm64"))
            {
                await updater.LoadVersionsAsync();
                var older = updater.Status.Versions!.Items.Single(item => item.Build == Current - 2);
                Require(!older.Selectable && older.Blocked!.Contains("Android"), "Android offered a downgrade");
                // The page receives the list inside the status, serialized without reflection.
                string json = JsonSerializer.Serialize(updater.Status, QuicNet.Serialization.SharedJsonContext.Default.UpdateStatus);
                Require(json.Contains("\"Versions\":{\"Items\":[{\"Version\":", StringComparison.OrdinalIgnoreCase), "The version list was not serialized");
                await Rejected(() => updater.SelectVersionAsync(Current - 2, true), "Android accepted a downgrade");
                await updater.SelectVersionAsync(Current);
                await updater.CheckAsync(true);
                Require(installed.Count == 0 && cdn.Downloads == 0 && !updater.TryCommitAutomaticInstallation(() => throw new Exception("Committed while pinned")),
                    "Android updated a pinned installation");
            }

            // A damaged pin keeps the installed version.
            File.WriteAllText(Path.Combine(root, "android", "updates", "pin.json"), "{");
            using (var updater = Open("android", cdn, "android-arm64"))
                Require(updater.Status.PinnedBuild == Current, "A damaged pin allowed updates");

            // The commands used by the page.
            cdn = Published(Current + 1);
            using (var updater = Open("api", cdn))
            {
                static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement;
                await UpdatesApiModule.ExecuteAsync(updater, null, "updates.pin", Data("{\"build\":" + Current + "}"));
                Require(updater.Status.PinnedBuild == Current, "updates.pin did not pin");
                await UpdatesApiModule.ExecuteAsync(updater, null, "updates.unpin", default);
                Require(updater.Status.PinnedBuild == null, "updates.unpin did not release");
                try { await UpdatesApiModule.ExecuteAsync(updater, null, "updates.pin", Data("{\"build\":\"1\"}")); throw new Exception("Invalid pin accepted"); }
                catch (ArgumentException) { }
            }
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("Version pinning, signed history, explicit downgrade, Android limits and data warnings passed.");
    }
}
