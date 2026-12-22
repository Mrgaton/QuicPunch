# Problemas de QuicNet 1.2.19-50-beta en Windows

Incidente del 20 de diciembre de 2026. Horas locales del equipo (UTC+01:00). El ejecutable instalado coincide con el paquete Windows de la beta `1.2.19-50-beta`.

Fuente del incidente: `%LOCALAPPDATA%/Programs/QuicNet/logs/quicpunch_2026-12-20.log`. Se omitieron las direcciones de red, los identificadores y las credenciales. La investigación cubrió el registro local y el código del repositorio. La consulta del estado en vivo agotó el tiempo de espera. Sin registros del otro equipo ni pruebas de reproducción.

## 1. WAN descubre al contacto y se queda sin respuesta UDP

| Hora local | Evidencia del registro |
| --- | --- |
| 19:43:07.672 | `[WAN RECOVERY] Accepted announcement` con dos candidatos públicos. Nostr registra a «Contacto A» como `[VERIFIED]` y empieza el sondeo WAN. |
| 19:43:07.695, 19:43:08.215 y 19:43:09.249 | `Send hello packet to Contacto A that responded False`. El patrón se repite durante varios minutos. |
| 19:45:54.088 | `[SUCCESS] QUIC connection established` con «Contacto B», que figura con otra identidad WAN en el registro. |
| 19:48:37.508–19:48:37.535 | Se acepta otro anuncio de «Contacto A», esta vez con seis candidatos públicos. El primer sondeo vuelve a registrar `responded False`. |
| 19:49:59.296 | Otro sondeo a «Contacto A» registra `responded False`. |

**Qué hay que arreglar.** La conexión directa con el contacto detectado se atasca entre recibir su anuncio y obtener la primera respuesta UDP. Hay que corregir ese fallo y mostrar cuando la ruta directa sigue sin responder. El registro local confirma dónde se detiene el intento. La causa de la falta de respuesta queda pendiente.

## 2. Tor falla al abrir la sesión y la conexión que llega a abrirse dura 18 segundos

| Hora local | Evidencia del registro |
| --- | --- |
| 19:46:26.740, 19:47:15.793 y 19:47:41.509 | `[HandshakeHandler] System.IO.IOException: MsQuic connection establishment failed (status 0x80410005).` |
| 19:46:57.745, 19:49:19.485 y 19:49:50.373 | `[PEER TRANSPORT] No authenticated handshake response` dentro de `25s`. |
| 19:47:19.030 y 19:47:51.494 | `Tor multiplexer negotiation yielded` y `the incoming multiplexer was not established`. La negociación saliente cedió y la entrante quedó sin abrir. |
| 19:48:36.305–19:48:36.306 | `[QUIC TLS]` confirma la sesión autenticada y se inicia el multiplexor Tor. |
| 19:48:44.214 y 19:48:45.717 | Falla la sincronización del avatar con `EndOfStreamException: Unable to read beyond the end of the stream.` |
| 19:48:54.205 | Se cierran la sesión y el canal de control con `MsQuic connection closed` y `MsQuic stream read failed: -2`. |

**Qué hay que arreglar.** La negociación por Tor debe terminar en una sesión utilizable incluso cuando los dos equipos intentan conectar a la vez. La sesión debe mantenerse una vez abierta y la interfaz debe reflejar su caída. El error del avatar precede al cierre. El registro local no permite determinar si lo provocó.

## 3. El menú «Código» no permite copiar la invitación propia

El diálogo de la captura, «Usar una invitación recibida», deja escribir o pegar un código ajeno y buscar al contacto. La opción de copiar el código propio está en los ajustes de conexión y queda fuera de ese recorrido.

**Qué hay que arreglar.** Desde «Código» debe ser fácil encontrar, ver y copiar la invitación propia, con una indicación clara del tipo de conexión al que corresponde. Debe seguir siendo fácil pegar o escribir la invitación recibida. [Diálogo de código](../../QuicNet.Shared/wwwroot/index.html#L580) · [Códigos en ajustes](../../QuicNet.Shared/wwwroot/views/settings.html#L227)

## 4. «Invitación aceptada» aparece cuando la búsqueda apenas empieza

En WAN, la interfaz muestra «Invitación aceptada» y borra el código cuando el servidor confirma que inició la búsqueda. En ese momento todavía puede faltar respuesta del contacto y la búsqueda puede fallar después.

**Qué hay que arreglar.** El usuario debe poder distinguir una búsqueda en curso, un contacto encontrado y listo para revisar, y un intento fallido. Si el intento falla, debe poder reintentarlo sin volver a pegar el código. [Mensaje de la interfaz](../../QuicNet.Shared/wwwroot/dashboard.js#L1150) · [Inicio de la búsqueda WAN](../../QuicPunch/QuicPunch.cs#L3010)

## 5. «Todos», «Guardados» y «Por revisar» muestran estados confusos y la revisión depende de la conexión

«Todos» excluye a los contactos sin confianza. «Por revisar» puede mostrar contactos ya revisados que no figuran en su contador. Cuando un contacto deja de figurar entre los contactos activos, la interfaz puede perder las acciones de revisión. La API puede devolver `404 Authenticated peer not found.` en esa situación. Ese error se identificó en el código.

**Qué hay que arreglar.** Las pestañas y sus contadores deben coincidir con el contenido que muestran. Debe quedar claro qué contactos están guardados, cuáles esperan una decisión y cuáles ya se revisaron sin conceder confianza. Si la identidad ya se verificó, debe seguir disponible para revisarla, aceptarla o elegir «No confiar» aunque el contacto se desconecte. [Filtros y contador](../../QuicNet.Shared/wwwroot/experience.js#L82) · [Acciones de revisión](../../QuicNet.Shared/wwwroot/experience.js#L491) · [Validación de la decisión](../../QuicNet.Shared/WebUi/Modules/PeerApiModule.cs#L481)

## 6. «Conectar y revisar» y el guardado manual pueden conceder confianza implícita

El código confirma que «Conectar y revisar» puede conceder confianza de aplicación al iniciar la conexión con un contacto descubierto, antes de que el usuario revise su identidad. El guardado manual también puede concederla. El botón «Buscar contacto» del diálogo de códigos usa otro flujo. El registro en disco no permite atribuir el cambio de confianza de este incidente a una acción concreta.

**Qué hay que arreglar.** Buscar, conectar o guardar deben respetar la decisión de confianza existente. Conceder o restaurar confianza debe requerir una decisión explícita del usuario sobre la identidad del contacto, y la interfaz debe mostrar con claridad cuándo se concede. [Conectar a un contacto descubierto](../../QuicNet.Shared/WebUi/Modules/PeerApiModule.cs#L889) · [Concesión de confianza](../../QuicPunch/QuicPunch.cs#L2881) · [Guardado manual](../../QuicNet.Shared/WebUi/Modules/PeerApiModule.cs#L693)
