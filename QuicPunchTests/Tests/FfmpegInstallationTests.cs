using System.Text.Json;
using System.Security.Cryptography;
using QuicNet.Serialization;
using QuicNet.Updates;
using QuicNet.Video;

namespace QuicPunchTests.Tests;

public static class FfmpegInstallationTests
{
    public static async Task RunAsync()
    {
        static void Check(bool valid, string message) { if (!valid) throw new InvalidDataException(message); }
        static FfmpegInstallOption[] Linux(string text) => FfmpegInstallation.InstallOptions("linux", FfmpegInstallation.ParseOsRelease(text));
        var windows = await FfmpegInstallation.DetectAsync("windows", "", [], (_, _) => throw new Exception("Unexpected probe"), default);
        Check(!windows.installed && windows.nativeCaptureSupported, "Missing FFmpeg must expose Windows installation help.");
        Check(windows.options[0].command == "winget install --id yt-dlp.FFmpeg --exact --source winget", "Recommend the user's modern FFmpeg package.");
        var install = FfmpegInstallation.WinGetStartInfo("winget-fixture.exe");
        Check(!install.UseShellExecute && install.ArgumentList.SequenceEqual(new[] { "install", "--id", "yt-dlp.FFmpeg", "--exact",
            "--source", "winget", "--scope", "user", "--disable-interactivity", "--no-upgrade" }), "The local installation must use a fixed, user-scoped WinGet command.");
        Check(windows.options[1].command.Contains("Gyan.FFmpeg"), "Offer the alternative Windows package.");
        Check(Linux("ID=debian\nPRETTY_NAME=\"Debian GNU/Linux\"")[0].command == "sudo apt update && sudo apt install ffmpeg", "Debian command.");
        Check(Linux("ID=linuxmint\nID_LIKE=\"ubuntu debian\"")[0].command.Contains("apt install ffmpeg"), "Quoted derivative ID_LIKE.");
        Check(Linux("ID=fedora\nID_LIKE=\"rhel centos\"")[0].command == "sudo dnf install ffmpeg-free", "Fedora's official package name differs.");
        Check(Linux("ID=fedora\nVARIANT_ID=silverblue")[0].command == "", "Do not suggest dnf on Atomic Fedora.");
        Check(Linux("ID=arch")[0].command == "sudo pacman -Syu ffmpeg", "Arch must avoid partial upgrades.");
        Check(Linux("# comment\nID=derivative\nID_LIKE='arch'")[0].command.Contains("pacman"), "Arch derivative.");
        Check(Linux("ID=unknown\nID_LIKE=$(untrusted)")[0].command == "", "Unknown distribution must not produce a guessed/interpolated shell command.");
        int probes = 0;
        var android = await FfmpegInstallation.DetectAsync("android", "", ["not-run"], (_, _) => { probes++; throw new Exception("Android must not probe FFmpeg"); }, default);
        Check(probes == 0 && android.options.Length == 0 && android.installed && android.nativeCaptureSupported,
            "Android bundles FFmpeg and must neither probe nor request an external executable.");
        var installed = await FfmpegInstallation.DetectAsync("windows", "", ["broken", "working"],
            (candidate, _) => Task.FromResult<string?>(candidate == "working" ? "ffmpeg version test" : null), default);
        Check(installed.installed && installed.executable == "working" && installed.options.Length == 0, "Skip broken installs and accept the usable candidate.");
        var linux = await FfmpegInstallation.DetectAsync("linux", "ID=fedora", [], (_, _) => throw new Exception(), default);
        Check(!linux.nativeCaptureSupported && linux.options[0].command.Contains("ffmpeg-free"), "Installation guidance must not imply Linux native capture support.");
        var broken = await FfmpegInstallation.DetectAsync("linux", "ID=fedora", ["broken"], (_, _) => Task.FromResult<string?>(null), default, linuxX11: true);
        Check(!broken.installed && broken.incompatibleExecutable && !linux.incompatibleExecutable, "Distinguish unusable executables from an absent installation.");
        const string devices = " D  lavfi           Libavfilter virtual input device\n D  x11grab         X11 screen capture, using XCB";
        const string encoders = " V..... libx264              libx264 H.264\n VFS... mjpeg                MJPEG";
        Check(FfmpegInstallation.SupportsLinuxCapture(devices, encoders), "Accept a system FFmpeg that can capture and encode.");
        Check(!FfmpegInstallation.SupportsLinuxCapture(devices, encoders.Replace("libx264 ", "libopenh264 ")) &&
            !FfmpegInstallation.SupportsLinuxCapture(devices.Replace("x11grab", "v4l2"), encoders) && !FfmpegInstallation.SupportsLinuxCapture(null, null),
            "A reduced distribution build must not replace the bundled FFmpeg.");
        foreach (var status in new[] { windows, android, installed, linux })
        {
            string json = JsonSerializer.Serialize(status, SharedJson.Options);
            var decoded = JsonSerializer.Deserialize<FfmpegInstallationStatus>(json, SharedJson.Options);
            Check(JsonSerializer.Serialize(decoded, SharedJson.Options) == json, "Installation JSON must preserve the complete generated AOT contract.");
        }
        Check(await FfmpegInstallation.ProbeAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing-ffmpeg"), default) == null,
            "Missing executable must return a recoverable status.");
        await VerifyPortableDownloadAsync();
        var actual = await FfmpegInstallation.GetStatusAsync(true, default);
        Console.WriteLine($"FFmpeg detection: {actual.system}; installed={actual.installed}; {actual.version}");
        Console.WriteLine("FFmpeg installation tests passed.");
    }

    private static async Task VerifyPortableDownloadAsync()
    {
        byte[] content = [1, 2, 3, 4];
        var feed = new Uri("https://cdn.example/QuicNet/latest-v2.json");
        string sha256 = Convert.ToHexString(SHA256.HashData(content));
        using var signer = new UpdateSigner();
        byte[] payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
            schema = 1, channel = "stable", signaturePolicy = "rsa+mldsa65-v2", version = "1.2.6", build = 37,
            artifacts = new Dictionary<string, object> { [LinuxFfmpegPackage.Platform] = new {
                url = "releases/QuicNet-ffmpeg-linux-x64.bin", sha256, sha3_384 = UpdateSigner.Digest(content), size = 4
            } }
        });
        var artifact = UpdateSigner.Parse(signer.Sign(payload), feed, LinuxFfmpegPackage.Platform, signer.Keys);
        var directory = Directory.CreateTempSubdirectory("quicnet-ffmpeg-test-");
        try
        {
            var destination = Path.Combine(directory.FullName, "ffmpeg.partial");
            await LinuxFfmpegPackage.DownloadAsync(new MemoryStream(content), destination, artifact, default);
            foreach (byte[] invalid in new byte[][] { [1, 2], [1, 2, 3, 0], [1, 2, 3, 4, 5] })
            {
                File.Delete(destination);
                try { await LinuxFfmpegPackage.DownloadAsync(new MemoryStream(invalid), destination, artifact, default); }
                catch (InvalidDataException) { continue; }
                throw new InvalidDataException("The verified media installer must reject truncated, altered and oversized downloads.");
            }
            File.Delete(destination);
            await VerifyCompressedDownloadAsync(directory.FullName, content);
            try { await LinuxFfmpegPackage.DownloadAsync(new MemoryStream(content), destination, artifact, new CancellationToken(true)); }
            catch (OperationCanceledException) { return; }
            throw new InvalidDataException("The media installer must honor cancellation.");
        }
        finally { directory.Delete(recursive: true); }
    }

    // Releases publish only the compressed executable.
    private static async Task VerifyCompressedDownloadAsync(string directory, byte[] content)
    {
        string original = Path.Combine(directory, "original"), packed = Path.Combine(directory, "packed.zst");
        await File.WriteAllBytesAsync(original, content);
        await UpdateCompression.CompressAsync(original, packed);
        byte[] wire = await File.ReadAllBytesAsync(packed);
        var url = new Uri("https://cdn.example/QuicNet/releases/QuicNet-ffmpeg-linux-x64.bin");
        var artifact = new UpdateArtifact("1.2.6", 37, url, Convert.ToHexString(SHA256.HashData(content)), content.Length,
            Compressed: new CompressedUpdate(new Uri(url + ".zst"), Convert.ToHexString(SHA256.HashData(wire)), wire.Length, 27, UpdateSigner.Digest(wire)),
            Sha3_384: UpdateSigner.Digest(content));
        string destination = Path.Combine(directory, "ffmpeg.unpacked");
        await LinuxFfmpegPackage.DownloadAsync(new MemoryStream(wire), destination, artifact, default);
        if (!(await File.ReadAllBytesAsync(destination)).AsSpan().SequenceEqual(content) || File.Exists(destination + ".zst"))
            throw new InvalidDataException("The media installer must unpack the published package and remove it.");
        File.Delete(destination);
        try { await LinuxFfmpegPackage.DownloadAsync(new MemoryStream(content), destination, artifact, default); }
        catch (InvalidDataException) { File.Delete(destination); return; }
        throw new InvalidDataException("The media installer must reject a package other than the signed one.");
    }
}
