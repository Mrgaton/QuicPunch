# Cloudflare WARP: cómo funciona y la librería `QuicNet.Warp`

[`QuicNet.Warp`](../../QuicNet.Warp) saca conexiones TCP y datagramas UDP de la aplicación por Cloudflare sin instalar nada y sin tocar la red del equipo. Sirve para llegar a los relés, el CDN y otros servidores cuando el operador bloquea las IP de Cloudflare o las de esos servicios. **Todavía no está integrada en QuicNet.**

## Cómo funciona el Cloudflare One Client

WARP es el nombre del túnel. La aplicación **1.1.1.1** es la versión para particulares y el **Cloudflare One Client** la de empresas (Zero Trust). Comparten protocolo y cambian la cuenta, las políticas y las IP de entrada.

| Parte | Qué hace |
| --- | --- |
| Servicio en segundo plano | Todo el trabajo: registro, túnel, rutas y DNS. La interfaz solo lo manda |
| Interfaz virtual `CloudflareWARP` | El sistema enruta por ella todo lo que no esté excluido en *split tunnel* |
| Proxy DNS local | Escucha en `127.0.2.2` y `127.0.2.3` y reenvía por DoH dentro del túnel |
| API de orquestación | Alta del dispositivo y ajustes, por HTTPS fuera del túnel |

**Túnel.** Hay dos protocolos, los dos sobre UDP: WireGuard (puerto 2408, con alternativas 500, 1701 y 4500) y MASQUE, el actual (QUIC en 443, con alternativas 500, 1701, 4500, 4443, 8443 y 8095, y TCP 443 como respaldo por HTTP/2). En MASQUE viajan paquetes IP enteros con `CONNECT-IP`.

**Modo proxy.** En lugar de una interfaz virtual, el cliente ofrece un proxy SOCKS/HTTP local. Desde 2025 lleva cada conexión TCP en un flujo QUIC con `CONNECT` de HTTP/3, sin paquetes IP ni pila TCP propia. **La librería lo usa para TCP, y el `CONNECT-IP` para UDP.**

**DNS.** El modo completo apunta el sistema al proxy local y resuelve por DoH dentro del túnel. El modo «solo DNS» no crea túnel: solo cifra las consultas a `1.1.1.1`.

## Lo que hace la librería

```mermaid
sequenceDiagram
  participant A as Aplicación
  participant API as api.cloudflareclient.com
  participant W as WARP (162.159.198.x)
  participant D as Destino
  A->>API: POST /reg (una sola vez)
  A->>API: PATCH /reg/{id} con la clave ECDSA P-256
  API-->>A: identificador, clave pública del túnel y direcciones
  A->>W: QUIC/HTTP3, certificado propio, clave del servidor fijada
  A->>W: CONNECT 1.1.1.1:443 (DoH para resolver el nombre)
  A->>W: CONNECT ip:puerto (un flujo por conexión)
  W->>D: TCP
  A->>D: TLS de extremo a extremo dentro del flujo
```

1. **Registro** ([WarpRegistration](../../QuicNet.Warp/WarpRegistration.cs)). Dos peticiones crean un dispositivo anónimo. Se guarda el resultado y la API no vuelve a hacer falta.
2. **Autenticación** ([WarpIdentity](../../QuicNet.Warp/WarpIdentity.cs)). TLS 1.3 con un certificado autofirmado de la clave registrada, SNI `consumer-masque-proxy.cloudflareclient.com`. Del servidor solo se acepta la clave que dio el registro.
3. **Conexiones** ([Http3Session](../../QuicNet.Warp/Http3Session.cs)). Una conexión QUIC lleva todas; cada `CONNECT` abre un flujo. .NET no permite hacer esto con `HttpClient`.
4. **DNS** ([WarpResolver](../../QuicNet.Warp/WarpResolver.cs)). WARP responde 403 a un nombre: solo acepta direcciones. Se resuelve con DoH a `1.1.1.1` por el propio túnel, así que la red local no ve las consultas.
5. **Reconexión** ([WarpClient](../../QuicNet.Warp/WarpClient.cs)). Si la sesión muere, la siguiente conexión abre otra.

## Uso

```csharp
// Una sola vez, y mejor mientras la API no esté bloqueada. El parámetro acepta las condiciones de Cloudflare.
using var http = new HttpClient();
WarpAccount account = await WarpRegistration.RegisterAsync(http, acceptTermsOfService: true);
Guardar(account.ToJson());   // Contiene la clave privada y el token.

await using var warp = new WarpClient(account);

using var web = new HttpClient(warp.CreateHandler());        // HTTP
using var socket = new ClientWebSocket();                    // WebSocket
using var invoker = new HttpMessageInvoker(warp.CreateHandler());
await socket.ConnectAsync(new Uri("wss://relay.primal.net"), invoker, token);

Stream tcp = await warp.ConnectAsync("github.com", 22);      // TCP en crudo
```

## Desviar el tráfico del programa

[`WarpRouting`](../../QuicNet.Warp/WarpRouting.cs) se pone como proxy por defecto de .NET, mediante un SOCKS5 interno en `127.0.0.1` con una contraseña nueva en cada arranque. No cambia el proxy de Windows ni afecta a otros programas.

```csharp
await using var warp = new WarpClient(account);
await using var routing = WarpRouting.Install(warp);   // Antes de la primera petición.

using var web = new HttpClient();                      // Ya sale por WARP.
```

| Tráfico | ¿Pasa por WARP? |
| --- | --- |
| `HttpClient` y `ClientWebSocket` con el proxy por defecto, también los de bibliotecas | Sí |
| Manejadores con `UseProxy = false` o con proxy propio | **No** |
| `Socket`, `TcpClient`, UDP, QUIC | No |
| Bibliotecas nativas y otros procesos | No, salvo que se les configure `ProxyUri` y admitan SOCKS5 con contraseña |
| Este equipo y la red local | No, a propósito |

**En QuicNet esto apenas capturaría nada:** [`SecureNetwork`](../../QuicPunch/Security/SecureNetwork.cs) usa `UseProxy = false`. Allí hay que enchufar `WarpClient.ConnectAsync` en su abstracción `Tunnel`, la misma que usa Tor.

Si WARP no responde, las peticiones fallan. Con `FallbackToDirect` salen en directo, dejando de ocultar el destino a la red; un rechazo de WARP a un destino no se reintenta así.

Para capturar también lo que no usa el proxy está el [añadido](#el-añadido-todo-el-programa-sin-tocar-su-código).

## UDP

El modo proxy solo lleva TCP, así que UDP va por el túnel IP: `CONNECT-IP` sobre HTTP/2 (TCP 443), con los paquetes en cápsulas ([Http2Tunnel](../../QuicNet.Warp/Http2Tunnel.cs)). La librería arma las cabeceras IP y UDP ([IpPackets](../../QuicNet.Warp/IpPackets.cs)). No usa `System.Net.Quic`.

```csharp
await using var udp = await warp.OpenUdpAsync();            // Un socket UDP con salida en Cloudflare.
await udp.SendAsync(datos, destino);
WarpDatagram respuesta = await udp.ReceiveAsync();

// Para lo que solo admite una dirección (QUIC, un motor de voz):
await using var puente = await warp.ForwardUdpAsync(destino);
// ... y se conecta a puente.Local en lugar de a destino.
```

- Sirve para IPv6 aunque la red local no lo tenga.
- Hasta 1252 bytes por datagrama en IPv4 y 1232 en IPv6, sin fragmentar.
- Al ir dentro de TCP, un segmento perdido retrasa a los siguientes. Los datagramas de HTTP/3 lo evitarían, pero .NET no los expone (el puente MsQuic de QuicNet sí tiene datagramas).

### NAT: las conexiones directas no funcionan igual

WARP da **un puerto público distinto para cada destino** (NAT simétrico), así que la dirección que ve un servidor STUN no sirve a un contacto.

| El otro extremo | ¿Se conecta desde WARP? |
| --- | --- |
| Servidor o relé con IP pública | Sí (comprobado) |
| Router doméstico que filtra por puerto, como el de la prueba | **No** (comprobado) |
| Puerto abierto en el router, o filtrado solo por IP | En teoría sí; sin comprobar |
| Otro equipo tras WARP | Sí, con un método propio y según la sesión: [laboratorio](../discovery/hard-nat-lab.md). La aplicación aún no lo usa |

Para las llamadas conviene seguir intentando la vía directa: un bloqueo de IP de Cloudflare no la afecta. WARP hace falta para el descubrimiento y, con relé, cuando la directa falle.

## Capturar todo el tráfico, por capas

Una conexión baja por estas capas. Capturar más abajo atrapa más y exige más permisos.

```text
Aplicación        HttpClient · Socket · QuicConnection (msquic, nativo)
.NET              proxy por defecto: solo lo ven HTTP y WebSocket
Winsock           connect · send · WSASendTo
AFD.sys           el controlador que hay detrás de cada socket
tcpip.sys         TCP, UDP e IP · tabla de rutas · filtros WFP
Adaptador (NDIS)  la tarjeta física, o una virtual (TUN)
```

Al conectar, el sistema resuelve el nombre, elige por la tabla de rutas la interfaz y con ella la IP de origen, y envía el SYN o el datagrama; el router traduce dirección y puerto.

| Forma | Qué captura | Requisitos y pegas |
| --- | --- | --- |
| Proxy por defecto (`WarpRouting`) | HTTP y WebSocket de .NET | Nada |
| Usar `WarpClient` en el código (sockets, reenviador) | TCP y UDP donde se enchufe | Nada. Cambiar cada punto de salida |
| Interceptar Winsock dentro del proceso (el [añadido](#el-añadido-todo-el-programa-sin-tocar-su-código)) | TCP y UDP del proceso | Sin administrador. Solo Windows x64; parches nativos propios |
| Proveedor Winsock en capas (LSP) | Todo el equipo | Obsoleto desde Windows 8 |
| Redirección con WFP | Por proceso | Controlador de núcleo propio y firmado |
| [WinDivert](https://reqrypt.org/windivert-doc.html) | Paquetes; sabe qué proceso abre cada socket | Controlador ya firmado (LGPL/GPL), administrador en cada ejecución; algunos antivirus lo marcan |
| Adaptador virtual TUN | Todo lo que sea IP, también msquic y bibliotecas nativas | Administrador en Windows (Wintun), root o `CAP_NET_ADMIN` en Linux, permiso del usuario en Android |

Con un adaptador TUN no hace falta pila TCP: el sistema entrega paquetes IP y el túnel de la librería ya los transporta. Faltaría crear el adaptador y mover los paquetes.

- **Android es el mejor caso.** [`VpnService`](https://developer.android.com/reference/android/net/VpnService.Builder) con `addAllowedApplication` captura solo la propia aplicación, sin root y con un diálogo de permiso; el socket del túnel se excluye con `protect()`. Sustituye a cualquier otra VPN activa.
- **Windows:** un adaptador Wintun con ruta predeterminada de métrica alta, y la aplicación enlazando sus sockets a la IP del adaptador, debería limitarlo a ella. Sin probar; crearlo cambia la red del equipo.
- **Linux:** TUN más un espacio de nombres de red o una marca por cgroup.

## El añadido: todo el programa sin tocar su código

[`QuicNet.Warp.AddOn`](../../QuicNet.Warp.AddOn) desvía las llamadas de Winsock del propio proceso. Basta con referenciar el paquete desde el proyecto del ejecutable:

```xml
<PropertyGroup><WarpAcceptTerms>true</WarpAcceptTerms></PropertyGroup>
<ItemGroup><PackageReference Include="QuicNet.Warp.AddOn" Version="0.1.0" /></ItemGroup>
```

### Paquetes

```powershell
./scripts/pack-warp.ps1 -Version 0.1.0
dotnet nuget add source "<repositorio>\bin\packages" --name warp-local   # En el equipo que los consume.
```

Crea `QuicNet.Warp` (la librería) y `QuicNet.Warp.AddOn`, que depende de ella, en `bin/packages`. No se publican en ningún servidor. NuGet guarda en caché cada versión: tras cambiar el código hay que subirla. Los paquetes llevan la licencia GPL-3.0 del repositorio. `bin/` se borra con `clean-project.ps1`.

Dentro del repositorio, sin paquete, se importa [el `.targets`](../../QuicNet.Warp.AddOn/build/QuicNet.Warp.AddOn.targets) con `<Import Project="..\QuicNet.Warp.AddOn\build\QuicNet.Warp.AddOn.targets" />`.

Arranca antes de `Main`, registra el dispositivo la primera vez (`WarpAcceptTerms` acepta las condiciones de Cloudflare) y desde entonces **todo el TCP y UDP a Internet sale por WARP**, incluidos MsQuic y las bibliotecas nativas. Este equipo y la red local siguen directos. No pide administrador ni cambia la red del equipo. Con `<WarpUdp>false</WarpUdp>` solo se desvía el TCP y las llamadas siguen en directo; con `<WarpAutoStart>false</WarpAutoStart>` no arranca solo. A través de otra biblioteca no se activa.

```mermaid
flowchart LR
  P[Programa] -->|connect / sendto| G[Gancho: cambia el destino]
  G --> R[Reenviador en 127.0.0.1]
  R -->|TCP| H3[CONNECT sobre HTTP/3]
  R -->|UDP| IP[Túnel IP sobre TCP 443]
  H3 --> W[WARP]
  IP --> W
```

- **Solo cambia direcciones.** Los datos los sigue moviendo Windows. En UDP, además, se restaura la dirección de origen al recibir, también en las colas de finalización y en el grupo de hilos de Windows que usa .NET con AOT ([Hooks](../../QuicNet.Warp.AddOn/Hooks.cs)).
- **Parcheado** ([Detour](../../QuicNet.Warp.AddOn/Detour.cs)): salto al principio de cada función, con trampolín. Ante una instrucción que no reconoce, no activa el añadido.
- **Si WARP falla**, el tráfico sale en directo y se anota en `Trace`. `WarpAddOnOptions.FallbackToDirect = false` lo impide.
- **Control manual:** `WarpAddOn.Stop()` deja de desviar; `Udp`, `Direct` y `AccountPath` se pasan a `WarpAddOn.Start`.

| Comprobado con una aplicación AOT que no menciona WARP | Resultado |
| --- | --- |
| `HttpClient` por HTTP/2 y por HTTP/3 (MsQuic) | `warp=on` |
| `ClientWebSocket` | Conecta |
| `UdpClient` contra un servidor STUN | Dirección pública de WARP, respuesta atribuida al servidor real |
| Descarga de 50 MB | 0,6–1,6 s |
| Alta de un dispositivo nuevo con los ganchos ya puestos | Funciona |
| Paquetes consumidos desde un proyecto ajeno al repositorio, en AOT | Igual que arriba |
| Windows Defender en tiempo real | Ningún aviso en la prueba del gancho; no se probaron otros antivirus |

Lo que no cubre o cambia:

- **`msquic.dll`.** La publicación AOT no lo incluye; el `.targets` copia el oficial de .NET. **Con la compilación propia de `QuicPunch`, que QuicNet publica, el saludo TLS de `System.Net.Quic` falla** y el TCP sale en directo: hay que resolverlo antes de añadirlo a QuicNet.
- **Conexiones directas entre contactos.** El UDP saliente va por WARP, con su NAT simétrico: la apertura de NAT no funcionará en general. Si un socket ya recibió de un par en directo, le responde en directo (sin probar).
- **No se desvían** las conexiones entrantes, los procesos hijos, la resolución de nombres, RIO ni `WSAConnectByName`.
- Una conexión rechazada parece establecerse y se corta a continuación.
- **Solo Windows x64.** En otros sistemas no hace nada.

## Comprobar

```powershell
./scripts/test.ps1 -Tests warp,warp-addon
./scripts/test.ps1 -Tests warp-live
```

`warp` usa una API y un WARP simulados (el servidor HTTP/3 es Kestrel); `warp-addon` pone los ganchos contra ellos y repite con el grupo de hilos de Windows. `warp-live` usa Cloudflare con el dispositivo guardado en `%LOCALAPPDATA%\QuicNet\warp\device.json`: es la prueba que conviene lanzar **durante un partido**. Sin dispositivo guardado, registra uno si se le pasa `--accept-terms`:

```powershell
dotnet run --project QuicPunchTests -c Test -- --test-warp-live --accept-terms
```

## Medido el 24 de diciembre de 2026

Windows 11, red doméstica española sin IPv6, .NET 11.

| Prueba | Resultado |
| --- | --- |
| `cdn-cgi/trace` a través de la librería | `warp=on`, salida por Madrid con otra IP |
| Abrir la sesión | 104–113 ms |
| Los cinco relés Nostr | Conectan, de 0,2 a 0,7 s |
| Descarga de 50 MB | 0,6–2 s (400 Mbit/s o más) |
| 200 conexiones simultáneas | Todas abiertas |
| Puertos UDP 443, 500, 1701, 4500, 4443, 8443, 8095 | Todos responden |
| `CONNECT` por HTTP/2 (TCP 443) | 400: ese modo no existe por TCP |
| Red del equipo antes y después | Idéntica |
| Abrir el túnel IP | 204 ms |
| DNS por UDP a `1.1.1.1`, `8.8.8.8`, `9.9.9.9` y por IPv6 | Responden, de 12 a 18 ms |
| QUIC (msquic) a tres servidores por el reenviador | Conecta, de 47 a 491 ms |
| Consultas UDP sin respuesta (directo: ninguna) | 0,2 % a 50/s, 0,8 % a 500/s, 10–12 % a 2500/s; la librería no descartó ninguna |

## Límites

- **TCP necesita UDP hacia WARP.** Por TCP 443 el servidor solo ofrece `CONNECT-IP`: sirve para UDP, pero llevar TCP por él exigiría una pila TCP en C# o un adaptador TUN.
- **Android, sin TCP.** .NET no trae QUIC ahí. El túnel de UDP no lo necesita, pero no está probado en Android.
- **UDP solo es transparente con el añadido.** Sin él hay que usar `WarpUdp` o el reenviador.
- **Servicio ajeno y no documentado.** Cloudflare puede cambiar la API, limitar los altas o rechazar clientes no oficiales sin avisar. No debe ser la única vía.
- **No está comprobado durante un bloqueo real** que el operador deje pasar `162.159.198.x`. La API de registro sí está detrás de Cloudflare: conviene registrar antes.
- **`speed.cloudflare.com` falla a veces** (una de cada ocho, más o menos) en sesiones recién abiertas. Sin WARP no falla, y con otros destinos tampoco. Causa sin identificar.
- **Borrar el dispositivo no corta al instante:** tras el `DELETE` siguió conectando unos segundos después.

## Qué ve Cloudflare

La IP real, a qué direcciones se conecta, el nombre en el TLS de cada una, horarios y volumen, además de las consultas DNS. El contenido no, siempre que dentro del túnel vaya TLS.

## Antes de integrarla

1. En modo **solo Tor** no debe usarse: sus conexiones saldrían fuera de Tor. Al referenciarla desde la aplicación, añadir `QuicNet.Warp` a `ShippedProjects` en [EgressTests.Sources.cs](../../QuicPunchTests/Tests/EgressTests.Sources.cs) y cerrar sus sockets con la puerta de `SecureNetwork`.
2. Mantener la comprobación de transparencia de certificados en los manejadores que pasen por WARP.
3. Guardar la cuenta donde solo la lea el usuario (DPAPI en Windows), nunca en cachés ni registros.
4. Decir en la interfaz que se usa Cloudflare y pedir la aceptación de sus condiciones antes de registrar.
5. Decidir cuándo: lo prudente es solo cuando la vía directa falle.

## Fuentes

[Arquitectura del cliente](https://developers.cloudflare.com/cloudflare-one/team-and-resources/devices/cloudflare-one-client/configure/route-traffic/client-architecture/) · [IP y puertos](https://developers.cloudflare.com/cloudflare-one/team-and-resources/devices/cloudflare-one-client/deployment/firewall/) · [modo proxy sobre QUIC](https://blog.cloudflare.com/faster-sase-proxy-mode-quic/) · [condiciones de la aplicación](https://www.cloudflare.com/application/terms/) · [usque](https://github.com/Diniboy1123/usque), cliente libre del que salen los detalles del protocolo
