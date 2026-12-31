using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using QuicNet.Serialization;
using QuicNet.Speech;

namespace QuicPunchTests.Tests;

/// <summary>Descarga del modelo de voz con archivos y servidor simulados. `--test-speech-live` usa los reales.</summary>
public static class SpeechModelTests
{
    private static void Check(bool valid, string message) { if (!valid) throw new InvalidDataException(message); }

    public static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "quicnet-speech-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] small = RandomNumberGenerator.GetBytes(1000), large = RandomNumberGenerator.GetBytes(400_000);
            SpeechAsset[] assets = [Asset("vocab.txt", small), Asset("encoder.onnx", large)];
            using var server = new FakeServer(new() { ["vocab.txt"] = small, ["encoder.onnx"] = large });

            var store = new SpeechModelStore(root, default, assets, server);
            Check(store.Status is { installed: false, downloading: false } && store.Status.total == 401_000, "Nothing may be downloaded or announced as ready before asking.");
            Check(server.Requests.Count == 0 && !Directory.Exists(Path.Combine(root, "speech")), "Opening the application must not contact the model servers.");
            Check(store.Find("encoder.onnx") == null, "A missing model must not be served.");

            // The connection drops halfway: the download continues from there without starting again.
            server.CutAt = 150_000;
            store.Install(); store.Install();
            await store.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Check(store.Status is { installed: true, error: "" } && store.Status.received == 401_000, "The download must recover from a dropped connection: " + store.Status.error);
            Check(server.Requests.Count == 3 && server.Requests[2] == ("encoder.onnx", 150_000L), "Resume with a range request.");
            Check(File.ReadAllBytes(store.Find("encoder.onnx")!).AsSpan().SequenceEqual(large), "The resumed file must be intact.");
            Check(store.Find("../secret") == null && store.Find("encoder.onnx.partial") == null, "Only the known files are served.");
            Check(new SpeechModelStore(root, default, assets, server).Status.installed, "The model stays available after restarting.");

            await store.RemoveAsync();
            Check(!store.Status.installed && store.Status.received == 0 && !Directory.Exists(Path.Combine(root, "speech")), "Deleting the model frees its folder.");

            // A partial file left by a previous run, from a server that ignores ranges.
            string folder = Path.Combine(root, "speech", SpeechModelStore.Revision), old = Path.Combine(root, "speech", "old-revision");
            Directory.CreateDirectory(folder); Directory.CreateDirectory(old);
            await File.WriteAllBytesAsync(Path.Combine(folder, "encoder.onnx.partial"), large[..100_000]);
            server.IgnoreRanges = true;
            store = new(root, default, assets, server);
            store.Install(); await store.Completion;
            Check(store.Status.installed && File.ReadAllBytes(store.Find("encoder.onnx")!).AsSpan().SequenceEqual(large), "A full response must replace the partial file: " + store.Status.error);
            Check(!Directory.Exists(old), "Older revisions must not keep using space.");
            server.IgnoreRanges = false;

            // Anything that is not exactly the pinned file is discarded.
            await store.RemoveAsync();
            byte[] tampered = [.. large]; tampered[^1] ^= 1;
            server.Files["encoder.onnx"] = tampered;
            store.Install(); await store.Completion;
            Check(store.Status is { installed: false } && store.Status.error.Contains("no coincide") && store.Find("vocab.txt") == null, "A modified model must be rejected.");
            Check(!File.Exists(Path.Combine(folder, "encoder.onnx.partial")) && !File.Exists(Path.Combine(folder, "encoder.onnx")), "A rejected model must not stay on disk.");
            server.Files["encoder.onnx"] = [.. large, 1, 2, 3];
            store.Install(); await store.Completion;
            Check(!store.Status.installed && store.Status.error.Contains("supera"), "An oversized response must stop.");
            server.Files["encoder.onnx"] = large;

            // Cancelling keeps what was received.
            server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Install();
            await server.Holding.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(store.Status.downloading, "The status must show the download in progress.");
            store.Cancel(); await store.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Check(store.Status is { installed: false, downloading: false, error: "" }, "Cancelling is not an error.");
            server.Hold = null;
            store.Install(); await store.Completion;
            Check(store.Status.installed, "Install again after cancelling.");

            string json = JsonSerializer.Serialize(store.Status, SharedJson.Options);
            Check(json.Contains("\"installed\":true") && json.Contains("\"files\":[{\"name\":\"vocab.txt\",\"size\":1000}"), "Keep the JSON contract used by speech.js: " + json);
            Check(SpeechModelStore.DefaultAssets.All(asset => asset.Sha256.Length == 64 && asset.Url.StartsWith("https://") && !asset.Url.Contains("/main/")),
                "Public files must be pinned to a revision and a hash.");

            await CheckQualitiesAsync(root, server);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        Console.WriteLine("Speech model tests passed.");
    }

    /// <summary>Descarga los 696 MB reales de la calidad completa a una carpeta temporal y comprueba su SHA-256.</summary>
    public static async Task RunLiveAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "quicnet-speech-live-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SpeechModelStore(root, default);
            store.Install();
            while (await Task.WhenAny(store.Completion, Task.Delay(5000)) != store.Completion) Console.WriteLine($"{store.Status.received / 1e6:F0} / {store.Status.total / 1e6:F0} MB");
            if (!store.Status.installed)
            {
                using var http = new HttpClient(QuicPunch.SecureNetwork.CreateHandler(redirect: true));
                foreach (var asset in SpeechModelStore.DefaultAssets)
                    try { using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead); Console.WriteLine($"{asset.Name}: {(int)response.StatusCode}"); }
                    catch (Exception ex) { Console.WriteLine($"{asset.Name}: {ex}"); }
            }
            Check(store.Status.installed, "The public model could not be installed: " + store.Status.error);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        Console.WriteLine("Live speech model download passed.");
    }

    /// <summary>Dos calidades comparten archivos: cambiar descarga solo lo que falta y nunca deja sin modelo.</summary>
    private static async Task CheckQualitiesAsync(string root, FakeServer server)
    {
        byte[] vocabulary = server.Files["vocab.txt"], light = RandomNumberGenerator.GetBytes(2000), full = RandomNumberGenerator.GetBytes(3000);
        server.Files["light.onnx"] = light;
        server.Files["full.onnx"] = full;
        SpeechAsset[] assets =
        [
            Asset("vocab.txt", vocabulary),
            Asset("encoder.onnx", full) with { Url = "https://models.example/full.onnx", Quality = "full" },
            Asset("encoder.onnx", light) with { Url = "https://models.example/light.onnx", Quality = "light" }
        ];
        string data = Path.Combine(root, "qualities");
        var store = new SpeechModelStore(data, default, assets, server);
        var defaults = new SpeechModelStore(root, default).Status;
        Check(defaults.total == defaults.qualities.Single(quality => quality.id == "full").size, "The default download must be Complete.");
        store.Install("light");
        await store.Completion;
        Check(store.Status is { installed: true, quality: "light", total: 3000 } && File.ReadAllBytes(store.Find("encoder.onnx")!).AsSpan().SequenceEqual(light),
            "Only the chosen quality is downloaded: " + store.Status.error);

        server.Requests.Clear();
        server.Files["full.onnx"] = [.. full, 1];
        store.Install("full");
        await store.Completion;
        Check(store.Status is { installed: true, quality: "light" } && store.Status.error.Length > 0 && File.ReadAllBytes(store.Find("encoder.onnx")!).AsSpan().SequenceEqual(light),
            "A failed change of quality keeps the previous model working.");
        server.Files["full.onnx"] = full;
        server.Requests.Clear();
        store.Install("full");
        await store.Completion;
        Check(store.Status is { installed: true, quality: "full", error: "" } && server.Requests.Count == 1, "Shared files are not downloaded twice.");
        Check(File.ReadAllBytes(store.Find("encoder.onnx")!).AsSpan().SequenceEqual(full), "The chosen encoder is the one served.");

        server.Requests.Clear();
        store.Install("light");
        Check(store.Status is { quality: "light", downloading: false } && server.Requests.Count == 0, "A downloaded quality is used at once.");
        Check(new SpeechModelStore(data, default, assets, server).Status.quality == "light", "The choice survives a restart.");
        store.Install("unknown");
        Check(store.Status.quality == "light" && server.Requests.Count == 0, "Unknown qualities change nothing.");
        await store.RemoveAsync();
        Check(store.Status is { installed: false, quality: "" } && store.Status.qualities.All(entry => !entry.installed), "Deleting removes every quality.");
    }

    private static SpeechAsset Asset(string name, byte[] data) => new(name, "https://models.example/" + name, data.Length, Convert.ToHexStringLower(SHA256.HashData(data)));

    private sealed class FakeServer(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files => files;
        public List<(string Name, long From)> Requests { get; } = [];
        public int CutAt { get; set; }
        public bool IgnoreRanges { get; set; }
        public TaskCompletionSource? Hold { get; set; }
        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string name = request.RequestUri!.Segments[^1];
            byte[] data = files[name];
            int from = IgnoreRanges ? 0 : (int)(request.Headers.Range?.Ranges.First().From ?? 0);
            lock (Requests) Requests.Add((name, from));
            if (Hold != null && name == "encoder.onnx") { Holding.TrySetResult(); await Hold.Task.WaitAsync(token); }
            byte[] body = data[from..];
            if (CutAt > 0 && body.Length > CutAt) { body = body[..CutAt]; CutAt = 0; }
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(body)) };
            if (from > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, data.Length - 1, data.Length);
            return response;
        }
    }
}
