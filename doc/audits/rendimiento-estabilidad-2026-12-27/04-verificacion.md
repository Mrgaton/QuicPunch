# Primera implementación y verificación

[Auditoría inicial](README.md) · [Errores](01-errores.md) · [Rendimiento](02-rendimiento.md)

27 de diciembre de 2026. Árbol local de Windows, compilación Test y Chromium. Se usaron datos sintéticos. Los tiempos dependen del equipo y de la carga de fondo.

## Estabilidad

| Tarea | Cambio | Evidencia |
| --- | --- | --- |
| E1 | Lectura independiente de índices IPv4 e IPv6 | En el equipo de prueba se enumeraron 5 de 5 IPv4 aptas, frente a 4 de 5. Se simularon también los fallos por familia. |
| E2 | El lector puede seguir recibiendo durante el envío inicial y el historial. Cada sesión conserva una sincronización activa, la última petición pendiente y hasta 1.024 acuses. Un envío sin progreso durante 30 s termina su sesión. | [Pruebas de entrega](../../../QuicPunchTests/Tests/ChatDeliveryTests.cs) con ventanas de 64 KiB y 4 MiB, intercambio simultáneo, acuse, orden, señal de fin y sustitución de sesión bloqueada. |
| E3 | Se invalidan páginas, cursores y resúmenes al vaciar. Una actualización forzada durante una carga deja una recarga pendiente. | [Chromium](../../../QuicPunchTests/Tests/ChatHistoryBrowserTests.mjs) con respuestas retenidas, vaciado por HTTP y evento simulado de otra ventana, doble vaciado, cambio de contacto, error y mensaje posterior. |
| E4 | Las marcas, acciones, adjuntos y mensajes se actualizan en una transacción. La cola cambia después de confirmar. Un fallo de mantenimiento del WAL queda pendiente. | [Pruebas SQLite](../../../QuicPunchTests/Tests/ChatDeliveryTests.Storage.cs) con abortos en cuatro puntos del vaciado y de la caducidad, reapertura, reintento y reanudación entre lotes. |
| E5 | El plazo monotónico de tres minutos se aplica hasta la entrega al instalador. Al vencer se conserva el paquete verificado y rige la inactividad habitual. | [Pruebas de actualización](../../../QuicPunchTests/Tests/AutoUpdateTests.cs) con descarga de cuatro minutos, vencimiento al final de la cuenta atrás y durante la entrega, aplazamiento e inactividad. |

### Historial con conflictos anteriores a E4

Durante la migración se comprueba si alguna pareja de contacto y mensaje está a la vez en las tablas de mensajes visibles y ocultos. Si existe, se registra un aviso sin identificadores. No se modifica la intersección automáticamente.

Para una reparación futura, detener las escrituras y crear una copia privada y coherente mediante la API de copia de SQLite, fuera del repositorio y las cachés. Conservar también los adjuntos y la base de transferencias. Validar la copia con `PRAGMA integrity_check` y contrastar recuentos antes de trabajar en un duplicado. Revisar cada conflicto con el propietario, sin asumir si el borrado era intencionado. En el duplicado, quitar solo la marca si se conserva el mensaje o usar el borrado transaccional si se confirma su retirada. Verificar de nuevo integridad, intersecciones, referencias compartidas y reapertura antes de sustituir la base con la aplicación cerrada. Conservar los originales para poder restaurar el conjunto completo sin mezclar archivos WAL de distintas versiones.

## R1 · SQLite

Base temporal de 100.000 mensajes y 20.000 acciones, SQLite 3.55.0. Medianas de nueve consultas tras calentamiento. Se materializaron y comprobaron las 101 filas de la página profunda con el mismo cursor en ambas consultas.

| Medida | Referencia | Resultado |
| --- | ---: | ---: |
| Últimos 1.000 mensajes con el orden estable, sin y con índices nuevos | 101,810 ms | 1,263 ms |
| Página profunda, SQL e índices originales frente a la variante con tupla | 26,112 ms | 0,217 ms |
| Limpieza sin caducados, referencia de la auditoría inicial | 26,569 ms | 0,087 ms |
| P95 de 500 inserciones individuales por variante | 6,136 ms | 6,433 ms |
| Espacio de páginas activas, excluidas las libres | 31.051.776 B | 33.976.320 B |

La reapertura con migración tardó 416 ms. El plan de limpieza busca primero por el índice de caducidad y después por la clave de las acciones. Con 10.000 caducados, los 20 lotes de hasta 512 mensajes tardaron 772 ms en total. El lote mediano duró 39 ms y el máximo 46 ms. Se liberan los bloqueos entre lotes. Quedaron 10.000 marcas y 10.000 acciones vigentes. El procesamiento por lotes reduce el tiempo de bloqueo continuo a costa de más trabajo total.

## R2 · Carga de conversaciones

La conversación elegida solicita primero una página de hasta 50 mensajes. Las demás usan `/api/chat/previews` con hasta 50 contactos por petición y cuatro peticiones simultáneas. El recuento de pendientes se limita a 100 para representar «99+». Si el servidor devuelve 404 o 405 se pide un mensaje por contacto. Las vistas previas se mantienen separadas del historial paginado.

Ensayo de interfaz en Chromium a 1366 × 900. Se reconstruyeron veinte veces la lista y la conversación sobre una página ya abierta, con respuestas en memoria, 50 mensajes de texto por página y una sola vista previa por contacto. El tiempo mide hasta el primer fotograma con el editor habilitado. Los bytes corresponden al JSON sintético de historial y resúmenes, sin cabeceras, estado general, compresión ni latencia de transporte.

| Contactos | Solicitudes | Bytes | P95 | Tareas de más de 50 ms en 20 repeticiones |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 1 | 14.772 | 26 ms | 0 |
| 20 | 2 | 20.713 | 30 ms | 0 |
| 200 | 5 | 76.789 | 86 ms | 19 |

Con 200 contactos, el uso de memoria de JavaScript tras forzar la recolección pasó de 3,9 a 4,3 MiB después de 30 cambios de conversación. Quedaron 31 conversaciones y 1.550 mensajes en memoria. Sigue habiendo pausas al reconstruir la lista grande. Antes de virtualizar conviene separar el coste de las filas de contactos del de los mensajes y verificar foco, búsqueda, lectura y accesibilidad.

## Pruebas y límites

- La ejecución general de C# pasó las 87 suites distintas. La de reconexión automática necesitó el reintento individual. Tras los últimos ajustes se repitieron las suites afectadas, incluidas entrega, recuperación, multiplexación, archivos, actualizaciones, privacidad Tor, estado, seguridad web y JSON AOT.
- La ejecución general web pasó 90 de 92 suites, incluidas todas las de chat. Persisten los dos fallos iniciales de [latencia recomendada](../../../QuicPunchTests/Tests/EncoderHintsBrowserTests.mjs#L36) y [pie de página móvil](../../../QuicPunchTests/Tests/PhoneLayoutBrowserTests.mjs#L144). La prueba de ajustes de FFmpeg pasó al ejecutarse sola.
- No se hizo una publicación, una instalación real ni las pruebas explícitas de laboratorio, privilegios o servicios externos. La sincronización bidireccional con ventanas acotadas usa canales en memoria. Falta repetir ese escenario específico en dos dispositivos con versiones distintas, QUIC nativo y Tor real.
