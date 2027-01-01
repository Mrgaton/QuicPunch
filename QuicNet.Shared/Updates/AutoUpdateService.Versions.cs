// Versiones publicadas entre las que elegir y versión fijada. Con una fijada no se descarga ni instala nada por sí solo,
// y solo se vuelve a una versión anterior porque el usuario la ha elegido: ni el CDN ni un manifiesto pueden hacerlo.
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuicNet.Updates;

/// <param name="Data">same, older, unknown or blocked: what that release understands of the data saved today.</param>
public sealed record ReleaseVersion(string Version, long Build, string Channel, DateTimeOffset? PublishedAt, long Size,
    string Data, bool Selectable, string? Blocked = null, string? Warning = null);
public sealed record ReleaseList(ReleaseVersion[] Items, bool Loading = false, string? Message = null);

/// <param name="AutomaticPaused">Automatic updates were switched off because the chosen release cannot pin.</param>
internal sealed record VersionPin(long Build, string Version, bool AutomaticPaused = false, bool RestoreAutomatic = false);

[JsonSerializable(typeof(VersionPin))]
internal partial class UpdateJsonContext { }

public sealed partial class AutoUpdateService
{
    internal const string IndexName = "versions-v2.json";
    private const int MaximumIndexBytes = 1024 * 1024, MaximumVersions = 40;

    private VersionPin? _pin;          // Written under _automaticGate.
    private int _choosing;             // Guarded by _automaticGate.
    private CancellationTokenSource _interrupt = new(); // Cancels a download when the user chooses a version.
    private int _loadingVersions;

    private string PinPath => Path.Combine(_directory, "pin.json");
    private string HistoryDirectory => Path.Combine(_directory, "history");
    /// <summary>A version is pinned, or being chosen: nothing may happen on its own.</summary>
    private bool Held => _pin != null || _choosing > 0;

    private static string PinnedMessage(VersionPin pin) => pin.Build == ReleaseIdentity.Build
        ? "Versión fijada. Las versiones nuevas no se descargan ni se instalan."
        : "Has fijado la versión " + pin.Version + ". Pulsa Instalar para cambiar a ella.";

    private void LoadPin()
    {
        if (!File.Exists(PinPath)) return;
        VersionPin? pin = null;
        try { pin = JsonSerializer.Deserialize(File.ReadAllBytes(PinPath), UpdateJsonContext.Default.VersionPin); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        // Unreadable: stay put rather than update behind the user's back.
        if (pin is not { Build: > 0, Version: not null }) pin = new(ReleaseIdentity.Build, ReleaseIdentity.Version);
        // An older release that cannot pin had automatic updates switched off. On again, the user did it there.
        else if (pin.AutomaticPaused && _status.Automatic)
        {
            File.Delete(PinPath);
            return;
        }
        _pin = pin;
        _status = _status with { PinnedBuild = pin.Build, PinnedVersion = pin.Version, Message = PinnedMessage(pin) };
    }

    private void SavePin(VersionPin? pin)
    {
        lock (_automaticGate)
        {
            if (pin == null) File.Delete(PinPath);
            else
            {
                string temporary = PinPath + ".tmp";
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(pin, UpdateJsonContext.Default.VersionPin));
                File.Move(temporary, PinPath, true);
            }
            _pin = pin;
        }
        // Outside the lock: observers of the status run here.
        Set(s => s with { PinnedBuild = pin?.Build, PinnedVersion = pin?.Version });
    }

    /// <summary>Gives back the automatic updates that a pin had to switch off.</summary>
    private void RestoreAutomatic()
    {
        if (_pin is not { AutomaticPaused: true } pin) return;
        SavePin(pin with { AutomaticPaused = false, RestoreAutomatic = false });
        if (pin.RestoreAutomatic) SetAutomatic(true);
    }

    /// <summary>Last step before the installer runs: protects what the other release could lose and keeps it in place.</summary>
    private void PrepareReplacement(UpdateArtifact artifact)
    {
        if (artifact.Build < ReleaseIdentity.Build) BackupData();
        if (artifact.DataFormat != null || _pin is not { AutomaticPaused: false } pin) return;
        bool automatic = Status.Automatic;
        SetAutomatic(false);
        SavePin(pin with { AutomaticPaused = true, RestoreAutomatic = automatic });
    }

    // Settings, address book and permissions are small and have no private keys.
    private void BackupData()
    {
        string profile = Path.GetDirectoryName(_directory)!, backup = Path.Combine(_directory, "backup-" + ReleaseIdentity.Build);
        foreach (string name in new[] { Settings.AppPreferencesStore.FileName, "peers.v2.db", "permissions.json" })
        {
            string source = Path.Combine(profile, name);
            if (!File.Exists(source)) continue;
            Directory.CreateDirectory(backup);
            File.Copy(source, Path.Combine(backup, name), true);
        }
    }

    /// <summary>Stays on a published release, or on the installed one. Installing it is a separate, explicit step.</summary>
    public Task SelectVersionAsync(long build, bool confirmDowngrade = false, CancellationToken token = default) => ChooseAsync(async () =>
    {
        if (build == ReleaseIdentity.Build)
        {
            RestoreAutomatic();
            SavePin(new(build, ReleaseIdentity.Version));
            _available = null;
            _readyPath = null;
            Set(s => s with { Stage = "current", Downloaded = 0, Total = 0, Message = PinnedMessage(_pin!) });
            return;
        }
        var target = (await ReadReleasesAsync(token)).Releases.FirstOrDefault(release => release.Build == build)
            ?? throw new InvalidOperationException("Esa versión ya no está disponible. Actualiza la lista.");
        var version = Describe(target);
        if (!version.Selectable) throw new InvalidOperationException(version.Blocked + ". " + version.Warning);
        if (build < ReleaseIdentity.Build && !confirmDowngrade)
            throw new InvalidOperationException("Confirma que quieres volver a una versión anterior.");
        RestoreAutomatic();
        if (_available?.Build != build) _readyPath = null;
        _available = target;
        SavePin(new(build, target.Version));
        Set(s => s with { Stage = _readyPath == null ? "available" : "ready", Downloaded = 0, Total = 0, Message = PinnedMessage(_pin!) });
    }, token);

    /// <summary>Releases the pin. The next check offers the newest release again.</summary>
    public Task ClearPinAsync(CancellationToken token = default) => ChooseAsync(() =>
    {
        if (_pin == null) return Task.CompletedTask;
        RestoreAutomatic();
        SavePin(null);
        _available = null;
        _readyPath = null;
        Set(s => s with { Stage = "idle", LastCheck = null, Downloaded = 0, Total = 0, Message = "Versión liberada. Buscando nuevas versiones…" });
        return Task.CompletedTask;
    }, token);

    // Whatever was going to happen on its own stops as soon as the user chooses, even in the middle of a download.
    private async Task ChooseAsync(Func<Task> choose, CancellationToken token)
    {
        lock (_automaticGate)
        {
            _choosing++;
            CancelCountdown();
            _interrupt.Cancel();
        }
        try
        {
            if (!await _gate.WaitAsync(TimeSpan.FromSeconds(5), token))
                throw new InvalidOperationException("Espera a que termine la actualización para elegir otra versión.");
            try
            {
                if (Status.Stage == "installing") throw new InvalidOperationException("La instalación ya está en curso.");
                await choose();
            }
            finally { _gate.Release(); }
        }
        finally
        {
            lock (_automaticGate)
                if (--_choosing == 0) _interrupt = new();
        }
    }

    /// <summary>A check with a pinned version: reports what is published, but only ever prepares the chosen one.</summary>
    private async Task ApplyPinAsync(VersionPin pin, UpdateArtifact? latest, Exception? feedError, CancellationToken token)
    {
        if (latest != null) Set(s => s with { LatestVersion = latest.Version, LatestBuild = latest.Build, LatestChannel = latest.Channel });
        if (pin.Build == ReleaseIdentity.Build)
        {
            _available = null;
            _readyPath = null;
            if (latest == null && feedError != null) throw feedError;
            Set(s => s with { Stage = "current", FeedCheckComplete = feedError == null, Downloaded = 0, Total = 0, Message = PinnedMessage(pin) });
            return;
        }
        var target = _available?.Build == pin.Build ? _available : latest?.Build == pin.Build ? latest
            : (await ReadReleasesAsync(token)).Releases.FirstOrDefault(release => release.Build == pin.Build);
        if (target != _available) _readyPath = null;
        _available = target;
        Set(s => target == null
            ? s with { Stage = "error", ErrorKind = "pinned", Message = "No se encuentra la versión fijada (" + pin.Version + "). Quita la fijación o vuelve a buscar." }
            : s with { Stage = _readyPath == null ? "available" : "ready", Message = PinnedMessage(pin) });
    }

    /// <summary>Publishes in the status the releases that can be chosen.</summary>
    public async Task LoadVersionsAsync(CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref _loadingVersions, 1) != 0) return;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
            Set(s => s with { Versions = new(s.Versions?.Items ?? [], Loading: true) });
            var (releases, complete) = await ReadReleasesAsync(linked.Token);
            string channel = Status.Channel;
            var items = releases.Where(release => channel == "beta" || release.Channel == "stable" || release.Build == ReleaseIdentity.Build)
                .Take(MaximumVersions).Select(Describe).ToArray();
            Set(s => s with { Versions = new(items, Message: complete ? null : "No se pudo consultar todo el historial. Puede faltar alguna versión.") });
        }
        catch (OperationCanceledException) { Set(s => s with { Versions = null }); }
        catch (Exception ex)
        {
            Diagnostics.CoreErrorReporter.Report("Lista de versiones", ex);
            Set(s => s with { Versions = new([], Message: "No se pudo leer la lista de versiones.") });
        }
        finally { Interlocked.Exchange(ref _loadingVersions, 0); }
    }

    private ReleaseVersion Describe(UpdateArtifact release)
    {
        bool older = release.Build < ReleaseIdentity.Build, installed = release.Build == ReleaseIdentity.Build;
        string data = installed ? "same"
            : (release.DataFormat ?? 1) < ReleaseIdentity.DataFloor ? "blocked"
            : release.DataFormat == null ? "unknown"
            : release.DataFormat < ReleaseIdentity.DataFormat ? "older" : "same";
        string? blocked = null, warning = null;
        if (older && Status.Platform == "android-arm64")
            (blocked, warning) = ("Android no permite volver atrás",
                "Para bajar de versión habría que desinstalar QuicNet, y al desinstalar se borran todos sus datos. Puedes fijar la versión instalada.");
        else if (data == "blocked")
            (blocked, warning) = ("No puede abrir tus datos", "La versión instalada guarda datos que esa versión no sabe leer.");
        else if (older)
            warning = data switch
            {
                "same" => "Usa el mismo formato de datos, aunque los ajustes añadidos después pueden volver a su valor de origen.",
                "older" => "No conoce parte de lo que guarda la versión actual, como los permisos por contacto.",
                _ => "No se puede comprobar qué entiende de tus datos: puede no conocer los permisos por contacto ni lo añadido después."
            } + " Antes de cambiar se guarda una copia de los ajustes, la agenda y los permisos. Lo más nuevo puede dejar de funcionar con tus contactos.";
        if (blocked == null && !installed && release.DataFormat == null)
            warning = (warning == null ? "" : warning + " ") + "No sabe fijar versiones: se desactivará la actualización automática para que no la sustituya.";
        return new(release.Version, release.Build, release.Channel, release.PublishedAt, release.Compressed?.Size ?? release.Size,
            data, blocked == null, blocked, warning);
    }

    /// <summary>
    /// Every release with a valid signature that this device knows about: the published index, the current feeds, the frozen
    /// bridge and what was seen before. Each one is verified by itself, so the CDN can hide releases but not invent them.
    /// </summary>
    private async Task<(List<UpdateArtifact> Releases, bool Complete)> ReadReleasesAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        // Within what the page waits for an answer.
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        bool complete = true;
        var directory = new Uri(ReleaseIdentity.FeedUrl);
        string[] names = [IndexName, "latest-v2.json", "latest-v2-beta.json", "latest-beta.json", "latest.json"];
        var downloads = await Task.WhenAll(names.Select(async name =>
        {
            try { return (Name: name, Bytes: await FetchAsync(new Uri(directory, name), name == IndexName ? MaximumIndexBytes : UpdateManifest.MaximumManifestBytes, timeout.Token)); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException ||
                ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                complete = false;
                return (Name: name, Bytes: (byte[]?)null);
            }
        }));
        token.ThrowIfCancellationRequested();

        var envelopes = new List<byte[]>();
        foreach (var (name, bytes) in downloads)
        {
            if (bytes == null) continue;
            if (name != IndexName) { envelopes.Add(bytes); continue; }
            try
            {
                using var index = JsonDocument.Parse(bytes);
                foreach (var entry in index.RootElement.GetProperty("releases").EnumerateArray().Take(MaximumVersions * 2))
                    envelopes.Add(Encoding.UTF8.GetBytes(entry.GetRawText()));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { complete = false; }
        }
        if (Directory.Exists(HistoryDirectory))
            foreach (string file in Directory.EnumerateFiles(HistoryDirectory, "*.json"))
                try
                {
                    if (new FileInfo(file).Length <= UpdateManifest.MaximumManifestBytes) envelopes.Add(await File.ReadAllBytesAsync(file, token));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var releases = envelopes.Select(ReadRelease).OfType<UpdateArtifact>()
            .Where(release => release.Build >= ReleaseIdentity.OldestPinnableBuild)
            .GroupBy(release => release.Build).Select(group => group.OrderBy(release => release.Channel == "stable" ? 0 : 1).First())
            .OrderByDescending(release => release.Build).ToList();
        return (releases, complete);
    }

    private UpdateArtifact? ReadRelease(byte[] envelope)
    {
        try
        {
            string channel = UpdateManifest.ClaimedChannel(envelope);
            return UpdateManifest.ParseWithAnchor(envelope, new Uri(ReleaseIdentity.GetFeedUrl(channel)), Status.Platform, _publicKey, channel, _anchor);
        }
        // Wrong signature, unsigned legacy manifest or no package for this platform: it is simply not offered.
        catch (Exception ex) when (ex is InvalidDataException or JsonException or KeyNotFoundException or FormatException or
            InvalidOperationException or CryptographicException or ArgumentException) { return null; }
    }

    private async Task<byte[]?> FetchAsync(Uri url, int limit, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url + "?check=" + (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60).ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(token);
        return await ReadLimitedAsync(input, limit, token);
    }

    /// <summary>The signed manifest of a release already seen, for whoever has to check it again.</summary>
    internal static string EnvelopePath(string updates, UpdateArtifact release) => Path.Combine(updates, "history",
        release.Build.ToString("D10", System.Globalization.CultureInfo.InvariantCulture) + "-" + release.Channel + ".json");

    /// <summary>Keeps the signed manifest of every release seen, so that it can be chosen after the feed moves on.</summary>
    private void Remember(byte[] envelope, UpdateArtifact release)
    {
        try
        {
            string path = EnvelopePath(_directory, release);
            if (File.Exists(path)) return;
            Directory.CreateDirectory(HistoryDirectory);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, envelope);
            File.Move(temporary, path, true);
            foreach (string old in Directory.GetFiles(HistoryDirectory, "*.json").Order(StringComparer.Ordinal).SkipLast(MaximumVersions))
                File.Delete(old);
        }
        // History is a convenience: it never gets in the way of updating.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
