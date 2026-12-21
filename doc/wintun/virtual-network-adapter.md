# Wintun Virtual Network Adapter

> `QuicPunch.Vpn/Windows` provides a high-performance C# P/Invoke wrapper around `wintun.dll`, the official WireGuard virtual TUN adapter driver for Windows.

---

### Wintun Architecture Classes

| Class | File | Responsibility |
| :--- | :--- | :--- |
| [`WintunApi`](../../QuicPunch.Vpn/Windows/WintunApi.cs) | `QuicPunch.Vpn/Windows/WintunApi.cs` | Native P/Invoke definitions for all `wintun.dll` exported functions. |
| [`WintunAdapter`](../../QuicPunch.Vpn/Windows/WintunAdapter.cs) | `QuicPunch.Vpn/Windows/WintunAdapter.cs` | Managed handle to a virtual network adapter (`WintunCreateAdapter`, LUID lookup, session creation). |
| [`WintunSession`](../../QuicPunch.Vpn/Windows/WintunSession.cs) | `QuicPunch.Vpn/Windows/WintunSession.cs` | High-speed ring-buffer reader and writer with kernel event synchronization. |

---

## Zero-Copy Ring Buffer Packet I/O

```mermaid
sequenceDiagram
    autonumber
    participant OS as Windows Kernel (IP Stack)
    participant Wintun as Wintun Ring Buffer (4MB)
    participant App as VirtualLanHandler

    OS->>Wintun: Enqueue Outbound IP Packet
    Wintun->>App: Signal ReadWaitEvent (AutoReset Event)
    App->>Wintun: WintunReceivePacket() -> byte* pointer
    Note over App: Zero-copy inspect IPv4 header (Dest IP)
    App->>Wintun: WintunReleaseReceivePacket() (Advance read ring index)
    App->>App: Relay packet across P2P QUIC Stream
```

### Key API Methods
1. **`WintunStartSession(adapter, capacity)`**: Starts a ring buffer session. Capacity must be a power of two between `128 KiB` and `64 MiB` (default is `16 MiB`).
2. **`WintunGetReadWaitEvent(session)`**: Returns a Win32 event handle signaled whenever new packets arrive.
3. **`WintunAllocateSendPacket(session, packetSize)`**: Allocates memory directly inside the send ring buffer, avoiding unnecessary buffer copies.
