using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using QuicNet.Updates;

namespace QuicNet.Video;

internal static class LinuxFfmpegPackage
{
    /// <summary>Package for the architecture of this process, or the x64 one where none exists.</summary>
    internal static string Platform => GetPlatform(RuntimeInformation.ProcessArchitecture) ?? "ffmpeg-linux-x64";
    internal static string? GetPlatform(Architecture architecture) =>
        QuicNet.Updates.ReleaseIdentity.GetDesktopPlatform(windows: false, architecture) is { } platform ? "ffmpeg-" + platform : null;
    private const long MaximumPackageBytes = 64 * 1024 * 1024;
    private static readonly SemaphoreSlim InstallGate = new(1, 1);
    private static readonly HttpClient Http = new(global::QuicPunch.SecureNetwork.CreateHandler());

    [System.Runtime.Versioning.SupportedOSPlatformGuard("linux")]
    internal static bool IsSupported => OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid() &&
        GetPlatform(RuntimeInformation.ProcessArchitecture) != null;

    /// <summary>FFmpeg embedded in the release: static, so it runs without any system package.</summary>
    internal static string? Bundled => IsSupported ? QuicPunch.Helpers.NativeAssetBundle.Find("ffmpeg") : null;

    private static string DirectoryPath => Path.Combine(QuicPunch.QuicPunch.AppDataPath, "media");
    internal static string Executable => Path.Combine(DirectoryPath, "ffmpeg");
    private static string SelectionPath => Path.Combine(DirectoryPath, "ffmpeg-path.txt");

    internal static string? ReadSelection()
    {
        try { return File.Exists(SelectionPath) ? File.ReadAllText(SelectionPath) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static async Task<FfmpegInstallResult> SelectAsync(string executable, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(executable) ||
            await FfmpegInstallation.ProbeAsync(executable, token).ConfigureAwait(false) == null)
            return new(false, "El archivo elegido no es un FFmpeg ejecutable. Comprueba el archivo y sus permisos.");

        Directory.CreateDirectory(DirectoryPath);
        string temporary = SelectionPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temporary, executable, token).ConfigureAwait(false);
            File.Move(temporary, SelectionPath, true);
        }
        finally { File.Delete(temporary); }
        return new(true, "FFmpeg seleccionado. Comprobando qué puede capturar.");
    }

    internal static async Task<FfmpegInstallResult> InstallAsync(CancellationToken token)
    {
        if (!IsSupported) return new(false, "El paquete de FFmpeg para tu usuario está disponible en Linux x64 y ARM64.");
        if (!await InstallGate.WaitAsync(0, token).ConfigureAwait(false))
            return new(false, "Ya hay una instalación de FFmpeg en curso.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        string? temporary = null;
        try
        {
            var artifact = await ReadArtifactAsync(timeout.Token).ConfigureAwait(false);
            Directory.CreateDirectory(DirectoryPath);
            temporary = Path.Combine(DirectoryPath, "ffmpeg." + Guid.NewGuid().ToString("N") + ".partial");
            using var response = await Http.GetAsync(artifact.Compressed?.Url ?? artifact.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await DownloadAsync(input, temporary, artifact, timeout.Token).ConfigureAwait(false);
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (await FfmpegInstallation.ProbeAsync(temporary, timeout.Token).ConfigureAwait(false) == null)
                return new(false, "El paquete descargado no se puede ejecutar en este equipo. Revisa los permisos de la carpeta de datos.");
            File.Move(temporary, Executable, overwrite: true);
            File.Delete(SelectionPath);
            return new(true, "FFmpeg instalado para tu usuario.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(false, "La descarga de FFmpeg tardó demasiado. Puedes volver a intentarlo.");
        }
        catch (KeyNotFoundException)
        {
            return new(false, "El canal todavía no publica el paquete de FFmpeg. Puedes elegir un FFmpeg existente o consultar la instalación del sistema.");
        }
        catch (HttpRequestException)
        {
            return new(false, QuicPunch.SecureNetwork.EgressProblem ?? "No se pudo descargar FFmpeg. Comprueba la conexión y vuelve a intentarlo.");
        }
        catch (UnauthorizedAccessException)
        {
            return new(false, "QuicNet no puede escribir en tu carpeta de datos. Revisa sus permisos.");
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or FormatException or ArgumentException)
        {
            return new(false, "No se pudo verificar o guardar FFmpeg. Puedes volver a intentarlo.");
        }
        finally
        {
            try { if (temporary != null) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            InstallGate.Release();
        }
    }

    private static async Task<UpdateArtifact> ReadArtifactAsync(CancellationToken token)
    {
        // Stable and beta packages use the same platform baseline; the running
        // binary's channel remains available when the user switches enrollment.
        string channel = ReleaseIdentity.Channel;
        var feed = new Uri(ReleaseIdentity.GetFeedUrl(channel));
        string minute = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60).ToString(CultureInfo.InvariantCulture);
        using var response = await Http.GetAsync(feed + "?check=" + minute, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new KeyNotFoundException();
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] bytes = await AutoUpdateService.ReadLimitedAsync(stream, UpdateManifest.MaximumManifestBytes, token).ConfigureAwait(false);
        var artifact = UpdateManifest.Parse(bytes, feed, Platform, UpdateManifest.ReadPublicKey(), channel);
        if (artifact.Build < ReleaseIdentity.Build || artifact.Size > MaximumPackageBytes)
            throw new InvalidDataException("Paquete de FFmpeg desactualizado o demasiado grande.");
        return artifact;
    }

    /// <summary>Stores the verified executable; a compressed package is checked before and after unpacking it.</summary>
    internal static async Task DownloadAsync(Stream source, string destination, UpdateArtifact artifact, CancellationToken token)
    {
        if (artifact.Compressed is not { } compressed)
        {
            await ReceiveAsync(source, destination, artifact, token).ConfigureAwait(false);
            return;
        }
        string packed = destination + ".zst";
        try
        {
            var wire = artifact with { Sha256 = compressed.Sha256, Sha3_384 = compressed.Sha3_384, Size = compressed.Size, Compressed = null };
            await ReceiveAsync(source, packed, wire, token).ConfigureAwait(false);
            await UpdateCompression.DecompressAsync(packed, destination, artifact.Size,
                hash => UpdateManifest.VerifyHash(hash, artifact.Sha256), token).ConfigureAwait(false);
            await UpdateManifest.VerifyFileAsync(destination, artifact, token).ConfigureAwait(false);
        }
        finally { File.Delete(packed); }
    }

    private static async Task ReceiveAsync(Stream source, string destination, UpdateArtifact artifact, CancellationToken token)
    {
        var buffer = new byte[65536];
        await using (var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
        {
            while (true)
            {
                int count = await source.ReadAsync(buffer, token).ConfigureAwait(false);
                if (count == 0) break;
                if (file.Position + count > artifact.Size) throw new InvalidDataException("El paquete supera el tamaño firmado.");
                await file.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
        }
        await UpdateManifest.VerifyFileAsync(destination, artifact, token).ConfigureAwait(false);
    }
}
