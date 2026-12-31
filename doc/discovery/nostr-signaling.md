# Nostr Decentralized Signaling & BIP-340 Schnorr

> QuicPunch uses Nostr (NIP-01) for decentralized signaling. Its BIP-340 signatures and x-only ECDH are backed by NBitcoin.Secp256k1.

---

### Nostr Protocol Specification

| Property | Value |
| :--- | :--- |
| **Nostr Event Kind** | `27227` (Ephemeral P2P Signaling Event) |
| **Channel Tag** | `x` tag: SHA3-384 hex of the scope and the room, see [Rooms](#rooms) |
| **Curve** | secp256k1 ($y^2 = x^3 + 7 \pmod p$) |
| **Signature Format** | 64-byte BIP-340 Schnorr Signature ($R_x || s$) |
| **Payload Format** | Signed announcement: clear JSON on the public channel, sealed in a room |
| **Default Relays** | `wss://purplerelay.com`, `wss://nostr.oxtr.dev`, `wss://relay.primal.net`, `wss://offchain.pub`, `wss://nostr.bitcoiner.social` |

---

## Rooms

> QuicNet uses [private pools](../architecture/discovery-pools.md) instead: several at once, one network each, with a daily channel and no effect on sessions. They reuse the sealed box described here.

`UsePool("id")` puts a library node in a room. Discovery then finds only nodes with the same identifier, and only they can read what it publishes. Nodes without a room (QuicNet) share the public channel, as before. A room also has to match to open a session, and it does not affect connecting from a token.

| | Public channel | Room |
| :--- | :--- | :--- |
| Nostr channel | `SHA3-384(scope ‖ "-public")` | `SHA3-384(scope ‖ "/sealed" ‖ room)` |
| Nostr content | announcement JSON | `base64(sealed(brotli(announcement)))`, bound to the author key |
| LAN beacon | `Offer` (44 bytes), record in clear | `RoomOffer` (44 bytes) with a 16-byte member tag, record sealed |
| IPv6 multicast group | derived from no room | derived from the room |

`room` is `SHA3-384("QuicNet/group/v2\0" ‖ id)`. A sealed box is `nonce(12) ‖ AES-256-GCM ‖ tag(16)`, with a key derived from the room. The member tag is an HMAC of the offer ID and port, so it changes in every beacon. Other nodes, older versions included, drop a `RoomOffer` without answering.

What an observer still sees: that some node publishes on a channel, its Nostr public key, the size and timing, and the IP address each relay or neighbour sees anyway. **A room is as private as its identifier is hard to guess**: anyone who knows or guesses it is a member, so use a random one (`Guid.NewGuid().ToString("N")`) when that matters and add `WithPassword` to restrict sessions.

---

### Changing room while running

```csharp
await node.JoinRoomAsync("another-room");
```

Discovery restarts in the new room and the list of discovered peers starts empty. Strangers met before are sent a disconnect, so they stop listing the node; saved or trusted contacts and peers with open protocol sessions stay. There is no call to go back to the public channel, which would publish in clear: build a node without a room for that.

---

## BIP-340 secp256k1 implementation

[`NostrSchnorr.cs`](../../QuicPunch/Discovery/NostrSchnorr.cs) is an adapter for NBitcoin.Secp256k1 4.0.1. It retains the existing 32-byte public keys, 64-byte signatures, x-only ECDH format, and deterministic identity derivation. The derivation maps HKDF output into `(d mod (n-1)) + 1` using fixed-width arithmetic, so existing contacts keep their identities.

Secret-key point multiplication and signing no longer use the application's variable-time BigInteger curve engine. BIP-340 signatures include fresh auxiliary randomness; private key objects and temporary shared-point bytes are cleared when finished. The reliability suite checks the official fixed-message BIP-340 vectors, including invalid keys and signatures.

---

## Nostr Signaling Event Flow

Discovery announcements are published every 45 seconds, with jitter. Their signed `created_at` timestamp is valid for three minutes. The receiver retains that original UTC timestamp after validating the event and the endpoint token's certificate; receipt time and repeated or older announcements do not extend availability.

The status API exposes `discoveryAvailableUntilUtc` for discovered, saved and active contacts. A contact with a recent announcement appears as **Disponible** in the **Disponibles** group even before a direct QUIC connection exists. Expiry moves it to **Sin conexión** and updates its presence indicator without requiring a page reload. An established direct connection remains connected independently of announcement age; an ongoing connection attempt keeps its **Conectando** state.

```mermaid
sequenceDiagram
    autonumber
    participant Alice as Node A (Pool: "gaming-room")
    participant Relay as Nostr Relay (WebSocket)
    participant Bob as Node B (Pool: "gaming-room")

    Note over Alice,Bob: Channel Tag: p2p:room:6c8f9... (SHA256 of PoolId)
    Alice->>Relay: REQ ["REQ", subId, {"kinds":[27227], "#t":[channelTag]}]
    Bob->>Relay: REQ ["REQ", subId, {"kinds":[27227], "#t":[channelTag]}]

    Note over Alice: Alice publishes her candidate endpoints
    Alice->>Relay: EVENT (Kind 27227, BIP-340 Signed, Content: Base64 Token)
    Relay->>Bob: EVENT broadcasted to channel subscribers
    Note over Bob: Bob extracts Alice's token and initiates PeerInterrogation
```
