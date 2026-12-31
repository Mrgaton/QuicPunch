# 2. Plan de rendimiento y consumo de recursos

[Auditoría y método](README.md) · [Errores](01-errores.md) · [Funciones nuevas](03-funciones.md)

Las cifras de partida proceden de pruebas sintéticas locales. Los objetivos propuestos sirven para decidir si merece la pena integrar cada cambio. No son resultados garantizados. Ejecutar una variante por vez sobre los mismos datos, con la misma máquina, configuración y carga de fondo.

## R1 · Alta · M · Reducir el trabajo de SQLite en el arranque y durante el uso

| Operación | Antes | Variante | Qué se midió |
| --- | ---: | ---: | --- |
| [LoadRecent](../../../QuicNet.Shared/WebUi/ChatHistoryStore.cs#L116), 1.000 filas | 100,264 ms | 1,236 ms | Método C# real, SQLite 3.55.0, base temporal, con y sin índice global |
| Misma consulta SQL | 165,101 ms | 1,193 ms | SQLite 3.50.4 en memoria, resultado materializado en Python |
| [Página antigua](../../../QuicNet.Shared/WebUi/ChatHistoryStore.cs#L175), 101 filas | 24,556 ms | 0,190 ms | SQL en memoria con índice compuesto y cursor por tupla |
| [Limpieza de acciones](../../../QuicNet.Shared/WebUi/ChatHistoryStore.cs#L428), cero caducadas | 22,164 ms | 0,006 ms | Solo la sentencia SQL en memoria |
| `DeleteExpired` completo, cero caducadas | 26,569 ms | Pendiente | Método C# real con 20.000 acciones |

La interfaz [carga los últimos 1.000 mensajes](../../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs#L71) de toda la base. El índice por contacto no proporciona ese orden global. En el ensayo en memoria `EXPLAIN QUERY PLAN` mostró ordenación temporal. La limpieza [se repite cada diez segundos](../../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs#L95), bajo el mismo bloqueo de la cola que usa la llegada de mensajes. Aun sin caducados, el SQL original recorrió todas las acciones y buscó su mensaje una por una.

**Implementación por pasos**

1. Resolver antes [E4](01-errores.md#e4--p1--m--un-fallo-de-escritura-puede-dejar-mensajes-visibles-y-ocultos-a-la-vez). Medir migración, tamaño y tiempo de escritura con bases pequeñas y grandes. Añadir el índice global de forma idempotente. Definir un desempate estable para las 1.000 filas de arranque y comprobar si requiere incluir `message_id` en el índice.
2. Distinguir la primera página de la consulta con cursor. Conservar el cursor externo y los filtros de caducidad. Usar una única comparación de la pareja ordenada para permitir que el motor empiece directamente en el cursor. Verificar el plan antes de retirar un índice redundante.
3. Borrar las acciones partiendo de los mensajes vencidos mediante el índice de caducidad. Probar muchos vencimientos simultáneos, sin saltarse las marcas de ocultación, la limpieza de adjuntos, `secure_delete` ni el mantenimiento de WAL. Si los lotes grandes bloquean, acotarlos con transacciones completas y reanudables.
4. Si el directorio de datos no admite otra copia o la migración falla, preservar el esquema previo y permitir abrir el historial. No cambiar el protocolo ni exigir reprocesar contenido para aprovechar los índices.

Variantes evaluadas en la base desechable, para convertirlas en migraciones y consultas parametrizadas tras validarlas.

```sql
CREATE INDEX IF NOT EXISTS global_recent ON messages(timestamp_ms DESC);
CREATE INDEX IF NOT EXISTS conv ON messages(peer_id, timestamp_ms DESC, message_id DESC);

-- Predicado adicional solo para páginas que ya tienen cursor
-- AND (timestamp_ms, message_id) < ($before_time, $before_id)

DELETE FROM message_actions
WHERE (peer_id, message_id) IN (
    SELECT peer_id, message_id FROM messages
    WHERE expires_at_ms IS NOT NULL AND expires_at_ms <= $now
);
```

**Aceptación propuesta.** En el conjunto de referencia, reducir al menos un 70 % la mediana de arranque de la consulta y de la página profunda. Con cero caducados, eliminar el recorrido completo de acciones. Comprobar equivalencia fila por fila con empates, caracteres no ASCII, múltiples contactos, borrados y caducidad. Medir p95 de inserción y espacio extra antes de aceptar. Si empeora más del 10 % la escritura, revisar el conjunto de índices. Suites `chat-delivery,webui-status,resumable-files` y Chromium `ChatIsolation,ChatSocial`. Reversión mediante retirada de los índices nuevos y restauración de las consultas, sin revertir la transacción de E4.

## R2 · Alta · M · Cargar el chat seleccionado antes que el resto de la agenda

[refreshChat](../../../QuicNet.Shared/wwwroot/chat.js#L1487) mueve el contacto seleccionado al frente y programa todas las conversaciones con `Promise.allSettled`. En una carga inicial puede pedir 50 mensajes por contacto y [datos de transferencias](../../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs#L587). Cada [mergeHistory](../../../QuicNet.Shared/wwwroot/chat.js#L1403) reconstruye el mapa de todos los mensajes y reordena toda la colección. [El renderizado](../../../QuicNet.Shared/wwwroot/chat.js#L1874) reutiliza nodos pero recorre y serializa las filas cargadas. [getStatus](../../../QuicNet.Shared/wwwroot/app.js#L524) ya usa caché y comparte la solicitud pendiente. Evitar atribuir a cada refresco una petición de estado en la red.

En Node, fusionar 20, 100 y 200 páginas de 50 mensajes de contactos distintos consumió respectivamente **1, 21 y 82 ms** de mediana acumulada, sin DOM, red ni SQLite. La prueba muestra crecimiento del trabajo de fusión. No predice el tiempo de apertura de una WebView.

1. Tras E3, cargar primero la conversación visible. Para las demás, usar una consulta agrupada de última actividad, vista previa y no leídos. Si se amplía el contrato, campos opcionales, JSON generado para AOT y compatibilidad con el cliente anterior. Como primer cambio independiente, limitar cargas en segundo plano a cuatro y dar prioridad al cambio de contacto.
2. Mantener por conversación un mapa por identificador y una lista ordenada con fusión de dos secuencias. Conservar la ordenación de empates del cursor de SQLite, comprobando la diferencia con `localeCompare` de JavaScript. Calcular el último instante de forma incremental, sin expandir toda la conversación como argumentos de `Math.max`.
3. [Cada mensaje recuperado](../../../QuicNet.Shared/WebUi/Modules/ChatApiModule.Social.cs#L38) emite `chat_sync`. El [consumidor principal](../../../QuicNet.Shared/wwwroot/chat.js#L1090) fuerza una actualización general. Agrupar por contacto durante 150 ms y hacer una última lectura al completar, incluso si ya había una en curso. [El módulo social](../../../QuicNet.Shared/wwwroot/chat-social.js#L193) ya agrupa eventos. Mantener una vía temporizada para versiones sin señal de fin.
4. Medir por separado la necesidad de virtualizar el DOM. Si se limita la memoria de conversaciones inactivas, conservar borradores, transferencias, pendientes, posición, búsqueda, accesibilidad, foco y recibos. Nunca eliminar historial persistente para reducir la caché.

**Aceptación propuesta.** Con 200 contactos, una sola página completa antes de mostrar la conversación elegida, sin duplicados al paginar y sin perder el último evento durante la carga. Medir solicitudes, bytes, p95 hasta poder escribir, tareas de más de 50 ms y memoria tras 30 cambios de conversación. Repetir con 1, 20 y 200 contactos, teclado, móvil y mensajes simultáneos. Probar `ChatNavigation,ChatIsolation,ChatOutbox,ChatSocial,WebTransportLifecycle` y `aot-json` si cambia el contrato. Poder volver al modo anterior sin borrar datos.

## R3 · Alta · M · Evitar que una ventana lenta acumule trabajo de WebSocket

[Broadcast](../../../QuicNet.Shared/WebUi/WebUiWebSocketHub.cs#L607) dispara envíos sin esperar al consumidor. [El audio de pantalla](../../../QuicNet.Shared/WebUi/WebUiWebSocketHub.cs#L545) hace algo similar. [El bloqueo de envío](../../../QuicNet.Shared/WebUi/WebUiWebSocketHub.cs#L213) serializa las escrituras, pero se crean tareas, plazos y, en texto, copias UTF-8 antes de obtener turno. Los plazos de dos y cinco segundos limitan la duración y pueden abortar el socket. Falta medir la acumulación en ráfagas. El estado en vivo ya se agrupa por separado.

- Medir por ventana bytes pendientes, espera de turno, eventos repetidos, abortos y tiempo de respuesta. Compartir la representación UTF-8 inmutable de cada difusión. Probar un escritor por cliente y un presupuesto por bytes además del número de elementos.
- Mantener orden y entrega de respuestas, revocaciones, confirmaciones y fin de llamada. Reemplazar solo estados equivalentes y descartar audio vencido antes de empezar una trama. Ante saturación persistente, provocar una resincronización explícita del cliente lento.
- Validar con una ventana normal y otra que deja de leer durante cinco segundos. Exigir memoria acotada, ninguna desconexión de la ventana normal y recuperación completa al reconectar. Usar `webui-status,webui-security,screen-audio` y `WebTransportLifecycle,VoiceRoom`. Desactivar la nueva cola si cambia el orden observable.

## R4 · Media · L · Separar la E/S del disco virtual del bloqueo global

[Execute](../../../QuicNet.Shared/VirtualDisk/VirtualDiskService.cs#L79) mantiene `_gate` durante las operaciones ordinarias. La verificación de una subida ya sale del bloqueo y revalida la reserva. [List](../../../QuicNet.Shared/VirtualDisk/VirtualDiskService.cs#L560) vuelve a empezar la enumeración en cada página de hasta 200 entradas. [La interfaz](../../../QuicNet.Shared/wwwroot/virtual-disk.js#L540) pasa el número acumulado de filas. Para 10.000 elementos en 50 páginas completas, la suma de prefijos y páginas es 255.000 visitas, más las comprobaciones de continuidad. Es una cuenta teórica con directorio estable, sin filtros adicionales ni límite de JSON anticipado.

- Medir espera y duración de `_gate`. Ensayar una reserva por operación y exclusión por recurso. Separar E/S lenta de las decisiones de permisos. Revalidar propietario, ruta, versión, bloqueo, cancelación y revocación antes de entregar resultados o publicar cambios.
- Para listados grandes usar cursor opaco de vida corta vinculado a contacto, ruta y versión, con cuota de enumeradores y caducidad. Detectar cambios y pedir recarga. Mantener `skip` como alternativa para clientes previos. Tratar por separado [proveedores de documentos](../../../QuicNet.Shared/VirtualDisk/IVirtualDiskDocuments.cs) de Android.
- En `virtual-disk` y `VirtualDisk` comparar dos contactos, uno con almacenamiento lento, cambios entre páginas, pérdida de volumen y revocación durante la operación. Exigir progreso del otro recurso y ninguna entrega tras revocar. Conservar el diario y la verificación final completa. Si no mejora el p95, conservar la paginación anterior.

## R5 · Media · M · Reducir las copias y esperas en VPN

[SendCaptured](../../../QuicNet/Vpn/VpnZoneProtocol.cs#L460) crea una trama antes de saber si necesitará fragmentar. En sentido inverso, [Receive](../../../QuicNet/Vpn/VpnZoneTunnel.cs#L126) llama directamente a [SendPacket del broker](../../../QuicPunch.Vpn/Broker/BrokerVpnAdapter.cs#L131), que puede esperar sincrónicamente a una escritura bajo bloqueo. Hay cancelación a cinco segundos sobre el token de sesión. El riesgo es latencia durante congestión del canal local.

- Medir asignaciones y espera por paquete en ambos sentidos, con MTU normal y reducida. Aplazar la copia hasta saber que se usará la trama entera. Si se alquila memoria, definir quién la libera tras el último consumidor, incluidos multicast y cancelación.
- Evaluar un escritor asíncrono acotado por sesión con prioridad para ajustes de MTU y contadores de descartes. Mantener comprobaciones de política y generación al consumir. Evitar que un paquete retrasado sobreviva a una revocación.
- Comparar p99, paquetes por segundo, CPU, bytes asignados y pérdida bajo ráfaga. Exigir paridad de política, cancelación y restauración de rutas. Suites `vpn-broker,vpn-policy,vpn-orchestration,vpn-adapter`. Wintun y TUN reales quedan para laboratorio. Descartar el cambio si solo traslada la cola o añade latencia.

## R6 · Media · S · Espaciar reconexiones de relés que aceptan y cierran

[El bucle Nostr](../../../QuicPunch/Discovery/NostrDiscovery.cs#L210) restablece `failures` al abrir el WebSocket, antes de suscribirse y publicar. Si abre y cierra inmediatamente en cada intento, vuelve a esperar dos segundos. El intervalo aleatorio de anuncios no dispersa estos reintentos. El [buzón](../../../QuicPunch/Discovery/NostrMailbox.cs#L519) tiene un patrón similar, aunque la mensajería Nostr del chat está desactivada.

- Restablecer el contador después de actividad útil o de un intervalo estable. Añadir aleatoriedad acotada a los reintentos, conservar el tope de 30 s y permitir un intento inmediato al cambiar de red sin duplicar conexiones.
- Simular rechazo, apertura y cierre, estabilidad y cancelación. Medir intentos por minuto, bytes y tiempo hasta recuperar la presencia. Suites `nostr-trust,nostr-mailbox,discovery-presence,contact-reconnect,egress`. Mantener aisladas las políticas WAN y Tor.

## R7 · Baja · S · Corregir acumulaciones pequeñas y esperas de herramientas

| Evidencia | Cambio propuesto y verificación |
| --- | --- |
| [CallSignals](../../../QuicNet.Shared/WebUi/Modules/VoiceApiModule.cs#L108) recibe eventos de inicio y fin. Solo se encontró [la propiedad pública](../../../QuicNet.Shared/WebUi/WebUiServer.cs#L115) y los productores, sin drenaje interno. | Comprobar consumidores externos, acotar el historial o retirar la cola tras deprecarla. Simular 10.000 ciclos y verificar tamaño estable y entrega de `voice_signal`. |
| [Activación de audio de Windows](../../../QuicNet.Shared/Video/WindowsSystemAudioCapture.cs#L72) espera el callback COM sin plazo propio. `StartAsync` deja de esperar a los diez segundos, pero [DisposeAsync](../../../QuicNet.Shared/Video/WindowsSystemAudioCapture.cs#L130) espera al hilo. | Simular callback tardío y ausente. Delimitar la espera del consumidor, liberar exactamente una vez los recursos nativos cuando corresponda y evitar nuevas activaciones acumuladas. Conservar la exclusión del audio de la llamada. Suite `screen-audio`. |
| [NativeBuilder](../../../QuicPunch.NativeBuilder/Program.cs#L494) lee stdout y después stderr cuando captura ambos. Si el segundo conducto se llena, el proceso puede esperar mientras el padre aguarda EOF del primero. | Leer ambos concurrentemente, acotar el tiempo por operación y comprobar código de salida. Usar un proceso de prueba que llene ambos conductos y otro que no termine. Preservar todas las comprobaciones de compilación. |

## Criterio común de medición

Usar compilaciones equivalentes y semillas fijas. Registrar frío y caliente por separado. Tras calentamiento, recoger al menos 30 repeticiones por variante para p50 y p95, y series largas para p99 de paquetes. Conservar los valores originales junto con el resumen, tamaño del conjunto, configuración y versión. Comparar primero en Windows y repetir en Linux y Android para los flujos compartidos. Una mejora de media que empeore la integridad, el cierre o el p95 de interacción debe detener el despliegue.
