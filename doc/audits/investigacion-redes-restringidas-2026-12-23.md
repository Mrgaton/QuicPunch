# Investigación: QuicNet en redes restringidas

23 de diciembre de 2026, sobre el árbol de trabajo (`899513c` más cambios sin confirmar). No se ha cambiado código del producto.

Cómo leer las afirmaciones:

- **Leído**: se ve en el código de este repositorio.
- **Medido**: probado en un laboratorio aislado, con las condiciones de la [sección 3](#3-mediciones).
- **Documentado**: lo dice un estándar o la documentación enlazada.
- **Deducido**: consecuencia razonada que no se ha reproducido.

Madurez de cada solución:

- **Viable**: tecnología estable, lista para producción.
- **Experimental**: funciona, pero el estándar o la implementación aún cambian.
- **Posible**: técnicamente factible, con poco beneficio o sin evidencia suficiente.
- **Administrador**: necesita permiso o configuración de quien gestiona la red.

Índice: [resumen](#1-resumen) · [estado actual](#2-qué-hay-hoy-en-el-código) · [mediciones](#3-mediciones) · [transporte y datos](#4-seguridad-del-transporte-y-seguridad-de-los-datos) · [arquitectura](#5-arquitectura-propuesta) · [escenarios](#6-escenarios) · [matriz](#7-matriz) · [plan](#8-plan) · [no verificado](#9-lo-que-no-se-ha-verificado) · [fuentes](#fuentes)

---

## 1. Resumen

**QuicNet resiste bien los NAT, pero fuera de UDP solo le queda Tor.** Y Tor no es un respaldo automático: usa otra identidad, así que un contacto WAN no puede pasar a Tor por sí solo.

Lo que más limita hoy, por orden:

1. **No hay transporte TCP para contactos WAN.** Si la red descarta UDP, no conectan nunca.
2. **Ninguna petición usa el proxy del sistema.** `UseProxy = false` es fijo. Donde solo se sale por proxy no hay ni descubrimiento, ni buzón, ni actualizaciones.
3. **La inspección TLS corta toda la señalización.** Es seguro, porque no se envía ningún dato, pero la aplicación no explica la causa.
4. **El DNS depende de 13 servidores DoH fijos.** Si se bloquean, no hay resolución aunque el DNS de la red funcione. Con descarte silencioso tarda 8 s en rendirse.
5. **Tor tampoco pasa un proxy**, porque no se le configura. Además, Snowflake no admite proxies HTTP.

La buena noticia es que **el cifrado entre equipos ya es independiente del transporte**. Por Tor ya viaja una sesión QUIC completa dentro de un flujo TCP. He llevado esa misma sesión por un relé que termina TLS, como haría un proxy corporativo:

- Conectó con la autenticación real de QuicNet, y el relé no vio texto claro.
- Rechazó una identidad equivocada y descartó los paquetes alterados.
- Rindió 85 Mbit/s en un enlace de 100, frente a 92 por UDP directo.
- Con un 1 % de pérdida bajó a 7–9 Mbit/s, frente a 87–90 por UDP. Sirve de respaldo, no de sustituto.

**Recomendación:** un relé WebSocket sobre TLS 443 que transporte los paquetes QUIC actuales sin tocar su cifrado, precedido por soporte de proxy y un diagnóstico que distinga cada caso.

**Lo que ninguna técnica puede dar:**

- Conexión en una red cuya política la prohíbe. Ahí lo correcto es decirlo y parar.
- Confidencialidad frente a quien administra el propio equipo. El cifrado entre extremos protege del intermediario, no del extremo.

---

## 2. Qué hay hoy en el código

| Mecanismo | Estado leído | Reutilizable |
| --- | --- | --- |
| QUIC directo por UDP, con apertura de NAT y máscara | [QuicPunchConnection.cs](../../QuicPunch/QuicPunchConnection.cs), [Birthday](../../QuicPunch/QuicPunchConnection.Birthday.cs) | Sí, sigue siendo la primera opción |
| Sesión segura: TLS 1.3 con X25519MLKEM768, claves fijadas, firma ML-DSA-65 ligada al canal | [MsQuicBridgeTransport.cs](../../QuicPunch/Tor/MsQuicBridgeTransport.cs), [PeerAuthentication.cs](../../QuicPunch/Security/PeerAuthentication.cs) | Sí, sin cambios |
| QUIC dentro de TCP | Clase privada `SecureTunnel` en [TorQuicConnectionManager.cs](../../QuicPunch/Tor/TorQuicConnectionManager.cs): puente UDP local ↔ flujo | Sí, extrayéndola de Tor |
| Multiplexor, permisos, recuperación de sesión de 60 s | [QuicPeerMultiplexer.cs](../../QuicPunch/Multiplexer/QuicPeerMultiplexer.cs), [SessionRecovery](../../QuicPunch/QuicPunch.SessionRecovery.cs) | Sí, no dependen del transporte |
| Sustituir la conexión en caliente | `PromoteAsync` en [Handover.cs](../../QuicPunch/QuicPunch.Handover.cs), apagado por defecto | Sí, para pasar de relé a directo |
| Salida HTTP única para toda la aplicación | [SecureNetwork.cs](../../QuicPunch/Security/SecureNetwork.cs), con una abstracción `Tunnel` que hoy solo usa Tor | Sí, es el sitio exacto para el proxy |
| Mensajes sin conexión por WSS 443 | [NostrMailbox.cs](../../QuicPunch/Discovery/NostrMailbox.cs), hasta 14 KiB cifrados entre extremos | Sí, ya funciona sin UDP |
| Diagnóstico por etapas y causas | [ConnectionDiagnostician.cs](../../QuicNet.Shared/Diagnostics/ConnectionDiagnostician.cs) | Sí, le faltan causas |
| Tor con cascada directo → Snowflake → obfs4 | [TorRuntimeManager.cs](../../QuicPunch/Tor/TorRuntimeManager.cs) | Sí, le falta proxy y WebTunnel |

**Cambios estructurales necesarios:**

- `TransportType` solo admite `Wan` y `Tor`, y mezcla tres cosas: por dónde viajan los paquetes, qué identidad se usa y qué permisos hay. Aparece en 172 líneas de `QuicPunch` y `QuicNet.Shared`. Un relé es otro camino con la **misma** identidad WAN.
- El puente nativo solo escucha en `127.0.0.1` e informa de su puerto cuando la identidad es la de Tor (`q->scope == 2` en [qp_transport.c](../../QuicPunch.AndroidProbe/native/qp_transport.c)). Hay que separar «túnel local» de «ámbito de identidad». Si no, el oyente de un relé quedaría abierto a la red.
- El acuerdo entre equipos supone una dirección IP activa. Por relé no la hay.

---

## 3. Mediciones

Laboratorio temporal con espacios de red de Linux (WSL2, .NET 11.0.100) y las bibliotecas nativas del proyecto. Cada equipo está a 10 ms del nodo central, con 100 Mbit/s y Cubic en el TCP exterior. El RTT entre equipos es de 40 ms en todos los casos.

### Coste de usar un relé TCP

| Pérdida por enlace | UDP directo | QUIC en WebSocket/TLS por relé | Un solo flujo TLS por relé |
| --- | --- | --- | --- |
| 0 % | 92 Mbit/s | 85 Mbit/s | 93 Mbit/s |
| 0,1 % | 92 Mbit/s | 38 Mbit/s | 53 Mbit/s |
| 1 % (3 rondas) | 87–90 Mbit/s | 6,6–8,5 Mbit/s | 7,2–13,1 Mbit/s |

| Latencia con el enlace cargado (p50 / p95) | UDP directo | QUIC por relé |
| --- | --- | --- |
| 0 % | 95 / 98 ms | 97–107 / 102–120 ms |
| 0,1 % | 95 / 98 ms | 199 / 306 ms |
| 1 % | 101–137 / 190–205 ms | 165–516 / 242–842 ms |

- En reposo no hay diferencia: 41 ms frente a 42 ms.
- El límite lo pone el TCP exterior, no el QUIC interior. Anidar QUIC cuesta entre un 8 % y un 35 % respecto a un flujo TLS simple.
- Preparar la conexión costó de 0,6 a 1,6 s en ambos casos, arranque de .NET incluido.
- Las filas de 0,1 % son una sola ronda.

En una de las rondas UDP con un 1 % de pérdida hubo un ping de 2 s con el enlace en reposo. No volvió a ocurrir en 646 pings posteriores, cuyo peor valor fue de 201 ms. Lo dejo anotado como caso aislado sin explicar.

### Seguridad a través del relé

| Prueba | Resultado |
| --- | --- |
| Buscar una marca conocida en lo que reenvía el relé | No aparece en 70 MB. Control: sin la capa interior, sí aparece |
| Clave fijada incorrecta | Rechazada en 0,6 s |
| Alterar todos los paquetes interiores | No conecta |
| Alterar un 2 % de los paquetes interiores | 813 descartados; la conexión sigue a 80 Mbit/s |

### Proxies en .NET

Proxy local que exige autenticación, con `ClientWebSocket` sobre `SocketsHttpHandler` y credenciales explícitas:

| Autenticación | Windows | Linux |
| --- | --- | --- |
| Ninguna, Basic, Digest | Conecta | Conecta |
| NTLM | Conecta | Falla por defecto. Conecta con `System.Net.Security.UseManagedNtlm = true` |
| Negotiate | Conecta (NTLM dentro de Negotiate) | Agotó los 6 s con un dominio ficticio. Sin probar con Kerberos real |
| Rechazo 403 | Error claro `ProxyTunnelError` | Igual |

Con proxy, `ConnectCallback` recibe la dirección del proxy y no la del destino. El DoH de `SecureNetwork` no debe intentar resolver un proxy con nombre interno.

### Inspección TLS y DNS

Con una CA de prueba en la que el proceso confiaba y las direcciones DoH reales redirigidas a un interceptor local:

| Caso | Cliente HTTP corriente | `SecureNetwork` |
| --- | --- | --- |
| Inspección TLS | Acepta el certificado y envía datos | Rechaza los 13 servidores en 0,26 s, sin enviar nada |
| DoH rechazado al instante | — | Falla en 0,07 s |
| DoH descartado en silencio | — | Falla a los 8 s |

Los tres casos terminan en el mismo error, «nombre desconocido».

### Tor tras un proxy

Con el Tor 16.0.1 y el lyrebird 0.10.0 que usa el proyecto:

| Transporte | Proxy HTTP | Proxy SOCKS5 |
| --- | --- | --- |
| Tor directo | Usa `CONNECT` con Basic | Documentado |
| obfs4, meek, WebTunnel | Aceptado | Aceptado |
| Snowflake | **Rechazado**: tipo de proxy no admitido | Solo si el proxy transporta UDP |

Con obfs4 comprobé además que `HTTPSProxy` llega hasta el puente. WebTunnel ya está incluido en el lyrebird del proyecto, pero el código no lo usa.

### UDP bloqueado

Dos nodos del laboratorio tras NAT de Linux que descartan todo el UDP: no conectan. El intento se agota a los 15 s, tras recorrer también la búsqueda de puertos, que ahí no sirve de nada.

---

## 4. Seguridad del transporte y seguridad de los datos

### Dos preguntas distintas

- **Transporte:** ¿puedo entregar bytes al otro lado? Aquí caben UDP, TCP, un proxy, un relé o una CA corporativa.
- **Datos:** ¿quién puede leerlos o cambiarlos, y con quién hablo? Aquí solo cuentan las claves fijadas de los dos equipos.

La regla que las separa: **ninguna decisión de identidad o confidencialidad puede depender del TLS exterior.** Ese TLS solo sirve para llegar al relé y ocultar metadatos a terceros.

QuicNet ya la cumple en la conexión entre equipos. La identidad se comprueba con la clave fijada y con una firma ligada al canal TLS **interior**. Si un intermediario intentara terminarlo, tendría que presentar esa clave.

### Qué arquitectura usar para los datos

| Opción | Qué aporta | Problema | Veredicto |
| --- | --- | --- | --- |
| **QUIC/TLS 1.3 actual sobre cualquier flujo** | Conserva autenticación, claves poscuánticas, streams, datagramas y permisos | Dos controles de congestión anidados | **Elegida. Viable**, medida |
| QMux dentro de TLS interior | Un solo control de congestión | [Borrador 02](https://datatracker.ietf.org/doc/draft-ietf-quic-qmux/); no cifra por sí mismo ni migra; otra pila en tres plataformas | Experimental, revisar cuando sea RFC |
| Noise | Ligero y sin certificados | Repite lo que ya hay y obliga a rehacer la parte poscuántica | Descartada |
| MLS (RFC 9420) | Grupos grandes con rotación de claves | No es un transporte; no resuelve nada entre dos equipos | Solo para salas futuras |
| Cifrado por mensaje (CMS, HPKE) | Funciona sin que ambos estén conectados | No sirve para tiempo real | Ya se usa en el buzón |
| [TLS en capa de aplicación (ATLS)](https://datatracker.ietf.org/doc/draft-friel-tls-atls/) | Misma idea que la elegida, sobre HTTP | Borrador caducado en 2021 | Solo como referencia |

La elegida tiene precedentes en producción. [Tailscale](https://tailscale.com/docs/reference/derp-servers) reenvía WireGuard ya cifrado por relés TCP 443. [Syncthing](https://docs.syncthing.net/users/relaying.html) lleva su TLS de extremo a extremo por relés públicos y vuelve a la ruta directa cuando puede. [iroh](https://docs.iroh.computer/concepts/relays) usa relés que tampoco pueden leer el tráfico.

### Qué ve cada intermediario

| Intermediario | Ve | No ve | Puede |
| --- | --- | --- | --- |
| Proxy sin inspección | Destino, volumen, horarios | Nada del contenido | Cortar |
| Proxy con inspección TLS | Lo anterior y la capa exterior, con los identificadores de ruta | Contenido entre equipos | Cortar, retrasar, analizar tamaños y ritmos |
| Relé de QuicNet | IP de ambos, volumen, horarios, quién coincide con quién | Contenido, nombres, claves | Cortar, retrasar |
| Administrador del equipo | **Todo**, si controla el sistema | — | Leer pantalla, memoria y archivos |

### Señalización bajo inspección TLS

Si algún día se acepta una CA corporativa para el TLS exterior, cada canal queda así:

| Canal | Protección propia | Qué quedaría a la vista | Decisión |
| --- | --- | --- | --- |
| Conexión por relé | QUIC/TLS interior | Metadatos | Permitir si el usuario lo acepta |
| Buzón | Cifrado entre extremos con firma | Claves públicas de Nostr y horarios | Permitir si el usuario lo acepta |
| Anuncio en sala privada | AES-256-GCM | Etiqueta de la sala | Permitir si el usuario lo acepta |
| Anuncio en el canal público | Firma, sin cifrado | IP e identidad anunciada | Avisar antes |
| Actualizaciones | Manifiesto firmado y hash | Versión descargada | Permitir |
| DoH | Ninguna | Nombres consultados; respuestas falsificables | Sustituir por el proxy, que resuelve el destino |
| Hora por HTTPS | Ninguna | Hora falsificable; rompe la comprobación de frescura | No usar |
| Informes de error y comentarios | Ninguna | **Contenido completo** | No enviar |

---

## 5. Arquitectura propuesta

```mermaid
flowchart TB
  A["Aplicaciones: chat, voz, archivos, LAN virtual"] --> M["Multiplexor y permisos"]
  M --> S["Sesión segura entre equipos: QUIC con TLS 1.3 y claves fijadas"]
  S --> P["Portador: mueve paquetes opacos"]
  P --> U["UDP directo"]
  P --> T["TCP directo a un equipo con puerto abierto"]
  P --> R["Relé WebSocket sobre TLS 443"]
  P --> O["Tor, con su propia identidad"]
  R --> X["Acceso: directo o proxy del sistema"]
  T --> X
```

- **Acceso** decide cómo salir: directo, proxy, credenciales y CA exterior aceptada.
- **Portador** mueve paquetes. No conoce identidades ni permisos.
- **Sesión segura** es la misma siempre. Es lo único que cifra y autentica datos.

### Reglas que no se negocian

1. La sesión interior exige siempre el mismo ALPN, grupo poscuántico y clave fijada. Hoy ya se comprueba al conectar.
2. Cambiar de portador nunca cambia de identidad. Tor sigue separado y nunca se activa solo.
3. El portador usado se firma en el acuerdo y se muestra en la interfaz. Quien bloquee UDP puede forzar el relé, que revela metadatos; no debe pasar inadvertido.
4. Los portadores permitidos son configurables. «Solo directo» debe impedir el relé.
5. Aceptar una CA corporativa es una decisión expresa, limitada a esa red y visible. Nunca se aplica a informes, hora ni conexiones entre equipos.
6. Las credenciales del proxy no se registran ni se envían a otro destino.
7. Ante un rechazo explícito de la política (403, dominio bloqueado) no se prueban disfraces ni se cambia a Tor.

### Orden de intentos

| Momento | Acción |
| --- | --- |
| 0 s | UDP directo por LAN, IPv6 e IPv4, como hoy |
| 0 s si la red ya se conoce sin UDP | Relé de inmediato, sin buscar puertos |
| 1,5 s sin ruta directa | Abrir el relé en paralelo |
| Conectado por relé | Usarlo y seguir buscando ruta directa, con espera creciente |
| Ruta directa estable | Pasar la sesión sin cerrarla |

El margen de 1,5 s es una propuesta: las conexiones directas del laboratorio tardaban de 0,3 a 1,3 s con NAT normal. Debe ajustarse con datos reales.

### Por qué WebSocket sobre TLS 443

| Portador TCP | A favor | En contra | Veredicto |
| --- | --- | --- | --- |
| **WebSocket propio** | Atraviesa proxies HTTP y es HTTP válido para la inspección; .NET lo incluye en las tres plataformas | Hay que mantener el relé | **Viable, elegido** |
| [TURN sobre TLS](https://www.rfc-editor.org/rfc/rfc8656.html) | Estándar, servidores maduros | No es HTTP, así que un proxy que inspeccione puede cortarlo (deducido); cliente propio | Viable, segunda opción |
| [MASQUE CONNECT-UDP](https://www.rfc-editor.org/rfc/rfc9298.html) | RFC, válido sobre HTTP/1.1, 2 y 3 | Va hacia un destino concreto. Lo que necesitan dos equipos es [un borrador](https://www.ietf.org/archive/id/draft-ietf-masque-connect-udp-listen-16.html) | Experimental |
| [WebTransport sobre HTTP/2](https://datatracker.ietf.org/doc/draft-ietf-webtrans-http2/) | Streams nativos | Borrador en última llamada | Experimental |
| TCP directo a un puerto abierto | Sin servidor ni tercero | Requiere que un equipo reciba TCP y que la red deje salir a ese puerto | Viable, complemento |
| Perforación TCP | [Cerca del 70 % de éxito](https://arxiv.org/abs/2510.27500), igual que QUIC en ese estudio | Donde se bloquea UDP suele haber también control de salida TCP (deducido) | Posible, poco beneficio |
| Relés Nostr como canal de datos | Ya existen | Límites de tamaño y frecuencia; abuso de servicios ajenos | Descartado salvo buzón |

---

## 6. Escenarios

Cada ficha sigue el mismo orden: causa, comportamiento actual, detección, solución, alternativas, criptografía, impacto, riesgos, plataformas y pruebas.

### 6.1 UDP bloqueado, TCP permitido

1. **Causa.** Cortafuegos que solo deja salir TCP. Los estudios que cita el [RFC 9308](https://www.rfc-editor.org/rfc/rfc9308.html) sitúan el bloqueo total de UDP entre el 3 % y el 5 % de las redes, con datos antiguos. [Otro trabajo](https://arxiv.org/abs/1612.07816) lo ve concentrado en empresas. Varios fabricantes, como [Fortinet](https://docs.fortinet.com/document/fortisase/latest/administration-guide/219936/blocking-quic), recomiendan bloquear QUIC para poder inspeccionar.
2. **Hoy.** Nostr y el buzón funcionan. Las conexiones WAN no llegan a abrirse y se reintentan sin fin. Tor puede funcionar con contactos que ya tengan dirección onion.
3. **Detección.** Ningún STUN responde por ninguna familia y al menos un relé Nostr sí conecta. El diagnóstico ya detecta la mitad: propone «Tu red no está dejando salir UDP».
4. **Solución.** Relé WebSocket 443. **Viable.**
5. **Respaldo.** Relé, TCP directo, buzón para texto. Tor si el usuario lo activa.
6. **Criptografía.** La sesión interior no cambia. El relé pasa a conocer IP, volumen y horarios.
7. **Impacto.** Hasta un 60 % menos de caudal con un 0,1 % de pérdida y más del 90 % con un 1 % (medido). Las llamadas notarán retrasos acumulados. El relé gasta el doble de ancho de banda del que transporta.
8. **Riesgos.** Abuso del relé como proxy abierto, colas largas y dependencia de un servicio. Mitigación: solo une a dos equipos que se piden mutuamente, con cuotas y colas cortas.
9. **Plataformas.** Igual en las tres. En Android conviene apagar la búsqueda de puertos en estas redes por batería.
10. **Pruebas.** Laboratorio con todo el UDP descartado: conectar por relé en menos de 3 s y no abrir los 256 sockets de búsqueda.

### 6.2 Restricciones de puertos o protocolos

1. **Causa.** Listas de puertos permitidos, normalmente TCP 80 y 443, o UDP limitado a DNS.
2. **Hoy.** La señalización usa 443 y pasa. El UDP entre equipos usa puertos altos y falla. De los siete puentes obfs4 escritos en el código, tres usan el 443.
3. **Detección.** Comparar STUN en puertos altos y en el 443, y TCP hacia el 443 y hacia otro puerto. Un servidor propio daría una respuesta fiable.
4. **Solución.** Relé en TCP 443. Además, un oyente UDP 443 en el relé evitaría TCP donde se permita. **Viable.**
5. **Respaldo.** Puerto de datos en 443 si el router del usuario lo concede. Es raro y no debe exigirse.
6. **Criptografía.** Sin cambios.
7. **Impacto.** Igual que 6.1 por TCP. Por UDP 443, cercano al directo.
8. **Riesgos.** Sondear muchos puertos parece un escaneo. Dos destinos propios bastan.
9. **Plataformas.** Escuchar en el 443 requiere permisos en Linux y Android. Salir hacia él no.
10. **Pruebas.** Matriz con nftables: solo 443/TCP, solo 443/UDP y solo 80/TCP. Este último debe fallar con un mensaje claro.

### 6.3 Cortafuegos con inspección de paquetes (DPI)

1. **Causa.** Clasificación por firma, SNI o comportamiento.
2. **Hoy.** La máscara de cabeceras y la ausencia de SNI evitan el reconocimiento como QUIC v1 (medido con filtros propios en el trabajo anterior). Siguen visibles los prefijos constantes `QNv2`, `QNX2` y `QCP3`, y el patrón de sondeo.
3. **Detección.** El sondeo UDP pasa, pero el canal no se establece, o cae siempre tras los primeros paquetes. Es un indicio, no una prueba.
4. **Solución.** En una red gestionada, pedir una excepción. **Administrador.** En redes que clasifican mal el tráfico, la máscara actual y el relé TLS.
5. **Respaldo.** Relé 443. Tor con WebTunnel, que [imita HTTPS](https://blog.torproject.org/fighting-censorship-with-webtunnel/), si el usuario elige Tor.
6. **Criptografía.** La máscara es ofuscación y no protege nada. No debe presentarse como seguridad.
7. **Impacto.** La máscara no tuvo coste medible. El relé, el de 6.1.
8. **Riesgos.** Parecer malicioso en una red corporativa. La búsqueda de puertos puede disparar alertas, así que no debe usarse si hay proxy, inspección o gestión detectada.
9. **Plataformas.** La máscara necesita las bibliotecas nativas nuevas en ambos equipos. Si no, se negocia sin ella.
10. **Pruebas.** Mantener `scripts/test-nat-lab.sh … block-quic` y añadir un filtro por los prefijos constantes. Un DPI comercial real queda fuera del laboratorio.

### 6.4 Proxy HTTP o HTTPS sin autenticación

1. **Causa.** La salida directa está cerrada y solo se admite `CONNECT` a través del proxy, a menudo limitado al 443.
2. **Hoy.** Falla todo: DoH, Nostr, buzón, actualizaciones y Tor. `SecureNetwork` conecta por su cuenta e ignora la configuración del sistema.
3. **Detección.** Hay proxy configurado (sistema, PAC o variables) y la conexión directa al 443 falla. Un 403 al `CONNECT` indica política, no avería.
4. **Solución.** Usar el proxy del sistema en `SecureNetwork`, pidiendo el destino por nombre para no necesitar DoH. **Viable**, medido.
5. **Respaldo.** Relé por el proxy. Tor con `HTTPSProxy` y sin Snowflake.
6. **Criptografía.** `CONNECT` no descifra. El proxy ve los nombres de destino.
7. **Impacto.** Un viaje más por conexión. Los proxies cortan conexiones ociosas, así que hacen falta pings.
8. **Riesgos.** Un proxy malicioso anunciado por la red ve destinos, pero no contenido. En modo solo Tor no debe haber salida por el proxy sin pasar por Tor.
9. **Plataformas.**
   - Windows: .NET lee la configuración del usuario y los scripts PAC ([código](https://raw.githubusercontent.com/dotnet/runtime/main/src/libraries/System.Net.Http/src/System/Net/Http/SocketsHttpHandler/HttpWindowsProxy.cs)).
   - Linux: solo [variables de entorno](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultproxy). Leer la del escritorio sería trabajo adicional.
   - Android: .NET no lee el proxy de la Wi‑Fi. La aplicación debe tomarlo de [`ProxyInfo`](https://developer.android.com/reference/android/net/ProxyInfo) y seguir sus cambios. Un PAC tendría que evaluarse aparte.
10. **Pruebas.** Suite con proxy local: directo prohibido, `CONNECT` permitido, 403, corte por inactividad y proxy que desaparece.

### 6.5 Proxy con autenticación

1. **Causa.** El proxy responde 407 y pide Basic, Digest, NTLM o Kerberos.
2. **Hoy.** Igual que 6.4. Nunca se llega al 407.
3. **Detección.** Respuesta 407 y sus esquemas en `Proxy-Authenticate`.
4. **Solución.** Windows: credenciales de la sesión para NTLM y Kerberos. Resto: usuario y contraseña pedidos al usuario y guardados en el almacén del sistema. **Viable** con Basic, Digest y NTLM.
5. **Respaldo.** Si solo se admite Kerberos y no hay sesión de dominio, explicarlo. No hay alternativa sin el **administrador**.
6. **Criptografía.** Basic envía la contraseña legible hasta el proxy. NTLM es débil. Conviene avisar cuando el proxy sea `http://` y pida Basic.
7. **Impacto.** Dos o tres viajes extra al conectar. Un relé con una sola conexión larga lo paga una vez.
8. **Riesgos.** Entregar credenciales de Windows a un proxy no confiable. Solo deben usarse con el proxy que declare el sistema, nunca con uno descubierto por otra vía. Bloquear la cuenta por reintentos: un solo intento por credencial.
9. **Plataformas.** Medido en Windows y Linux. En Linux, NTLM requiere activar la versión gestionada de .NET. Android [la incluye de serie](https://raw.githubusercontent.com/dotnet/runtime/main/src/libraries/System.Net.Security/src/System.Net.Security.csproj), sin probar aquí. Tor [solo admite Basic](https://manpages.debian.org/testing/tor/torrc.5.en.html).
10. **Pruebas.** Los cinco esquemas, credencial errónea sin reintento en bucle, cambio de contraseña y ausencia de credenciales en los registros.

### 6.6 Inspección TLS con CA corporativa

1. **Causa.** El proxy termina TLS y firma otro certificado con una CA instalada en el equipo. En 2017 se estimó [entre un 4 % y un 10 % del tráfico HTTPS](https://blog.cloudflare.com/understanding-the-prevalence-of-web-traffic-interception/). El [estudio original](https://www.ndss-symposium.org/ndss2017/ndss-2017-programme/security-impact-https-interception) halló que casi todos los equipos de inspección probados empeoraban la seguridad.
2. **Hoy.** Todo se rechaza sin enviar datos (medido). `SecureNetwork` exige transparencia de certificados, y una CA privada no la tiene. Es más estricto que [Chrome](https://chromium.googlesource.com/chromium/src/+/main/net/docs/certificate-transparency.md), que exime a las CA instaladas localmente. El usuario solo ve que no hay servidores de descubrimiento.
3. **Detección.** Fiable en escritorio: cadena válida para el sistema, pero sin transparencia de certificados. En Android la cadena suele salir como no confiable, porque las aplicaciones [no aceptan CA de usuario por defecto](https://developer.android.com/privacy-and-security/security-config); ahí solo se puede decir «posible inspección».
4. **Solución recomendada.** Que el administrador excluya los dominios de QuicNet de la inspección. Microsoft [pide lo mismo](https://learn.microsoft.com/en-us/microsoft-365/enterprise/network-intermediation) para sus servicios. **Administrador.**
5. **Respaldo.** Aceptar esa CA solo para el TLS exterior, con permiso expreso y la tabla de la [sección 4](#señalización-bajo-inspección-tls). **Viable**, porque el cifrado interior no depende de ella.
6. **Criptografía.** El TLS exterior pierde confidencialidad y autenticidad frente al inspector. El interior conserva ambas (medido). La CA se fija por su huella y por red, no se acepta «cualquier CA del sistema».
7. **Impacto.** Añade latencia y puede [interferir con WebSocket](https://learn.microsoft.com/en-us/microsoft-365/enterprise/network-intermediation).
8. **Riesgos.** El mayor es que la excepción se filtre a otros usos o a otras redes. Debe ser un tipo de cliente aparte, no una opción global de `SecureNetwork`.
9. **Plataformas.** En Android haría falta una validación propia para admitir la CA, ya que no se ha verificado cómo la trata .NET. Por eso va después de escritorio.
10. **Pruebas.** Interceptor con CA de prueba cargada solo en el proceso: rechazo por defecto, clasificación correcta, aceptación limitada al relé, y negativa en informes, hora y otras redes.

### 6.7 NAT, CGNAT y conectividad asimétrica

1. **Causa.** Traducción con puertos variables, doble NAT, límite de puertos por abonado o entrada bloqueada en un solo lado.
2. **Hoy.** Es la parte más completa: STUN, UPnP/PCP/NAT‑PMP, IPv6, papeles invertidos y búsqueda por turnos. En el laboratorio conecta en 0,3–1,3 s con NAT normal y en 2–8 s si un lado varía el puerto.
3. **Detección.** Puertos distintos según el STUN consultado, dirección externa del router dentro de `100.64.0.0/10`, y tipo de respuesta del router.
4. **Solución.** Mantener lo actual. Si **ambos** lados varían el puerto por destino, usar relé: no hay cruce directo práctico. **Viable.**
5. **Respaldo.** IPv6, TCP directo si un lado puede recibir, relé.
6. **Criptografía.** Sin cambios. Las sondas ya van autenticadas.
7. **Impacto.** La búsqueda usa 256 sockets y unas 320 sondas/s. En CGNAT consume cupo de puertos del abonado, que el operador [puede limitar](https://www.rfc-editor.org/rfc/rfc6888.txt).
8. **Riesgos.** Agotar ese cupo y cortar otras aplicaciones de la casa. Con relé disponible, la búsqueda puede ser más corta.
9. **Plataformas.** Android depende del operador; sin medir en red móvil real.
10. **Pruebas.** Las suites actuales de NAT, más un caso con ambos lados variables que deba acabar en relé, y otro con cupo de 64 puertos.

### 6.8 Varias restricciones a la vez

1. **Causa.** Lo habitual en una empresa: sin UDP, solo por proxy autenticado, con inspección y lista de dominios.
2. **Hoy.** No funciona nada y el mensaje apunta a UDP, que es solo una parte.
3. **Detección.** En orden y con tope de 5 s: enlace, portal cautivo, proxy, autenticación, TLS, DNS, UDP. Se guarda el **primer** obstáculo y el resto como contexto.
4. **Solución.** Acceso por proxy, más relé, más excepción del administrador o CA aceptada. Cada capa se resuelve por separado.
5. **Respaldo.** Buzón para mensajes. Si el dominio está prohibido, ninguno.
6. **Criptografía.** Se suman los metadatos expuestos, no el contenido.
7. **Impacto.** Suma de 6.1, 6.5 y 6.6. Voz probablemente usable en reposo y degradada con descargas simultáneas (deducido).
8. **Riesgos.** Combinar atajos que por separado eran aceptables. La inspección aceptada nunca debe habilitar Tor ni al revés.
9. **Plataformas.** Escritorio primero. Android con proxy y CA de usuario es el caso más débil.
10. **Pruebas.** Combinaciones de dos en dos de los casos anteriores, más la completa. Cada una con su resultado esperado, incluidas las que deben fallar.

### 6.9 Cortes, degradación y cambios de red

1. **Causa.** Paso de Wi‑Fi a móvil, suspensión, pérdida, cambio de proxy o VPN, portal cautivo.
2. **Hoy.** Latido cada 2 s, caída a los 8 s y recuperación de sesión durante 60 s. La migración en caliente existe, pero está apagada por defecto y ninguna aplicación la activa. Al cambiar de red se renuevan STUN, Nostr y puertos.
3. **Detección.** Avisos del sistema, ya conectados. Falta usar en Android [`NET_CAPABILITY_CAPTIVE_PORTAL` y `NET_CAPABILITY_VALIDATED`](https://developer.android.com/reference/android/net/NetworkCapabilities).
4. **Solución.** Una conexión TCP no migra. Al cambiar de red se abre otra al relé y se recupera la sesión. **Viable**, reutiliza lo existente.
5. **Respaldo.** Pasar de directo a relé si la ruta cae, y volver con `PromoteAsync`. Hoy ese paso exige que la conexión antigua siga viva; de directo caído a relé hay que usar la recuperación.
6. **Criptografía.** Cada conexión nueva repite la autenticación completa. No hay reanudación sin comprobar identidad.
7. **Impacto.** Corte breve por relé frente a casi ninguno con migración QUIC. Las asignaciones UDP deben durar [al menos 2 minutos](https://www.rfc-editor.org/rfc/rfc4787.txt) y las TCP [2 h 4 min](https://www.rfc-editor.org/rfc/rfc5382.txt), pero muchos equipos no lo cumplen; se mantienen los pings.
8. **Riesgos.** Oscilar entre rutas. Exigir 30 s de estabilidad antes de volver a directo y espera creciente tras cada fallo.
9. **Plataformas.** Android puede congelar la aplicación en segundo plano y el relé no evita eso. Windows y Linux avisan de cambios de dirección, no siempre de cambios de proxy.
10. **Pruebas.** Cambio de red durante transferencia y llamada, relé reiniciado, pérdida del 0,1, 1 y 5 %, 500 ms de latencia, y diez cambios seguidos sin fugas de sockets.

### 6.10 La política no permite conectar

1. **Causa.** Dominio, categoría o aplicación prohibidos.
2. **Hoy.** Reintentos continuos y mensajes genéricos.
3. **Detección.** 403 del proxy, página de bloqueo, portal cautivo, o política del equipo que desactive funciones.
4. **Solución.** Estado estable «Esta red no permite QuicNet», con el motivo y qué pedir al administrador. **Administrador.**
5. **Respaldo.** Otra red. Tor no se propone aquí.
6. **Criptografía.** Ninguna garantía se rebaja para conectar.
7. **Impacto.** Menos batería: reintento solo al cambiar de red o a petición.
8. **Riesgos.** Confundir una avería temporal con una prohibición. Solo se concluye con un rechazo explícito repetido.
9. **Plataformas.** Conviene una política administrada (registro en Windows, archivo en Linux, restricciones gestionadas en Android) que fije portadores permitidos y proxy.
10. **Pruebas.** Con 403 persistente no debe haber más de un intento por cambio de red ni arranque de Tor.

---

## 7. Matriz

| Problema | Causa | Solución principal | Alternativas | A cambio de | Madurez |
| --- | --- | --- | --- | --- | --- |
| Sin UDP | Cortafuegos | Relé WebSocket 443 | TCP directo, TURN/TLS, Tor, buzón | Menos caudal con pérdida; relé que mantener; metadatos | Viable |
| Solo el puerto 443 | Lista de puertos | Relé en 443 TCP y UDP | Puerto de datos en 443 | Dos oyentes en el relé | Viable |
| Solo el puerto 80 | Lista de puertos | Ninguna segura propuesta | Cambiar de red | Se renuncia a conectar | Administrador |
| QUIC reconocido y cortado | DPI | Máscara actual, relé | WebTunnel por Tor | Puede parecer sospechoso | Viable / Administrador |
| Prefijos propios visibles | Protocolo de control constante | Cifrar o variar el prefijo | — | Cambio de protocolo | Viable |
| Solo por proxy | Política de salida | Usar el proxy del sistema | Configuración manual | Destinos visibles para el proxy | Viable |
| Proxy con Basic, Digest o NTLM | Control de acceso | Credenciales del sistema o del usuario | — | Riesgo al custodiarlas | Viable |
| Proxy con Kerberos | Dominio | Sesión de Windows | Excepción | Linux y Android sin comprobar | Viable en Windows (sin probar con dominio real) |
| Script PAC en Android | Wi‑Fi gestionada | Pedir proxy manual | Evaluar el PAC | Ejecutar JavaScript ajeno | Posible |
| Inspección TLS | CA corporativa | Excepción del administrador | CA aceptada solo en el TLS exterior | Metadatos visibles | Administrador / Viable |
| Contenido expuesto al inspector | TLS terminado | Sesión interior actual | QMux, Noise | Doble congestión | Viable |
| DoH bloqueado | Política DNS | Resolver a través del proxy | DNS del sistema con aviso | Privacidad de consultas | Viable |
| Un lado con NAT variable | NAT simétrico | Búsqueda actual | Relé, IPv6 | 2–8 s y muchas sondas | Viable |
| Ambos lados con NAT variable | CGNAT más móvil | Relé | IPv6 | Depende de un tercero | Viable |
| Cupo de puertos | CGNAT | Búsqueda corta y relé | PCP | Menos rutas directas | Viable |
| Cambio de red | Movilidad | Recuperación de sesión | Migración QUIC | Corte breve por TCP | Viable |
| Pérdida alta por relé | TCP exterior | Volver a directo cuanto antes | Varias conexiones, BBR en el relé | Complejidad | Viable / Experimental |
| Portal cautivo | Red pública | Avisar y abrir el portal | — | Acción del usuario | Viable |
| Tor tras proxy | Sin configurar | `HTTPSProxy` y WebTunnel | obfs4 en 443 | Solo Basic | Viable |
| Snowflake tras proxy HTTP | No admitido | Omitirlo en la cascada | — | Un transporte menos | Viable |
| Uso prohibido | Política | Decirlo y parar | Otra red | No hay conexión | Administrador |

---

## 8. Plan

Cada fase aporta algo por sí sola y se puede publicar por separado. El tamaño es relativo.

| Fase | Contenido | Tamaño | Prioridad | Por qué en ese orden |
| --- | --- | --- | --- | --- |
| 0 | Diagnóstico y laboratorio | Pequeño | Alta | Sin distinguir causas no se sabe qué arreglar ni si funcionó |
| 1 | Acceso por proxy | Medio | Alta | Recupera señalización, buzón y actualizaciones, y el relé lo necesita |
| 2 | Relé | Grande | Alta | Resuelve UDP bloqueado y doble NAT variable |
| 3 | Paso entre relé y directo | Medio | Alta | Limita el coste medido con pérdida |
| 4 | Redes con inspección | Medio | Media | Exige que el relé esté probado y es la decisión más delicada |
| 5 | Tor y TCP directo | Medio | Media | Mejora casos menos frecuentes |
| 6 | Revisión de estándares | Pequeño | Baja | QMux y MASQUE entre equipos aún son borradores |

### Fase 0. Diagnóstico y laboratorio

> Hecha el 2026-12-23. Las causas se deciden en `NetworkAccess` y el laboratorio es `scripts/test-restricted-net.sh`. Los casos en los que la red no contesta nada tardan 7 s, no 5.

- Clasificar: sin UDP, proxy necesario, 407, 403, inspección TLS, DoH bloqueado, portal cautivo.
- `SecureNetwork` debe devolver la causa en lugar de «nombre desconocido».
- Llevar el laboratorio temporal de esta investigación a `scripts/test-restricted-net.sh`.
- **Listo cuando** cada caso produce su causa en menos de 5 s y una red normal no da ningún falso aviso.
- **Pruebas:** `connection-diagnosis`, `doh` y el laboratorio nuevo.

### Fase 1. Acceso por proxy

- Añadir el proxy del sistema a `SecureNetwork`, con `CONNECT` por nombre de destino.
- Credenciales según 6.5, ajuste manual y lectura de `ProxyInfo` en Android.
- Mantener intacto el modo solo Tor: la salida por proxy se decide **después** de esa regla.
- **Listo cuando** con salida directa cortada funcionan descubrimiento, buzón y actualización con los esquemas medidos, y ningún registro contiene credenciales.
- **Pruebas:** suite `proxy` nueva, `egress`, `doh`, `nostr-mailbox`, `updates`.

### Fase 2. Relé

Servidor:

- Une a dos equipos que presentan el mismo identificador efímero y se piden mutuamente. No conecta a direcciones arbitrarias.
- Cuotas por equipo, por IP y totales. Sin registro de contenido y con IP de corta retención.
- Alojable por el usuario. Dirección configurable y firmada en la invitación.

Cliente:

- Extraer `SecureTunnel` a un portador genérico y separar en el puente nativo el túnel local del ámbito de identidad.
- Añadir «portador» como concepto distinto de `TransportType`, y firmarlo en el acuerdo.
- Colas acotadas: descartar datagramas de voz viejos antes que acumular retraso.
- Pasar por el relé también el saludo y el acuerdo, con la identidad WAN.

**Listo cuando:**

- Conecta sin UDP en menos de 3 s tras iniciar el relé.
- Alcanza al menos 70 Mbit/s en el escenario de 100 Mbit/s sin pérdida.
- El relé no puede leer, modificar ni suplantar, repitiendo las cuatro pruebas de la sección 3.
- «Solo directo» impide su uso.

**Pruebas:** suite `relay-carrier`, `multiplexer`, `pqc`, `connectivity-security`, datos malformados hacia el relé y carga con cuota agotada.

**Decisión pendiente del usuario:** quién aloja el relé y con qué límites. Todo el tráfico que no logre ruta directa pasaría por él.

### Fase 3. Paso entre relé y directo

- Reutilizar `PromoteAsync` de relé a directo, con 30 s de estabilidad.
- De directo caído a relé, usar la recuperación de sesión.
- **Listo cuando** una transferencia y una llamada sobreviven diez cambios sin perder bytes ni repetir permisos.
- **Pruebas:** `session-recovery`, `voice-mobility`, `wan-mobility` y laboratorio.

### Fase 4. Redes con inspección

- Primero, documentación para administradores: dominios, puertos y qué se transmite.
- Después, aceptación expresa de una CA por huella y por red, solo para relé, Nostr y actualizaciones firmadas.
- Política administrada para prohibir relé, Tor o excepciones.
- **Listo cuando** la CA aceptada no sirve en otra red ni para informes u hora, y la interfaz muestra el estado mientras dura.
- **Pruebas:** suite `tls-inspection` y revisión de seguridad específica antes de publicar.

### Fase 5. Tor y TCP directo

- Pasar el proxy a Tor, omitir Snowflake con proxy HTTP y añadir WebTunnel.
- Aceptar conexiones TCP entrantes en equipos cuyo router conceda un puerto.
- **Listo cuando** Tor arranca tras un proxy Basic y un equipo sin UDP conecta con otro que tenga puerto TCP abierto, sin relé.
- **Pruebas:** `tor-cascade`, `port-openers`, `upnp`.

### Fase 6. Revisión de estándares

Reconsiderar QMux si se publica como RFC y el doble control de congestión resulta un problema real. Reconsiderar MASQUE cuando el borrador de escucha sea RFC y haya una implementación para las tres plataformas.

### Regresiones que hay que vigilar

| Riesgo | Control |
| --- | --- |
| El relé gana la carrera y se queda como ruta | Medir el porcentaje de conexiones directas antes y después |
| Fuga fuera de Tor por el proxy | `egress` con proxy configurado |
| Excepción de CA usada en otro sitio | Cliente separado y prueba negativa por cada uso |
| Más batería en Android | Contar despertares con y sin UDP |
| Equipos con versión anterior | El acuerdo firmado negocia el portador; sin él, solo UDP |

---

## 9. Lo que no se ha verificado

- Ninguna red corporativa, operador móvil, proxy comercial ni DPI reales. Todo es laboratorio.
- Ningún teléfono. Lo de Android procede de documentación y código fuente.
- Kerberos con un dominio real, y PAC en cualquier plataforma.
- El relé de prueba empieza el WebSocket sobre TLS sin negociación HTTP previa. El paso de WebSocket por un proxy se midió aparte, no las dos cosas juntas.
- Conexión completa entre dos nodos de QuicNet por relé: probé la sesión segura, no el descubrimiento ni el acuerdo.
- Calidad de voz o vídeo sobre el relé. Solo caudal y latencia.
- Tor completo a través de un proxy: comprobé que lo usa, no una conexión terminada.
- Si iroh usa el puerto 443 y proxies: su documentación consultada no lo dice.

## Fuentes

**Estándares:** [RFC 9298, UDP en HTTP](https://www.rfc-editor.org/rfc/rfc9298.html) · [RFC 9308, aplicabilidad de QUIC](https://www.rfc-editor.org/rfc/rfc9308.html) · [RFC 8656, TURN](https://www.rfc-editor.org/rfc/rfc8656.html) · [RFC 8835, transportes de WebRTC](https://www.rfc-editor.org/rfc/rfc8835.html) · [RFC 8446, TLS 1.3](https://www.rfc-editor.org/rfc/rfc8446.html) · [RFC 9266, enlace de canal](https://www.rfc-editor.org/rfc/rfc9266.html) · [RFC 9849, ECH](https://datatracker.ietf.org/doc/rfc9849/) · [RFC 4787](https://www.rfc-editor.org/rfc/rfc4787.txt), [5382](https://www.rfc-editor.org/rfc/rfc5382.txt) y [6888](https://www.rfc-editor.org/rfc/rfc6888.txt), NAT · [RFC 8908](https://www.rfc-editor.org/rfc/rfc8908.html) y [8910](https://www.rfc-editor.org/rfc/rfc8910.html), portales cautivos

**Borradores:** [QMux 02](https://datatracker.ietf.org/doc/draft-ietf-quic-qmux/) · [escucha en CONNECT-UDP 16](https://www.ietf.org/archive/id/draft-ietf-masque-connect-udp-listen-16.html) · [WebTransport sobre HTTP/2](https://datatracker.ietf.org/doc/draft-ietf-webtrans-http2/) · [ATLS, caducado](https://datatracker.ietf.org/doc/draft-friel-tls-atls/)

**Implementaciones:** [relés de Tailscale](https://tailscale.com/docs/reference/derp-servers) y [su TLS](https://raw.githubusercontent.com/tailscale/tailscale/main/net/tlsdial/tlsdial.go) · [relés de Syncthing](https://docs.syncthing.net/users/relaying.html) y [su protocolo](https://docs.syncthing.net/specs/relay-v1.html) · [relés de iroh](https://docs.iroh.computer/concepts/relays) · [relé de libp2p](https://raw.githubusercontent.com/libp2p/specs/master/relay/circuit-v2.md) · [WebTunnel](https://blog.torproject.org/fighting-censorship-with-webtunnel/) · [manual de Tor](https://manpages.debian.org/testing/tor/torrc.5.en.html)

**Plataformas:** [proxy en .NET](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultproxy) · [proxy de .NET en Unix](https://raw.githubusercontent.com/dotnet/runtime/main/src/libraries/System.Net.Http/src/System/Net/Http/SocketsHttpHandler/SystemProxyInfo.Unix.cs) · [ProxyInfo](https://developer.android.com/reference/android/net/ProxyInfo) · [CA en Android](https://developer.android.com/privacy-and-security/security-config) · [transparencia de certificados en Chrome](https://chromium.googlesource.com/chromium/src/+/main/net/docs/certificate-transparency.md)

**Estudios y guías:** [interceptación HTTPS, NDSS 2017](https://www.ndss-symposium.org/ndss2017/ndss-2017-programme/security-impact-https-interception) · [UDP en Internet](https://arxiv.org/abs/1612.07816) · [perforación de NAT a gran escala](https://arxiv.org/abs/2510.27500) · [túneles MASQUE, NSDI 2024](https://www.usenix.org/system/files/nsdi24-zhang-jiaxing.pdf) · [inspección y Microsoft 365](https://learn.microsoft.com/en-us/microsoft-365/enterprise/network-intermediation) · [aviso de la NSA sobre inspección TLS](https://www.securityweek.com/nsa-issues-advisory-mitigation-risks-associated-tlsi)
