// Actualización de las instalaciones sin Docker. Baja la misma imagen que usa Docker, comprueba cada pieza por su huella,
// prueba el programa nuevo antes de cambiarlo y vuelve al anterior si el servicio no arranca.
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace QuicNet.Relay;

internal sealed class RelayUpdate
{
    internal const string DefaultImage = "ghcr.io/mrgaton/quicnet-relay:latest";
    private const int MaxDownload = 128 * 1024 * 1024;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly string _root, _repository, _tag, _host;

    internal RelayUpdate(string? image = null)
    {
        image ??= Environment.GetEnvironmentVariable("RELAY_IMAGE") is { Length: > 0 } chosen ? chosen : DefaultImage;
        int slash = image.IndexOf('/'), colon = image.LastIndexOf(':');
        if (slash <= 0 || colon < slash) throw new InvalidDataException($"\"{image}\" is not a complete image name.");
        (_host, _repository, _tag) = (image[..slash], image[(slash + 1)..colon], image[(colon + 1)..]);
        // Sin TLS solo dentro del propio equipo, para las pruebas.
        _root = $"{(_host.StartsWith("localhost:") || _host.StartsWith("127.0.0.1:") ? "http" : "https")}://{_host}/v2/{_repository}/";
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("quicnet-relay");
        foreach (string type in new[] { "application/vnd.oci.image.index.v1+json", "application/vnd.oci.image.manifest.v1+json", "application/vnd.docker.distribution.manifest.list.v2+json", "application/vnd.docker.distribution.manifest.v2+json" })
            _http.DefaultRequestHeaders.Accept.ParseAdd(type);
    }

    /// <summary>Baja el programa si hay uno distinto de <paramref name="known"/>. Devuelve la huella publicada.</summary>
    internal async Task<(string Digest, byte[]? Program)> DownloadAsync(string? known, CancellationToken token)
    {
        if (_host == "ghcr.io")
        {
            using var answer = await _http.GetAsync($"https://ghcr.io/token?scope=repository:{_repository}:pull", token).ConfigureAwait(false);
            if (!answer.IsSuccessStatusCode) throw new IOException($"The registry refused access to {_repository} (HTTP {(int)answer.StatusCode}). The image may not be public.");
            _http.DefaultRequestHeaders.Authorization = new("Bearer", JsonNode.Parse(await answer.Content.ReadAsStringAsync(token).ConfigureAwait(false))?["token"]?.GetValue<string>());
        }
        byte[] top = await GetAsync($"manifests/{_tag}", null, token).ConfigureAwait(false);
        string digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(top));
        if (digest == known) return (digest, null);
        var manifest = JsonNode.Parse(top)!;
        if (manifest["manifests"] is JsonArray platforms)
        {
            string cpu = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : RuntimeInformation.OSArchitecture == Architecture.X64 ? "amd64" : throw new PlatformNotSupportedException("Only x64 and ARM64 are published.");
            var mine = platforms.FirstOrDefault(item => item?["platform"]?["os"]?.GetValue<string>() == "linux" && item["platform"]?["architecture"]?.GetValue<string>() == cpu)
                ?? throw new IOException($"The published image has no version for {cpu}.");
            string wanted = mine["digest"]!.GetValue<string>();
            manifest = JsonNode.Parse(await GetAsync($"manifests/{wanted}", wanted, token).ConfigureAwait(false))!;
        }
        foreach (var layer in manifest["layers"]!.AsArray().Reverse())
        {
            string wanted = layer!["digest"]!.GetValue<string>();
            byte[] data = await GetAsync($"blobs/{wanted}", wanted, token).ConfigureAwait(false);
            using var tar = new TarReader(new GZipStream(new MemoryStream(data), CompressionMode.Decompress));
            while (await tar.GetNextEntryAsync(false, token).ConfigureAwait(false) is { } entry)
            {
                if (entry is not { EntryType: TarEntryType.RegularFile or TarEntryType.V7RegularFile, DataStream: { } content } || entry.Name.TrimStart('.', '/') != "quicnet-relay") continue;
                if (entry.Length > MaxDownload) throw new IOException("The published program is too large.");
                byte[] program = new byte[entry.Length];
                await content.ReadExactlyAsync(program, token).ConfigureAwait(false);
                return (digest, program);
            }
        }
        throw new IOException("The published image does not contain the relay.");
    }

    private async Task<byte[]> GetAsync(string path, string? digest, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _root + path);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new IOException($"The registry answered {(int)response.StatusCode} for {_repository}.");
        if (response.Content.Headers.ContentLength > MaxDownload) throw new IOException("The download is too large.");
        await response.Content.LoadIntoBufferAsync(MaxDownload, token).ConfigureAwait(false);
        byte[] data = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        if (digest != null && digest != "sha256:" + Convert.ToHexStringLower(SHA256.HashData(data))) throw new IOException("The download is damaged or was altered.");
        return data;
    }

    /// <summary>Actualiza el servicio instalado. Devuelve el código de salida.</summary>
    internal async Task<int> RunAsync(CancellationToken token)
    {
        string program = RelayService.ProgramPath, known = RelayService.UpdateFolder + "/installed", failed = RelayService.UpdateFolder + "/failed";
        Directory.CreateDirectory(RelayService.UpdateFolder);
        string? Read(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        var (digest, data) = await DownloadAsync(Read(known), token).ConfigureAwait(false);
        if (data == null) { Console.WriteLine($"Version {RelayServer.Version} is up to date."); return 0; }
        if (digest == Read(failed)) { Console.WriteLine("The published version did not start on this computer last time; waiting for the next one."); return 0; }

        byte[] installed = File.Exists(program) ? await File.ReadAllBytesAsync(program, token).ConfigureAwait(false) : throw new IOException("The service is not installed. Use \"quicnet-relay install\".");
        if (data.AsSpan().SequenceEqual(installed))
        {
            File.WriteAllText(known, digest); // Recién instalado: es la misma, sin haberlo apuntado.
            Console.WriteLine($"Version {RelayServer.Version} is up to date.");
            return 0;
        }

        string fresh = program + ".new", old = program + ".old";
        await File.WriteAllBytesAsync(fresh, data, token).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fresh, (UnixFileMode)0b111_101_101);
        var (works, version) = await RelayService.CommandAsync(fresh, "version").ConfigureAwait(false);
        if (!works) { File.Delete(fresh); File.WriteAllText(failed, digest); Console.Error.WriteLine($"The new version does not run on this computer: {version}"); return 1; }
        File.Copy(program, old, overwrite: true);
        File.Move(fresh, program, overwrite: true);
        // El servicio avisa cuando ya atiende: si no lo hace, systemctl devuelve un error.
        var (started, problem) = await RelayService.CommandAsync("systemctl", "restart", RelayService.Name).ConfigureAwait(false);
        if (started)
        {
            File.WriteAllText(known, digest);
            File.Delete(failed);
            Console.WriteLine($"Updated from {RelayServer.Version} to {version.Trim()}.");
            return 0;
        }
        File.Move(old, program, overwrite: true);
        File.WriteAllText(failed, digest);
        await RelayService.CommandAsync("systemctl", "restart", RelayService.Name).ConfigureAwait(false);
        Console.Error.WriteLine($"Version {version.Trim()} did not start, so {RelayServer.Version} is back. {problem}");
        return 1;
    }
}
