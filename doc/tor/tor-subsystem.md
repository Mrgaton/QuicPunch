# Tor Subsystem: Daemon Management & Hidden Services

> QuicPunch embeds a fully automated, portable Tor v3 Hidden Service subsystem. If WAN UDP hole punching fails, QuicPunch routes connections through an isolated, zero-privilege Tor daemon.

---

### Tor Subsystem Classes

| Class | File | Responsibility |
| :--- | :--- | :--- |
| [`TorRuntimeManager`](../../QuicPunch/Tor/TorRuntimeManager.cs) | `Tor/TorRuntimeManager.cs` | Portable bundle downloader, tar.gz extractor, process supervisor, and log monitor. |
| [`TorControlClient`](../../QuicPunch/Tor/TorControlClient.cs) | `Tor/TorControlClient.cs` | RFC-compliant Tor ControlPort client (`AUTHCHALLENGE SAFECOOKIE`, `ADD_ONION`, `DEL_ONION`, `SIGNAL`). |
| [`TorManager`](../../QuicPunch/Tor/TorManager.cs) | `Tor/TorManager.cs` | High-level SOCKS5 connection factory with stream isolation (`<torS0X>0`). |
| [`TorIdentity`](../../QuicPunch/Tor/TorIdentity.cs) | `Tor/TorIdentity.cs` | Pure C# Ed25519 scalar multiplication to derive 56-char base32 `.onion` addresses. |
| [`TorOnionService`](../../QuicPunch/Tor/TorOnionService.cs) | `Tor/TorOnionService.cs` | Represents an active v3 Onion Service hosting local TCP port forwarders. |
| [`TorTcpConnection`](../../QuicPunch/Tor/TorTcpConnection.cs) | `Tor/TorTcpConnection.cs` | Stream wrapper supporting half-close (`SocketShutdown.Send`) and aborts. |

---

## Portable Tor Runtime Extraction & Verification

[`TorRuntimeManager.cs`](../../QuicPunch/Tor/TorRuntimeManager.cs) enforces strict binary supply chain security:
1. **Pinned Bundle Version**: Downloads official `tor-expert-bundle` version `16.0.1` (Tor `0.4.9.16`).
2. **SHA-256 Hash Verification**:
   - Windows x64: `9eed3c3ff1fe43df034ce360196c9ec95472560d77ff55614d0cd5120edea27b`
   - Linux x64: `7039cb16060ab22e669852e55774d894b55f25ea8bd0ab7194d3478429a58725`
   - Linux ARM64: `67040520d44c87ccaaf5aa7df0dc1ff122eb938dbb600ae7722e8b6b75282a4b`
3. **Safe Tar Extraction**: Validates archive paths against path traversal vulnerabilities (Zip Slip defense).
4. **Dynamic Configuration (`quicpunch.torrc`)**:
   ```ini
   ClientOnly 1
   DataDirectory "<LocalAppData>/QuicPunch/TorData"
   SocksPort 127.0.0.1:0 IsolateSOCKSAuth
   ControlPort 127.0.0.1:0
   CookieAuthentication 1
   CookieAuthFile "<LocalAppData>/QuicPunch/TorData/control_auth_cookie"
   __OwningControllerProcess <ProcessId>
   Log notice stdout
   ```

---

## SAFECOOKIE Challenge-Response Handshake

```mermaid
sequenceDiagram
    autonumber
    participant Client as TorControlClient
    participant Cookie as control_auth_cookie (32B)
    participant Tor as Tor ControlPort

    Client->>Cookie: Read 32-byte secret cookie
    Client->>Tor: AUTHCHALLENGE SAFECOOKIE <ClientNonce_Hex (32B)>
    Tor-->>Client: 250 AUTHCHALLENGE SERVERHASH=<ServerHash> SERVERNONCE=<ServerNonce>

    Note over Client: Compute actualServerHash = HMAC-SHA256("Tor safe cookie...", Cookie || ClientNonce || ServerNonce)
    Note over Client: Verify actualServerHash == ServerHash (Constant Time)

    Note over Client: Compute controllerHash = HMAC-SHA256("Tor safe cookie controller...", Cookie || ClientNonce || ServerNonce)
    Client->>Tor: AUTHENTICATE <ControllerHash_Hex>
    Tor-->>Client: 250 OK (Authenticated!)
```

## Modo solo Tor: salida obligatoria

Con la WAN desactivada, nada de la aplicación sale directamente. `QuicPunch.WanEnabled = false` registra el nodo en [`SecureNetwork.Egress`](../../QuicPunch/Tor/SecureNetwork.Egress.cs), y la restricción vale para todo el proceso:

- HTTPS, WebSocket y la resolución DoH de `SecureNetwork` pasan por el puerto SOCKS de Tor.
- Mientras Tor no está listo, las peticiones fallan; no hay salida alternativa. Lo mismo con WAN y Tor desactivados.
- La hora no usa NTP (UDP): sale de las cabeceras HTTPS a través de Tor.
- Tor no transporta UDP: STUN, LAN, UPnP, NAT-PMP, PCP, sondas, escuchas y conexiones QUIC directas no se envían. Los pings entre equipos van por el canal Tor.
- Las conexiones, escuchas y sockets directos que siguieran abiertos se cierran al activar la restricción. Solo se conceden dos segundos para retirar los puertos abiertos en el router, dentro de la red local.
- Antes de leer los ajustes la restricción ya está puesta (`HoldEgress`), así que un arranque en solo Tor no envía nada mientras decide.

Todo socket que no sea de loopback se crea con `SecureNetwork.OpenUdp` o pasa por `GuardDirect` o `EnsureDirectAllowed`, que lanzan `DirectTrafficBlockedException` en solo Tor. Un recurso se anota antes de comprobar el modo, para que un cambio simultáneo no lo deje abierto. `EgressTests.Sources.cs` recorre el código y falla si aparece un socket, `HttpClient`, `Dns` o `Ping` nuevo sin revisar.

### Lo que puede salir fuera de Tor, con permiso

Con Tor activado, también junto a la conexión directa, estas acciones muestran un aviso cuyo botón de aceptar tarda tres segundos en activarse:

- abrir un enlace externo en el navegador (los `.onion` solo se pueden copiar);
- abrir un archivo recibido con otra aplicación, porque puede cargar contenido de Internet;
- instalar programas con `winget` o un instalador;
- descargar el propio Tor si el paquete no lo trae. Esta avisa siempre: `TorRuntimeOptions.AllowDownload` es `false` por defecto, y sin permiso Tor termina con `TorDownloadRequiredException` y un motivo visible. La excepción es de su propio cliente (`SecureNetwork.CreateTorDownloadHandler`): solo llega a `torproject.org`, con su consulta DNS cifrada aparte, y se cierra al acabar. El resto del proceso sigue bloqueado mientras tanto.

[`external-links.js`](../../QuicNet.Shared/wwwroot/external-links.js) intercepta clics, teclado, `window.open` y navegaciones en un único sitio. La defensa está en el servidor: [`OutsideTorGate`](../../QuicNet.Shared/WebUi/OutsideTorGate.cs) responde 409 con un permiso de un solo uso, ligado a esa acción y válido solo pasados los tres segundos.

### Motor web

[`WebEngineIsolation`](../../QuicNet/WebEngineIsolation.cs) deja a WebView2 y WebKitGTK sin salida: un proxy que nadie atiende para todo lo que no sea `127.0.0.1`, sin resolución de nombres ni UDP de WebRTC. En Android, `MobileWebViewClient` rechaza cualquier petición ajena a la interfaz, y Safe Browsing y las métricas del WebView están desactivados.

QuicNet no controla los procesos propios de WebView2 Runtime (actualizador e informes de fallos), los servicios del sistema, ni la interfaz abierta en un navegador normal con `--browser`.

Pruebas: `--test-egress`, `OutsideTorBrowserTests` y `scripts/test-tor-only-net.sh`, que cuenta los paquetes de la aplicación real en una red aislada.
