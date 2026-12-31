# 1. Errores de estabilidad y de datos

[Auditoría y resultados](README.md) · [Rendimiento](02-rendimiento.md) · [Funciones nuevas](03-funciones.md)

Cada apartado se puede convertir en una tarea. P1 afecta a una función principal o a la integridad de los datos. P2 requiere condiciones más específicas o afecta a herramientas de verificación. P3 tiene un impacto menor. El tamaño S indica un cambio acotado, M afecta a varios componentes y L necesita pruebas de integración o compatibilidad. La prioridad expresa impacto, no frecuencia observada.

## E1 · P1 · S · Se pierde IPv4 al consultar IPv6 en Windows

**Reproducido con el ensamblado Test.** En esta máquina había cinco direcciones IPv4 aptas y el descubrimiento solo devolvió cuatro. En la interfaz descartada, `GetIPv6Properties()` lanzó `NetworkInformationException` con código 10043. [GetLanInterfaces](../../../QuicPunch/Discovery/PeerDiscoveryManager.Lan.cs#L262) consulta las dos familias dentro del mismo `try` antes de recorrer las direcciones. El operador `?.` cubre una respuesta nula, pero la excepción descarta todo el adaptador. El registro lo confunde con una interfaz que desapareció. Si es la única ruta LAN, dos equipos pueden no encontrarse.

1. Extraer la lectura de índices por familia y tratar de forma independiente protocolo no configurado, índice ausente y adaptador retirado. Conservar los filtros de estado, direcciones duplicadas, interfaces excluidas, multicast y ámbito IPv6.
2. Probar con un proveedor simulado IPv4 válido e IPv6 que lanza, el inverso, ambos válidos y retirada entre lecturas. Comprobar la lista usada para anunciar y escuchar, sin depender de loopback.
3. Ejecutar `lan-discovery,connectivity-security,rooms,ipv6`. En una red de laboratorio, verificar anuncio y recepción entre dos equipos de una sola familia. Aceptar si cada dirección válida figura una sola vez y ninguna inválida se incorpora.

## E2 · P1 · L · Dos historiales grandes pueden bloquear el chat al reconectar

**Reproducido con canales acotados.** [El único lector](../../../QuicNet.Shared/Protocols/ChatHandler.cs#L117) espera a `ProcessFrameAsync`. Al recibir [chat_sync_req](../../../QuicNet.Shared/Protocols/ChatHandler.cs#L261) espera a que se envíe [todo el historial](../../../QuicNet.Shared/Protocols/ChatHandler.History.cs#L57). Si los dos extremos responden a la vez y agotan el espacio de envío, los dos necesitan que el otro lea. El plazo de 30 s cubre la lectura parcial de una trama, no esta espera. El transporte puede seguir conectado.

En la [prueba de contraste](README.md#experimentos) ambos extremos leyeron solo 68 bytes y quedaron con el escritor ocupado. La suite [HistoryIsIncremental](../../../QuicPunchTests/Tests/ChatDeliveryTests.cs#L141) envía el historial grande en un solo sentido.

1. Añadir primero la prueba bidireccional. Extraer la respuesta de sincronización del bucle lector, con un trabajo activo por sesión y una petición pendiente como máximo. Observar excepciones y cancelar y esperar el trabajo al sustituir o cerrar la sesión.
2. Serializar por trama con [ChatSession](../../../QuicNet.Shared/Protocols/ChatHandler.Session.cs#L65), ceder paso a mensajes y confirmaciones entre lotes y mantener la secuencia de historial, acciones, lecturas y fin. Revisar también los ACK generados desde el lector. Si deben esperar al mismo escritor, encolarlos con prioridad y límites explícitos. Evitar una tarea independiente por mensaje.
3. Conservar la compatibilidad con pares antiguos y no interrumpir una trama a medias. Si el transporte deja de progresar, finalizar solo la sesión afectada según su política de recuperación.
4. Aceptar cuando ambos lados recuperen todos los identificadores sin duplicados, puedan intercambiar un mensaje durante la copia y liberen trabajos al cancelar. Probar con ventanas de 64 KiB y 4 MiB, par antiguo, QUIC nativo y Tor en laboratorio. Suites `chat-delivery,resumable-files,session-recovery,multiplexer,tor-privacy`.

## E3 · P1 · S · Una respuesta antigua repuebla una conversación vaciada

**Reproducido en JavaScript aislado.** [Vaciar](../../../QuicNet.Shared/wwwroot/chat.js#L1287) elimina el estado de paginación. Tanto [la primera página](../../../QuicNet.Shared/wwwroot/chat.js#L1421) como [las anteriores](../../../QuicNet.Shared/wwwroot/chat.js#L1466) fusionan la respuesta aunque esa página ya no pertenezca a la generación actual. Con una petición retenida el recuento pasó de cero a uno al liberarla. El mensaje volvió a la memoria de la interfaz. Esta prueba no escribió en SQLite.

1. Invalidar la generación de ese contacto incluso si aún no hay mensajes. Antes de aplicar cualquier respuesta, incluidos adjuntos, errores y cursores, exigir que `messagePages.get(peerId) === state`. Cancelar las lecturas antiguas si procede.
2. Si llega una actualización forzada durante una carga, recordar una sola recarga pendiente de esa generación. Hoy `state.loading` descarta la actualización. Mantener el comportamiento de borrado individual y los mensajes nuevos posteriores al vaciado.
3. En Chromium retener un GET, vaciar desde la misma ventana y desde otra, recibir un mensaje nuevo y liberar el GET. Repetir con `before`, cambio de contacto, error y doble vaciado. Debe quedar solo el mensaje nuevo, también al recargar. Suites `ChatIsolation`, `ChatOutbox` y `ChatSocial`.

## E4 · P1 · M · Un fallo de escritura puede dejar mensajes visibles y ocultos a la vez

**Reproducido con SQLite del proyecto.** [DeletePeer y DeleteExpired](../../../QuicNet.Shared/WebUi/ChatHistoryStore.cs#L398) ejecutan varias sentencias sin una transacción explícita. Al abortar el borrado con un disparador de prueba, el mismo identificador quedó en `messages` y `hidden_messages`. Además, [vaciar](../../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs#L703) y [caducar](../../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs#L212) modifican la cola antes de confirmar la base. El fallo puede dejar diferencias entre ventanas y reinicios.

1. Seguir el patrón de [DeleteMessage](../../../QuicNet.Shared/WebUi/ChatHistoryStore.cs#L377). Una transacción debe incluir marcas, acciones, mensajes y efectos de los disparadores de adjuntos. Conservar el bloqueo y el orden de adquisición actuales. Ejecutar el vaciado del WAL tras confirmar y diferenciar un fallo de mantenimiento de un fallo de borrado.
2. Actualizar cola, contadores y eventos después del commit. Mientras se reintenta una caducidad fallida, seguir filtrando contenido vencido en las vistas. Detectar intersecciones previas y diseñar reparación reversible con copia validada antes de modificar datos existentes.
3. Inyectar error tras cada sentencia. Reabrir la base y comprobar que el estado anterior o el nuevo es completo, que una segunda ejecución converge y que ningún adjunto en uso se elimina. Suites `chat-delivery,resumable-files,webui-security` y Chromium `ChatIsolation`.

## E5 · P1 · M · Una descarga lenta prolonga la excepción de instalación al arrancar

**Deducido del flujo.** [RunAsync](../../../QuicNet.Shared/Updates/AutoUpdateService.cs#L195) comprueba una ventana de tres minutos antes de consultar el canal. [TryStartupUpdateAsync](../../../QuicNet.Shared/Updates/AutoUpdateService.Startup.cs#L21) puede tardar mucho más en descargar si sigue recibiendo datos. Al terminar inicia la cuenta atrás de diez segundos sin volver a comprobar la ventana. [CanApplyAutomatically](../../../QuicNet.Shared/Updates/AutoUpdateService.cs#L320) admite `_startupApproved` sin exigir cinco minutos de inactividad. Una persona que ya está trabajando puede recibir la oferta de reinicio de arranque. Siguen existiendo el aplazamiento y la protección de llamadas y dispositivos.

- Pasar un plazo monotónico por toda la operación. Revisarlo tras consultar, tras verificar, al finalizar la cuenta atrás y al entregar el instalador. Al vencer, conservar el paquete verificado y pasar a las reglas normales de inactividad.
- Extender [TestStartupUpdateAsync](../../../QuicPunchTests/Tests/AutoUpdateTests.cs#L305) con reloj simulado, descarga de cuatro minutos, vencimiento en la cuenta atrás, usuario activo, aplazamiento y llamada entrante. Con usuario activo y plazo vencido debe haber cero instalaciones. Al cumplir la inactividad debe haber como máximo una. Conservar firma, hashes, política AOT y canales.

## E6 · P2 · M · Un servidor que rechaza la reanudación puede impedir terminar la descarga

**Reproducido en el receptor de actualizaciones y deducido en dictado.** En [ReceiveAsync](../../../QuicNet.Shared/Updates/AutoUpdateService.cs#L417) una respuesta 416 lanza antes de evaluar el rango. [DownloadCoreAsync](../../../QuicNet.Shared/Updates/AutoUpdateService.cs#L402) conserva el parcial ante `HttpRequestException`. Dos intentos simulados solicitaron `bytes=10-` y conservaron los mismos diez bytes. [SpeechModelStore](../../../QuicNet.Shared/Speech/SpeechModelStore.cs#L250) también valida el estado antes del rango y propaga los errores 4xx. No se observó un 416 del CDN real.

- Con parcial y 416, permitir un único intento sin rango. Separar cabeceras 206 incoherentes, 200 completo, 416 y errores transitorios. Reiniciar posición, longitud, hash incremental y progreso de forma coherente al aceptar un cuerpo completo. No entrar en un bucle ni perder parciales por un corte normal.
- En `updates,speech-model` simular 206 correcto, rango ignorado, 416 seguido de 200, rechazo persistente, cancelación, tamaño y digest erróneos. Aceptar solo contenido íntegro y firmado cuando corresponda. Mantener el formato comprimido de la distribución.

## E7 · P2 · M · La autoría de un mensaje recuperado puede cambiar otra vez

**Derivado del modelo.** [El proveedor](../../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs#L137) descarta `IsMe`. [El emisor](../../../QuicNet.Shared/Protocols/ChatHandler.History.cs#L63) decide `mine` mediante `Sender == "Me"`. [La recuperación](../../../QuicNet.Shared/WebUi/Modules/ChatApiModule.Social.cs#L28) guarda los mensajes propios con `IsMe=true` y el texto «Recuperado del contacto». Al reenviarlos, el bit resulta falso. Un contacto llamado «Me» produce el error inverso.

- Propagar el booleano persistido hasta el serializador sin inferirlo del nombre. Conservar el indicador de procedencia, la compatibilidad de la API pública y el tratamiento de pares antiguos que no envían `mine`. No elevar la fiabilidad de lo recuperado.
- Probar ida, recuperación y segunda recuperación con «Me», alias, Tor y nombres iguales. Verificar autoría, marcas locales, recibos, caducidad y exclusión de rutas. Suites `chat-delivery,tor-privacy,webui-security,aot-json`.

## E8 · P2 · M · QuicWatch supera el presupuesto de caché con lecturas simultáneas

**Reproducido con el transporte de prueba bloqueado.** La [caché remota](../../../QuicNet.Shared/Watch/Services/MediaLibrary.cs#L79) deja pasar un bloque obligatorio si todos los anteriores están pendientes. Doce lecturas distintas contabilizaron 12 MiB frente a 8 MiB previstos. Es capacidad reservada por la aplicación, no una medición de memoria residente. [Los límites de transporte](../../../QuicNet.Shared/Watch/Protocols/MediaTransferHandler.cs#L298) controlan descargas activas, pero quedan peticiones esperando y [cada lector crea su resultado](../../../QuicNet.Shared/Watch/Services/MediaLibrary.cs#L45).

- Reservar bytes y número de bloques antes de iniciar trabajo, compartir la misma tarea para un índice y suspender la precarga si hay demanda. Esperar espacio fuera del bloqueo, con cancelación y liberación al completar, fallar o retirar la sala. Evitar que una espera retenga los recursos necesarios para progresar.
- Probar con `watch-reliability` doce lecturas paralelas, saltos, lectores del mismo bloque y cierre de sala. Exigir máximo de 8 MiB por caché, progreso del siguiente lector y cero reservas al cerrar. Medir aparte los búferes de respuesta HTTP.

## E9 · P2 · M · Una comprobación de vídeo puede superar los seis segundos anunciados

**Riesgo en pares sin inventario previo.** [ProbeScreenDecodersAsync](../../../QuicNet.Shared/Protocols/VoiceCallHandler.cs#L483) inicia el plazo de respuesta después de enviar. [SendFrameAsync](../../../QuicNet.Shared/Protocols/VoiceCallHandler.cs#L252) espera el escritor, escribe y vacía el flujo. [La API web](../../../QuicNet.Shared/WebUi/Modules/VoiceApiModule.Screen.cs#L85) pasa `CancellationToken.None` y [el arranque](../../../QuicNet.Shared/Protocols/VoiceCallHandler.ScreenControl.cs#L462) espera a todos los participantes. Un escritor detenido puede retrasar al grupo. Aplicar directamente un token corto a una escritura ya iniciada podría cerrar la sesión.

- Separar la espera de turno y respuesta de la vida de la trama iniciada, siguiendo [el multiplexor](../../../QuicPunch/Multiplexer/QuicPeerMultiplexer.cs#L911). Aplicar un presupuesto total por receptor, invalidar respuestas tardías y aislar al receptor lento. Mantener permisos y orden de inicio y fin.
- En `screenshare,voice-mobility,platform-video` bloquear el escritor antes y después de la cabecera. Los otros receptores deben progresar, la voz debe continuar y el cierre debe retirar todos los sondeos.

## E10 · P2 · S · Dos pruebas de Chromium impiden validar la interfaz completa

**Fallos reales del ejecutor.** Revisar por separado los contratos de producto antes de actualizar las aserciones.

- [EncoderHintsBrowserTests](../../../QuicPunchTests/Tests/EncoderHintsBrowserTests.mjs#L36) esperaba 25–33 ms y recibió 100–150 ms. [encoderAdvice](../../../QuicNet.Shared/wwwroot/call-screen-quality.js#L155) usa petición de fotograma clave y margen de bitrate. Revisar también las líneas 49 y 59, el GOP bajo demanda y SVT-AV1. Probar casos por capacidad y margen con valores esperados independientes. El fallo por sí solo no mide latencia de reproducción.
- [PhoneLayoutBrowserTests](../../../QuicPunchTests/Tests/PhoneLayoutBrowserTests.mjs#L144) agotó 10 s esperando `.workspace-footer a`. El selector sigue en estilos pero falta en [la página](../../../QuicNet.Shared/wwwroot/index.html). Verificar si se retiró la acción. Si ya no procede, comprobar el último control visible real, exigir que exista y conservar las comprobaciones de tamaño táctil y solapamiento. Revisar también el selector de la línea 130.
- Ejecutar ambas suites completas tras reparar el primer fallo y luego `node scripts/test-web.mjs --web --browser`. El objetivo es 91/91 en el último inventario, con todas las aserciones posteriores ejecutadas.

## E11 · P3 · S · El contador de omisiones cuenta texto de diagnóstico

[IsSkipLine](../../../QuicPunchTests/TestOutput.cs#L71) reconoce cualquier palabra `skipped`. Incluyó cinco diagnósticos de interfaz LAN y un `PASS` sobre comprobaciones evitadas en modo Tor. Las seis etiquetas no equivalen a seis pruebas sin ejecutar. Adoptar un marcador explícito de resultado, conservar los formatos válidos de las pruebas nativas e incluir ejemplos negativos en `output`. Conservar el diagnóstico de interfaz aunque deje de computar como omisión.

## E12 · P2 · S · WARP puede perder el registro de un socket nuevo

**Deducido en un componente independiente.** [OpenUdpAsync](../../../QuicNet.Warp/WarpClient.Udp.cs#L26) intenta puertos aleatorios en un bucle sin límite ni cancelación después de obtener el túnel. [DisposeAsync](../../../QuicNet.Warp/WarpUdp.cs#L44) retira el puerto por número en cada llamada. Si A se cierra, B obtiene el mismo puerto y se vuelve a cerrar A, la segunda retirada puede afectar a B. El impacto se limita a este cliente opcional.

- Hacer el cierre idempotente y retirar por pareja exacta de puerto e instancia. Rechazar envíos tras cerrar. Recorrer los puertos a partir de un inicio aleatorio con un máximo de una vuelta, respetar cancelación y devolver un error de capacidad si se agotan.
- En `warp` y `warp-addon`, simular un espacio de dos puertos, doble cierre, reutilización y cierre concurrente del cliente. El nuevo socket debe seguir recibiendo y la falta de capacidad debe terminar sin espera activa. No se necesita conectar con Cloudflare.

## E13 · P2 · M · La pasarela local no aplica el plazo al primer byte

**Deducido en encaminamiento por aplicación.** [LocalGateway](../../../QuicNet.Routing/Gateway/LocalGateway.cs#L58) lanza una tarea por conexión. La lectura inicial de la línea 92 usa el token general. El límite de 15 s se arma después en [HTTP](../../../QuicNet.Routing/Gateway/LocalGateway.Http.cs#L15) o [SOCKS](../../../QuicNet.Routing/Gateway/LocalGateway.Socks.cs#L18). Una aplicación que preabre conexiones sin usarlas puede mantenerlas hasta cerrar. `DisposeAsync` solicita cancelación pero no espera a los clientes.

- Empezar el plazo de negociación al aceptar, liberarlo al establecer el túnel, limitar negociaciones simultáneas y observar su finalización durante el cierre. Mantener el aislamiento y las reglas de salida.
- En `app-routing` verificar con flujos controlados que un cliente inactivo libera recursos, uno establecido sigue operativo pasado el plazo y la pasarela queda vacía al terminar. Probar también el camino de `ServeTrustedAsync`.
