---
title: MsQuic Native Telemetry and Transport Tuning
description: Native MsQuic telemetry, XDP policy, and configuration before connection startup.
ms.date: 11/24/2026
ms.topic: conceptual
ms.service: quicpunch
---

# MsQuic Native Telemetry and Transport Tuning

## Native transport and configuration

`QuicPunch.QuicConnection` wraps `MsQuicBridgeTransport`. The native `qp_transport` bridge owns its `HQUIC` handles and uses the public function table returned by `MsQuicOpen2`. It exposes connection settings, statistics, endpoint addresses and negotiated TLS parameters to managed code. Compatibility overloads for `System.Net.Quic.QuicConnection` can expose its public endpoint properties. Native tuning requires a connection created by the bridge.

The default policy configures BBR, pacing, ECN, PMTU discovery, migration and datagrams before the connection starts. It sets 16 MiB connection and 4 MiB stream receive windows, a 1,248-byte minimum MTU and round-robin stream scheduling. Choose BBR or CUBIC before startup. A live request to set the algorithm succeeds only when that algorithm is already active. Apply a different algorithm when creating a new connection.

## XDP datapath

Windows x64 requests XDP for QUIC streams and RFC 9221 datagrams. Linux and Android use their OS UDP datapaths. The bridge sets `QUIC_PARAM_GLOBAL_SETTINGS.XdpEnabled` before the first listener binds and sets the client policy before startup. MsQuic uses its socket path if the driver, permissions, adapter or route cannot use XDP. See the [pinned upstream XDP documentation](https://github.com/microsoft/msquic/blob/d9c912419f6e80f2ace5e8aa64ac2fd7fd831e9d/docs/XDP.md).

The following command installs the pinned production runtime 1.4.0 from an Administrator PowerShell 7 session.

```powershell
./scripts/install-quic-xdp.ps1
```

`-PrepareOnly` downloads and verifies its hash and signatures without installing. Restart QuicNet after installation. Set `$env:QUICNET_XDP='0'` before launching the process to disable the request.

`MsQuicTuner.IsXdpRequested` and the JSON field `xdpRequested` report the request setting. Use MsQuic and XDP traces to confirm the physical datapath. Compare CPU, latency, loss and throughput on the same hosts, adapters and route.

## Connection telemetry

`qp_get_stats` reads `QUIC_STATISTICS_V2` using the pinned native headers. Callers with the original 21-value buffer still receive the original layout. The extended 30-value result includes more counters and settings. `MsQuicBridgeTransport.TryGetTelemetry` maps the result to `QuicConnectionTelemetry`.

| Field | Meaning |
| --- | --- |
| `ecnEnabled`, `pacingEnabled` | Settings read from the native connection configuration. Unavailable settings are null. |
| `ecnCapable`, `greaseBitNegotiated`, `encryptionOffloaded`, `pathMtu` | Observations from native connection statistics. |
| `sendRetransmittablePackets` | Transmissions containing retransmittable frames. |
| `sendSuspectedLostPackets`, `sendSpuriousLostPackets` | Separate counters for suspected and spurious losses. |
| `packetLossRatio` | Suspected lost packets divided by transmitted packets. |
| `correlationId` | MsQuic connection ID expressed as a decimal string in JSON to preserve all 64 bits. |
| `rttMs`, `minRttMs`, `maxRttMs`, `rttVarianceMs` | Native microseconds converted to milliseconds. |

`GET /api/telemetry` returns an object containing active `sessions`, `peers`, a timestamp and a session count. The WebUI reads `quicTelemetry` from status and live WebSocket messages. Its diagnostics show the endpoints, MTU, negotiated TLS group, XDP request and observed ECN capability. `POST /api/quic/congestion-control` accepts `peerId`, optional `protocolId` and `algorithm`. It checks whether the live connection already uses the requested algorithm.

The diagnostics timeline can be filtered to a physical QUIC connection. All
plots share a selected sample. RTT P99 uses the peaks observed in the previous
two minutes of status samples. A newly increased MsQuic maximum contributes at
the time it was observed. Estimated outbound loss, inbound discards,
congestion, ECN and reordering use transport counter differences. The status feed is normally sampled
about every 2.5 seconds.

## Verification and comparative benchmarks

`--test-quic-optimizations` checks settings before listener binding and on both sides of the first connection. It also verifies telemetry serialization and an 8 MiB stream transfer by SHA-256. Run it in fresh processes with the default environment and with `QUICNET_XDP=0`. `--test-quic-datagrams` checks concurrent payloads and completion cleanup.

Build `QuicPunchTests` in the `Test` configuration and run one process per algorithm.

```powershell
dotnet QuicPunchTests/bin/Test/net11.0/QuicPunchTests.dll --benchmark-quic --rtt-ms=80 --loss-every=500 --verbose
dotnet QuicPunchTests/bin/Test/net11.0/QuicPunchTests.dll --benchmark-quic-cubic --rtt-ms=80 --loss-every=500 --verbose
```

Both commands use the multiplexer and a loopback UDP proxy. Set `--loss-every=0` for a clean path, `--loss-every=100` for periodic 1% loss, and `--rtt-ms=160` for a longer path. Record throughput, baseline and loaded RTT, loaded p95, sample count and process CPU time. CPU includes both peers and the proxy. Exclude runs that report queue overflow. The [earlier performance audit](../audits/quic-performance-2026-10-15.md) records the context for selecting BBR before startup.
