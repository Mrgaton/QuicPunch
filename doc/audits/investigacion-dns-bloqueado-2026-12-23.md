# Investigación: descubrimiento, buzón y actualizaciones con el DNS cifrado bloqueado

23 de diciembre de 2026, sobre el árbol de trabajo (`899513c` más cambios sin confirmar). La investigación se hizo sin cambiar código del producto.

> **Decisión posterior, el mismo día, ya programada** en [SecureNetwork.Backup.cs](../../QuicPunch/Security/SecureNetwork.Backup.cs): solo IP incluidas, sin DNS del sistema ni caché en disco, probando candidatas hasta que una responde. Los dos relés de Cloudflare usan además IP prestadas; el dominio propio, solo las suyas. Con los 13 resolutores apuntando a direcciones muertas conectaron los cinco relés, el CDN, GitHub y los dos STUN: unos 4,3 s la primera vez y menos de 1 s las siguientes (medido). Se probaron además las seis combinaciones que faltan en la [tabla](#por-ip-propia-y-ajena), y todas respondieron. Las secciones 4 y 7 son el análisis previo a esa decisión.

Cómo leer las afirmaciones:

- **Leído**: se ve en el código de este repositorio.
- **Medido**: probado hoy, con las condiciones de la [sección 3](#3-mediciones).
- **Documentado**: lo dice la documentación enlazada.
- **Deducido**: consecuencia razonada que no se ha reproducido.

Índice: [resumen](#1-resumen) · [dónde encaja](#2-qué-hace-hoy-el-código-y-dónde-encaja) · [mediciones](#3-mediciones) · [opciones](#4-opciones) · [límites](#5-lo-que-no-resuelve) · [Cloudflare](#6-condiciones-de-cloudflare) · [plan](#7-recomendación-y-plan) · [no verificado](#8-lo-que-no-se-ha-verificado) · [fuentes](#fuentes)

---

## 1. Resumen

**Sí, se puede seguir encontrando contactos, buzón y actualizaciones con el DoH bloqueado.** Conectar a una IP fija no toca la validación: el certificado y la transparencia se siguen comprobando contra el nombre real (medido).

**La idea de las IP de Cloudflare es cierta en la práctica, con cinco correcciones:**

1. **No sirve cualquier IP de Cloudflare.** `1.1.1.1` y `104.16.132.229` responden 403; las otras ocho probadas sirvieron los dominios que se les pidieron (medido).
2. **Solo cubre una parte.** Están en Cloudflare `purplerelay.com`, `relay.primal.net`, el CDN y `cloudflare-dns.com`. No lo están otros tres relés, GitHub ni los STUN de Google (medido por DNS).
3. **Para `cdn.gato.ovh` no debe hacerse.** Es un dominio propio, y el acuerdo de Cloudflare prohíbe hacer que su tráfico vaya a una IP que no le haya asignado (documentado, [sección 6](#6-condiciones-de-cloudflare)).
4. **Es un comportamiento, no una garantía.** Cloudflare ya lo ha restringido antes para algunas IP (documentado).
5. **No sirve contra un bloqueo por nombre.** El nombre real viaja a la vista en el SNI (deducido de TLS; .NET 11 no tiene ECH, medido).

**Recomendación**, solo cuando ningún resolutor contesta, solo en modo directo y solo para una lista cerrada de servidores de la aplicación:

1. Última respuesta buena guardada en disco.
2. **DNS del sistema, con aviso visible.** Es lo que más cubre y no caduca. Revela a la red poco que no vea ya por el SNI.
3. IP incluidas en la aplicación, como semilla para la primera instalación o un DNS que falle o mienta.

Las IP compartidas de Cloudflare quedan como candidatas extra para los dos relés ajenos. La lista firmada en el manifiesto y más servidores DoH no compensan ahora.

---

## 2. Qué hace hoy el código y dónde encaja

| Pieza | Estado leído |
| --- | --- |
| [SecureNetwork.cs](../../QuicPunch/Security/SecureNetwork.cs) | 13 resolutores fijos, plazo total de 8 s y 1,2 s por intento. Sin respuesta de ninguno, devuelve lista vacía y lanza «nombre desconocido», igual que si el nombre no existiera. `ConnectCallback` es el único sitio donde se eligen direcciones |
| [SecureNetwork.Egress.cs](../../QuicPunch/Tor/SecureNetwork.Egress.cs) | En solo Tor, o con proxy de Tor, hay un `Tunnel` no nulo. La descarga de Tor lleva el suyo |
| [SecureNetwork.Access.cs](../../QuicPunch/Security/SecureNetwork.Access.cs) y [NetworkAccess.cs](../../QuicPunch/Diagnostics/NetworkAccess.cs) | El diagnóstico ya distingue «DNS cifrado bloqueado»: falla el DoH y el HTTPS con DNS del sistema funciona. Si un relé conecta, no diagnostica nada |
| [NostrDiscovery.cs](../../QuicPunch/Discovery/NostrDiscovery.cs) y [NostrMailbox.cs](../../QuicPunch/Discovery/NostrMailbox.cs) | Cinco relés fijos. Límite de 10 s por conexión, **que incluye la resolución** |
| [StunGatherer.cs](../../QuicPunch/Discovery/StunGatherer.cs) | STUN por nombre, más cinco listas de `raw.githubusercontent.com`, algunas con IP literales. Guarda caché en disco |
| [UpdateManifest.cs](../../QuicNet.Shared/Updates/UpdateManifest.cs) | Manifiesto firmado en `cdn.gato.ovh`; la descarga tiene que ser del mismo servidor. Ignora los campos que no conoce |
| [CertificateTransparencyLog.cs](../../QuicPunch/Security/CertificateTransparencyLog.cs) | La lista de registros solo se renueva **tras un DoH con éxito** |

Tres consecuencias:

- **Sin STUN no basta con llegar a los relés.** El anuncio se quedaría con direcciones locales, salvo lo que aporte el router por UPnP o PCP (deducido). Los STUN también necesitan resolverse.
- **Con descarte silencioso solo se prueban 7 de los 13 resolutores**, los índices 0 a 6, y se rinde a los 8 007 ms (medido sin red). En una red sin IPv6 los de IPv6 fallan al instante y se llega algo más lejos (deducido). Añadir resolutores al final de la lista no ayuda.
- **El límite de 10 s de los relés deja 2 s** para conectar después de agotar el DoH. El respaldo no puede esperar a que venzan los 8 s.

**Dónde encaja.** En `ResolveCoreAsync`, cuando `tunnel == null`, las dos consultas terminan con `Index == -1` y el nombre está en la lista cerrada. Un NXDOMAIN o una respuesta vacía de un resolutor se respetan. Conviene un parcial nuevo, `SecureNetwork.Fallback.cs`, enganchado con un método parcial para que `QuicNet.ReleaseTools`, que enlaza `SecureNetwork.cs`, no lo arrastre.

---

## 3. Mediciones

Una sola red doméstica, Windows 11, .NET 11.0.1, **sin IPv6** (ni dirección global ni ruta por defecto). El programa de prueba, fuera del repositorio, enlaza `SecureNetwork.cs` y la comprobación de transparencia del producto y solo sustituye la IP de `ConnectCallback`. Peticiones de lectura; en Nostr solo `REQ` de un identificador inexistente y `CLOSE`, **sin publicar eventos**.

### Registros DNS de hoy

| Servidor | A | AAAA | ¿Cloudflare? | Publica ECH |
| --- | --- | --- | --- | --- |
| `purplerelay.com` | 104.21.16.1, 104.21.32.1 | 2606:4700:3030::6815:1001, ::6815:2001 | Sí | Sí |
| `relay.primal.net` | 104.26.8.197, 104.26.9.197, 172.67.68.169 | 2606:4700:20::681a:8c5, ::681a:9c5, ::ac43:44a9 | Sí | No |
| `cdn.gato.ovh` | 104.21.6.242, 172.67.135.125 | 2606:4700:3032::ac43:877d, 2606:4700:3037::6815:6f2 | Sí | Sí |
| `cloudflare-dns.com` | 104.16.248.249, 104.16.249.249 | 2606:4700::6810:f8f9, ::6810:f9f9 | Sí | No |
| `stun.cloudflare.com` | 162.159.207.0 | 2606:4700:49:: | Sí | — |
| `stun.l.google.com` | 74.125.250.129 | — (no consultado) | No | — |
| `nostr.oxtr.dev` | 144.76.199.124 | — | No | No |
| `offchain.pub` | 23.137.254.12 | — | No | No |
| `nostr.bitcoiner.social` | 23.137.255.132 | — | No | No |
| `raw.githubusercontent.com` | 185.199.108.133 a .111.133 | 2606:50c0:8000::154 a 8003::154 | No | No |

### Por IP propia y ajena

En todas las filas que dicen 200 o 101, el certificado y la transparencia pasaron para el nombre real.

| IP de Cloudflare | De quién es | `purplerelay.com` | `relay.primal.net` | `cdn.gato.ovh` | `cloudflare-dns.com` |
| --- | --- | --- | --- | --- | --- |
| 104.21.16.1 | purplerelay | WS 101 | WS 101 | 200 | 200 |
| 104.26.8.197 | primal | WS 101 | WS 101 | 200 | — |
| 172.67.135.125 | CDN | WS 101 | — | 200 | 200 |
| 104.16.248.249 | cloudflare-dns | 200 | — | 200 | 200 |
| 104.18.20.20 | ajena | — | WS 101 | 200 | — |
| 162.159.140.245 | ajena | WS 101 | — | 200 | 200 |
| 188.114.96.3 | ajena | WS 101 | WS 101 | 200 | 200 |
| 162.159.207.0 | STUN de Cloudflare | — | WS 101 | 200 | — |
| 1.1.1.1 | resolutor | 403, error 1034 | — | 403 | — |
| 104.16.132.229 | cloudflare.com | 403, error 1034 | WS 403 | 403 | — |

«—» es que no se probó. «WS 101» incluye el `REQ` contestado con `EOSE`. Para el CDN se pidió solo la cabecera del manifiesto beta, así que sus 403 no muestran el código de error.

**Por qué fallan las dos últimas.** El error 1034 es la validación de IP en el borde: hay rangos reservados a cuentas concretas, como direcciones propias, estáticas o dedicadas, y Cloudflare cita `1.1.1.1` como caso ([documentación](https://developers.cloudflare.com/support/troubleshooting/http-status-codes/cloudflare-1xxx-errors/error-1034/)). Que `104.16.132.229` pertenezca a ese grupo es deducido. Dos cosas importan:

- Estar en los [rangos publicados](https://www.cloudflare.com/ips/) no basta: `104.16.132.229` está dentro de `104.16.0.0/13`. `1.1.1.1` ni siquiera figura en ellos.
- El TLS **termina bien** y el rechazo llega como HTTP 403. `ConnectCallback` no puede detectarlo.

### El resto

| Prueba | Resultado |
| --- | --- |
| WebSocket a `nostr.oxtr.dev`, `offchain.pub` y `nostr.bitcoiner.social` por su IP | 101 y `EOSE` en los tres; los dos últimos envían además `AUTH` |
| `nostr.oxtr.dev` y `raw.githubusercontent.com` por 104.21.16.1 | Falla el saludo TLS: Cloudflare no sirve dominios ajenos |
| `raw.githubusercontent.com` por 185.199.108.133 y 111.133; `www.gstatic.com` por su IP | 200 |
| DoH en `dns10.quad9.net` (9.9.9.10), `unfiltered.adguard-dns.com` (94.140.14.140) y `doh.opendns.com` (208.67.222.222) | Los tres responden |
| STUN a 162.159.207.0:3478 | Responde |
| `Socket.ConnectAsync` con una IP muda delante de una buena | Con límite de 10 s no llega a la segunda; con 30 s llega a los 14 s |
| ECH en .NET 11.0.1 | `SslClientAuthenticationOptions` no tiene ninguna propiedad de ECH, ni hay tipos en `System.Net.Security` o `System.Net.Http` |

La fila de la IP muda obliga a probar candidatas **escalonadas y con plazo propio**. Pasar la lista entera a `ConnectAsync`, como hoy, no vale para IP que pueden estar caducadas o filtradas.

### IPv6

No se pudo medir. Los rangos publicados incluyen siete bloques IPv6 y los cuatro dominios de Cloudflare anuncian AAAA. Que funcionen de forma cruzada como en IPv4 es deducido.

---

## 4. Opciones

| Opción | Qué bloqueo supera | Cuánto dura | Privacidad | Riesgo | Veredicto |
| --- | --- | --- | --- | --- | --- |
| **Última IP buena en disco** | DoH bloqueado por IP o nombre, si antes funcionó una vez | Hasta que el servidor cambie de IP | Sin consultas. En disco, solo servidores de la aplicación | Entrada vieja. Un archivo alterado solo puede denegar el servicio | **Sí** |
| **DNS del sistema con aviso** | Cualquier bloqueo de DoH, para todos los servidores | No caduca | El resolutor de la red ve esos nombres, que ya ve en el SNI. Los de STUN, sin SNI, sí son información nueva | Respuestas falsas: las rechaza el certificado | **Sí** |
| **IP propias de cada servidor, incluidas** | Lo mismo, también en la primera instalación y con el DNS filtrado | Sin plazo garantizado; cada versión las renueva | Sin consultas | IP reasignada: su nuevo dueño ve que alguien pide ese nombre, pero no puede suplantarlo | **Sí, como semilla** |
| **IP compartidas de Cloudflare** | Además, el filtrado de algunos prefijos | Mientras Cloudflare no valide más | Igual | Los dominios de Cloudflare caen juntos. No para el dominio propio | Extra, solo relés ajenos |
| **Lista firmada en el manifiesto** | Ninguno nuevo: hay que llegar antes al CDN | Hasta la siguiente lista | Sin consultas nuevas | Cambio de formato. Una lista mala solo desvía o deniega, no suplanta | No ahora: cada versión ya trae IP nuevas |
| **Más resolutores DoH** | Listas de bloqueo incompletas, no el filtrado por categoría | Años | Más terceros que ven consultas | Hoy no se llegaría a probarlos | No sin probarlos en paralelo |
| **DoH por IP de Cloudflare** | Bloqueo de `1.1.1.1` por IP, no del nombre `cloudflare-dns.com` | Mientras 104.16.248.249 y 249.249 sigan siendo sus IP | Como hoy | El mismo nombre que ya se intenta | Barato: añadir esas dos, antes en la lista |

Bloquear el DoH suele hacerse con reglas de cortafuegos contra los proveedores conocidos por TCP 443 ([ejemplo de Fortinet](https://community.fortinet.com/t5/FortiGate/Technical-Tip-DoH-DoT-traffic-bypassing-FortiOS-DNS-filter/ta-p/193862)) para que se use el DNS de la red. En ese caso el DNS del sistema funciona por construcción (deducido).

### Sobre el DNS del sistema

- Solo para la lista cerrada. Nunca para nombres de contactos o relés que añada el usuario.
- El aviso lo tiene que dar el propio respaldo: con los relés conectados, el diagnóstico actual no ve ningún problema (leído).
- El texto actual de [NetworkAdvisor.cs](../../QuicNet.Shared/Diagnostics/NetworkAdvisor.cs) presenta el DoH como la forma de que la red no vea los nombres. Sin ECH, el SNI los muestra igual.
- Se puede forzar esta vía bloqueando el DoH. Quien lo haga aprende qué servidores de la aplicación se usan, nada de contactos ni contenido.

**Decisión del usuario:** activarlo solo (recomendado, con interruptor para desactivarlo) o pedir permiso la primera vez.

---

## 5. Lo que no resuelve

| Obstáculo | Por qué |
| --- | --- |
| Bloqueo por SNI | El nombre real va en claro con cualquier IP |
| Bloqueo por rangos IP | Un proveedor puede filtrar prefijos de Cloudflare, y Cloudflare no garantiza que no ocurra ([documentación](https://developers.cloudflare.com/support/troubleshooting/general-troubleshooting/potential-isp-blocking/)). Sin Cloudflare quedan tres relés y ni CDN ni actualizaciones |
| Inspección TLS | Se sigue rechazando, como debe ser |
| Salida solo por proxy | `UseProxy = false`. Es la fase 1 de la [otra investigación](investigacion-redes-restringidas-2026-12-23.md#8-plan) |
| UDP bloqueado | Tampoco cambia: ver la misma investigación |
| Solo Tor | Queda fuera a propósito: nada de esto sale directo |

### ¿Cambia algo ECH?

No hoy.

- .NET 11 no lo ofrece (medido). La [petición](https://github.com/dotnet/runtime/issues/43912) sigue abierta, sin API aprobada ni versión.
- OpenSSL 4.0 [ya lo incluye](https://openssl-library.org/post/2026-04-14-openssl-40-final-release/) y Android 17 [lo trae para sus pilas de Java](https://developer.android.com/privacy-and-security/encrypted-client-hello), pero `SslStream` no expone cómo usarlo. Que no se active solo en Android es deducido.
- Aunque llegara, solo lo publican `purplerelay.com` y el CDN de la lista (medido). Cloudflare lo activa por defecto [en zonas gratuitas](https://developers.cloudflare.com/ssl/edge-certificates/ech/), con `cloudflare-ech.com` como nombre visible.
- La clave de ECH llega por DNS, así que una red que controla el DNS puede quitarla (documentado en la misma página).
- Puede bloquearse ECH entero: [Rusia lo hizo en 2024](https://therecord.media/russia-blocks-thousands-of-websites-that-use-cloudflare-service) contra la combinación de ese nombre con la extensión.

---

## 6. Condiciones de Cloudflare

**No es *domain fronting*.** Esa técnica pone un dominio en la consulta DNS y el SNI y otro distinto en la cabecera `Host`, oculta dentro del TLS ([Fifield y otros, 2015](https://www.petsymposium.org/popets/2015/popets-2015-0009.php)). Aquí SNI y `Host` llevan el dominio real; solo se omite la consulta DNS. Cloudflare entrega el certificado de ese dominio (medido).

**Dominio propio (`cdn.gato.ovh`).** El [acuerdo de suscripción](https://www.cloudflare.com/terms/), apartado 2.2.1(b), prohíbe causar, directa o indirectamente, que el tráfico de un dominio propio vaya a «an IP address that was not assigned by Cloudflare for the domain», salvo permiso escrito. Incluir en la aplicación IP ajenas para el CDN encaja en eso. Sus IP asignadas y la última respuesta buena no (deducido). La página anuncia una versión nueva del acuerdo para el 15 de enero de 2027, que no he revisado.

**Relés ajenos.** El acuerdo obliga a quien lo acepta; los visitantes de un sitio no son parte, y las [condiciones de la web](https://www.cloudflare.com/website-terms/) no cubren los sitios de los clientes. No encontré ninguna norma de Cloudflare que permita o prohíba a un cliente conectar a otra de sus IP, ni ninguna declaración oficial sobre *fronting*.

**Estabilidad.** Los rangos son compartidos y [cambian poco](https://developers.cloudflare.com/fundamentals/concepts/cloudflare-ip-addresses/), pero nada promete que cualquier IP sirva cualquier dominio. La validación del borde que produce el 1034 es un endurecimiento de ese tipo.

---

## 7. Recomendación y plan

Orden de candidatas cuando ningún resolutor contesta: **disco → DNS del sistema → semillas incluidas**, probadas de forma escalonada. Con una IP que funciona, se recuerda; si el certificado no llega a validarse o hay 403, el siguiente intento empieza por otra.

Lista cerrada: los cinco relés, `cdn.gato.ovh`, `raw.githubusercontent.com`, `www.gstatic.com` y los STUN incluidos.

| Fase | Contenido | Tamaño |
| --- | --- | --- |
| 1 | `SecureNetwork.Fallback.cs`: distinguir «nadie contestó» de «no existe», disco y DNS del sistema, conexión escalonada, aviso, y recordar que el DoH está caído para no esperar 8 s cada vez | Medio |
| 2 | Semillas incluidas con su fecha, comprobación de que siguen respondiendo antes de publicar, y renovar la lista de transparencia también por esta vía | Pequeño |
| 3 | Opcional: las dos IP de `cloudflare-dns.com` al principio de la lista y, si hace falta, resolutores en paralelo | Pequeño |

**Garantías que hay que probar en cada fase:**

- Con `tunnel != null` no se usa disco, DNS del sistema ni semillas. La consulta del sistema no es un socket que el guardián pueda cerrar, así que el modo se mira antes y después, como en `OtherHttpsAsync`.
- [EgressTests.Sources.cs](../../QuicPunchTests/Tests/EgressTests.Sources.cs) rechazará el nuevo uso de `Dns` hasta que se revise y se anote.
- El certificado y la transparencia se validan igual con una IP del disco o incluida; un certificado de otro nombre se rechaza.
- Un NXDOMAIN de un resolutor no activa el respaldo, y un nombre fuera de la lista tampoco.
- Una IP muda delante no agota el plazo del relé.
- Ninguna petición nueva lleva datos del usuario ni del proyecto.

**Suites:**

```powershell
./scripts/test.ps1 -Tests doh,egress,network-access,connection-diagnosis,nostr-trust,nostr-mailbox,stun-validation,updates
```

Y en el laboratorio de `scripts/test-restricted-net.sh`, casos nuevos con el DoH rechazado y descartado, con y sin DNS de la red.

### Observaciones fuera de alcance

- El WebSocket de descubrimiento envía `User-Agent: QuicPunch-Discovery/1.0`, que identifica el proyecto ante cada relé (leído).
- `stun.syncthing.net`, de la lista de STUN incluidos, hoy no existe (NXDOMAIN, medido).
- El recorte a 7 resolutores afecta también al diagnóstico, que solo consulta esos mismos (leído).
- El informe de errores, los modelos de voz y otras descargas usan el mismo DoH y quedarían igual sin DNS: no están en la lista propuesta (deducido).

---

## 8. Lo que no se ha verificado

- **Ninguna red que bloquee el DoH de verdad.** Se probó conectar por IP, no el respaldo completo, que no existe todavía.
- IPv6, móvil, Android y Linux.
- Más de un punto de la red de Cloudflare y más de un día. Las IP pueden comportarse distinto en otro país.
- Las dos IP que no contestaron en la medición previa: no sé cuáles eran ni por qué.
- Una descarga completa de una actualización por IP fija; solo la cabecera del manifiesto.
- Publicar y recibir un anuncio o un mensaje por los relés; solo conexión y suscripción.
- Con qué frecuencia cambian las IP de los relés que no están en Cloudflare.
- Si Chrome en modo automático vuelve al DNS del sistema, y las páginas de Mozilla sobre su dominio canario (bloqueadas a la lectura automática).

## Fuentes

**Cloudflare:** [error 1034](https://developers.cloudflare.com/support/troubleshooting/http-status-codes/cloudflare-1xxx-errors/error-1034/) · [direcciones IP](https://developers.cloudflare.com/fundamentals/concepts/cloudflare-ip-addresses/) · [rangos publicados](https://www.cloudflare.com/ips/) · [bloqueo por proveedores](https://developers.cloudflare.com/support/troubleshooting/general-troubleshooting/potential-isp-blocking/) · [ECH](https://developers.cloudflare.com/ssl/edge-certificates/ech/) · [acuerdo de suscripción](https://www.cloudflare.com/terms/) · [condiciones de la web](https://www.cloudflare.com/website-terms/)

**ECH:** [petición en .NET](https://github.com/dotnet/runtime/issues/43912) · [OpenSSL 4.0](https://openssl-library.org/post/2026-04-14-openssl-40-final-release/) · [Android](https://developer.android.com/privacy-and-security/encrypted-client-hello) · [RFC 9849](https://datatracker.ietf.org/doc/rfc9849/) · [bloqueo en Rusia](https://therecord.media/russia-blocks-thousands-of-websites-that-use-cloudflare-service)

**Otras:** [*domain fronting*, PoPETs 2015](https://www.petsymposium.org/popets/2015/popets-2015-0009.php) · [Fortinet y el DoH](https://community.fortinet.com/t5/FortiGate/Technical-Tip-DoH-DoT-traffic-bypassing-FortiOS-DNS-filter/ta-p/193862)
