# Connection Establishment & UDP Hole Punching

> QuicPunch achieves direct P2P connectivity through stateful NATs using an ICE-inspired candidate gathering and racing algorithm, followed by mTLS-secured QUIC tunnel establishment.

---

## Complete Hole Punching & QUIC Sequence

```mermaid
sequenceDiagram
    autonumber
    participant App as Application Layer
    participant QP as QuicPunch Engine
    participant Stun as STUN Servers
    participant Peer as Remote Peer

    Note over QP: Discovery authenticates identity, without granting trust
    QP->>QP: EnsureMultiplexerConnectedAsync(RemotePeer)
    QP->>Stun: GatherCandidatesAsync() (Host, ServerReflexive)
    Stun-->>QP: List<CandidateEndpoint> (e.g. 192.168.1.50:54321, 203.0.113.10:48900)
    QP->>Peer: NegotiateConnection(Guid.Empty, Candidates)
    Peer-->>QP: HandshakeDecision.Accepted(RemoteCandidates, Port)

    Note over QP,Peer: SIMULTANEOUS UDP HOLE PUNCHING (OpenPortCore)
    par Burst Probe to Remote Candidates
        QP->>Peer: Send FinalHandshake ('F') bursts to all candidates
    and Listen on Bound Socket
        Peer->>QP: Send FinalHandshake ('F') bursts
        QP-->>Peer: Send Ack ('A') bursts
    end
    Note over QP: First valid response nominates Peer-Reflexive Endpoint!

    Note over QP,Peer: ROLE RESOLUTION (AmIServer)
    alt Local Guid > Remote Guid (Local is SERVER)
        QP->>QP: Dispose UDP socket & Bind QuicListener on same port
        QP->>Peer: Send QuicReady ('Q') packet with listening port
        QP->>QP: QuicListener.AcceptConnectionAsync()
    else Local Guid < Remote Guid (Local is CLIENT)
        QP->>Peer: WaitForQuicReadyAsync()
        Peer-->>QP: QuicReady ('Q') signal received
        QP->>Peer: QuicConnection.ConnectAsync() with mTLS pinned cert
    end

    Note over QP,Peer: QUIC TLS 1.3 Handshake completes!
    Note over QP,Peer: Transport ready; applications still require trust and permission
    App->>QP: InitQuicConnection(ProtocolId, RemotePeer)
    QP->>Peer: Request authorized virtual application session
    QP->>App: handler.HandleAsync(virtualConnection, virtualStream, peer)
```

---

## Step-by-Step Code Walkthrough

### WAN control listener STUN sampling

[`NatPinCoordinator`](../../QuicPunch/Discovery/NatPinCoordinator.cs) sends an initial batch of up to 40 requests when the WAN path starts, rebinds, or receives a network-change notification. It then sends one request every 750 ms while the device is active, on the same UDP socket. The listener validates responses independently of the send schedule.

On Android, screen-off time starts the idle schedule at 1.5 seconds between requests. Desktop platforms that report input inactivity enter that schedule after 30 seconds idle. At 1, 3, 5, and 10 minutes idle, the interval becomes 5, 15, 30, and 90 seconds, respectively. Resuming activity wakes the sampler and restores the 750 ms interval. The catalog rotates between requests and revisits a responsive server every fourth request. At intervals of 30 seconds or more, a recent responsive server is preferred to refresh the same mapping.

A periodic reply that reports a changed public IP compared with the last measurement of the same STUN server and address family schedules a refresh burst. These refresh bursts are spaced at least five seconds apart. Port-only remaps stay in the periodic sample stream.

After eight probes without any answer (no internet, or UDP blocked) the interval grows from 3 to 30 seconds, and forced catalog refreshes go from every 30 seconds up to every 10 minutes. An answer or a network change restores the normal pace.

NAT classification uses a FIFO of up to 40 burst responses and a separate FIFO of up to 40 periodic responses. Observations expire 40 seconds after receipt, extended during prolonged idle to the probe interval plus five seconds if that is longer. This gives a sleeping node time to receive the next reply before dropping its last mapping. Rebinding or a network-change notification also invalidates the previous path's observations and pending transactions. Tunnel candidate gathering below uses the tunnel's own UDP socket and mappings.

### 1. Candidate Gathering in [`SimpleStunClient.GatherCandidatesAsync`](../../QuicPunch/Discovery/SimpleStunClient.cs)
- Binds a UDP socket with `SocketOptionName.ReuseAddress = true`.
- Concurrently queries multiple public STUN servers (e.g., `stun.l.google.com:19302`, `stun1.l.google.com:19302`).
- Assembles local host interfaces and server-reflexive public IP/ports, filtering out bogon/loopback IPs.
- Ends about one round trip after the first IPv4 answer (40–150 ms; 250 ms if only IPv6 has answered). That margin lets another server reveal a second port, the sign of a symmetric NAT. The one-second budget is spent only when nobody answers.
- Asks the router for the data port at the same time, through the gateway that already granted the control port, without a new SSDP search. If STUN finishes first the mapping gets 300 ms more, because an open data port is what lets a peer behind a symmetric NAT reach this one.

### 2. Simultaneous Hole Punching in [`QuicPunchConnection.OpenPortCore`](../../QuicPunch/QuicPunchConnection.cs)
- Spawns background task `SendLoopAsync`, sending `FinalHandshake` packets to all target endpoints every `125ms`.
- Awaits first matching packet in `ReceiveHoleLoopAsync`.
- Responds with 4 `Ack` bursts and nominates the winning `remoteEndpoint`.

### 3. Server Listener Handoff in [`QuicPunchConnection.TryRunServer`](../../QuicPunch/QuicPunchConnection.cs)
- Disposes the initial hole-punch UDP socket.
- Binds `QuicListener` on `IPAddress.Any` and `localPort`.
- Sends `QuicReady` to the remote peer via `SendQuicReadyAsync`. The compact form is one datagram of 55 bytes authenticated with the key of the UDP checks, bound to the attempt and to the server's certificate, so it is valid from any source address. The signed form is still sent once for versions that do not know the compact one; it exceeds 1024 bytes and needs the 2.5 round trips of `ControlExchange`.
- Accepts native inbound QUIC connection and bidirectional stream.

### 4. Client Connection in [`QuicPunchConnection.TryRunClient`](../../QuicPunch/QuicPunchConnection.cs)
- Awaits `WaitForQuicReadyAsync` notification from the server for at most 600 ms, then connects anyway.
- Connects to server endpoint with exponential backoff (`50ms` -> `400ms`).
- Injects client certificate in `ClientAuthenticationOptions`.
- Validates server certificate hash in `RemoteCertificateValidationCallback`.

---

## RFC 9221 datagrams (`IQuicDatagramChannel`)

Voice, input and VPN packets use unreliable QUIC datagrams, so a lost packet does not stall the ones behind it. [`MsQuicBridgeTransport`](../../QuicPunch/Tor/MsQuicBridgeTransport.cs) exposes them through [`IQuicDatagramChannel`](../../QuicPunch/Helpers/IQuicDatagramChannel.cs) on top of the project's own [native MsQuic bridge](../../QuicPunch.AndroidProbe/native/qp_transport.c). `System.Net.Quic` is not used for them.

- `Send` returning `true` means the datagram was queued, not delivered. MsQuic discards what does not fit in the congestion window.
- The native receive queue holds 256 KiB or 256 datagrams, for at most 250 ms.
- `SendFrame` splits a frame into fragments without pacing. On a cold connection about 12 KiB fit in the window. The rest of a larger burst is lost, and repeating the same burst does not open the window. Ramp the frame size, or use a stream for large payloads.

## LAN control ports and eight-port STUN advertisements (2026-10-15)

The host binds one UDP control socket. Its actual bound port is `PeerInfo.PreferredPort`
(the historical property name); it is independent of externally observed NAT ports.
No STUN query is needed for the host's LAN address. IPv4 private/link-local addresses
with a known host port are probed at that exact port. They do not inherit WAN port
lists or sampled ranges. For QUIC data sockets, explicit `CandidateType.Host`
endpoints retain their own address/port pairs instead of inheriting the control port
or another candidate's external port. Same-subnet destinations are tried first.

STUN observations use `Single` for one distinct port, `Multiple` for two through
eight distinct ports, and compact `Range` bounds starting at nine. Hit frequency
cannot discard a rare observed port or turn eight ports into a broad range.
Ranges do not allocate or scan every integer: endpoint budgets remain 32 for
control interrogation and 64 for transport probing. LAN beacons advertise the
bound control port directly. A broad WAN range remains an inference, not a router
reservation or a guarantee that an arbitrary port within it is reachable.

Control framing changes from `PNch` to `PNci`; both applications must be updated.
This prevents an old three-port reader from parsing the extended discovery format.
ConnectionFlags bit 4 (`HasHostPort`) appends a nonzero UInt16 host control port
after the public port advertisement, before the certificate hash in endpoint tokens
and ACK shared peers, or before the name in Hello packets. Bit 3 retains counted
Multiple framing in discovery. Endpoint tokens use bit 4 in all three port modes;
legacy Range tokens with bit 3 and a preferred port are still readable. Invalid
or truncated host ports are rejected. The signed Nostr token covers the host port;
no unauthenticated JSON field is used for routing. The Tor token layout is unchanged
and carries no host/LAN port. Stored contacts retain the host port separately and
do not merge a LAN endpoint into public NAT range bounds.

Android uses the same PCP ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ NAT-PMP ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ UPnP mapping stack as desktop and holds a
Wi-Fi multicast lock. UPnP availability depends on the connected network's router;
LAN unicast does not depend on successful port mapping. UPnP diagnostics preserve
HTTP status and SOAP error code/description instead of returning only a generic
mapping failure. Failed discovery/lease attempts appear in network event logs.

Validation: `--test-lan-ports`, `--test-nat-pin-coordinator`,
`--test-lan-discovery`, `--test-upnp`, `--test-connectivity-security`,
`--test-discovery-announcements`, `--test-critical-reliability` and `--test-aot-json`.
LAN socket tests use isolated identities and ports; the beacon regression also uses
an isolated shared discovery port to avoid stealing traffic from an installed app.


## Rotating probes and bounded birthday traversal (2026-10-15)

A fixed set of evenly spaced ports, retransmitted forever, does not gain birthday
collision probability over time. Production control and transport attempts now
use `PortProbeSchedule`: a random permutation within the advertised range, with
real observed bounds retained as exact retry anchors. After the first three
rounds, dynamic port advertisements also explore ports outside the observed
STUN list/range (1024Ã¢â‚¬â€œ65535). Different STUN destinations do not necessarily see
the mapping that a new peer will use. LAN host endpoints stay exact; stable
single-port peers without `ExternalPortMayDiffer` do not trigger random expansion. Per-round limits are 16
endpoints for dynamic transport rounds. QUIC socket traversal retains its fast
25/125 ms burst. Control Hello retries instead start immediately, then wait
0.5, 1, 2, 4, 8, 16 and at most 25 seconds. Manual interrogation expires at 45
seconds and bounded automatic discovery at 30. Eligible saved contacts use
persistent control retries without that deadline; see [peer transport](peer-transport.md).

If the exact candidates have not answered after 750 ms, both sides start a port
search in turns ([`SearchPortsAsync`](../../QuicPunch/QuicPunchConnection.Birthday.cs)).
In each 4.5 second turn one side opens up to 256 temporary sockets towards the data
port of the other, which meanwhile sends about 320 probes per second from its own
data socket to random ports. A quarter of those stay near the known port, where NATs
that assign ports in order or in blocks put new sockets. Then they swap. A useful
turn finds a pair about 98 % of the time, and a 15 second attempt has three turns.

- The search does not depend on the announced port mode. That mode is measured on the
  control socket, and a NAT may treat the data socket differently: both peers looked
  stable and neither searched.
- Who opens sockets first comes from the signed route offers, which both sides hold:
  the one with the lower `Stability`, or the client on a tie.
- The public address that the peer uses towards this one gets three of every four
  rounds, because mobile operators may spread a device over several addresses.
- Only one socket of the side that opens them may confirm a path (`PathClaim`). Otherwise two that
  succeed almost together would leave each peer with a different one.
- LAN and IPv6 addresses are never searched, and a process has one socket pool.

All paths use the same authenticated probes and fresh challenges, so no unverified
response can nominate a path. The winning **socket and its local port** are kept for
QUIC; the others are closed and awaited first. Two NATs that both change the port with
every destination still cannot be crossed this way: they need Tor, IPv6 or an open port.
A [prototype](../discovery/hard-nat-lab.md) crosses them when their NATs allocate ports in small blocks; it is not integrated.
See the [NAT traversal explanation from Tailscale](https://tailscale.com/blog/how-nat-traversal-works).

For `PortMode.Single` with `ExternalPortMayDiffer = true`, QUIC traversal also
uses a bounded neighbouring-port search: rounds 1-8 sample `P..P+512`, rounds
9-16 sample `P..P+1024`, and later rounds sample `P-1024..P+1024`, clipped to
valid UDP ports 1-65535. `P` is the public QUIC socket candidate when available,
then the requested tunnel port, then the sole advertised control port. Exact
candidates keep priority, private/LAN endpoints do not expand, and each round
retains the 16-endpoint budget. Random permutations continue exploring each
window instead of repeating a fixed grid.
Single peers without the bit and existing Multiple/Range traversal are unchanged;
the published port array is never rewritten into a synthetic range.

A successful lease on a publicly addressed UPnP/PCP/NAT-PMP router takes precedence
over inconsistent STUN observations: advertise that exact public IP and port.
A lease on a private/CGNAT gateway does not override the outer STUN observations.
When no control-port router mapping has succeeded, new QUIC sockets use direct
and STUN candidates without serially repeating gateway discovery behind the
control mapping lock. Control mapping continues retrying independently; once it
succeeds, subsequent sockets can request their own mappings.

### Opening a path in two steps

Public IPv4 targets cross the NAT of both sides, and two kinds of equipment spoil a path that
opens carelessly. Some mobile carriers cut the uplink of a flow for good when it is answered
after one packet, and some routers give a port away when somebody knocks on it before their own
device has used it. Both were [measured on a real network](../discovery/hard-nat-lab.md#datos-móviles).
[`QuicPunchConnection.Opening.cs`](../../QuicPunch/QuicPunchConnection.Opening.cs) avoids them:

1. Each side sends 8 probes together with a TTL of 5 to at most 4 targets. They open its own NAT
   and die before the router of the peer.
2. 125 ms later the same targets get 8 probes with the usual TTL, and the normal rounds follow.
3. The first answer to a public address waits 50 ms, so that it does not overtake the salvo of the peer.

Local targets and IPv6 do not wait. The packets are the same as before, so older versions
interoperate; a carrier that cuts the uplink only needs the update on the mobile side. If the
system rejects the TTL, the first step is skipped. The port search still opens each extra socket
with a single packet.

A path is nominated only when a challenge sent **after** hearing the peer comes back. A path that
went silent is therefore never chosen, and the log says when the peer was heard but nothing returned.

`--test-birthday-punch` verifies full port-space traversal without replacement,
bounded rounds, LAN exclusion, expansion beyond explicit lists, stable/public
router leases, the no-mapper fast path, authentication, cancellation, retaining
the last of the opened sockets, and cleanup of losing sockets. `--test-nat-search`
runs the turns against simulated NATs, and `scripts/test-nat-lab.sh` against real Linux
NATs with an optional filter that drops QUIC; its `cut` and `knock` modes reproduce the two
faults above. `scripts/test-nat-live.sh` connects two nodes through two real Internet connections. Existing
`--test-connectivity-security` checks endpoint-bound return proof and native QUIC.


### Networks that inspect packets

A QUIC Initial is encrypted with keys derived from a connection ID in the packet itself, so
any middlebox can read the server name and the ALPN of the ClientHello. Some networks
filter by them or drop unknown QUIC. Two measures apply:

- TLS sends **no server name**: the client passes an IP literal. The former fixed name of
  someone else's website was a signature of its own.
- When both versions support it, the first 64 bytes of every QUIC datagram are XORed with
  a ChaCha20 block. The key is derived from the secret of the attempt and the nonce is the
  end of the datagram, so its size does not change. The patch is
  [`msquic-mask.patch`](../../QuicPunch.NativeBuilder/msquic-mask.patch) and covers
  handshake, data, stateless packets and migrated sockets.

Support is announced inside the random challenge of the UDP probes: with masking, its last
8 bytes are an HMAC of the first 8 under the secret of the attempt. Earlier versions see a
random number. Each side only ends the UDP checks after verifying a probe of the other one,
so both reach the same conclusion; otherwise QUIC goes out unmasked.

This is obfuscation, not security: TLS and the pinned identities protect the content as
before. It does not hide sizes, timing or the control and probe packets, whose first bytes
(`QNv2`, `QNX2`, `QCP3`) are constant. If a network blocks all UDP or any unknown
UDP, only the Tor transport with bridges remains.

### Mobile restart and duplicate network notifications

The Android observer seeds its route snapshot before callback registration and
uses `NetworkPathTracker` to ignore the initial `OnAvailable`, repeated
`OnLinkPropertiesChanged`, IPv6-only temporary-address changes and late loss
notifications for a previous default network. Actual default-network, IPv4
address and route changes still refresh discovery and NAT state. Previously,
registering the observer after startup cancelled negotiations that had just
begun, leading to unnecessary exponential retries.

An incoming replacement multiplexer request now checks an apparently active old
tunnel with a correlated QUIC control ping before declining it. A responding
tunnel retains its application sessions. An unresponsive old tunnel is disposed
and the **same incoming request** proceeds, rather than declining the restarted
phone and forcing another 5/10/20-second retry cycle. Idle tunnels use a one-second correlated liveness check. Tunnels with application
sessions wait 500 ms plus four round trips, between 1 and 2.5 seconds: a peer only asks for a new tunnel, without naming the old one
as its parent, after losing it. Before opening a session on an existing tunnel the check lasts between 3 and 6 seconds. Tor keeps the
heartbeat deadline. This is an authenticated QUIC
control ping, not an unauthenticated UDP ping. A regression
uses a transport whose writes succeed but which never returns a correlated pong
and verifies that the replacement request is accepted after liveness fails.

### Handshakes that arrive through another address

Two devices can see each other through different addresses: link-local IPv6 on one side and the public IPv4 on the other, for example.
Discovery still owns `ActiveEndPoint`, and a signed datagram does not prove where its signer is, so a handshake from another source is
used only for its own attempt and only if:

- the source completed the token echo of `ControlExchange`, so it receives at that address;
- a request also carries the pairwise reunion tag of an earlier connection, which proves that it was written for this device and not
  forwarded by another contact. A response is bound by its random attempt id.

The answer goes back to that source, `ActiveEndPoint` does not change, and its address with the announced data port joins the UDP checks
as a `PeerReflexive` candidate. Everything else is still ignored and recorded as `reject.route`; in particular, a first contact must be
verified by discovery at that address. Test: `--test-fast-connection`.

### Tor-only mode

Nothing on this page runs with the direct connection disabled. `SecureNetwork` refuses every non-loopback socket, listener and QUIC
connection with `DirectTrafficBlockedException`, and switching to Tor-only closes the ones already open. The restriction covers the whole
process, so in tests one node with `WanEnabled = false` also stops the direct traffic of the others. See
[Tor-only egress](../tor/tor-subsystem.md#modo-solo-tor-salida-obligatoria).

---

## Diagnóstico: «¿Por qué no conecta?»

Cada contacto sin conexión que esté guardado o tenga un intento fallido ofrece este informe.

- [`ConnectionTraceLog`](../../QuicPunch/Diagnostics/ConnectionTraceLog.cs) anota en memoria, por contacto, cada etapa de un intento: presencia publicada, saludos, respuesta, acuerdo, perforación y QUIC, además de los descartes que antes eran silenciosos (hora desajustada, firma o identidad distinta, ruta distinta). No se guarda en disco. Está limitado a 256 contactos y 40 sucesos por contacto.
- [`ConnectionDiagnostician`](../../QuicNet.Shared/Diagnostics/ConnectionDiagnostician.cs) convierte esos sucesos y el estado de la red local en la etapa donde se queda y hasta tres causas ordenadas por probabilidad. Las puntuaciones son reglas fijas, no mediciones.
- La interfaz consulta `GET /api/diagnostics/connection?certHash=…`. «Copiar informe» recorta las direcciones IP.

Al añadir un paso o un rechazo nuevo en la conexión, anótalo en el registro y da una regla a la función. Pruebas: `./scripts/test.ps1 -Tests connection-diagnosis`.

### Bloqueos de la red

Cuando faltan los servidores de descubrimiento o las respuestas STUN durante ocho segundos, el nodo averigua la causa y la publica en `wan.problems`.
[`SecureNetwork.Access`](../../QuicPunch/Security/SecureNetwork.Access.cs) reúne las pruebas y [`NetworkAccess`](../../QuicPunch/Diagnostics/NetworkAccess.cs) decide con ellas:

- **Certificados.** Se anota por qué se rechazó cada uno; lo que se acepta no cambia. Dos servidores distintos firmados al vuelo por el mismo emisor significan inspección TLS. Certificados públicos fuera de fecha señalan al reloj.
- **DNS cifrado.** Si alguno de los servidores habituales contesta, hay salida y no se comprueba nada más.
- **Solo si falla todo lo anterior:** una petición HTTP a `1.1.1.1`, que descubre portales cautivos; una conexión TLS a `www.gstatic.com` con el DNS del sistema; y un `CONNECT` sin credenciales al proxy configurado.

UDP solo se da por bloqueado si se preguntó a algún servidor STUN y hay salida por otro lado. En modo solo Tor no se comprueba nada, porque sería tráfico fuera de Tor.
QuicNet todavía no usa proxies ni acepta CA corporativas: solo lo explica.

### Sin DNS cifrado

Si **ningún** resolutor DoH contesta, [`SecureNetwork.Backup`](../../QuicPunch/Security/SecureNetwork.Backup.cs) usa IP incluidas para los cinco relés, el CDN de actualizaciones, las listas de GitHub y los STUN de Cloudflare y Google. Un «no existe» de un resolutor se respeta, ningún otro nombre tiene respaldo y en solo Tor no se usan.

- Las candidatas se prueban con 750 ms de ventaja entre ellas, hasta que una termina el saludo TLS con el certificado y la transparencia del nombre real. Cada conexión empieza por otra.
- Los dos relés que están en Cloudflare prueban además IP de Cloudflare de otros dominios. El dominio propio solo usa las suyas, porque el acuerdo de Cloudflare no permite otra cosa.
- Se espera al DoH 4 s en lugar de 8 y, mientras no conteste, durante un minuto se va directo a las IP.

Las IP se anotaron el 2026-12-23 y caducan sin avisar: conviene revisarlas al publicar. No sirven contra un bloqueo por SNI o por rangos. Ver la [investigación](../audits/investigacion-dns-bloqueado-2026-12-23.md). Prueba: `./scripts/test.ps1 -Tests doh`.
