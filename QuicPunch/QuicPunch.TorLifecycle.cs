using QuicPunch.Discovery;
using QuicPunch.Discovery.PortMapping;
using QuicPunch.Helpers;
using QuicPunch.PacketHandler;
using QuicPunch.Security;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunch
{
    // Tor startup and shutdown.
    public partial class QuicPunch
    {
        private readonly SemaphoreSlim _torLifecycleLock = new(1, 1);
        private CancellationTokenSource? _torLoopCts;
        private Task? _torAcceptLoopTask;
        private readonly ConcurrentDictionary<Guid, Task> _torReceiveLoopTasks = new();
        internal event Action? TorBootstrapChanged;

        public Task StartTorAsync(int virtualPort = 0, TorRuntimeOptions? options = null, TorManager? existingTorManager = null, CancellationToken cancellationToken = default) =>
            StartTorAsync(virtualPort, options, existingTorManager, cancellationToken, default);

        internal async Task StartTorAsync(int virtualPort, TorRuntimeOptions? options, TorManager? existingTorManager,
            CancellationToken cancellationToken, CancellationToken startupCancellation, TorTransportMode? transportMode = null)
        {
            EnsureStarted();
            using var start = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, startupCancellation);
            // A Tor lent by the caller is not ours to start again.
            _torStart = (virtualPort, options, transportMode, cancellationToken);
            _torKeeper.Want(existingTorManager == null);
            await _torLifecycleLock.WaitAsync(start.Token).ConfigureAwait(false);
            try
            {
                EnsureStarted();
                if (IsTorStarted)
                    return;
                TorLastError = null;
                TorDownloadRequired = false;
                await StartTorCoreAsync(virtualPort, options, existingTorManager, cancellationToken, startupCancellation, transportMode).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (start.IsCancellationRequested || LifecycleToken.IsCancellationRequested)
            {
                _torKeeper.Want(false);
                await StopTorCoreAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                await StopTorCoreAsync().ConfigureAwait(false);
                ReportTorFailure(ex);
                throw;
            }
            finally
            {
                _torLifecycleLock.Release();
            }
        }

        private void ReportTorFailure(Exception ex)
        {
            TorLastError = ex.Message;
            TorDownloadRequired = ex is TorDownloadRequiredException;
            TorBootstrapStatus = $"Failed: {ex.Message}";
        }

        public TorRuntimeOptions? DefaultTorRuntimeOptions { get; set; }

        /// <summary>Set once the user accepts that downloading Tor needs a direct connection. It lasts until QuicNet closes.</summary>
        public bool AllowTorDownload { get; set; }
        public bool TorDownloadRequired { get; private set; }

        /// <summary>What to tell the user when something needs Tor and it is not ready.</summary>
        internal string TorUnavailableReason => !string.IsNullOrEmpty(TorLastError) ? "Tor no pudo iniciarse: " + TorLastError
            : TorManager != null || _torLifecycleLock.CurrentCount == 0 ? $"Tor todavía está conectando ({TorBootstrapProgress} %). Espera a que termine e inténtalo de nuevo."
            : "Tor no está iniciado. Actívalo en Ajustes → Conexión y Tor.";

        private async Task StartTorCoreAsync(int virtualPort, TorRuntimeOptions? options, TorManager? existingTorManager,
            CancellationToken cancellationToken, CancellationToken startupCancellation, TorTransportMode? transportMode)
        {
            options ??= DefaultTorRuntimeOptions;
            QuicPunchLog.Info("[TOR SERVER] Initializing Tor runtime...");

            try { _torLoopCts?.Cancel(); _torLoopCts?.Dispose(); } catch { }
            _torLoopCts = CancellationTokenSource.CreateLinkedTokenSource(LifecycleToken, cancellationToken);
            CancellationToken torToken = _torLoopCts.Token;
            await using var cancelStartup = startupCancellation.UnsafeRegister(static source => ((CancellationTokenSource)source!).Cancel(), _torLoopCts);
            torToken.ThrowIfCancellationRequested();

            Directory.CreateDirectory(NodeAppDataPath);
            string identityPath = Path.Combine(NodeAppDataPath, "tor_identity.key");

            if (File.Exists(identityPath))
            {
                try
                {
                    string keyBase64 = await File.ReadAllTextAsync(identityPath, torToken).ConfigureAwait(false);
                    TorIdentity = TorIdentity.FromPrivateKeyBase64(keyBase64);
                    // Earlier versions left it readable by other users of the computer.
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(identityPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception ex) when (!torToken.IsCancellationRequested)
                {
                    // A new identity is a new .onion address: every contact would lose this device. Keep the file for recovery.
                    throw new InvalidDataException($"No se pudo leer la identidad de Tor en {identityPath}. Restaura ese archivo desde una copia, " +
                        "o apártalo si prefieres una dirección nueva y volver a invitar a tus contactos.", ex);
                }
            }
            else
            {
                TorIdentity = TorIdentity.CreateRandom();
                await SaveTorIdentityAsync(identityPath, TorIdentity, torToken).ConfigureAwait(false);
            }

            int resolvedPort = virtualPort > 0
                ? virtualPort
                : Utilities.GetDeterministicPortFromCertHash(TorCertManager.CertPublicHash);

            if (existingTorManager != null)
            {
                TorManager = existingTorManager;
                _ownsTorManager = false;
            }
            else
            {
                var runtimeOptions = options != null
                    ? new TorRuntimeOptions
                    {
                        AllowDownload = AllowTorDownload || options.AllowDownload,
                        ExecutablePath = options.ExecutablePath,
                        DataDirectory = options.DataDirectory ?? Path.Combine(NodeAppDataPath, "TorData"),
                        InstallDirectory = options.InstallDirectory,
                        SocksPort = options.SocksPort,
                        ControlPort = options.ControlPort,
                        TransportMode = transportMode ?? options.TransportMode,
                        StartupTimeout = options.StartupTimeout,
                        BootstrapTimeout = options.BootstrapTimeout,
                        TierBootstrapTimeout = options.TierBootstrapTimeout,
                        ShutdownTimeout = options.ShutdownTimeout,
                        AdditionalTorrcLines = options.AdditionalTorrcLines,
                        CustomBridges = options.CustomBridges
                    }
                    : new TorRuntimeOptions
                    {
                        AllowDownload = AllowTorDownload,
                        DataDirectory = Path.Combine(NodeAppDataPath, "TorData"),
                        TransportMode = transportMode ?? TorTransportMode.AutoCascade
                    };

                var trm = new TorRuntimeManager(runtimeOptions);
                TorBootstrapStatus = "Bootstrapping...";
                TorBootstrapProgress = 0;
                trm.LogLine += (line) =>
                {
                    if (line.Contains("Bootstrapped ", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf("Bootstrapped ", StringComparison.OrdinalIgnoreCase);
                        string progress = line[idx..];
                        TorBootstrapStatus = $"{trm.ActiveTransport}: {progress}";
                        var match = System.Text.RegularExpressions.Regex.Match(line, @"\b(\d{1,3})%");
                        if (match.Success && int.TryParse(match.Groups[1].Value, out int pVal) && pVal != TorBootstrapProgress)
                        {
                            TorBootstrapProgress = pVal;
                            TorBootstrapChanged?.Invoke();
                        }
                        WriteLine($"[TOR SERVER] [{trm.ActiveTransport}] {progress}");
                    }
                    else if (line.Contains("Cascading to ", StringComparison.OrdinalIgnoreCase) ||
                             line.Contains("Attempting connection via ", StringComparison.OrdinalIgnoreCase))
                    {
                        TorBootstrapStatus = line.Trim();
                        TorBootstrapProgress = 0;
                        TorBootstrapChanged?.Invoke();
                        WriteLine($"[TOR SERVER] {line.Trim()}");
                    }
                };

                try { await trm.StartAsync(torToken).ConfigureAwait(false); }
                catch { await trm.DisposeAsync().ConfigureAwait(false); throw; }
                TorManager = new TorManager(trm, ownsRuntime: true);
                _ownsTorManager = true;
            }

            TorHub = await TorPeerTransportHub.CreateAsync(TorManager, TorIdentity, resolvedPort, torToken).ConfigureAwait(false);

            TorOnionAddress = TorHub.OnionAddress;
            TorCurrentPeer.OnionAddress = TorHub.OnionAddress;
            TorCurrentPeer.PortArray = [(ushort)resolvedPort];
            TorCurrentPeer.ConnectionFlags.PortMode = PortMode.Single;
            TorCurrentPeer.ConnectionFlags.IsTor = true;
            InvalidateTokenCache();
            TorBootstrapProgress = 100;
            TorBootstrapStatus = $"Active (100%) [{TorManager.ActiveTransport}]";
            TorLastError = null;
            WriteLine($"[TOR SERVER] Hidden Service active at: {TorOnionAddress}:{resolvedPort} (via {TorManager.ActiveTransport})");

            _torAcceptLoopTask = Task.Run(() => AcceptTorLoopAsync(torToken), CancellationToken.None);

            if (Discovery.TorNostrDiscoveryEnabled && IsStarted)
            {
                try
                {
                    await Discovery.StartTorNostrDiscoveryAsync(torToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    QuicPunchLog.Info($"[NOSTR-TOR] Discovery start warning: {ex.Message}");
                }
            }
            if (IsStarted) await Discovery.StartPoolsAsync(tor: true, torToken).ConfigureAwait(false);
            // Superseding an operation can interrupt bootstrap, but cannot stop an already-started service.
            await cancelStartup.DisposeAsync().ConfigureAwait(false);
            torToken.ThrowIfCancellationRequested();
        }

        private static async Task SaveTorIdentityAsync(string path, TorIdentity identity, CancellationToken token)
        {
            string temporary = path + ".tmp";
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Options = FileOptions.WriteThrough | FileOptions.Asynchronous };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                File.Delete(temporary);
                await using (var file = new FileStream(temporary, options))
                {
                    await file.WriteAsync(Encoding.ASCII.GetBytes(identity.PrivateKeyBase64), token).ConfigureAwait(false);
                    file.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }

        public async Task StopTorAsync()
        {
            _torKeeper.Want(false);
            await _torLifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopTorCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _torLifecycleLock.Release();
            }
        }

        private async Task StopTorCoreAsync()
        {
            TorBootstrapStatus = "Stopping...";
            try { await Discovery.StopTorNostrDiscoveryAsync().ConfigureAwait(false); } catch { }
            try { await Discovery.StopPoolsAsync(tor: true).ConfigureAwait(false); } catch { }
            try { _torLoopCts?.Cancel(); } catch { }
            await CloseTransportSessionsAsync(TransportType.Tor).ConfigureAwait(false);
            if (TorHub != null)
            {
                try { await TorHub.DisposeAsync().ConfigureAwait(false); } catch { }
                TorHub = null;
            }
            if (TorManager != null)
            {
                if (_ownsTorManager) { try { await TorManager.DisposeAsync().ConfigureAwait(false); } catch { } }
                _ownsTorManager = false;
                TorManager = null;
            }
            await AwaitTorWorkersAsync().ConfigureAwait(false);
            TorOnionAddress = null;
            if (CurrentPeer != null)
            {
                CurrentPeer.OnionAddress = null;
            }
            if (TorCurrentPeer != null)
            {
                TorCurrentPeer.OnionAddress = null;
            }
            InvalidateTokenCache();
            TorBootstrapStatus = "Stopped";
            TorBootstrapProgress = 0;
            TorLastError = null;
        }

    }
}
