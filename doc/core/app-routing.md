# Encaminamiento por aplicación

Cada aplicación sale por su propio túnel, con su política, sin redirigir el resto del equipo. Está en [`QuicNet.Routing`](../../QuicNet.Routing/) (biblioteca sin dependencias) y [`QuicNet.Routing.Cli`](../../QuicNet.Routing.Cli/) (`quicroute`). **QuicNet todavía no lo ofrece en su interfaz.**

## Arquitectura

```text
captura                          control                        salida
─────────────────────────        ─────────────────────────      ─────────────────────────
variables de proxy / Chromium ─┐                             ┌─ WARP (TCP, UDP, paquetes)
espacio de red + proxy (Linux) ┼─► LocalGateway ─► AppRouter ┼─ contacto de QuicNet (TCP)
ganchos en el proceso (WARP)  ─┘    (una por app)  política  ├─ SOCKS5 ajeno, como Tor (TCP)
espacio de red + TUN (Linux) ──────────────────────────────► └─ directo / bloqueado
                                 paquetes enteros (IPacketTunnel)
```

| Pieza | Qué hace |
| --- | --- |
| `IAppTunnel`, `IPacketTunnel` | Contrato de una salida. Añadir un transporte es implementarlo |
| `RouteProfile`, `RouteRule` | Túnel de la aplicación y excepciones por destino (nombre, `*.dominio`, red, puerto) |
| `AppRouter`, `RouteMetrics` | Elige túnel, corta si falla y cuenta conexiones, bytes, fallos y tiempos (también como `Meter` `QuicNet.Routing`) |
| `LocalGateway` | SOCKS5 (con UDP) y proxy HTTP en 127.0.0.1, un puerto y una contraseña por aplicación |
| `RoutedApp` | Lanza el programa, sigue a sus hijos, lo reconoce por proceso y vigila sus sockets |
| `NamespaceHost`, `NamespaceShim` | Aislamiento de Linux |
| `ExitTunnelHandler`, `PeerTunnel` | [Salida a través de un contacto](#salida-a-través-de-un-contacto) |

Se reutiliza lo que ya había: el multiplexor QUIC con sus permisos por protocolo, el punto de salida de `SecureNetwork` (el mismo que usa solo Tor), el adaptador TUN de Linux de la VPN, el cliente [WARP](cloudflare-warp.md) y sus ganchos de Winsock. La VPN entre contactos sigue aparte: une redes, no aplicaciones.

## Uso

```powershell
dotnet run --project QuicNet.Routing.Cli -- run --tunnel warp -- curl.exe https://www.cloudflare.com/cdn-cgi/trace
```

| Opción | Efecto | Sistema |
| --- | --- | --- |
| *(ninguna)* | Variables de proxy, o parámetros de Chromium si lo reconoce; vigila sockets y avisa | Windows, Linux |
| `--kill-on-leak` | Cierra el programa al verlo salir por fuera | Windows, Linux |
| `--dotnet-hook` | Ganchos dentro de un programa .NET que ignora los proxies (`DOTNET_STARTUP_HOOKS`); solo WARP | Windows x64 |
| `--isolate` | Espacio de red propio: solo sale lo que usa el proxy | Linux |
| `--transparent` | Espacio de red propio con TUN: sale todo, sin configurar nada; solo WARP | Linux |
| `--rule destino=túnel` | Excepción (`direct`, `block` u otro túnel); vale la primera que coincida | |

`--tunnel` admite `warp`, `direct` o `socks5://usuario:clave@dirección:puerto`. La primera vez con WARP hace falta `--accept-terms`.

Desde código:

```csharp
var router = new AppRouter(new DirectTunnel(), new PeerTunnel(_ => new(multiplexor)));
var perfil = new RouteProfile { Name = "navegador", Tunnel = "peer", Rules = [new("*.local.example", "direct")] };
await using var app = RoutedApp.Start(router, new RoutedAppOptions { Profile = perfil, FileName = "curl" });
app.Leaked += fuga => Console.WriteLine(fuga);
```

`SecureNetwork.UseRoute(...)` lleva por un túnel las conexiones HTTPS y WebSocket del propio QuicNet (descubrimiento, actualizaciones, descargas, DoH incluido). No mueve QUIC, STUN ni la perforación, y solo Tor manda sobre él.

### Salida a través de un contacto

`PeerTunnel` envía las conexiones por la conexión QUIC cifrada (poscuántica) con un contacto, que las abre desde su red. El que presta la salida registra `ExitTunnelHandler` con una `ExitPolicy`:

- Nadie entra salvo que `Allowed` lo diga; no hay permiso heredado ni pregunta automática, y se vuelve a consultar en cada conexión.
- Por defecto no se llega a su equipo ni a su red local, tampoco con un nombre que resuelva allí.
- Respeta su modo solo Tor, y limita las conexiones simultáneas.

El contacto ve los destinos, como cualquier salida. Solo lleva TCP.

## Matriz de alternativas

| Mecanismo | Privilegios | Qué captura | Riesgos y límites | Estado |
| --- | --- | --- | --- | --- |
| Variables de proxy y parámetros de Chromium | Ninguno | TCP de quien las respeta | Se pueden ignorar; la detección de fugas es por muestreo | **Hecho** |
| Integración en la propia aplicación (`ConnectCallback`, `IAppTunnel`) | Ninguno | Lo que la aplicación decida | Requiere cambiar la aplicación | **Hecho** |
| `DOTNET_STARTUP_HOOKS` con ganchos Winsock | Ninguno | TCP y UDP de programas .NET | Parchea código en memoria: un antivirus podría marcarlo. No sirve con AOT. No incluye hijos no .NET | **Hecho** (WARP) |
| Inyección de DLL al arrancar un programa nativo (como Proxifier) | Ninguno sobre programas propios | TCP y UDP de Winsock | Más riesgo de antivirus; no entra en procesos protegidos; hay que mantener el inyector | Descartada por ahora |
| `LD_PRELOAD` (como proxychains) | Ninguno | TCP de binarios dinámicos | No afecta a Go ni a binarios estáticos; el espacio de red lo supera | Descartada |
| Espacio de red de Linux | Ninguno | Todo, sin escapatoria | Algunas distribuciones restringen los espacios de usuario (Ubuntu 24.04, con AppArmor). Los sockets Unix lo atraviesan | **Hecho** |
| cgroup + nftables/TPROXY | root | Todo lo del grupo | Toca el cortafuegos del sistema y hay que deshacerlo | No |
| Reglas del [Firewall de Windows](https://learn.microsoft.com/windows/win32/fwp/ale-layers) o filtros WFP por ejecutable | Administrador | No redirige: **bloquea** la salida directa (sirve de fail-closed) | Reglas persistentes que hay que retirar; los hijos con otro ejecutable necesitan la suya | Siguiente, sin probar |
| [Redirección de conexiones WFP](https://learn.microsoft.com/windows-hardware/drivers/network/using-bind-or-connect-redirection) | Controlador de núcleo firmado | TCP y UDP, sin que la aplicación lo sepa | Firma de controladores; un fallo bloquea el equipo | Descartada |
| [WinDivert](https://github.com/basil00/Divert) (LGPL/GPL) | Administrador | Paquetes, con su proceso | Controlador de terceros que algunos antivirus señalan; hay que hacer NAT propio | Posible |
| Wintun (ya incluido) y filtrar por proceso | Administrador | Todo el equipo; se reparte por proceso | Necesita una pila TCP/IP en modo usuario para lo que no va por WARP; cambia las rutas | Posible |
| [Filtros por aplicación de las VPN de Windows](https://learn.microsoft.com/windows/security/operating-system-security/network-security/vpn/vpn-profile-options) | Perfil VPN del sistema | Por aplicación | Solo para una VPN de Windows o un complemento UWP | Descartada |
| AppContainer sin capacidad de red | Administrador para permitirle el bucle local | Aísla, no redirige | Muchos programas no funcionan dentro | Descartada |
| [`VpnService` de Android](https://developer.android.com/develop/connectivity/vpn) con `addAllowedApplication` | Consentimiento del usuario, sin root | Todo lo de las apps elegidas | Una sola VPN activa en el sistema; hay que excluir el propio túnel con `protect` | Siguiente: usaría `IPacketTunnel` |

## Problemas y cómo se resuelven

| Problema | Solución | Lo que queda |
| --- | --- | --- |
| Fugas de DNS | La pasarela recibe nombres y los resuelve la salida; UDP por nombre se descarta; en Linux se tapan `resolv.conf`, systemd-resolved, nscd y avahi | Con solo variables de proxy, un programa puede resolver por su cuenta |
| Aplicaciones que ignoran el proxy | Aislamiento (Linux), ganchos (.NET en Windows) o, al menos, detección | En Windows sin administrador no se puede obligar a un programa nativo |
| Procesos secundarios | Objeto de trabajo (Windows), árbol de `/proc` (Linux); heredan las variables; el espacio de red los incluye a todos | Un servicio ya en marcha que haga el trabajo por él no es hijo suyo |
| Conexiones ya abiertas | Solo se encaminan programas lanzados desde aquí: no hay conexiones previas. Chromium usa un perfil aparte para que no lo absorba una ventana abierta | No se puede mover un programa en marcha; `UseRoute` no corta las conexiones que QuicNet ya tenía |
| Bucles | La pasarela bloquea cualquier destino del propio equipo; los túneles conectan fuera del proceso capturado | |
| Aislamiento entre aplicaciones | Puerto y contraseña propios; sin contraseña solo entra un proceso de esa aplicación; políticas y métricas separadas | Otro programa del mismo usuario puede leer las variables de entorno y con ellas la contraseña |
| Fail-closed | Un túnel caído falla la conexión; la salida directa hay que pedirla (`AllowDirectFallback`) y queda anotada. En los espacios de red no hay otra salida y, si muere `quicroute`, el programa se cierra | Con solo variables de proxy, lo que ignore el proxy sale |
| Captura pasiva en la red local | WARP y contacto van cifrados (`EncryptsTransport`) | `direct` y un SOCKS5 corriente no cifran nada |

### Límites del detector de fugas

Mira la tabla de sockets del sistema cada 50 ms. **Una conexión más corta puede no verse**, así que «0 fugas» no demuestra nada; `quicroute` avisa además cuando nada pasó por el túnel. De UDP solo se sabe que el socket existe, no adónde envía. Ver todas las conexiones pide ETW o WFP, con administrador. La comprobación firme es estructural (espacio de red) o desde el destino (`cdn-cgi/trace` con `warp=on`).

## Comprobado y medido

En este equipo (Windows 11 y WSL2, 24-12-2026), con el dispositivo WARP de prueba:

| Prueba | Resultado |
| --- | --- |
| `curl.exe` y Chromium sin ventana (15 procesos) | `warp=on`, sin sockets fuera |
| Programa .NET con `UseProxy = false` | Sin gancho: `warp=off`, detectado. Con `--dotnet-hook`: `warp=on` |
| Linux `--transparent`, `curl` sin configurar | `warp=on` por IPv4 e IPv6, DNS por el túnel; 20 MB en 1,3 s |
| Linux `--isolate` con `--tunnel direct` | Con proxy sale; ignorándolo no resuelve ni el nombre |
| Linux `--tunnel warp` en modo proxy, sin `libmsquic` | **Falla** (`quicroute` dice por qué); ver [lo que falta](#lo-que-falta) |

| Coste en el mismo equipo | Directo | Por la pasarela |
| --- | --- | --- |
| Abrir una conexión (Windows) | 0,1 ms | 0,4 ms |
| Un flujo (Windows / Linux) | 250–500 / 1500–1900 MiB/s | 200–260 / 900–1450 MiB/s |
| CPU por GiB, cliente y eco incluidos (Windows) | 0,5–0,8 s | 1,3–1,6 s |

Una conexión quieta ocupa unos 260 KiB administrados contando los dos extremos de la prueba. La salida por un contacto dio 90–275 MiB/s sobre QUIC en bucle local, con una conexión siguiente de 1 ms por dirección. Los tiempos con WARP real dependen de la red.

```powershell
./scripts/test.ps1 -Tests app-routing
```

Los casos de aislamiento solo corren en Linux (las pruebas compiladas en Windows necesitan además los `.so` de `QuicPunch/runtimes/linux-x64/native` junto a ellas). No usan internet.

## Lo que falta

1. Elegir aplicaciones y contactos desde la interfaz de QuicNet, y guardar el permiso de salida por contacto.
2. Android con `VpnService`.
3. Windows con administrador: bloqueo por ejecutable como fail-closed, con su retirada automática.
4. UDP a través de un contacto, y paquetes (modo transparente) por él.
5. En Linux, `--tunnel warp` fuera de `--transparent` usa el QUIC de .NET. Sin `libmsquic` falla cada conexión, y con el de este repositorio no contestó ningún servidor de WARP. Con el paquete de Microsoft no se ha probado.
6. La salida directa (y la de un contacto) prueba las direcciones de un nombre una detrás de otra. Si las primeras no escuchan, la conexión tarda: en Windows, unos 2 s por cada rechazo.
