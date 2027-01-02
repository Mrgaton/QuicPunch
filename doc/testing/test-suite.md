# Test Harness & Integration Suite

> QuicPunch includes automated unit, security, and integration test suites covering native MsQuic tuning, RFC 9221 datagrams, port mapping cascades, STUN burst probing, Opus voice compression, and Tor mesh networking.

---

### Test Modules Directory

| Test Class / Suite | Source File | CLI Flag | Focus Area |
| :--- | :--- | :--- | :--- |
| [`AutomaticContactReconnectTests`](../../QuicPunchTests/Tests/AutomaticContactReconnectTests.cs) | `Tests/AutomaticContactReconnectTests.cs` | `--test-contact-reconnect --loopback-only` | 48-hour eligibility, real exponential UDP intervals capped at 25 seconds beyond 45 seconds, signed reappearance and rejection of invalid announcements, opt-out, WAN stop/restart. Runs for approximately one minute. |
| [Linux VPN kernel and broker](../../QuicPunch.Vpn.Tests/Program.cs) | `QuicPunch.Vpn.Tests/Program.cs` | `bash scripts/test-vpn-linux.sh` | Isolated real TUN UDP capture/injection, broadcast, MTU, routes/bypasses, forwarding restoration, cancellation/disposal, zero-allocation I/O and unprivileged Unix-socket broker reconnects. No QUIC/GUI dependencies. |
| [Linux VPN distribution matrix](../audits/vpn-linux-distros-2026-10-18.md) | `scripts/vpn-distro.Dockerfile` | `bash scripts/test-vpn-distros.sh` | Ubuntu 24.04, Arch rolling and Fedora 44 userspace, installer smoke checks and real TUN packet/broker tests in disposable Docker network namespaces. Native desktop security policies need separate VM tests. |
| [`QuicMigrationTests`](../../QuicPunchTests/Tests/QuicMigrationTests.cs) | `Tests/QuicMigrationTests.cs` | `--test-quic-migration` | Moves a live native client to another local address: same connection, replaced CID and intact data on an open stream. Skips without two mutually reachable addresses. `bash scripts/test-quic-migration.sh <QuicPunchTests.dll>` repeats it on Linux or WSL2 without root, removing the old address, with an open and a closed server. |
| [`MultipathTests`](../../QuicPunchTests/Tests/MultipathTests.cs) | `Tests/MultipathTests.cs` | `--test-multipath` | One connection over several networks: silent cuts in both roles, a network that goes away and returns, total loss for six seconds, an unstable Wi-Fi, a call and a large upload during a cut, a load shared by two networks, two networks on both sides with the permission changing meanwhile, forged packets, and two full nodes, one of them without support. `--throughput` compares its cost. `bash scripts/test-multipath.sh <QuicPunchTests.dll>` repeats it with real interfaces on Linux or WSL2 without root; `QP_LAB_TRANSFER=both` or `one` measures an upload instead. |
| [`NatSearchTests`](../../QuicPunchTests/Tests/NatSearchTests.cs) | `Tests/NatSearchTests.cs` | `--test-nat-search` | Port search in turns against simulated NATs, opposite roles on both sides, and QUIC masking seen from a relay that tries to decrypt the Initial. `bash scripts/test-nat-lab.sh <QuicPunchTests.dll> cone\|hard-client\|hard-server\|knock\|cut [block-quic]` repeats it through real NATs on Linux or WSL2 without root. |
| [`ConnectionRecoveryTests`](../../QuicPunchTests/Tests/ConnectionRecoveryTests.cs) | `Tests/ConnectionRecoveryTests.cs` | `--test-connection-recovery` | Mailbox/Hello ordering, authenticated placeholder promotion, cancellation, and simultaneous native QUIC startup. |
| [`SecurityDiscoveryTests`](../../QuicPunchTests/Tests/SecurityDiscoveryTests.cs) | `Tests/SecurityDiscoveryTests.cs` | `--test-security` | Untrusted candidate isolation, certificate pinning gates, token validation, and subservice lifecycles. |
| [`SecurityDiscoveryTests`](../../QuicPunchTests/Tests/SecurityDiscoveryTests.cs) | `Tests/SecurityDiscoveryTests.cs` | `--test-singleflight` | Concurrency single-flight deduplication under high-load parallel connection requests. |
| [`HandshakeCancellationLifecycleTests`](../../QuicPunchTests/Tests/HandshakeCancellationLifecycleTests.cs) | `Tests/HandshakeCancellationLifecycleTests.cs` | `--test-handshake-cancellation` | Timeout cancellation and resource cleanup during aborted handshakes. |
| [`WebUiSecurityTests`](../../QuicPunchTests/Tests/WebUiSecurityTests.cs) | `Tests/WebUiSecurityTests.cs` | `--test-webui-security` | CSRF token validation, Origin header checks, and CSP enforcement. |
| [`RotatingLoggerTests`](../../QuicPunchTests/Tests/RotatingLoggerTests.cs) | `Tests/RotatingLoggerTests.cs` | `--test-rotating-logger` | Delayed IO and disk failure, concurrent flush barriers, queue saturation, rotation, directory changes, graceful disposal and Zstandard integrity. Supports `--loopback-only`. |
| [`WatchReliabilityTests`](../../QuicPunchTests/Tests/WatchReliabilityTests.cs) | `Tests/WatchReliabilityTests.cs` | `--test-watch-reliability` | Bounded per-session/global media work, EOF and replacement cleanup, duplex range integrity and cancellation, cache quotas and room lifecycle, WAN/Tor identity separation. Uses loopback TCP and controlled streams; supports `--loopback-only`. |
| [`AutomaticPeerTransportTests`](../../QuicPunchTests/Tests/AutomaticPeerTransportTests.cs) | `Tests/AutomaticPeerTransportTests.cs` | `--test-automatic-transport` | Native QUIC without trust, application denial and permissions, tunnel reuse, capacity, retry, idle parking, revocation and lifecycle cleanup. |
| [`SessionRecoveryTests`](../../QuicPunchTests/Tests/SessionRecoveryTests.cs) | `Tests/SessionRecoveryTests.cs` | `--test-session-recovery` | General session continuation across native QUIC replacement, scoped consent, expiry, revocation during transport loss, isolation of protocols, and correlated heartbeat failure detection. |
| [`SupervisionTests`](../../QuicPunchTests/Tests/SupervisionTests.cs) | `Tests/SupervisionTests.cs` | `--test-supervision` | Internal workers that fail or stall, and WAN and Tor retried on their own without restarting the node |
| [`SystemAdminTests`](../../QuicPunchTests/Tests/SystemAdminTests.cs) | `Tests/SystemAdminTests.cs` | `--test-system-admin` | System administration wire format, permissions, two-step code and root allowlist |
| [`EngineTests`](../../QuicPunchTests/Tests/EngineTests.cs) | `Tests/EngineTests.cs` | `--test-engine` | The core: orders over the local channel, the window in its own process (crash, reopen, lost video) and the root helper that updates a server |
| [`PeerAccessControllerTests`](../../QuicPunchTests/Tests/PeerAccessControllerTests.cs) | `Tests/PeerAccessControllerTests.cs` | `--test-peer-acl` | Application trust, revocation, ExpectedCertSet, and saved-identity trust. |
| [`LinuxCaptureTests`](../../QuicPunchTests/Tests/LinuxCaptureTests.cs) and [its invisible desktop](../../QuicPunchTests/Tests/LinuxNestedDesktopTests.cs) | `Tests/LinuxCaptureTests.cs` | `--test-linux-capture [x11]` | V4L2 cameras, X11 windows, system audio without the call and remote control on Wayland. The control part runs in a headless Sway and is skipped without it. With `x11`, [the whole mouse](../../QuicPunchTests/Tests/LinuxX11MouseTests.cs) on the X server of `DISPLAY`: it moves its pointer. |
| [`LinuxDesktopTests`](../../QuicPunchTests/Tests/LinuxDesktopTests.cs) | `Tests/LinuxDesktopTests.cs` | `--test-linux-desktop` / `--test-linux-desktop-live` | Tray menu, notices, stay-awake request and inactivity on Linux. The live one shows notices and a tray icon on the real desktop for a moment, and `--idle` shows the inactivity count: run it only on request. |
| [`LinuxInstallTests`](../../QuicPunchTests/Tests/LinuxInstallTests.cs) | `Tests/LinuxInstallTests.cs` | `--test-linux-install` | Application menu entry of an installed Linux copy: contents, repair, other people's entries and development builds. Writes only to a temporary folder. |
| [`NatPinCoordinatorTests`](../../QuicPunchTests/Tests/NatPinCoordinatorTests.cs) | `Tests/NatPinCoordinatorTests.cs` | `--test-nat-pin-coordinator` | STUN burst sampling across 32+ servers, port delta variance learning, and pinhole keepalive logic. |
| [`SpeedTestTests`](../../QuicPunchTests/Tests/SpeedTestTests.cs) | `Tests/SpeedTestTests.cs` | `--test-speedtest` | Isolated and simultaneous goodput, ordered All phases, cancellation, concurrency, native/stream quality probes, actual injected loss/duplicates/rejections and legacy-peer compatibility. |
| [`QuicPerformanceTests`](../../QuicPunchTests/Tests/QuicPerformanceTests.cs) | `Tests/QuicPerformanceTests.cs` | `--benchmark-quic` / `--benchmark-quic-cubic` / `--benchmark-quic-default` | Diagnostic 10-second duplex benchmark with 80 ms added RTT and one UDP packet dropped per 500 in each direction. Prepared transport includes the real multiplexer; run each case in a fresh process. No hardware-independent speed assertion. |
| [`ScreenLatencyTests`](../../QuicPunchTests/Tests/ScreenLatencyTests.cs) | `Tests/ScreenLatencyTests.cs` | `--test-screen-latency` / `--benchmark-screen-latency` / `--benchmark-screen-capture` | Shared screen over real QUIC and simulated networks: delay, cuts and shown pictures with and without remote control. The capture benchmark needs Windows and NVENC, or Media Foundation with `--mf`. |
| [`VirtualScreenTests`](../../QuicPunchTests/Tests/VirtualScreenTests.cs) | `Tests/VirtualScreenTests.cs` | `--test-virtual-screen` / `--test-virtual-screen-live` / `--setup-virtual-screen` | Shapes, installation request, restoring the monitors and reopening an interrupted capture. The live one turns the real monitors off for a few seconds and the setup one installs the driver: run them only on request. |
| [`SecureDesktopTests`](../../QuicPunchTests/Tests/SecureDesktopTests.cs) | `Tests/SecureDesktopTests.cs` | `--test-secure-desktop` / `--test-secure-desktop-live` | The lock screen that the guard lends to the core: capture, input, stop keys, unlocking and impostors, without permissions and without locking anything. The live one captures the main monitor and shows the notice for a few seconds: run it only on request. |
| [`VideoDelayBrowserTests`](../../QuicPunchTests/Tests/VideoDelayBrowserTests.mjs) | `Tests/VideoDelayBrowserTests.mjs` | `node scripts/test-web.mjs --browser --filter=VideoDelay` | The delay panel of a shared screen: menu, hole in the native picture, advice, older versions and narrow screens. The frame rate rule is in `AutomaticCodecWebTests.mjs`. |
| Native MsQuic Congestion Control | `Program.cs` / `MsQuicTuner.cs` | `--test-quic-bbr` | Native controller inspection; rejects live changes that would only modify the reported setting. BBR must be selected before the handshake. |
| [`QuicDatagramTests`](../../QuicPunchTests/Tests/QuicDatagramTests.cs) | `Tests/QuicDatagramTests.cs` | `--test-quic-datagrams` | RFC 9221 unbuffered datagram channel negotiation and send/receive verification. |
| [`QuicAdvancedNativeTests`](../../QuicPunchTests/Tests/QuicAdvancedNativeTests.cs) | `Tests/QuicAdvancedNativeTests.cs` | `--test-quic-telemetry` | Microsecond `QuicStatisticsV2` telemetry querying, DSCP QoS voice/video tagging, and socket address mapping. |
| [`UpnpTests`](../../QuicPunchTests/Tests/UpnpTests.cs) | `Tests/UpnpTests.cs` | `--test-upnp` | UPnP IGD SSDP M-SEARCH discovery, XML root description parsing, and SOAP port mapping. |
| [`PortOpenerTests`](../../QuicPunchTests/Tests/PortOpenerTests.cs) | `Tests/PortOpenerTests.cs` | `--test-port-openers` | Cascaded port mapping coordinator: PCP (RFC 6887) -> NAT-PMP (RFC 6886) -> UPnP IGD. |
| [`OpusCodecTests`](../../QuicPunchTests/Tests/OpusCodecTests.cs) | `Tests/OpusCodecTests.cs` | `--test-opus` | Native Opus 1.6: compression, concealment, cost of the speech summaries (DRED), pauses and compatibility with the decoder of earlier versions. |
| [`TestTorFileShare`](../../QuicPunchTests/Tests/TestTorFileShare.cs) | `Tests/TestTorFileShare.cs` | `--test-tor` | End-to-end multi-peer file transfer over Tor v3 hidden services. Downloads Tor. |
| [`RelayProtocolTests`](../../QuicPunchTests/Tests/RelayProtocolTests.cs), [`RelayCircuitTests`](../../QuicPunchTests/Tests/RelayCircuitTests.cs), [`RelayLimitTests`](../../QuicPunchTests/Tests/RelayLimitTests.cs), [`RelayHostingTests`](../../QuicPunchTests/Tests/RelayHostingTests.cs) | `Tests/Relay*Tests.cs` | `--test-relay-protocol`, `--test-relay-circuits`, `--test-relay-limits`, `--test-relay-hosting` | Public relay: hybrid handshake, malformed data, three transports behind three TLS inspectors with QuicNet's QUIC inside, quotas, rates and statistics privacy; automatic certificate, router port, reverse proxy and updates against fake servers. `scripts/test-relay-hosting.sh` repeats the hosting part with real programs in containers. `scripts/test-relay-net.sh` runs `--test-relay-net` with real loss. |
| [`EgressTests`](../../QuicPunchTests/Tests/EgressTests.cs) | `Tests/EgressTests*.cs` | `--test-egress` | Tor-only egress: real sockets closed on the switch, the switch race, outside-Tor permissions, and a source scan that rejects unreviewed sockets, `HttpClient`, `Dns` and `Ping`. |

---

## Security & Discovery Test Coverage (`--test-security`)

`--test-critical-reliability` covers verified chat transfers over native QUIC (including zero-byte files), ordered writes during delayed disk I/O, sender and cancellation isolation, invalid offsets/end markers/digests, disk failures, destination collisions, persisted trust revocation, identity corruption preservation, safe native-handle lifetime, and shared incoming/outgoing session reservations. It also checks all fifteen fixed-message official BIP-340 vectors and compatibility of Nostr identity derivation.

The Ping liveness parser check uses nodes with WAN disabled, so live authenticated Hello responses cannot change `LastSeen` during its assertion. The CI workflow runs the managed reliability/security suites for managed-code changes on Windows and Linux as well as checking the native PQC handshake.

The `SecurityDiscoveryTests` suite rigorously exercises over 47 distinct security properties, network edge cases, and dynamic lifecycles:

1. **Token Encoding & Signatures**:
   - Fixed-offset raw encoding & zero-allocation roundtrips.
   - Deterministic Nostr identity derivation (BIP-340 Schnorr on secp256k1).
   - Token stability across polls and invalidation refreshes.
   - Cross-transport token separation (WAN vs. Tor tokens).
2. **Untrusted Stranger Isolation & Replay Rejection**:
   - Denial of protocol handshakes from untrusted discovered peers.
   - Anti-replay validation for Hello packets with strict timestamp monotone requirements.
   - Immediate rejection of corrupted signatures and spoofed certificate hashes.
   - Certificate handle leak prevention on invalid or malformed incoming packets.
3. **Session Cryptography & Nonce Collision Safety**:
   - Fresh control nonces across node restarts and peer reconnects.
   - Identity v2 delegation checks.
4. **Dynamic Subservice Lifecycles**:
   - Dynamic WAN UDP socket start/stop (`StartWanAsync` / `StopWanAsync`) and address cache eviction.
   - Dynamic Tor onion service initialization and teardown (`StartTorAsync` / `StopTorAsync`).
   - Dynamic port rebinding on active listeners (`RebindListenerPort`).
   - Rebind background refresh isolation to prevent resurrection after node termination.
5. **Concurrency & Resilience**:
   - Single-flight deduplication under 50 simultaneous connection attempts.
   - STUN auto-recovery after temporary network loss.
   - Bounded admission and LRU eviction under memory scanner attacks.

---

## Running the Automated Test Suites

Each successful suite prints one line: `OK --test-sha3 (0.1s)`. A suite that only reports skips prints `SKIP`; partial skips add `skipped=N` to the result. Skip reasons and complete failure diagnostics are saved under `.artifacts/test-output/`, with the log path printed after the result. A skipped check is not evidence that the capability works.

Failures print `FAIL`, up to three distinct failure messages and a short exception message, and exit with code **1**. Unknown test flags exit with code **2**. Successful and skipped suites exit with code **0**. `--verbose` shows the complete captured log and exception stack trace. Logs preserve the original run, so debugging does not require rerunning a flaky test.

For agents and repeated verification, use the PowerShell runner. It builds once, saves build output (including warnings) to `.artifacts/test-output/build-*.log`, and prints only the requested suite results when everything passes. It continues through selected suites after a test failure and returns **1** if any fail. Only the selected suites run; network, hardware and Tor tests remain explicit choices.

```powershell
./scripts/test.ps1 -Tests output,sha3 -Web
./scripts/test.ps1 -Tests security,handshake-cancellation -NoBuild
./scripts/test.ps1 -Tests quic-telemetry -Verbose
./scripts/test.ps1 -Tests all
./scripts/test.ps1 -Web
./scripts/test.ps1 -Browser
./scripts/test.ps1 -Web -Browser -BrowserFilter Voice
```

`-Tests` accepts short names or existing `--test-*` flags. `-Tests all` runs every suite that needs no second node, elevation, public WAN or Tor, and prints the ones it leaves out. Several suites run in parallel according to the CPU count; `-Jobs 1` forces serial runs and `-Jobs N` sets the limit. A suite that fails in parallel is repeated alone, and only that second result counts. `-Web` runs every `*WebTests.mjs` suite with Node.js and one result line per file. The default `Test` build configuration keeps test binaries separate from a running Debug/Release app. `-NoBuild` uses the existing binaries; omit it after changing C# source. `-Configuration Release` selects a different build configuration. `--test-output` verifies compact reporting, failure exit codes, skips, full diagnostic logs and verbose mode.

Run `dotnet run --project QuicPunchTests -c Test -- --list` to list canonical C# flags and use `--help` for aliases and suite requirements. See the [development map](../architecture/development-map.md) for test selection by feature.

### Maintaining web tests

`QuicNet.Shared/wwwroot/ui-values.js` contains pure byte/duration formatting and port parsing/formatting. Test these functions in an empty VM context without DOM mocks. The application exposes them through `QP`; `index.html` loads this file before `app.js`.

For view tests that need the application API, use `attachApp(context)` from `QuicPunchTests/Fixtures/WebAppRuntime.mjs`. It loads the real dependencies and preserves live getters such as `isWsConnected`; supply only the IO/DOM doubles needed by the test in `context.QP`. Use `loadApp(context)` for an application runtime without overrides. Do not copy formatting or connection-policy implementations into test doubles.

Port display summaries can span gaps in a large list. Editors must keep the exact port list and validate it with `QP.parsePorts`; never submit a display summary as the original set of ports. `PortValuesWebTests` checks the pure rules and `SavedPeerEditorWebTests` checks that saving an existing sparse list preserves its ports.

Validate cleanup-rule changes with `./scripts/test-clean-project.ps1`. It exercises the real cleaner in an isolated disposable repository, including preview mode and preservation of archives, nested repositories, tracked files and the recovered-key guard. Add directory names to the rule lists in `clean-project.ps1`; keep path validation and deletion separate from selection.

### Real browser suites

Install the pinned development dependency and its Chromium build once, from the repository root:

```sh
npm ci
npm run test:browser:install
npm run test:web
npm run test:browser
node scripts/test-web.mjs --browser --filter=Voice --list
```

`-Browser` (or `npm run test:browser`) runs every `*BrowserTests.mjs` suite explicitly. `-BrowserFilter ContactHome,ConnectionModes` selects browser suites without filtering `-Web`. In Node, repeat `--filter=Name` to select several suites. Use `node scripts/test-web.mjs --browser --list` to list them. The browser tests use isolated HTTP fixtures and synthetic media. The download page suite uses the Release build of `QuicNet.ReleaseTools`. Pass `--no-build` in Node or `-NoBuild` in PowerShell to reuse a previously compiled ReleaseTools build. FFmpeg must be installed separately for the synthetic video cases; `QUICNET_FFMPEG_PATH` overrides its location. On Windows, the viewer fixture also finds WinGet installations when the shell's PATH is stale.

`BrowserFixture.mjs` owns preview startup, browser creation and shutdown. It defaults to the Chromium version installed for the locked Playwright dependency, with loopback permission for intercepted local test pages. `QUICNET_PLAYWRIGHT_MODULE`, `QUICNET_TEST_BROWSER` and `QUICNET_TEST_BROWSER_PATH` remain optional overrides. Neither microphone/camera permission nor application CSP is relaxed. The Node runner is parallel too (`--jobs=N`). A line ending in `load-sensitive` failed in parallel and passed alone. The Node runner and PowerShell wrapper share discovery, output and failure logs in `.artifacts/test-output/`. No matching suites or invalid arguments return 2; a failing suite returns 1 and does not prevent the remaining selected suites from running.

Without PowerShell, build once and use `--no-build` for each subsequent run:

```bash
dotnet build QuicPunchTests --nologo --verbosity quiet
dotnet run --project QuicPunchTests --no-build -- --test-security
```

```bash

# 2. Full Security, Discovery & Lifecycle Suite
dotnet run --project QuicPunchTests -- --test-security

# 3. Single-Flight Concurrency Deduplication
dotnet run --project QuicPunchTests -- --test-singleflight

# 4. Handshake Cancellation & Cleanup
dotnet run --project QuicPunchTests -- --test-handshake-cancellation

# 5. WebUI CSRF & Header Security
dotnet run --project QuicPunchTests -- --test-webui-security

# 6. Rotating Async File Logger & Compression
dotnet run --project QuicPunchTests -- --test-rotating-logger

# 7. Zero-Trust Peer Access Control & Admission
dotnet run --project QuicPunchTests -- --test-peer-acl

# 8. STUN Burst Sampling & Pinhole Keepalives
dotnet run --project QuicPunchTests -- --test-nat-pin-coordinator

# 10. Native MsQuic Dynamic BBR Tuning
dotnet run --project QuicPunchTests -- --test-quic-bbr

# 11. RFC 9221 QUIC Datagram Channels
dotnet run --project QuicPunchTests -- --test-quic-datagrams

# 12. Native MsQuic Telemetry & DSCP QoS
dotnet run --project QuicPunchTests -- --test-quic-telemetry

# 13. UPnP IGD Gateway Port Mapping
dotnet run --project QuicPunchTests -- --test-upnp

# 14. Cascaded Port Openers (PCP -> NAT-PMP -> UPnP)
dotnet run --project QuicPunchTests -- --test-port-openers

# 15. Opus 1.6 audio codec, speech summaries and pauses
dotnet run --project QuicPunchTests -- --test-opus

# 16. End-to-End Tor Multi-Lane File Transfer
dotnet run --project QuicPunchTests -- --test-tor
```


## Speedtest: fases, cancelación e historial

`dotnet run --project QuicPunchTests -- --test-speedtest` comprueba subida, bajada,
simultánea y Todo sobre QUIC real, con datagramas y con sondas por stream fiable.
Incluye escrituras ralentizadas, cancelación con un frame en curso y respuestas a
sondas encoladas sin bloquear la lectura. Una cancelación de sonda solo puede
interrumpir la espera del escritor: un frame iniciado se termina con un plazo de
15 segundos para toda la escritura. Un fallo dentro del frame cierra la sesión,
porque continuar enviando corrompería su framing.

La prueba también interrumpe la conexión al empezar la tercera fase: comprueba
que las dos fases completadas, el RTT en reposo y el motivo del fallo permanecen
en el historial. Verifica por HTTP `/api/speedtest/status` y la limpieza mediante
`POST /api/speedtest/history/clear`. Se guardan hasta 50 planes en memoria durante
la sesión de la aplicación; sobreviven a recargas de la interfaz y a que el peer
desaparezca del descubrimiento. No se guardan mediciones inventadas de fases sin
completar.

`node QuicPunchTests/Tests/SpeedTestWebTests.mjs` verifica la media
`(subida + bajada) / 2` del indicador simultáneo, las velocidades independientes,
la aparición del RTT en reposo antes de terminar, los resultados parciales, la
recuperación del historial sin duplicados y su limpieza.

El RTT bajo carga incluye esperas de cola. Si las sondas comparten el stream
fiable con la transferencia, su retraso tampoco es una medida aislada del RTT
de red. Las sondas sin respuesta por este método no se presentan como pérdida
de paquetes; para ese cálculo se necesitan datagramas nativos.


## Anuncios de Android y Native AOT

`--test-discovery-announcements` arranca un proceso con
`System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault=false`, como la
APK Release. Genera y verifica los anuncios WAN y Tor con sus contextos
`JsonSerializable`, conserva sus cuatro propiedades originales y comprueba que
el receptor descubre y autentica cada identidad. El smoke test del EXE AOT
también genera un anuncio WAN real. Los fallos de creación del anuncio se
registran para no confundir relays conectados con publicación correcta.

## QUIC initialization and AOT regression checks

`--test-quic-optimizations` checks BBR on the **first** client and server handshake, before wrapping the server, without warming the configuration cache. It rejects live controller changes and verifies runtime settings do not attempt to change immutable ECN. It also covers unsigned loss-counter correction. `QuicNet --release-smoke-test` checks the same configuration inside the actual Native AOT single-file executable and exchanges real QUIC streams and datagrams in both directions. Merely preserving reflection metadata or reading a changed `CongestionControlAlgorithm` field is insufficient.

See [the performance audit](../audits/quic-performance-2026-10-15.md) for measurements, route limitations and reproduction commands.


`--test-mux` also verifies that stream priority reaches a QuicPunch transport without a System.Net.Quic handle. Android uses this path for the highest-priority control stream; a helper that requires .NET native handles first would silently skip it.


The native optimization suite forces a local ACK delay of 0 ms before an 8 MiB transfer with checksum verification. The outgoing ACK_FREQUENCY must still honor the peer's positive min_ack_delay. This regression fails with PROTOCOL_VIOLATION using the previous MsQuic binary and passes with msquic-ack-frequency.patch; it does not disable protocol validation at the receiver.
