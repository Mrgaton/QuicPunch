# Helpers & Cryptographic Utilities

> Comprehensive reference of helper utilities, time synchronization engines, native MsQuic reflection tuners, datagram pipelines, audio codecs, and persistent peer databases.

---

### Helper Modules Directory

| Helper Class | File | Responsibility |
| :--- | :--- | :--- |
| [`MsQuicTuner`](../../QuicPunch/Helpers/MsQuicTuner.cs) | `Helpers/MsQuicTuner.cs` | Native MsQuic tuner: BBR configuration before the handshake, DSCP QoS voice/video tagging, microsecond stats. |
| [`IQuicDatagramChannel`](../../QuicPunch/Helpers/IQuicDatagramChannel.cs) | `Helpers/IQuicDatagramChannel.cs` | RFC 9221 datagram contract. `MsQuicBridgeDatagramChannel` implements it for WAN and `TorEmulatedDatagramChannel` for Tor. |
| [`RotatingFileLogger`](../../QuicPunch/Helpers/RotatingFileLogger.cs) | `Helpers/RotatingFileLogger.cs` | Asynchronous channel-backed file logger with flush barriers, 50MB limits, daily rolling, and Zstandard archiving. |
| [`OpusVoiceCodec`](../../QuicPunch/Helpers/OpusVoiceCodec.cs) | `Helpers/OpusVoiceCodec.cs` | Voice packets over native Opus 1.6 (`NativeOpus.cs`), with adaptive bitrate, speech summaries (DRED) and pauses. |
| [`CertManager`](../../QuicPunch/Helpers/CertManager.cs) | `Helpers/CertManager.cs` | Ciclo de vida de la identidad (`QPID`), delegación post-cuántica y claves Nostr secp256k1. |
| [`HandshakeManager`](../../QuicPunch/Helpers/HandshakeManager.cs) | `Helpers/HandshakeManager.cs` | Asynchronous task completion tracking for protocol requests. |
| [`IpRateLimiter`](../../QuicPunch/Helpers/IpRateLimiter.cs) | `Helpers/IpRateLimiter.cs` | Per-IP sliding time window (1-sec window) rate limiter with bounded dictionary capacity. |
| [`PeerStore`](../../QuicPunch/Helpers/PeerStore.cs) | `Helpers/PeerStore.cs` | Thread-safe, cross-process atomic JSON database with multi-index lookups. |
| [`PreciseTime`](../../QuicPunch/Helpers/PreciseTime.cs) | `Helpers/PreciseTime.cs` | NTP clock synchronization with `pool.ntp.org:123` and monotonic offset tracking. |
| [`QuicPunchLog`](../../QuicPunch/Helpers/QuicPunchLog.cs) | `Helpers/QuicPunchLog.cs` | Centralized logging subsystem with delegate redirection. |
| [`Utilities`](../../QuicPunch/Helpers/Utilities.cs) | `Helpers/Utilities.cs`, `Utilities.EndpointTokens.cs` | Token packing/unpacking, Base32/Base64Url, BigSendAsync UDP broadcast helper. |

---

## Native MsQuic Tuning (`MsQuicTuner`)

[`MsQuicTuner`](../../QuicPunch/Helpers/MsQuicTuner.cs) uses high-performance reflection into .NET 11 `System.Net.Quic` internals (`MsQuicApi`, `<ApiTable>k__BackingField`, and `_handle`) to manipulate native MsQuic parameters on both **Linux** and **Windows**:

### Capabilities
1. **Congestion control before connecting (BBR / CUBIC)**:
   - Prepare the exact client/server configuration after it is created and before starting the handshake, including the first connection in a process. The native Android bridge configures BBR in `ConfigurationOpen`.
   - `TrySetCongestionControl` accepts an idempotent request only. A different controller needs a new connection: MsQuic otherwise updates the stored setting without replacing the running controller.
   - ECN is configured before the handshake. The runtime tuner excludes immutable ECN; settings updates are not atomic and can fail after partially modifying stored fields.
   - Native AOT obtains the callback already installed by .NET using the application-local native query `0x0500FF51`. This is a local `GetParam` extension, never a wire message. The JIT fallback can still use the reflected callback on an unpatched native library. Forwarding is retained through `SHUTDOWN_COMPLETE` after channel disposal.
2. **Differentiated Services Code Point (DSCP) QoS Tagging**:
   - Sets IP DSCP flags on underlying UDP sockets for enterprise QoS:
     - `DscpTag.Voice_EF` (Expedited Forwarding, DSCP 46, hex `0xB8`).
     - `DscpTag.Video_AF41` (Assured Forwarding 41, DSCP 34, hex `0x88`).
3. **Microsecond Telemetry (`QuicStatisticsV2`)**:
   - Reads exact connection metrics: RTT, MinRTT, send/receive throughput, packet loss counts, retransmission rates, and congestion window (CWND) in bytes.
4. **Cross-Platform Socket Address Translation**:
   - Accurately converts `sockaddr_in` and `sockaddr_in6` between Linux (`AF_INET6 = 10`) and Windows (`AF_INET6 = 23`).

---

## Opus Audio Compression (`OpusVoiceCodec`)

[`OpusVoiceCodec`](../../QuicPunch/Helpers/OpusVoiceCodec.cs) provides real-time voice compression using libopus 1.6.1, linked into the `qp_transport` native bridge. [`NativeOpus`](../../QuicPunch/Helpers/NativeOpus.cs) holds the bindings, which screen audio also uses:
- **48 kHz VoIP Processing**: Captures and renders at 48,000 Hz, 16-bit mono.
- **Bandwidth Reduction**: Yields 80-90% data reduction compared to raw PCM audio (96 kbps by default vs 768 kbps).
- **Speech summaries (DRED)**: `Summaries` adds to each packet a compact description of the previous 120 ms, about 34 kbps more. The receiver rebuilds lost frames from the next packet that arrives. `WithoutSummary` removes it without encoding again.
- **Pauses (DTX)**: with `Pauses`, a quiet microphone returns 1-2 byte packets that `IsPause` recognizes and need not be sent.
- **Packet Loss Concealment (PLC)**: a neural model continues the voice when nothing describes the missing frame.

---

## Asynchronous Rotating File Logger (`RotatingFileLogger`)

[`RotatingFileLogger`](../../QuicPunch/Helpers/RotatingFileLogger.cs) provides non-blocking disk logging:
- **Bounded async channel**: Capacity defaults to 10,000 commands (minimum 100). `Write` never blocks; when full it drops the new message. Accepted flush, rotation and directory-change commands are never evicted.
- **One writer and flush barriers**: The channel consumer owns the `StreamWriter`. `FlushAsync` waits until prior accepted messages are written and flushed to the stream; it does not promise physical disk persistence (`fsync`). Concurrent barriers are supported, and a writer failure faults pending barriers. Disposal drains accepted commands before closing.
- **50 MB file size cap and rolling**: Rotates at 50 MB or a local calendar-date change (`quicpunch_YYYY-MM-DD_NNN.log` for numbered files).
- **Background Zstandard compression**: Compresses inactive logs into `.log.zst` archives with `CompressionLevel.Optimal`.

---

## Atomic Peer Storage (`PeerStore`)

[`PeerStore.cs`](../../QuicPunch/Helpers/PeerStore.cs) provides persistent storage for trusted peers with multi-field indexing:

### Key Features
1. **Cross-Process File Locking**: Uses `.db.lock` with retry exponential backoff.
2. **Atomic Temp-File Swapping**: Writes to `.db.tmp`, flushes to disk, and calls `File.Replace`.
3. **Multi-Index Lookups**:
   - `ByCertHash`: Hex-encoded SHA3-256 certificate fingerprint.
   - `ByIpPort`: `IPEndPoint` string mapping.
   - `ByNostrKey`: 32-byte hex Nostr public key.
   - `ByOnion`: 56-character `.onion` service ID.
4. **Change Debouncing**: Debounces `FileSystemWatcher` events to reload cache on external process updates.

---

## ⏰ NTP Clock Synchronization (`PreciseTime`)

Because decentralized authentication packets require clock-skew verification (`±60s`), [`PreciseTime.cs`](../../QuicPunch/Helpers/PreciseTime.cs) synchronizes with NTP servers:
- Queries `pool.ntp.org` on UDP port `123` using standard 48-byte NTP binary packet.
- Computes monotonic time offset: `_offset = ntpTime - localTime`.
- `PreciseTime.GetCorrectTime()` returns `DateTime.UtcNow + _offset`.
