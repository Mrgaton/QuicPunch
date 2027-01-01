using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuicNet.Updates;

[JsonSerializable(typeof(UpdateStatus))]
internal partial class UpdateJsonContext : JsonSerializerContext { }

public sealed partial class AutoUpdateService : IDisposable
{
    private static readonly TimeSpan RequiredIdleTime = TimeSpan.FromMinutes(5);
    private readonly HttpClient _http;
    private readonly string _directory, _settings, _channelSettings, _publicKey;
    private readonly byte[] _anchor;
    internal sealed record TrustedKeys(string RsaPem, byte[] MlDsa65);
    private readonly Func<string, UpdateArtifact, bool, Task<bool>> _installer;
    private readonly Func<string, UpdateArtifact, bool, Task<bool>>? _userInstaller;
    private readonly Func<TimeSpan?>? _getIdleTime;
    private readonly Func<UpdateArtifact, bool>? _canStartAutomaticInstallation;
    private readonly string? _manualInstallationMessage;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private long _lastCheckTimestamp;
    private UpdateArtifact? _available;
    private string? _readyPath;
    private readonly object _stateGate = new();
    private readonly object _automaticGate = new();
    private UpdateStatus _status;
    public UpdateStatus Status { get { lock (_stateGate) return _status; } }
    public event Action? StatusChanged;
    private void Set(Func<UpdateStatus, UpdateStatus> update)
    {
        lock (_stateGate)
        {
            var next = update(_status);
            if (next.Stage != "error" && next.ErrorKind != null) next = next with { ErrorKind = null };
            if (next.Stage != "downloading" && next.DownloadPhase != null) next = next with { DownloadPhase = null };
            if (next.Stage != "ready" && next.RestartInSeconds != null) next = next with { RestartInSeconds = null };
            if (next == _status) return;
            _status = next with { Revision = _status.Revision + 1 };
        }
        foreach (Action observer in StatusChanged?.GetInvocationList() ?? [])
            try { observer(); } catch { /* A UI observer cannot interrupt an update. */ }
    }
    private void ReportUpdateError(Exception error)
    {
        string? torProblem = error is HttpRequestException ? QuicPunch.SecureNetwork.EgressProblem : null;
        string kind = error switch
        {
            _ when torProblem != null => "tor",
            InvalidDataException or CryptographicException or JsonException => "verification",
            UnauthorizedAccessException => "permission",
            HttpRequestException or OperationCanceledException => "network",
            _ when Status.Stage == "downloading" => "download",
            _ => "installation"
        };
        if (kind == "verification") _readyPath = null;
        Set(s => s with { Stage = "error", ErrorKind = kind, Message = error is OperationCanceledException
            ? "El servidor no respondió a tiempo." : torProblem ?? error.Message });
    }

    public string? ReadyPath => _readyPath;
    public void ResetInstallAttempt()
    {
        Set(s => s.Stage == "installing" && _readyPath != null
            ? s with { Stage = "ready", Message = "Actualización lista. Puedes volver a abrir el instalador." } : s);
    }

    public AutoUpdateService(string directory, string platform,
        Func<string, UpdateArtifact, bool, Task<bool>> installer, HttpMessageHandler? handler = null, string? publicKey = null,
        Func<TimeSpan?>? getIdleTime = null, Func<UpdateArtifact, bool>? canStartAutomaticInstallation = null,
        string? executablePath = null, Func<string, UpdateArtifact, bool, Task<bool>>? userInstaller = null,
        string? manualInstallationMessage = null)
        : this(directory, platform, installer, handler, new TrustedKeys(publicKey ?? UpdateManifest.ReadPublicKey(), UpdateManifest.ReleaseAnchor),
            getIdleTime, canStartAutomaticInstallation, executablePath, userInstaller, manualInstallationMessage) { }

    internal AutoUpdateService(string directory, string platform,
        Func<string, UpdateArtifact, bool, Task<bool>> installer, HttpMessageHandler? handler, TrustedKeys keys,
        Func<TimeSpan?>? getIdleTime = null, Func<UpdateArtifact, bool>? canStartAutomaticInstallation = null,
        string? executablePath = null, Func<string, UpdateArtifact, bool, Task<bool>>? userInstaller = null,
        string? manualInstallationMessage = null)
    {
        _directory = Path.Combine(directory, "updates");
        Directory.CreateDirectory(_directory);
        _settings = Path.Combine(_directory, "automatic.txt");
        _channelSettings = Path.Combine(_directory, "channel.txt");
        bool automatic = !File.Exists(_settings) || File.ReadAllText(_settings).Trim() != "false";
        string channel = File.Exists(_channelSettings) ? File.ReadAllText(_channelSettings).Trim() : ReleaseIdentity.Channel;
        if (!ReleaseIdentity.IsValidChannel(channel)) channel = "stable";
        _status = new(ReleaseIdentity.Version, ReleaseIdentity.Build, platform, automatic,
            Channel: channel, CurrentChannel: ReleaseIdentity.Channel)
        {
            ExecutablePath = executablePath,
            CanInstallForUser = userInstaller != null,
            LastInstallResult = ReadInstallResult()
        };
        LoadPin();
        // Enrollment must survive installing a stable binary on a beta device,
        // including when the user has never touched the channel selector.
        if (!File.Exists(_channelSettings) || File.ReadAllText(_channelSettings).Trim() != channel) PersistChannel(channel);
        _installer = installer;
        _userInstaller = userInstaller;
        _getIdleTime = getIdleTime;
        _canStartAutomaticInstallation = canStartAutomaticInstallation;
        _manualInstallationMessage = manualInstallationMessage;
        _publicKey = keys.RsaPem;
        _anchor = keys.MlDsa65;
        _http = new HttpClient(handler ?? global::QuicPunch.SecureNetwork.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan }; // Each request sets its own limit.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("QuicNet/" + ReleaseIdentity.Version);
    }

    private string? ReadInstallResult()
    {
        string file = Path.Combine(_directory, "install-result.txt");
        try { return File.Exists(file) ? File.ReadAllText(file) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public void ReportDesktopStartup()
    {
        Set(s => s with { LastInstallResult = $"QuicNet {s.CurrentVersion} · compilación {s.CurrentBuild} se abrió correctamente." });
    }

    public void SetAutomatic(bool enabled)
    {
        lock (_automaticGate)
        {
            if (!enabled) CancelCountdown();
            // A choice made here replaces the one a pin made on its own.
            if (_pin is { AutomaticPaused: true } pin) SavePin(pin with { AutomaticPaused = false, RestoreAutomatic = false });
            string temporary = _settings + ".tmp";
            File.WriteAllText(temporary, enabled ? "true" : "false");
            File.Move(temporary, _settings, true);
            Set(s => s with { Automatic = enabled, Message = !enabled && s.Stage == "available"
                ? "Actualización disponible. Puedes instalarla cuando quieras."
                : !enabled && s.Stage == "ready" ? "Actualización verificada. Puedes instalarla cuando quieras." : s.Message });
        }
    }

    public async Task SetChannelAsync(string channel, CancellationToken token = default)
    {
        if (!ReleaseIdentity.IsValidChannel(channel)) throw new ArgumentException("Elige el canal estable o beta.");
        if (!await _gate.WaitAsync(0, token)) throw new InvalidOperationException("Espera a que termine la actualización para cambiar de canal.");
        try
        {
            if (Status.Stage == "installing") throw new InvalidOperationException("La instalación ya está en curso.");
            if (Status.Channel == channel) return;
            CancelCountdown();
            PersistChannel(channel);
            // A previously downloaded package must never be installed after switching feeds.
            _available = null;
            _readyPath = null;
            Set(s => s with { Channel = channel, Stage = "idle", LatestVersion = null, LatestBuild = null, LatestChannel = null,
                Downloaded = 0, Total = 0, LastCheck = null, Versions = null, Message = "Canal cambiado. Buscando nuevas versiones…" });
        }
        finally { _gate.Release(); }
    }

    private void PersistChannel(string channel)
    {
        string temporary = _channelSettings + ".tmp";
        File.WriteAllText(temporary, channel);
        File.Move(temporary, _channelSettings, true);
    }

    private async Task<(UpdateArtifact? Artifact, Exception? Error)> ReadFeedAsync(string channel, CancellationToken token)
    {
        try
        {
            string feedUrl = ReleaseIdentity.GetFeedUrl(channel);
            using var request = new HttpRequestMessage(HttpMethod.Get, feedUrl + "?check=" + (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60).ToString(System.Globalization.CultureInfo.InvariantCulture));
            // Avoid the CDN's immutable cache without sending its challenge-triggering no-cache header.
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.NotFound) return (null, null);
            response.EnsureSuccessStatusCode();
            using var input = await response.Content.ReadAsStreamAsync(token);
            byte[] bytes = await ReadLimitedAsync(input, UpdateManifest.MaximumManifestBytes, token);
            // Each feed retains its own signed channel identity, even for beta subscribers.
            var release = UpdateManifest.ParseWithAnchor(bytes, new Uri(feedUrl), Status.Platform, _publicKey, channel, _anchor);
            Remember(bytes, release);
            return (release, null);
        }
        catch (Exception ex) { return (null, ex); }
    }

    /// <param name="startupUpdate">False right after installing an update, which must first prove that it opens.</param>
    public void Start(CancellationToken lifetime, bool startupUpdate = true)
    {
        _ = RunAsync(lifetime, startupUpdate);
    }

    private async Task RunAsync(CancellationToken lifetime, bool startupUpdate)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, _stop.Token);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), linked.Token);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            do
            {
                var status = Status;
                if (!status.Automatic || status.Stage == "installing") continue;
                var interval = status.Stage == "error" ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(15);
                startupUpdate &= WithinStartupWindow;
                bool due = status.LastCheck == null || Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastCheckTimestamp)) >= interval;
                if (due) await CheckAsync(!startupUpdate, linked.Token);
                if (startupUpdate)
                {
                    startupUpdate = !await TryStartupUpdateAsync(linked.Token);
                    if (!startupUpdate) await TryInstallAutomaticallyAsync(linked.Token);
                }
                else if (!due && status.Stage is "available" or "ready")
                    await TryInstallAutomaticallyAsync(linked.Token);
            } while (await timer.WaitForNextTickAsync(linked.Token));
        }
        catch (OperationCanceledException) { }
    }

    public async Task CheckAsync(bool installAutomatically = false, CancellationToken token = default)
    {
        if (!await _gate.WaitAsync(0, token)) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        try
        {
            if (Status.Stage == "installing") return;
            Interlocked.Exchange(ref _lastCheckTimestamp, Stopwatch.GetTimestamp());
            Set(s => s with { Stage = "checking", Message = "Buscando actualizaciones…", LastCheck = DateTimeOffset.UtcNow });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            string[] channels = Status.Channel == "beta" ? ["stable", "beta"] : ["stable"];
            var results = await Task.WhenAll(channels.Select(channel => ReadFeedAsync(channel, timeout.Token)));
            linked.Token.ThrowIfCancellationRequested();
            var candidate = results.Where(result => result.Artifact != null).Select(result => result.Artifact!)
                .OrderByDescending(artifact => artifact.Build).ThenBy(artifact => artifact.Channel == "stable" ? 0 : 1).FirstOrDefault();
            if (_pin is { } pin)
            {
                await ApplyPinAsync(pin, candidate, results.Select(result => result.Error).FirstOrDefault(error => error != null), linked.Token);
                return;
            }
            // A newer release replaces a pending beta. An offline/older feed must
            // still preserve a package whose download has already been verified.
            if (_readyPath != null && _available != null && (candidate == null || candidate.Build < _available.Build || candidate == _available))
            {
                Set(s => s with { Stage = "ready", Message = "Actualización verificada y lista para instalar." });
                if (installAutomatically) await InstallAutomaticallyCoreAsync(linked.Token);
                return;
            }
            if (candidate == null)
            {
                _available = null;
                if (results.Any(result => result.Error != null)) throw results.First(result => result.Error != null).Error!;
                Set(s => s with { Stage = "current", FeedCheckComplete = true, LatestVersion = null, LatestBuild = null, LatestChannel = null, Downloaded = 0, Total = 0,
                    Message = "Todavía no hay versiones publicadas para este canal." });
                return;
            }
            if (candidate != _available)
            {
                _readyPath = null;
                Set(s => s with { Downloaded = 0, Total = 0 });
            }
            _available = candidate;
            Set(s => s with { LatestVersion = _available.Version, LatestBuild = _available.Build, LatestChannel = _available.Channel });
            // Build is monotonically increasing across PC and Android; CDN rollback cannot downgrade clients.
            if (_available.Build <= ReleaseIdentity.Build)
            {
                _available = null;
                Set(s => s with { Stage = "current", FeedCheckComplete = results.All(result => result.Error == null),
                    Message = "No hay una actualización posterior.", Downloaded = 0, Total = 0 });
                return;
            }
            Set(s => s with { Stage = "available", Message = "Hay una actualización disponible." });
            if (installAutomatically) await InstallAutomaticallyCoreAsync(linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Diagnostics.CoreErrorReporter.Report("Búsqueda de actualizaciones", ex);
            ReportUpdateError(ex);
        }
        finally { _gate.Release(); }
    }

    internal async Task TryInstallAutomaticallyAsync(CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        if (!await _gate.WaitAsync(0, linked.Token)) return;
        try { await InstallAutomaticallyCoreAsync(linked.Token); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Diagnostics.CoreErrorReporter.Report("Actualización automática", ex);
            ReportUpdateError(ex);
        }
        finally { _gate.Release(); }
    }

    private async Task InstallAutomaticallyCoreAsync(CancellationToken token)
    {
        if (_available == null || Held || !Status.Automatic || Status.Stage == "installing") return;
        if (File.Exists(FailedMarker(_available)))
        {
            Set(s => s with { Stage = "error", ErrorKind = "installation", Message = "La instalación anterior falló. Se conserva la versión actual; espera otra publicación o pulsa Instalar para reintentar." });
            return;
        }
        if (_readyPath == null)
        {
            if (!CanApplyAutomatically())
            {
                SetWaitingForIdle();
                return;
            }
            await DownloadCoreAsync(token);
        }
        if (Held || !Status.Automatic) return;
        if (_canStartAutomaticInstallation?.Invoke(_available) == false)
        {
            Set(s => s with { Stage = "ready", Message = _manualInstallationMessage ?? "Actualización verificada. Pulsa Instalar para completarla en Android." });
            return;
        }
        await InstallCoreAsync(true, token);
    }

    private string FailedMarker(UpdateArtifact artifact) =>
        Path.Combine(_directory, "release-" + artifact.Build + UpdateManifest.PlatformExtension(Status.Platform) + ".failed");

    internal bool CanApplyAutomatically() => Status.Automatic && !Held && !DeviceBusy &&
        ((_startupApproved && WithinStartupWindow) || _getIdleTime?.Invoke() >= RequiredIdleTime);

    internal bool TryCommitAutomaticInstallation(Action commit)
    {
        lock (_automaticGate)
        {
            if (!CanApplyAutomatically()) return false;
            commit();
            Set(s => s with { Stage = "installing", Message = "Android está aplicando la actualización…" });
            return true;
        }
    }

    private void SetWaitingForIdle()
    {
        if (Held) return;
        Set(s => !s.Automatic
            ? (_readyPath == null ? s : s with { Stage = "ready", Message = "Actualización verificada. Puedes instalarla cuando quieras." })
            : s with { Stage = _readyPath == null ? "available" : "ready", Message = _readyPath == null
            ? "Actualización disponible. Se descargará tras 5 minutos de inactividad, sin llamadas en curso."
            : "Actualización verificada. Se instalará cuando el dispositivo vuelva a estar inactivo y no haya llamadas en curso." });
    }

    public Task InstallAsync(CancellationToken token = default) => InstallManualAsync(null, token);

    internal async Task InstallManualAsync(Action? endCalls, CancellationToken token = default, bool forUser = false)
    {
        CancelCountdown();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        try { await _gate.WaitAsync(linked.Token); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { return; }
        try
        {
            if (Status.Stage == "installing") return;
            if (forUser && _userInstaller == null) throw new InvalidOperationException("No está disponible la instalación para tu usuario.");
            if (_available == null) throw new InvalidOperationException("Comprueba primero si hay una actualización disponible.");
            // Only the pinned release, if there is one; otherwise only a newer one.
            if (_pin is { } pin ? _available.Build != pin.Build : _available.Build <= ReleaseIdentity.Build)
                throw new InvalidOperationException("La actualización preparada no es la versión elegida. Vuelve a buscar.");
            if (_readyPath == null) await DownloadCoreAsync(linked.Token);
            await InstallCoreAsync(false, linked.Token, endCalls, forUser ? _userInstaller : null);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Diagnostics.CoreErrorReporter.Report("Instalación de actualización", ex);
            ReportUpdateError(ex);
        }
        finally { _gate.Release(); }
    }

    private async Task DownloadCoreAsync(CancellationToken token)
    {
        var interrupt = _interrupt.Token;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, interrupt);
        try { await DownloadPackageAsync(linked.Token); }
        // The user is choosing a version: the part received stays and nothing else follows.
        catch (OperationCanceledException) when (interrupt.IsCancellationRequested && !token.IsCancellationRequested)
        { Set(s => s with { Stage = "available", Message = "Descarga detenida." }); }
    }

    private async Task DownloadPackageAsync(CancellationToken token)
    {
        var artifact = _available!;
        string destination = Path.Combine(_directory, "release-" + artifact.Build + UpdateManifest.PlatformExtension(Status.Platform));
        string temporary = destination + ".partial";
        string wirePath = artifact.Compressed == null ? temporary : temporary + ".zst";
        var wire = artifact.Compressed is { } compressed ? artifact with { Url = compressed.Url, Sha256 = compressed.Sha256, Sha3_384 = compressed.Sha3_384, Size = compressed.Size, Compressed = null } : artifact;
        Set(s => s with { Stage = "downloading", Downloaded = 0, Total = wire.Size, Message = "Descargando actualización…" });
        try
        {
            if (File.Exists(destination))
            {
                try
                {
                    await UpdateManifest.VerifyFileAsync(destination, artifact, token);
                    _readyPath = destination;
                    Set(s => s with { Stage = "ready", Downloaded = wire.Size, Message = "Actualización verificada y lista para instalar." });
                    return;
                }
                catch (InvalidDataException) { File.Delete(destination); }
            }
            await ReceiveAsync(wire, wirePath, token);
            await UpdateManifest.VerifyFileAsync(wirePath, wire, token);
            if (artifact.Compressed != null)
            {
                Set(s => s with { DownloadPhase = "verifying", Message = "Descomprimiendo y verificando en este dispositivo…" });
                await UpdateCompression.DecompressAsync(wirePath, temporary, artifact.Size,
                    hash => UpdateManifest.VerifyHash(hash, artifact.Sha256), token);
                await UpdateManifest.VerifyFileAsync(temporary, artifact, token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, true);
            _readyPath = destination;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException or IOException && ex is not InvalidDataException)
        {
            // The part already received stays for the next attempt; the hashes decide in the end whether it was good.
            if (wirePath != temporary && File.Exists(temporary)) File.Delete(temporary);
            throw;
        }
        catch { DeleteWork(); throw; }
        DeleteWork();
        void DeleteWork() { foreach (string file in new[] { temporary, wirePath }) if (File.Exists(file)) File.Delete(file); }
        Set(s => s with { Stage = "ready", Message = "Actualización verificada y lista para instalar." });
    }

    private static readonly TimeSpan DownloadStall = TimeSpan.FromSeconds(60);

    /// <summary>Downloads what is missing. A slow line may take as long as it needs, provided that data keeps arriving.</summary>
    private async Task ReceiveAsync(UpdateArtifact wire, string path, CancellationToken token)
    {
        foreach (string old in Directory.EnumerateFiles(_directory, "release-*.partial*"))
            if (!string.Equals(old, path, StringComparison.OrdinalIgnoreCase)) try { File.Delete(old); } catch (IOException) { }
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            long total = File.Exists(path) ? new FileInfo(path).Length : 0;
            if (total > wire.Size) { File.Delete(path); total = 0; }
            bool resumed = total > 0;
            if (total < wire.Size)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, wire.Url);
                if (resumed) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(total, null);
                stall.CancelAfter(DownloadStall);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                response.EnsureSuccessStatusCode();
                bool partial = resumed && response.StatusCode == System.Net.HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From == total;
                if (!partial) { total = 0; resumed = false; } // The server sent the whole file.
                if (response.Content.Headers.ContentLength is long size && size != wire.Size - total)
                    throw new InvalidDataException("El tamaño publicado no coincide con la descarga.");
                using var input = await response.Content.ReadAsStreamAsync(stall.Token);
                await using var output = new FileStream(path, partial ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
                byte[] buffer = new byte[65536];
                while (true)
                {
                    stall.CancelAfter(DownloadStall);
                    int count = await input.ReadAsync(buffer, stall.Token);
                    if (count == 0) break;
                    total += count;
                    if (total > wire.Size) throw new InvalidDataException("La descarga supera el tamaño firmado.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    Set(s => s with { Downloaded = total });
                }
                await output.FlushAsync(token);
            }
            if (total != wire.Size) throw new IOException("La descarga se cortó antes de terminar. Continuará por donde iba.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("La descarga lleva un minuto sin recibir datos. Continuará por donde iba."); }
    }

    private async Task InstallCoreAsync(bool automatic, CancellationToken token, Action? endCalls = null,
        Func<string, UpdateArtifact, bool, Task<bool>>? installer = null)
    {
        if (_readyPath == null || _available == null) return;
        if (automatic && !CanApplyAutomatically())
        {
            SetWaitingForIdle();
            return;
        }
        await UpdateManifest.VerifyFileAsync(_readyPath, _available, token);
        token.ThrowIfCancellationRequested();
        endCalls?.Invoke();
        if (!automatic && !QuicNet.Protocols.VoiceCallHandler.ActiveCalls.IsEmpty)
        {
            SetWaitingForCalls();
            return;
        }
        Set(s => s with { Stage = "ready", Message = "Actualización verificada. Preparando instalación…" });
        Task<bool>? installation;
        lock (_automaticGate)
        {
            token.ThrowIfCancellationRequested();
            // A confirmed preference change and the installer handoff must be ordered.
            if (automatic && !CanApplyAutomatically()) installation = null;
            else
            {
                PrepareReplacement(_available);
                installation = (installer ?? _installer)(_readyPath, _available, automatic);
            }
        }
        if (installation == null)
        {
            SetWaitingForIdle();
            return;
        }
        bool started = await installation;
        if (!automatic && !started && !QuicNet.Protocols.VoiceCallHandler.ActiveCalls.IsEmpty)
        {
            SetWaitingForCalls();
            return;
        }
        if (automatic && !started && !CanApplyAutomatically())
        {
            SetWaitingForIdle();
            return;
        }
        Set(s => s with { Stage = started ? "installing" : "ready", Message = started
            ? (Status.Platform != "android-arm64" ? "Reiniciando para actualizar…" : automatic ? "Android está aplicando la actualización…" : "Completa la instalación en Android.")
            : "Actualización verificada. Puedes pulsar Instalar para reintentar." });
    }

    internal void SetWaitingForCalls() => Set(s => s with
    {
        Stage = "ready",
        Message = "Hay una llamada en curso. Pulsa Instalar actualización para elegir si quieres finalizarla."
    });

    internal static async Task<byte[]> ReadLimitedAsync(Stream input, int limit, CancellationToken token)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("Respuesta demasiado grande.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public void Dispose() { _stop.Cancel(); /* In-flight requests observe cancellation before the loop exits. */ }
}
