# Relé público de QuicNet

**Estado (23 de diciembre de 2026): fases R0, R1 y R2 programadas; el resto es diseño.** El relé TCP está listo para alojarse: imagen de Docker, instalación en Linux, certificado, puerto del router y actualización automáticos. Faltan los anuncios, el UDP y su uso desde la aplicación: **QuicNet todavía no lo usa.** Continúa la fase 2 de la [investigación sobre redes restringidas](../audits/investigacion-redes-restringidas-2026-12-23.md).

Para alojar uno, la [guía del relé](../../QuicNet.Relay/README.md) tiene las órdenes y todos los ajustes. Este documento explica el diseño.

Cómo leer las afirmaciones: **medido**, probado con un prototipo desechable o, donde se dice, con el relé real; **documentado**, lo dice la fuente enlazada; **deducido**, razonado sin reproducir. Los límites y plazos sin etiqueta son propuestas.

## 1. Qué es

Un programa que cualquiera instala en su casa o en un servidor. Dos equipos de QuicNet que no logran conectarse directamente se encuentran en él y se pasan los paquetes.

Tres reglas lo definen:

1. **No lee nada y no puede leer nada.** Mueve los paquetes QUIC que los equipos ya cifran entre sí.
2. **No abre conexiones hacia donde le pidan.** Solo une a dos equipos que han llegado a él. No sirve de proxy ni de VPN.
3. **Es el último recurso.** La ruta directa va primero y se sigue buscando mientras el relé funciona.

### Decisiones

| Tema | Decisión |
| --- | --- |
| Transporte básico | WebSocket sobre TLS, TCP 443 |
| Si el WebSocket no pasa | Petición y respuesta HTTP continuas; después, peticiones cortas repetidas |
| Transporte UDP | HTTP/3 real en UDP 443, con los paquetes en datagramas |
| Cifrado | El contenido, entre equipos. El control, sellado para la clave del relé. El TLS exterior no protege nada propio |
| Inspección corporativa | Se admite sin instalar ni confiar en nada: detrás del TLS solo hay bytes cifrados |
| Encuentro | Cada equipo elige un relé «de casa» y lo publica en su anuncio y en su invitación |
| Descubrimiento | Los relés se anuncian por Nostr, como los contactos, más una lista inicial firmada |
| Alojamiento | Un ejecutable que se instala como servicio, abre los puertos y pide su certificado |
| Tecnología | .NET 11, Kestrel y Native AOT, en proyectos nuevos dentro de este repositorio |

## 2. Qué ve quien inspecciona la red

El objetivo es que inspeccionar no sirva para leer ni para manipular. Eso se cumple. Lo que no se puede ocultar también debe quedar claro.

| Quién | Ve | No ve | Puede |
| --- | --- | --- | --- |
| Red sin inspección TLS | IP o dominio del relé, volumen, horarios | Nada más | Cortar |
| Red **con** inspección TLS | Lo anterior y las peticiones HTTP por dentro | Contenido, contactos, claves, identificadores estables | Cortar, retrasar, analizar tamaños y ritmos |
| Quien aloja el relé | IP de los dos equipos, volumen, horarios y que han coincidido | Contenido, nombres, identidad de QuicNet | Cortar, retrasar |
| Quien administra el propio equipo | Todo | — | Leer pantalla y memoria |

- **Un relé público se puede bloquear.** Su dirección está en una lista que cualquiera puede descargar. Ayuda que haya muchos y que se puedan usar privados.
- **Parecer HTTPS no es invisible.** Una conexión larga con datos en los dos sentidos se parece más a una videollamada web que a visitar una página. Basta para pasar un cortafuegos que solo admite HTTPS, pero no contra un análisis dirigido.
- **Manipular los datos solo los rompe.** Los paquetes alterados se descartan. Medido en la investigación anterior: con un 2 % de paquetes alterados, la conexión siguió a 80 Mbit/s.

## 3. Referencias

| Proyecto | Qué copiamos | Qué no |
| --- | --- | --- |
| [Tailscale DERP](https://raw.githubusercontent.com/tailscale/tailscale/main/cmd/derper/README.md) | Relé de casa por equipo, 443, respaldo siempre disponible | No admite ir detrás de un proxy HTTP; el nuestro sí |
| [Tailscale Peer Relays](https://tailscale.com/docs/features/peer-relay) | Equipos propios que hacen de relé con un puerto UDP, preferidos al relé general | Depende de la política central de su red |
| [Syncthing](https://docs.syncthing.net/users/strelaysrv.html) | Relés de voluntarios, límite global y por sesión, UPnP integrado, página de estado, modo privado | El relé [conoce la identidad del equipo](https://docs.syncthing.net/specs/relay-v1.html); su protocolo no es HTTP |
| [iroh](https://raw.githubusercontent.com/n0-computer/iroh/main/iroh-relay/README.md) | Modos de acceso: todos, lista, clave compartida o consulta externa | — |
| [libp2p Circuit Relay v2](https://raw.githubusercontent.com/libp2p/specs/master/relay/circuit-v2.md) | Reserva previa, límites de tiempo y datos comunicados al cliente, códigos de rechazo claros | Relés pensados solo para arrancar la conexión |
| [AutoNAT v2](https://raw.githubusercontent.com/libp2p/specs/master/autonat/autonat-v2.md) | Comprobar un puerto desde fuera sin servir para atacar a terceros | — |
| [Cloudflare TURN](https://developers.cloudflare.com/realtime/turn/) | Límites por sesión de paquetes, caudal e IP nuevas; 0,05 USD/GB como referencia de coste | TURN abre rutas hacia terceros |
| [RustDesk](https://rustdesk.com/docs/en/self-host/rustdesk-server-oss/install/) | Servidor propio fácil de instalar | Necesita varios puertos |
| [AnyDesk](https://support.anydesk.com/docs/firewall) y TeamViewer | 443 y 80 como salida de emergencia | AnyDesk pide excluirse de la inspección HTTPS; el nuestro no debe necesitarlo |

La lección de seguridad más útil viene de TURN. Como acepta destinos arbitrarios, se ha usado para [entrar en redes internas](https://www.enablesecurity.com/blog/turn-server-security-threats/), y los filtros de direcciones [se han saltado varias veces](https://nvd.nist.gov/vuln/detail/CVE-2020-26262). Por eso la regla 2 no es un filtro: la función no existe.

## 4. Arquitectura

```mermaid
flowchart LR
  A["Equipo A"] -->|"TLS o HTTP/3, 443"| E
  B["Equipo B"] -->|"TLS o HTTP/3, 443"| E
  subgraph R["Relé"]
    E["Entrada HTTP y página web"] --> C["Control sellado: citas y cuotas"]
    E --> D["Circuitos: colas cortas y reparto"]
    C --> D
    D --> S["Estadísticas locales"]
  end
  A <-. "QUIC con TLS 1.3 y claves fijadas, de extremo a extremo" .-> B
```

Cada equipo mantiene **una conexión de control** con su relé de casa y abre **una conexión por circuito** cuando habla con alguien. Separarlas evita que una transferencia bloquee los avisos y deja a TCP frenar cada circuito por su cuenta.

### Dónde va el código

| Proyecto | Contenido |
| --- | --- |
| [`QuicNet.Relay.Protocol`](../../QuicNet.Relay.Protocol) | Saludo, mensajes, colas, los tres transportes y el cliente. No abre sockets: recibe el cliente HTTP ya hecho, para que QuicNet decida cómo sale a la red |
| [`QuicNet.Relay`](../../QuicNet.Relay) | Servidor, límites, estadísticas, instalación, actualización, certificados y puertos |
| `QuicPunchTests` | Suites `relay-*` |

El servidor no referencia `QuicPunch`: arrastraría audio, SQLite y Tor.

## 5. Transportes

El cliente prueba en este orden y recuerda por red lo que funcionó.

| Orden | Transporte | Para qué red |
| --- | --- | --- |
| 1 | HTTP/3 con datagramas, UDP 443 | UDP abierto pero NAT imposible. El mejor para voz y vídeo |
| 2 | WebSocket en HTTP/1.1, TCP 443 | UDP bloqueado, proxy, inspección |
| 3 | `POST` y `GET` continuos | WebSocket bloqueado |
| 4 | Peticiones cortas repetidas | Inspector que retiene las respuestas hasta completarlas |

El 1 y el 2 arrancan casi a la vez; gana el primero que responda, con preferencia por UDP. Bajar del 2 al 3 es lo que hacen las bibliotecas web corrientes cuando falta WebSocket. **Si la red bloquea el dominio entero o muestra una página de política, no se insiste**: se avisa al usuario, como ya hace el diagnóstico.

### Qué pasa un inspector TLS

Medido con un inspector de prueba que descifra y repite cada petición. No es un producto comercial.

| Transporte | Inspector normal | Bloquea WebSocket | Además retiene las respuestas |
| --- | --- | --- | --- |
| WebSocket | Pasa, 1,1 ms | No pasa | No pasa |
| `POST` y `GET` continuos | Pasa, 2,1 ms | Pasa, 1,6 ms | No pasa |
| Peticiones cortas | Pasa, 16 ms | Pasa, 16 ms | Pasa, 24 ms |

Los tiempos son de ida y vuelta (p50) dentro del mismo equipo, así que solo muestran lo que añade cada método. Con peticiones cortas cada mensaje cuesta además viajes de red: valen para texto y control, no para una llamada con distancia real.

### Coste en el servidor

Medido con un emisor en local, sin límite de red, en un i7-14700F con Linux (WSL2) y .NET 11. Una sola ronda de 3 s.

| Transporte | Caudal | CPU por GB reenviado |
| --- | --- | --- |
| WebSocket, un paquete por mensaje | 2,2 Gbit/s | 10,5 s |
| WebSocket, 12 paquetes por mensaje | 5,1 Gbit/s | 4,7 s |
| WebSocket sobre HTTP/2, 12 paquetes | 2,9 Gbit/s | 14,7 s |
| UDP reenviado sin capa exterior | 1,9 Gbit/s, con el emisor limitado a 2 | 3,6 s |
| 2.000 conexiones en reposo | — | 57 KB de memoria cada una, sin CPU apreciable |

- **Agrupar paquetes reduce el coste a la mitad.** Solo se agrupa lo que ya esté en cola: nunca se espera para llenar un mensaje.
- **WebSocket va por HTTP/1.1.** Sobre HTTP/2 cuesta el triple y no aporta nada aquí.
- El límite de un servidor pequeño será la red, no la CPU.

El relé real, publicado con Native AOT y con un solo circuito a 89 Mbit/s, gasta unos 20 s de CPU por GB, la mitad en el núcleo, y ocupa 45 MB. Es más que el prototipo porque a ese ritmo casi no hay paquetes que agrupar y la red simulada envía cada uno por separado.

### TCP con pérdidas

El punto débil era la caída de TCP con pérdidas. Medido con espacios de red, 100 Mbit/s y 10 ms por sentido en cada enlace, tres rondas, sin el QUIC interior:

| Control de congestión | Sin pérdida | 1 % de pérdida |
| --- | --- | --- |
| Cubic en clientes y relé | 95 Mbit/s | 6–8 Mbit/s |
| BBR solo en el relé | 82–86 Mbit/s | 6–7 Mbit/s |
| BBR en clientes y relé | 81–83 Mbit/s | 77–81 Mbit/s |

**Hace falta BBR en quien sube, no solo en el relé.** Cada enlace lo gobierna su emisor.

- Linux y Android: se puede pedir por conexión, si el núcleo lo incluye y lo permite. Sin comprobar en Android.
- Relé en Linux: BBR para la bajada, activado por el instalador solo para sus conexiones.
- Windows: no conozco un ajuste por conexión; el del sistema afecta a todo el equipo y no debemos cambiarlo. Repartir la subida entre varias conexiones no sirve (medido, abajo).

**Con el relé real y el QUIC de QuicNet por dentro.** Mismos enlaces, 40 ms entre los dos equipos, unos 15 s por caso:

| Control de congestión | Sin pérdida | 1 % de pérdida | 3 % de pérdida |
| --- | --- | --- | --- |
| BBR en clientes y relé | 88–89 Mbit/s | 82–89 Mbit/s | 78–86 Mbit/s |
| Cubic en clientes y relé | 90 Mbit/s | 6–8 Mbit/s | — |
| BBR, un circuito repartido en 4 conexiones | — | 18 Mbit/s | — |
| Cubic, un circuito repartido en 2 o 4 conexiones | 73 Mbit/s (4) | 5–6 Mbit/s | — |

- **Repartir un circuito empeora siempre.** Los paquetes llegan desordenados, QUIC los da por perdidos y frena. Se ha quitado del protocolo.
- **Queda un punto débil:** quien sube desde Windows con pérdidas depende del control de congestión del sistema. Lo resolverá el transporte por UDP (R4).
- Con la red cargada, la latencia sube de 40 a unos 90–180 ms.

### HTTP/3 por UDP

Comprobado con el prototipo: Kestrel atiende HTTP/1.1, HTTP/2 y HTTP/3 en el mismo puerto con el MsQuic de Microsoft. Hay dos obstáculos:

1. **La biblioteca QUIC del proyecto no sirve para la capa exterior.** Está [compilada](../../QuicPunch.NativeBuilder/msquic-openssl-pqc.patch) para aceptar solo firmas ML-DSA-65, y los certificados web públicos no las usan. Con ella, HTTP/3 falló al negociar TLS (medido). La capa exterior necesita un MsQuic estándar aparte. La interior conserva la suya, sin relajarla.
2. **.NET 11 no ofrece datagramas QUIC** (comprobado en su API; sigue como [propuesta](https://github.com/dotnet/runtime/issues/123418)). Enviar los paquetes por un flujo HTTP/3 devolvería el bloqueo de TCP y salió caro: 189 Mbit/s y 50 s de CPU por GB en Windows, en una sola medición. Hay que acceder a MsQuic directamente, como ya hace el puente nativo.

El formato sería el de [UDP sobre HTTP](https://www.rfc-editor.org/rfc/rfc9298.html), sin su destino libre. La capa exterior añade unos 35 bytes, así que el QUIC interior, que exige 1.200, cabe en cualquier ruta IPv4 de 1.280 o más. En IPv6 con el mínimo de 1.280 no cabe por unos pocos bytes, y ahí se usa TCP (deducido).

**Límite de esta vía:** los cortafuegos que inspeccionan suelen [bloquear QUIC para forzar TCP](https://docs.fortinet.com/document/fortisase/latest/administration-guide/219936/blocking-quic). UDP mejora sobre todo las redes domésticas y móviles con NAT difícil. Para la empresa típica, lo que cuenta es el WebSocket.

## 6. Protocolo

### Identidad del relé

Cada relé crea dos claves de cifrado, X25519 y ML-KEM-768, y su identificador es la huella de ambas. No firma nada: demuestra quién es al poder abrir el saludo. Es más simple que la idea inicial de una clave de firma y otra rotatoria, y protege igual, porque cada conexión usa además claves de un solo uso.

**El certificado web no identifica al relé.** Solo hace que la conexión parezca normal. Por eso el cliente puede aceptar, en esta conexión y en ninguna otra, el certificado de un inspector. No se pierde confidencialidad, porque nunca dependió de él. Será un cliente HTTP separado, sin tocar las comprobaciones de [SecureNetwork](../../QuicPunch/Security/SecureNetwork.cs), y la interfaz mostrará que la red inspecciona.

### Control sellado

1. El cliente abre la conexión HTTP. La petición no lleva nada propio: ni versión, ni nombre, ni identificador.
2. El cliente pide las claves públicas del relé y las compara con el identificador que ya conocía. Si no coinciden, corta.
3. Los dos se envían claves de un solo uso, protegidas con las del relé. Sigue el [esquema NK de Noise](https://noiseprotocol.org/noise.html), con X25519 y ML-KEM-768 a la vez: habría que romper los dos. Solo el relé auténtico puede contestar, y robar su clave más tarde no descifra lo grabado.
4. Solo entonces el cliente envía algo suyo, como la clave de acceso o sus etiquetas. El relé contesta con sus límites, la hora y la IP que ve.
5. Todo viaja con AES-256-GCM, contador y tamaños redondeados a 128 bytes. Un mensaje repetido, alterado o fuera de orden cierra la conexión.

El relé no pide la identidad del cliente. No la necesita, y no tenerla evita filtrarla.

### Citas

Los dos equipos presentan la misma **etiqueta** de 16 bytes, calculada con un secreto que ya comparten, el identificador del relé y el día. Para el relé es un número al azar que cambia a diario.

| Relación | Secreto |
| --- | --- |
| Contactos que ya han hablado | Uno derivado del [secreto de reunión](../../QuicPunch/Helpers/PqIdentity.Reunion.cs) actual, que caduca a los 7 días |
| Primera vez con invitación | 16 bytes en la invitación, ya previstos en la propuesta de [llamada por UDP](udp-knock-quic-control.md) |
| Descubrimiento público | Aplazado. Si la etiqueta saliera de una clave pública, cualquiera podría ponerse a escuchar en lugar del destinatario y bloquear sus llamadas. Antes hay que exigir una prueba de identidad |

```text
B  → relé   escucho estas etiquetas
A  → relé   llamo a la etiqueta T
relé → B    te llaman en T
B  → relé   acepto
relé → A,B  circuito n, límites, dirección que veo del otro si ambos la comparten
A,B → relé  una conexión por circuito; paquetes con su longitud delante
A  ↔  B     QUIC interior, autenticación y permisos de siempre
```

- **Nada se reenvía sin que B acepte.** Conocer un relé no permite molestar a nadie.
- **El saludo actual también pasa por aquí.** Dos contactos que ya comparten relé conectan aunque Nostr y el DNS cifrado estén bloqueados.
- La dirección del otro equipo solo se entrega si ambos la autorizan. Sirve para volver a probar la ruta directa.
- Hasta cuatro equipos pueden escuchar la misma etiqueta. Suenan todos y el primero que acepta se queda la llamada.
- Cada circuito se abre con un billete de 32 bytes que vale una vez y 15 segundos. Va dentro del primer mensaje, nunca en la dirección web.
- Los paquetes conservan sus límites para poder descartar uno entero sin romper el resto.

### Colas

Un paquete espera como mucho 150 ms en cada cola, del relé o del cliente; después se descarta, empezando por los más antiguos, y QUIC se adapta. Es preferible perder voz vieja a acumular retraso. El tope es de tiempo y no de tamaño: con una cola fija de 128 KB, el caso del 1 % de pérdida se quedaba en 57 Mbit/s. Si el operador fija un caudal total, se reparte por igual: quien pide poco lo recibe entero y el resto se divide entre los demás.

## 7. Descubrimiento

Sí puede ser el mismo sistema que usan los contactos, con un matiz: **lo esencial no es encontrar un relé, sino que los dos usen el mismo.** Lo resuelve cada equipo publicando el suyo.

| Fuente | Qué aporta | Cuándo |
| --- | --- | --- |
| Anuncio firmado del contacto | Su relé de casa y uno de reserva | Al conectar. Quien llama usa el relé de quien recibe |
| Invitación | Lo mismo, en unas decenas de bytes | Primera vez, sin necesidad de Nostr |
| Anuncios de relés en Nostr | Relés públicos nuevos | Al elegir relé de casa |
| Lista firmada en las actualizaciones | Unos pocos relés conocidos | Primer arranque o Nostr bloqueado |
| Dirección escrita a mano | Relé propio o de un amigo | Cuando el usuario quiera |

**Anuncio.** Lleva identificador, dirección, puertos, modo de acceso y ocupación aproximada. Se publica cada hora y caduca a las tres. El descriptor completo, con claves y límites, se descarga del propio relé y debe coincidir con el identificador. Así el anuncio queda pequeño.

**Elección.** El cliente toma una muestra al azar de candidatos, mide la latencia de unos ocho y se queda con dos de operadores y redes distintos. Los conserva días: cambiar a menudo reparte su IP entre más desconocidos.

**Relés malintencionados.** Alguien podría anunciar cientos. No puede leer nada, pero sí ver qué IP coinciden o hacer fallar conexiones. Lo limitan la muestra al azar, la diversidad de redes, los fallos recordados localmente y la preferencia por relés de contactos. No propongo una reputación global: es fácil de manipular.

**Solo Tor.** Con las conexiones directas desactivadas no se contacta con ningún relé, ni para medirlo.

## 8. Alojarlo

| Forma | Detalle |
| --- | --- |
| **Docker Compose** | El propio programa escribe su `compose.yaml`. Un segundo contenedor lo actualiza cada seis horas |
| **Linux con systemd** | `install.sh` o `quicnet-relay install`. Se actualiza de madrugada, a una hora distinta en cada equipo |
| Detrás de Caddy, nginx u otro proxy | El proxy pone el certificado y pasa la IP real, que solo se cree a los proxies declarados |
| Windows | Con Docker Desktop. No hay servicio propio |

**La imagen** no lleva sistema: solo el programa, que es [un único archivo estático](../../QuicNet.Relay/Dockerfile) con su OpenSSL dentro, y los certificados raíz. Unos 9 MB comprimida, para x64 y ARM64. Corre sin root, con el disco de solo lectura y un único permiso, el de escuchar en el 443. Compilarlo así descubrió dos diferencias con el .NET normal: no puede cargar bibliotecas del sistema, y con musl hay que evitar el hilo principal porque .NET mide mal su pila.

**La actualización** sin Docker usa [la misma imagen](../../QuicNet.Relay/RelayUpdate.cs), así que solo hay una cosa que publicar. Comprueba cada pieza por su huella, prueba el programa nuevo antes de cambiarlo y, si el servicio no arranca, vuelve al anterior y no lo reintenta. La confianza está en la cuenta de GitHub: las imágenes **no llevan la firma de publicación de QuicNet**. Actualizar corta los circuitos en curso unos segundos.

**Los ajustes** son variables `RELAY_*` en todas partes: en `.env` con Docker y en `/etc/quicnet-relay.conf`, legible solo por root, con systemd. Lo menos habitual va en un JSON.

### Abrir el 443

1. Con IP pública escucha en el 443 y no toca ningún router.
2. Detrás de un router que responde a UPnP, escucha en el 7443 y le pide que mande ahí su 443.
3. Antes mira si el 443 ya es de otro equipo. Si lo es, no lo pisa y lo dice.
4. Renueva la asignación cada media hora y la retira al cerrarse.
5. Si algo falla sigue en marcha, lo reintenta a los cinco minutos y muestra la regla exacta que hay que crear.

El estándar de UPnP [recomienda negar a los programas sin autenticar los puertos por debajo de 1024](https://upnp.org/specs/gw/UPnP-gw-WANIPConnection-v2-Service.pdf), tanto el exterior como el interior. Usar un puerto interior alto evita la mitad del problema. [MikroTik](https://www.ctrl.blog/entry/routeros-upnpc-tcp80/), por ejemplo, rechaza el 80 y el 443.

Una IP exterior privada en el router delata otro router o un CGNAT, y se avisa. No prueba PCP ni NAT-PMP, que muchos routers domésticos no tienen. La apertura es [propia del relé](../../QuicNet.Relay/RouterPort.cs): la de QuicNet solo gestiona UDP y depende de su red segura.

**Comprobación desde fuera.** Emitir el certificado ya demuestra que el TCP 443 es accesible. Sin certificado automático, el aviso desaparece con la primera visita desde Internet. No se consulta ningún servicio externo para saber la IP.

### Certificado

| Modo | Requisito | Cuándo usarlo |
| --- | --- | --- |
| Nombre con Let's Encrypt | Un dominio, aunque sea un subdominio gratuito | Recomendado. Es lo que menos llama la atención |
| **IP con Let's Encrypt**, `auto` | Nada más que el 443 abierto | Instalación sin dominio |
| Propio o del proxy | Archivos o proxy delante | Quien ya tiene servidor web |
| Autofirmado | Nada | Pruebas o red propia. Muchos cortafuegos lo rechazarán |

Let's Encrypt [emite certificados para IP](https://letsencrypt.org/2026/01/15/6day-and-ip-general-availability) desde enero de 2026. Duran 160 horas. La validación [se hace por el 443](https://letsencrypt.org/docs/challenge-types/), sin abrir el 80. Un relé con IP también evita el DNS, lo que ayuda cuando está bloqueado. A cambio, algunos filtros desconfían de las direcciones sin nombre (deducido).

El [cliente ACME](../../QuicNet.Relay/AcmeClient.cs) es propio y no envía correo ni ningún otro dato. Renueva al gastarse dos tercios de la vida del certificado, lo cambia sin cortar conexiones y, si la autoridad se niega, espacia los intentos para no agotar sus cuotas.

### Página web

Quien abra la dirección con un navegador verá una página normal. Es sincera: dice que es un relé de QuicNet, que no puede leer ni guarda nada, y un contacto si se indica. Los relés públicos ya están en una lista, así que disfrazarlos no protege, y un contacto visible evita quejas al proveedor. Quien quiera otra web puede ponerla en su proxy.

## 9. Prevención de abuso

Al no leer el contenido, **no se puede saber para qué se usa**. La defensa es que abusar no compense.

| Abuso | Defensa |
| --- | --- |
| Usarlo como proxy hacia terceros o la red interna | No existe la función: solo une conexiones entrantes |
| Amplificar ataques con UDP | HTTP/3 valida la dirección antes de responder con datos. Los datos solo circulan tras una cita aceptada |
| Molestar a un usuario | Hace falta su etiqueta y que acepte. Cuota por etiqueta |
| Acaparar ancho de banda | Límite por circuito, por red y global, con reparto por turnos |
| Agotar memoria o conexiones | Topes de conexiones, 10 s para saludar, colas acotadas, cierre a los 5 min sin tráfico |
| Agotar CPU con saludos falsos | Cuota por IP **antes** de TLS y de descifrar, y pocos saludos a la vez. Pendiente: una prueba de trabajo pequeña bajo carga |
| Usar a los visitantes de una web como clientes | Se rechazan las conexiones que vienen de una página |
| Usarlo para otros programas | Los límites lo hacen poco útil. El operador puede exigir clave |
| Repartirse entre muchas IP | Los límites cuentan por /24 en IPv4 y por /64 y /48 en IPv6, no solo por dirección |

Los límites por identidad no valen, porque crear identidades es gratis. Por red tienen el defecto contrario: una oficina entera comparte IP. Por eso son ajustables y el rechazo siempre dice el motivo: lleno, cuota, clave necesaria o mantenimiento.

### Límites iniciales

| Límite | Público | Privado con clave |
| --- | --- | --- |
| Por circuito | 20 Mbit/s durante los primeros 100 MB; después, 4 Mbit/s | Sin límite |
| Circuitos por IP | 8 | 64 |
| Conexiones nuevas por IP | 90 por minuto: cada circuito gasta una | 300 por minuto |
| Conexiones a la vez por IP | 48, y cuatro veces más por red | 200 |
| Total del servidor | Sin límite si el operador no lo pone | Igual |
| Tráfico mensual | Sin límite si el operador no lo pone; la guía avisa del coste | Igual |

Al 80 % del tráfico mensual avisa al operador y, cuando haya anuncios, dejará de anunciarse. Al 100 % solo mantiene citas y circuitos de 128 kbit/s, que bastan para voz y texto.

Como orientación, 1 TB de salida al mes son unas 17.000 horas de voz (128 kbit/s sumando los dos sentidos) o unas 550 de pantalla compartida a 4 Mbit/s.

### Acceso

- **Público**: cualquiera, con los límites anteriores. Se anuncia.
- **Con clave**: una clave en la invitación. No se anuncia.
- **Lista** (sin programar): solo identidades autorizadas. Es el único modo en que el relé conoce identidades.

### Privacidad y responsabilidad

- Sin IP en disco, en registros ni en estadísticas. En memoria, solo mientras hacen falta para los límites.
- Pendiente: que el operador pueda bloquear redes y activar un registro temporal para diagnosticar.
- En la UE, quien [solo transmite datos](https://www.freshfields.com/en/our-thinking/blogs/technology-quotient/the-digital-services-act-new-liability-rules-102iiyf) sin elegirlos ni modificarlos tiene responsabilidad limitada y no está obligado a vigilar, aunque debe atender órdenes de una autoridad. No he comprobado cómo se aplica a un voluntario particular. Conviene consultarlo antes de promocionar relés públicos.

## 10. Estadísticas

| Dónde | Qué |
| --- | --- |
| `quicnet-relay status` | Estado de puertos y certificado, circuitos, caudal, tráfico del mes y avisos |
| `127.0.0.1:9464/metrics` | Formato Prometheus, nunca expuesto a Internet |
| Página local de administración | Gráficas del último día, solo desde el propio equipo |
| Página pública, si el operador quiere | Versión, tiempo en marcha y ocupación por tramos |

Hoy existen `status` y `/metrics`, con equipos conectados, etiquetas, circuitos, bytes, paquetes descartados, transportes y rechazos por motivo. `status` añade el certificado y una lista de problemas con su solución. Lo demás está sin programar.

Métricas: circuitos activos y rechazados por motivo, transporte usado, bytes por sentido, paquetes descartados, retraso en cola (p50 y p95), duración de los circuitos por tramos, citas sin respuesta, días de certificado, renovación del puerto, CPU y memoria. **Ninguna lleva IP, etiqueta ni identidad.**

## 11. Usuarios de QuicNet como relé

Es una fase posterior, con el mismo núcleo y otra entrada: un puerto UDP ya abierto, sin página ni certificado web. No parecerá HTTPS, y no hace falta: resuelve el caso de dos equipos con NAT difícil, no el de la oficina bloqueada.

| Regla | Valor inicial |
| --- | --- |
| Activación | Apagado. «Ayudar a mis contactos» primero; «ayudar a cualquiera» es una segunda decisión, con aviso de que su IP será visible |
| Quién lo usa | Sus contactos, o dos contactos suyos entre sí |
| Límites | 5 Mbit/s, 4 circuitos, 10 GB al mes y nunca más del 20 % de la subida medida |
| Prioridad | Cede ante cualquier uso propio de la red |
| No disponible | Móviles, conexiones de uso medido, batería, solo Tor o sin puerto abierto |

Aquí hay un cambio de privacidad: un contacto que hace de relé sabe que dos personas hablan entre sí. Debe decirse en la interfaz.

## 12. Fases

| Fase | Contenido | Listo cuando |
| --- | --- | --- |
| **R0. Protocolo** ✓ | Especificación de tramas, sellado y códigos. Vectores de prueba | Los mensajes malformados se rechazan sin fallos y el sellado coincide en Windows y Linux |
| **R1. Relé TCP** ✓ | WebSocket, HTTP continuo y peticiones cortas; citas, colas, límites y métricas. Cliente de prueba | Une dos equipos con el QUIC real de QuicNet a través del inspector, con 70 Mbit/s o más en un enlace de 100 |
| **R2. Alojamiento** ✓ | Imagen de Docker, instalación, actualización, puertos y certificados | Un Linux limpio queda en marcha con una orden. Con el router simulado negando el 443, explica qué hacer |
| **R3. Público** | Descriptor, anuncio en Nostr, comprobación externa, límites bajo carga | Aguanta conexiones falsas y abuso de cuota sin degradar más de un 10 % un circuito legítimo |
| **R4. UDP** | MsQuic estándar, HTTP/3 y datagramas | Con un 1 % de pérdida, 70 Mbit/s o más y mejor latencia que TCP |
| **R5. QuicNet** | Cliente en la aplicación y paso de relé a directo. Debe funcionar sin DoH: los anuncios y la lista incluida llevan IP, no solo nombres. Requiere su propio plan | Criterios de las [fases 2 y 3](../audits/investigacion-redes-restringidas-2026-12-23.md#fase-2-relé) de la investigación |
| **R6. Usuarios como relé** | Sección 11 | No afecta a las llamadas de quien ayuda |

R0 y R1 cumplen sus condiciones: las tres suites pasan en Windows y en Linux (WSL2), y el caudal supera los 70 Mbit/s también con un 1 % y un 3 % de pérdida cuando hay BBR. R2 se ha probado con Pebble, miniupnpd, systemd y Docker reales; falta un router doméstico y Let's Encrypt. El programa de la imagen da 89, 86 y 86 Mbit/s con 0, 1 y 3 % de pérdida, con menos de 40 MB de memoria.

TCP va antes que UDP porque resuelve las redes bloqueadas y no depende de código nativo nuevo. R4 empieza con una prueba corta: si mantener dos versiones de MsQuic resulta demasiado costoso, se vuelve a decidir antes de seguir.

### Pruebas

| Qué | Comprueba |
| --- | --- |
| `./scripts/test.ps1 -Tests relay-protocol` | Cifrado con el ML-KEM de .NET y el nativo, suplantación, repetición, mensajes malformados, etiquetas, cola y configuración |
| `./scripts/test.ps1 -Tests relay-circuits` | Los tres transportes tras los tres inspectores, citas y el QUIC real. El inspector no encuentra ni el contenido ni el nombre del protocolo; alterar paquetes solo causa reenvíos; otra identidad no puede ocupar el lugar del contacto |
| `./scripts/test.ps1 -Tests relay-limits` | Cuotas por IP y red, caudal, tope mensual, billetes falsos, conexiones mudas, inundación y privacidad de las estadísticas |
| `scripts/test-relay-net.sh` | Caudal, latencia y CPU con pérdidas. Con `QUICNET_RELAY` mide el binario publicado |
| `./scripts/test.ps1 -Tests relay-hosting` | Ajustes, certificado y su renovación, router que niega o ya tiene el puerto, proxy delante y descargas alteradas, con servidores simulados |
| `scripts/test-relay-hosting.sh` | Lo mismo con programas reales en contenedores: Pebble, miniupnpd, `install.sh` en Debian con systemd, vuelta atrás de una versión rota y Docker Compose con su actualización |


## 13. Riesgos

| Riesgo | Respuesta |
| --- | --- |
| Nadie aloja relés | Hacen falta uno o dos propios desde el principio |
| La red principal acaba dependiendo de los relés | Medir la proporción de conexiones directas y no dejar de buscarlas |
| El rendimiento con pérdidas es malo desde Windows | Repartir la subida no funciona. Queda el transporte por UDP de R4 |
| Una pérdida de la clave del relé | Se crea otra: no guarda datos de nadie. Los clientes eligen otro |
| Un fallo del servidor expone la máquina | Sin privilegios, sin conexiones salientes pedidas por clientes, límites de memoria y actualizaciones automáticas |

## 14. Decisiones pendientes

1. **Quién pone los primeros relés.** Propongo un servidor alquilado pequeño, con límite mensual y transferencia incluida.
2. **Límites públicos.** Los de la sección 9 priorizan llamadas y mensajes sobre archivos grandes.
3. **Página sincera o neutra** por defecto. Propongo la sincera.

## 15. Sin verificar

- Inspectores y cortafuegos comerciales, redes corporativas y operadores móviles reales.
- La emisión por Let's Encrypt, probada solo con su servidor de pruebas, y la apertura del 443 en un router doméstico.
- La imagen ARM64 en un equipo ARM64: compila y arranca emulada.
- El proxy inverso con Caddy o nginx reales.
- Datagramas sobre HTTP/3 y BBR por conexión en Android.
- La ligera bajada de BBR sin pérdida puede deberse al simulador de red.
- El coste en un servidor pequeño y con muchos circuitos a la vez.
- La subida desde un Windows real con pérdidas: las medidas de Cubic son de Linux.
- Llamadas de voz o vídeo reales a través del relé.
