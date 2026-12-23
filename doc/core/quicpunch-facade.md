# Core Engine: QuicPunch Facade & Data Structures

> The [`QuicPunch`](../../QuicPunch/QuicPunch.cs) class is the central orchestrator of the entire library. It unifies UDP socket I/O, cryptographic identities, peer discovery tables, protocol negotiation, and Tor hidden services.

---

### Key Classes & Structures Breakdown

| Class / Structure | File | Responsibility |
| :--- | :--- | :--- |
| [`QuicPunch`](../../QuicPunch/QuicPunch.cs) | `QuicPunch.cs`, `QuicPunch.*.cs` | Main engine facade: identity and configuration in the main file, and one partial file per topic (`Lifecycle`, `Connections`, `Interrogation`, `IncomingHandshakes`, `Sessions`, `Receive`, `Mailbox`…). |
| [`QuicPunchBuilder`](../../QuicPunch/QuicPunchBuilder.cs) | `QuicPunchBuilder.cs` | Fluent builder API for configuring relays, discovery, pool IDs, passwords, and ports. |
| [`PeerInfo`](../../QuicPunch/Structures/PeerInfo.cs) | `Structures/PeerInfo.cs` | Representación del contacto: identidad verificada, rutas y nonces de control. |
| [`ConnectionFlags`](../../QuicPunch/QuicPunchStructures.cs) | `QuicPunchStructures.cs` | Bit-packed byte representation of NAT network types and capability flags. |
| [`CandidateEndpoint`](../../QuicPunch/QuicPunchStructures.cs) | `QuicPunchStructures.cs` | Represents an ICE candidate (`Host`, `ServerReflexive`, `PeerReflexive`, `Relayed`) with priority. |
| [`IncomingHandshakeSession`](../../QuicPunch/QuicPunchStructures.cs) | `QuicPunchStructures.cs` | State container for inbound handshake decisions with time-to-live tracking. |

---

## `PeerInfo` Cryptographic Memory Layout

```
PeerInfo Memory & State
├──  Identity: Guid Id, string Name, string OnionAddress, byte[] CertHash
├──  Identity proof:
│   ├── Device credential (ML-DSA-65) + scope
│   └── ML-KEM-768 probe public key
├──  Control session: local and remote 32-byte nonces
└──  Network Endpoints:
    ├── IPEndPoint ActiveEndPoint
    ├── IPAddress[] Addresses
    └── TransportType ActiveTransport (Wan | Tor)
```

---

## Fluent Builder API (`QuicPunchBuilder`)

```csharp
// Example: Creating and starting a QuicPunch node via builder
var quicPunch = await QuicPunch.CreateBuilder()
    .UsePool("my-p2p-mesh-room")               // Room: only its members discover and read each other
    .WithPort(5000)                            // Preferred UDP discovery port
    .WithPassword("SecretPassword123!")        // Optional HMAC challenge-response authentication
    .WithAutoDiscovery(enabled: true)          // Enables both WAN STUN and Nostr signaling
    .WithNostrRelays(new[] { "wss://purplerelay.com", "wss://relay.primal.net" })
    .BuildAndStartAsync();
```

See [rooms](../discovery/nostr-signaling.md#rooms) for what a room hides and what it does not.

---

## Discovery Admission & Memory Pruning

To protect against memory exhaustion from untrusted network scanners, [`AvailablePeerRegistry`](../../QuicPunch/Discovery/AvailablePeerRegistry.cs) implements bounded peer pruning:
- **`MaxDiscoveredPeerCount`**: Capped at `2048` unprotected available peers. The [available peer registry](../../QuicPunch/Discovery/AvailablePeerRegistry.cs) owns admissions, indexing and expiry.
- **`DiscoveredPeerTtl`**: Default `5 minutes`.
- **Protected Peer Filter (`IsPeerProtectedFromDiscoveryPrune`)**:
  - Peers in [`PeerStore`](../../QuicPunch/Helpers/PeerStore.cs) (Trusted).
  - Peers with active protocol sessions (`_activeProtocolSessions`).
  - Peers with in-flight negotiations or active interrogations.

---

## Dynamic Subservice & Discovery Controls

[`QuicPunch`](../../QuicPunch/QuicPunch.cs) exposes modular methods to control individual transports and signaling planes on demand:

| Method / Property | Description |
| :--- | :--- |
| `Task StartWanAsync(ushort port = 0)` | Dynamically opens the UDP socket, initializes STUN, and connects WAN Nostr relays. |
| `Task StopWanAsync()` | Closes UDP listener and STUN, clears WAN addresses, and disconnects WAN relays. |
| `Task JoinRoomAsync(string room)` | Moves a running node to another [room](../discovery/nostr-signaling.md#rooms). |
| `Task StartTorAsync(int virtualPort = 443)` | Initializes the Tor daemon, publishes a v3 onion service, and starts Tor transport. |
| `Task StopTorAsync()` | Shuts down the Tor onion service and disconnects Tor transports. |
| `Task SetWanPeerDiscoveryEnabledAsync(bool)` | Enables or disables Nostr signaling for WAN candidates without touching the UDP socket. |
| `Task SetTorPeerDiscoveryEnabledAsync(bool)` | Enables or disables Nostr signaling for Tor `.onion` addresses. |
| `bool RebindListenerPort(ushort newPort)` | Dynamically rebinds the UDP socket to a new local port. |
| `string? GetWanToken()` | Encodes current public/local UDP endpoints and certificate fingerprint. |
| `string? GetTorToken()` | Encodes the node's `.onion` address and certificate fingerprint. |
| `string GetToken(TransportType transport)` | Retrives the token for the specified transport (`Wan` or `Tor`). |

