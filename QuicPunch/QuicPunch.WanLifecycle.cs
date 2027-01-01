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
    // WAN startup, listener rebinding and shutdown.
    public partial class QuicPunch
    {
        public const int SioUdpConnReset = unchecked((int)0x9800000C);
        public const int SioUdpNetReset = unchecked((int)0x9800000F);

        public static void ConfigureUdpSocket(UdpClient client)
        {
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, false);
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (!OperatingSystem.IsWindows())
            {
                try { client.Client.SetSocketOption(SocketOptionLevel.Socket, (SocketOptionName)15, true); } catch (Exception swallowed) { QuicPunchLog.Recovered("UDP socket option not applied", swallowed); }
            }
            if (OperatingSystem.IsWindows())
            {
                byte[] optionInValue = new byte[] { 0 };
                client.Client.IOControl(SioUdpConnReset, optionInValue, null);
                client.Client.IOControl(SioUdpNetReset, optionInValue, null);
            }
        }

        /// <summary>
        /// Binds a socket prepared by <see cref="ConfigureUdpSocket"/>. Linux may give two sockets the same free port when
        /// both already allow sharing it, and then one of them receives nothing: a free port is chosen without sharing.
        /// </summary>
        internal static void BindUdpSocket(UdpClient client, int port)
        {
            var local = new IPEndPoint(EndpointAddressCodec.BindAddress(client), port);
            bool choose = port == 0 && !OperatingSystem.IsWindows();
            if (choose) client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            client.Client.Bind(local);
            // MsQuic opens the same port later, so sharing has to be allowed again.
            if (choose) client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        }

        public UdpClient? udp = null;
        public int LocalDiscoveryPort { get; private set; } //Random.Shared.Next(1, 1024);
        public int LocalBoundPort => udp != null && udp.Client.LocalEndPoint is IPEndPoint ip ? ip.Port : LocalPort;

        public bool RebindListenerPort(ushort newPort)
        {
            EnsureStarted();
            _lifecycleLock.Wait();
            try
            {
                if (LifecycleState != QuicPunchLifecycleState.Started || CancellationSource.IsCancellationRequested)
                    return false;

                if (!IsWanStarted)
                {
                    LocalPort = newPort;
                    LocalDiscoveryPort = newPort;
                    return true;
                }

                long generation = _lifecycleGeneration;
                CancellationToken token = _wanLoopCts?.Token ?? CancellationSource.Token;
                var oldUdp = udp;
                var newUdp = EndpointAddressCodec.CreateUdpClient();
                ConfigureUdpSocket(newUdp);
                newUdp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                BindUdpSocket(newUdp, newPort);
                if (newUdp.Client.AddressFamily == AddressFamily.InterNetwork) newUdp.Client.DontFragment = true;

                udp = newUdp;
                LocalDiscoveryPort = ((IPEndPoint)newUdp.Client.LocalEndPoint!).Port;
                LocalPort = LocalDiscoveryPort;

                _advertisedMapping = null;
                IsUpnpMapped = false;
                ActivePortMappingProtocol = null;
                NatCoordinator.SetUdpClient(newUdp);
                ResetNatMapping(resetStun: false);
                _upnpMappingTask = StartControlMappingAsync(newUdp, token);

                try { oldUdp?.Close(); oldUdp?.Dispose(); } catch { }

                var receiveTask = Task.Run(() => ReceiveUdpLoopAsync(newUdp, token), token);
                _receiveLoopTask = _receiveLoopTask == null ? receiveTask : Task.WhenAll(_receiveLoopTask, receiveTask);

                var refreshTask = Task.Run(() => RefreshAfterRebindAsync(newUdp, generation, token), token);
                _rebindRefreshTask = _rebindRefreshTask == null ? refreshTask : Task.WhenAll(_rebindRefreshTask, refreshTask);
                return true;
            }
            catch (Exception ex)
            {
                QuicPunchLog.Error($"[QuicPunch] Failed to rebind listener port to {newPort}", ex);
                return false;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        private async Task RefreshAfterRebindAsync(UdpClient expectedUdp, long generation, CancellationToken token)
        {
            try
            {
                await StunRequest(resetOnFailure: true, cancellationToken: token, generation: generation, expectedUdp: expectedUdp).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    QuicPunchLog.Info($"[QuicPunch] STUN request after rebind warning: {ex.Message}");
            }

            if (!IsLifecycleWorkerCurrent(generation, token, expectedUdp))
                return;

            await Discovery.PublishWanNostrDiscoveryAsync(token).ConfigureAwait(false);
        }

        private Task? _receiveLoopTask;
        private Task? _stunLoopTask;
        private Task? _stunCatalogTask;
        private Task? _rebindRefreshTask;
        private readonly SemaphoreSlim _wanLifecycleLock = new(1, 1);
        private CancellationTokenSource? _wanLoopCts;
        public bool IsWanStarted => udp != null && LifecycleState == QuicPunchLifecycleState.Started;
        public string? WanLastError { get; private set; }
        private bool _wanEnabled = true;
        // Desactivar WAN también obliga a que las peticiones de la aplicación salgan por Tor.
        public bool WanEnabled
        {
            get => _wanEnabled;
            set
            {
                _wanEnabled = value;
                SecureNetwork.SetEgress(this, value ? null : () => TorManager?.SocksPort ?? 0);
            }
        }
        internal Func<TimeSpan>? LanDiscoveryInterval { get; init; }
        internal Func<bool>? LocalNetworkAccessAllowed { get; init; }
        private bool CanAccessLocalNetwork => LocalNetworkAccessAllowed?.Invoke() != false;

        internal async Task RefreshLanNetworkAsync(CancellationToken cancellationToken)
        {
            await _wanLifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsWanStarted && _wanLoopCts is { IsCancellationRequested: false } wan)
                    await Discovery.RefreshLanDiscoveryAsync(wan.Token, cancellationToken).ConfigureAwait(false);
            }
            finally { _wanLifecycleLock.Release(); }
        }

        internal async Task RefreshLocalNetworkAccessAsync(CancellationToken cancellationToken)
        {
            await _wanLifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!IsWanStarted || _wanLoopCts is not { IsCancellationRequested: false } wan) return;
                if (CanAccessLocalNetwork)
                {
                    await Discovery.StartLanDiscoveryAsync(wan.Token).ConfigureAwait(false);
                    await Discovery.SendLocalLanDiscoveryAsync().ConfigureAwait(false);
                }
                else
                {
                    await Discovery.StopLanDiscoveryAsync().ConfigureAwait(false);
                }
                await RefreshPortMappingsForNetworkChangeAsync(wan.Token).ConfigureAwait(false);
            }
            finally { _wanLifecycleLock.Release(); }
        }

        public Task StartWanAsync(ushort port = 0, CancellationToken cancellationToken = default) =>
            StartWanAsync(port, cancellationToken, default);

        internal async Task StartWanAsync(ushort port, CancellationToken cancellationToken, CancellationToken startupCancellation)
        {
            EnsureStarted();
            using var start = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, startupCancellation);
            _wanLifetime = cancellationToken;
            _wanKeeper.Want(true);
            await _wanLifecycleLock.WaitAsync(start.Token).ConfigureAwait(false);
            try
            {
                EnsureStarted();
                if (IsWanStarted)
                    return;
                WanLastError = null;
                await StartWanCoreAsync(port > 0 ? port : LocalPort, cancellationToken, startupCancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (start.IsCancellationRequested || LifecycleToken.IsCancellationRequested)
            {
                _wanKeeper.Want(false);
                await StopWanCoreAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                WanLastError = ex.Message;
                throw;
            }
            finally
            {
                _wanLifecycleLock.Release();
            }
        }

        private long _lanBeaconNetwork = -1, _lanBeaconSince;

        // A device that starts or changes network looks for the others quickly, and they answer. Afterwards it only confirms it is there.
        private TimeSpan LanBeaconInterval()
        {
            long network = Volatile.Read(ref _networkGeneration);
            if (network != _lanBeaconNetwork) { _lanBeaconNetwork = network; _lanBeaconSince = Stopwatch.GetTimestamp(); }
            return Stopwatch.GetElapsedTime(_lanBeaconSince) < TimeSpan.FromMinutes(1) ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(10);
        }

        private async Task StartWanCoreAsync(int port, CancellationToken cancellationToken, CancellationToken startupCancellation = default)
        {
            QuicPunchLog.Info("[WAN] Starting WAN UDP service...");
            _wanReady = false;
            Helpers.MsQuicTuner.EnsurePathMtuDiscovery();
            try { _wanLoopCts?.Cancel(); _wanLoopCts?.Dispose(); } catch { }
            _wanLoopCts = CancellationTokenSource.CreateLinkedTokenSource(LifecycleToken, cancellationToken);
            CancellationToken wanToken = _wanLoopCts.Token;
            await using var cancelStartup = startupCancellation.UnsafeRegister(static source => ((CancellationTokenSource)source!).Cancel(), _wanLoopCts);
            wanToken.ThrowIfCancellationRequested();

            var newUdp = EndpointAddressCodec.CreateUdpClient();
            ConfigureUdpSocket(newUdp);
            int bindPort = port > 0 ? port : (LocalPort > 0 ? LocalPort : 0);
            if (bindPort > 0)
            {
                try { newUdp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true); } catch (Exception swallowed) { QuicPunchLog.Recovered("UDP address reuse not enabled", swallowed); }
            }

            try
            {
                BindUdpSocket(newUdp, bindPort);
            }
            catch (SocketException) when (bindPort > 0)
            {
                newUdp.Dispose();
                newUdp = EndpointAddressCodec.CreateUdpClient();
                ConfigureUdpSocket(newUdp);
                BindUdpSocket(newUdp, 0);
            }
            if (newUdp.Client.AddressFamily == AddressFamily.InterNetwork) newUdp.Client.DontFragment = true;

            _lanBeaconNetwork = -1;
            udp = newUdp;
            LocalDiscoveryPort = ((IPEndPoint)newUdp.Client.LocalEndPoint!).Port;
            LocalPort = LocalDiscoveryPort;
            ResetNatMapping();
            CurrentPeer.Addresses = Utilities.GetValidLocalIPAddresses().OrderBy(a => a.AddressFamily).ThenBy(a => a.ToString(), StringComparer.Ordinal).ToArray();
            OnNatMappingChanged(this, NatCoordinator.CurrentMapping);

            _upnpMappingTask = StartControlMappingAsync(newUdp, wanToken);

            UdpClient listenerUdp = udp;
            _receiveLoopTask = Task.Run(() => ReceiveUdpLoopAsync(listenerUdp, wanToken), wanToken);
            if (_autoConnectTask == null || _autoConnectTask.IsCompleted)
                _autoConnectTask = Task.Run(() => AutoConnectSavedPeersAsync(wanToken), wanToken);

            await Discovery.StartLanDiscoveryAsync(wanToken).ConfigureAwait(false);
            _stunLoopTask = Task.Run(async () =>
            {
                while (!wanToken.IsCancellationRequested)
                {
                    try
                    {
                        if (Discovery.LanDiscoveryPort > 0 && CanAccessLocalNetwork && !Discovery.IsLanDiscoveryListening)
                            await Discovery.StartLanDiscoveryAsync(wanToken).ConfigureAwait(false);
                        await Discovery.SendLocalLanDiscoveryAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (wanToken.IsCancellationRequested) { break; }
                    catch (Exception ex) { QuicPunchLog.Info($"[LAN] Beacon failed: {ex.Message}"); }
                    await Task.Delay(LanDiscoveryInterval?.Invoke() ?? LanBeaconInterval(), wanToken).ConfigureAwait(false);
                }
            }, wanToken);

            if (Discovery.WanNostrDiscoveryEnabled && IsStarted)
            {
                try
                {
                    await Discovery.StartWanNostrDiscoveryAsync(wanToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    QuicPunchLog.Info($"[NOSTR-WAN] Discovery start warning: {ex.Message}");
                }
            }
            if (IsStarted) await Discovery.StartPoolsAsync(tor: false, wanToken).ConfigureAwait(false);

            if (NatCoordinator.Servers.Count == 0)
            {
                var stunEndpoints = await StunGatherer.GatherStunEndpoints(ct: wanToken).ConfigureAwait(false);
                NatCoordinator.SetServerEndpoints(stunEndpoints);
            }

            NatCoordinator.Start(udp, wanToken);
            _stunCatalogTask = StunGatherer.StartBackgroundCatalogFetchAsync(batch =>
            {
                if (wanToken.IsCancellationRequested || !ReferenceEquals(udp, listenerUdp))
                    return;

                int previousCount = NatCoordinator.Servers.Count;
                NatCoordinator.AddServerEndpoints(batch);
                int addedCount = NatCoordinator.Servers.Count - previousCount;
                if (addedCount > 0)
                {
                    QuicPunchLog.Info(
                        $"[STUN] Added {addedCount} GitHub catalog endpoints; " +
                        $"{NatCoordinator.Servers.Count} STUN servers are now active.");
                }
            }, wanToken, startDelay: TimeSpan.FromSeconds(10));

            try
            {
                await NatCoordinator.ExecuteBurstAsync(wanToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                QuicPunchLog.Info($"[QuicPunch] Initial STUN burst warning: {ex.Message}");
            }

            if (CurrentPeer.Addresses == null || CurrentPeer.Addresses.Length == 0)
            {
                var localIps = Utilities.GetValidLocalIPAddresses();
                if (localIps.Count > 0)
                {
                    CurrentPeer.Addresses = localIps.OrderBy(a => a.AddressFamily).ThenBy(a => a.ToString(), StringComparer.Ordinal).ToArray();
                }
            }

            await cancelStartup.DisposeAsync().ConfigureAwait(false);
            wanToken.ThrowIfCancellationRequested();
            InvalidateTokenCache();
            if (WanEnabled) Discovery.QueueWanAnnouncement();
            WanLastError = null;
            _wanReady = true;
        }

        public async Task StopWanAsync()
        {
            _wanKeeper.Want(false);
            await _wanLifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopWanCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _wanLifecycleLock.Release();
            }
        }

        private async Task StopWanCoreAsync()
        {
            _wanReady = false;
            var oldUdp = udp;
            udp = null;
            try { _wanLoopCts?.Cancel(); } catch { }
            try { oldUdp?.Close(); } catch { }
            await CloseTransportSessionsAsync(TransportType.Wan).ConfigureAwait(false);
            try { await Discovery.StopWanNostrDiscoveryAsync().ConfigureAwait(false); } catch { }
            try { await Discovery.StopPoolsAsync(tor: false).ConfigureAwait(false); } catch { }
            try { await Discovery.StopLanDiscoveryAsync().ConfigureAwait(false); } catch { }
            try { _wanLoopCts?.Cancel(); } catch { }

            Task? catalogTask = _stunCatalogTask;
            _stunCatalogTask = null;
            if (catalogTask != null)
            {
                try { await catalogTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }

            if (_upnpMappingTask != null) { try { await _upnpMappingTask.ConfigureAwait(false); } catch (Exception swallowed) { QuicPunchLog.Recovered("UPnP mapping task failed", swallowed); } }
            await StopPortMappingsAsync().ConfigureAwait(false);
            try { oldUdp?.Close(); oldUdp?.Dispose(); } catch { }

            await NatCoordinator.StopAsync().ConfigureAwait(false);
            ResetNatMapping();
            if (CurrentPeer != null)
            {
                CurrentPeer.Addresses = Array.Empty<IPAddress>();
            }

            InvalidateTokenCache();
            WanLastError = null;
        }

    }
}
