# 3. Funciones nuevas y experimentos de producto

[Auditoría](README.md) · [Errores](01-errores.md) · [Rendimiento](02-rendimiento.md)

Orden recomendado según utilidad para el uso diario, dependencia técnica y coste de mantenimiento. Las decisiones de interfaz y los umbrales son propuestas. Cada función debe poder desactivarse por separado.

## F1 · Primero · Diagnóstico local de interrupciones

**Lo que vería el usuario.** En el [informe de conexión actual](../../../QuicNet.Shared/wwwroot/connection-diagnosis.js#L109), una línea temporal de los últimos minutos que distinga «no se encontró una interfaz», «el transporte responde, el chat está esperando» y «la vista local no consume datos». Incluir la hora del último progreso y una acción concreta cuando exista. Si no hay evidencia suficiente, mostrar causa desconocida.

**Primera entrega.** Extender [ConnectionTraceLog](../../../QuicPunch/Diagnostics/ConnectionTraceLog.cs) y [ConnectionDiagnostician](../../../QuicNet.Shared/Diagnostics/ConnectionDiagnostician.cs) con contadores por familia de red, espera del escritor, antigüedad de colas, descartes de vídeo, fallos de lectura y reconexiones. Tomar muestras solo de actividad existente. Mantener un búfer circular en memoria, por ejemplo 120 muestras cada cinco segundos y un máximo global de 1 MiB. Conservar causas por etapa sin guardar mensajes, audio, imágenes, direcciones, rutas, tokens o claves.

**Segunda entrega.** Añadir campos opcionales al contrato de diagnóstico y a la generación JSON AOT. Reutilizar [la vista de telemetría](../../../QuicNet.Shared/wwwroot/network-telemetry.js). Permitir revisar y copiar un resumen agregado solo a petición del usuario. Mantener separados los datos de Tor. No añadir sondeos externos ni transmitir el informe automáticamente.

**Validación.** Reproducir E1, E2 y una ventana lenta. Cada caso debe tener una señal distinta. Comprobar el límite de memoria y ausencia de tráfico adicional y contenido privado. Probar `connection-diagnosis,webui-status,aot-json,egress,core-logs` y Chromium `NetworkProblems`. Si la captura afecta a latencia o consumo, desactivar los contadores de alta frecuencia.

## F2 · Después de E3, E4 y R1 · Buscar en toda una conversación

Actualmente [la búsqueda](../../../QuicNet.Shared/wwwroot/chat.js#L1812) filtra solo lo cargado y lo indica al usuario. Añadir «Buscar en todo el historial» con resultados paginados, fecha, fragmento y salto al mensaje. Restringir cada consulta a la conversación seleccionada y cancelar la anterior al cambiar texto o contacto.

1. Definir semántica con las búsquedas actuales, incluidas tildes, mayúsculas, emojis, respuestas y mensajes temporales. Excluir JSON técnico, rutas y mensajes ocultos o caducados. Permitir abrir el contexto con un cursor centrado en el resultado.
2. Comparar un recorrido paginado y cancelable con un prototipo SQLite FTS5. Verificar primero si el proveedor distribuido lo incluye en Windows, Linux y Android. Probar también el coste de migración, inserción, borrado y espacio extra. Una búsqueda por términos puede dar resultados diferentes de una búsqueda por subcadena.
3. Elegir el índice solo si compensa en historiales grandes y mantiene las garantías de borrado, incluidas copias y estructuras auxiliares. Hasta entonces, mantener el recorrido local como alternativa. Usar mantenimiento transaccional y reconstrucción interrumpible. Desactivar y eliminar únicamente el índice derivado si se revierte.
4. Verificar con 100.000 mensajes, cancelación, cambio de contacto, borrado simultáneo, reinicio y versión sin extensión. Proponer p95 inferior a 250 ms para la primera página en el equipo de referencia. Suites `chat-delivery,webui-security,aot-json` y Chromium `ChatIsolation,ChatSocial`. Exigir cero apariciones cruzadas entre conversaciones.

## F3 · Después de E5 y E6 · Centro de transferencias y recuperación

**Necesidad.** Archivos de chat, modelo de voz y actualizaciones tienen estados y mecanismos de recuperación propios. Al volver tras un corte conviene ver qué queda pendiente, qué está verificándose y qué acción es segura.

- Empezar con una vista de solo lectura que agregue [transferencias del chat](../../../QuicNet.Shared/WebUi/Modules/ChatApiModule.Files.cs), [modelo de voz](../../../QuicNet.Shared/Speech/SpeechModelStore.cs) y [actualizaciones](../../../QuicNet.Shared/Updates/AutoUpdateService.cs). Mostrar bytes útiles, total conocido o desconocido, último progreso, causa de pausa y próximo intento. Separar descarga, verificación e instalación.
- Ofrecer acciones únicamente si el propietario las admite. Mantener confirmación para descartar un parcial, reglas de instalación, permisos por contacto y restricciones de salida. Usar identificadores opacos. No registrar rutas ni duplicar archivos, hashes o credenciales.
- Probar una política opcional que aplace las descargas pesadas durante una llamada o en una red que el usuario marque como limitada. Preferir pausar y reanudar en puntos admitidos por cada servicio. No retrasar el aviso de una versión nueva.
- Verificar corte al 50 %, reinicio, falta de espacio, llamada durante descarga y cancelación de un solo elemento. Las demás operaciones deben continuar. Suites `resumable-files,speech-model,updates,voice-mobility,egress` y Chromium `ChatFileControls,Speech,Updates`. Desactivar la vista debe devolver el control a los módulos actuales.

## F4 · Piloto posterior · Recuperar una sesión por relé cuando falla la ruta directa

El [servidor y cliente de relé](../../architecture/public-relay.md) ya existen como componentes independientes. El coste principal es la integración y su operación. Priorizar primero el descubrimiento LAN y los bloqueos del chat para no ocultar fallos locales detrás de una ruta alternativa.

1. Laboratorio con dos nodos y un relé controlado. Empezar en modo explícito, sin activación general. Mostrar ruta elegida, coste estimado de datos y motivo del cambio. Mantener las garantías de identidad de extremo a extremo, consentimiento por protocolo, revocación y separación de redes. Respetar solo Tor sin excepciones automáticas.
2. Integrar una única sesión de chat con [recuperación del transporte](../../../QuicPunch/QuicPunch.Connections.cs) y [RelayClient](../../../QuicNet.Relay.Protocol/RelayClient.cs). Acotar el presupuesto de conexión, cancelar la ruta perdedora, deduplicar sesión y registrar razones de rechazo, saturación y cierre. Verificar primero que no se entregan mensajes dos veces.
3. Medir tasa de éxito, p95 hasta el primer mensaje, tiempo para volver a la ruta directa, bytes y coste por sesión. Incluir relé lleno, reinicio, desconexión a mitad de envío y cambio de permisos. Antes de probar voz, medir jitter y cortes bajo pérdida. Dejar vídeo y VPN fuera de la primera entrega.
4. Exigir `relay-protocol,relay-circuits,relay-limits,relay-hosting,session-recovery,peer-acl,egress` y los laboratorios de relé. Cancelar el piloto si exige ampliar permisos, deteriora rutas directas o no mejora el éxito en redes difíciles. Reversión mediante opción desactivada, sin migración persistente obligatoria.

## F5 · Infraestructura compartida · Prueba prolongada de una jornada de uso

Añadir al arnés una suite explícita corta y otra de ocho horas para laboratorio, fuera de `all`. Alternar períodos de reposo, escritura y borrado en chat, reconexión con historial pendiente, archivo grande, llamada, compartir pantalla, saltos en QuicWatch y cierre de la ventana local. Incluir un cambio de red durante una transferencia. Usar datos generados y perfiles desechables independientes de la instalación normal.

| Plataforma | Escenario adicional | Señal que obliga a investigar |
| --- | --- | --- |
| Windows | Bloqueo de sesión, audio del sistema, Wintun y reapertura de la ventana | Hilos o identificadores que aumentan cada ciclo, pérdida de audio o rutas residuales |
| Linux | Wayland y X11, cambio de pantalla, TUN y cierre del portal | Captura o proceso auxiliar que no termina, bloqueo de la interfaz |
| Android físico | Permisos, rotación, pantalla bloqueada, Wi-Fi a datos y vuelta, servicio detenido durante el arranque | Servicio que no se recupera, captura que no cesa, consumo en reposo creciente |

Registrar memoria administrada y del proceso, identificadores, hilos, colas, latencias p50/p95 y tiempo desde solicitar cierre hasta liberar recursos. Comparar tramos equivalentes una vez calentadas las cachés. No forzar GC para ocultar pendientes. Conservar únicamente estadísticas regenerables. Una sesión huérfana, pérdida de datos o cierre que no termina debe fallar la suite. Fijar presupuestos de CPU, batería y memoria tras medir cada dispositivo. Si se añade un ejecutor, documentarlo en [scripts](../../../scripts/README.md).

## Decisiones tecnológicas que dependen de mediciones

| Decisión | Primer experimento | Condición para seguir |
| --- | --- | --- |
| SQLite actual o índice de texto completo | R1 y F2 sobre el mismo historial | Mejora sustancial en búsqueda con borrado verificable y coste de escritura aceptable |
| Colecciones completas o listas virtualizadas | R2 en WebView y Chromium | Persisten tareas largas tras limitar carga y fusionar por contacto |
| Escritor por cliente o envíos actuales | R3 con ventanas de velocidades distintas | Menor cola y p95 sin pérdida de eventos críticos |
| Cambiar transporte de medios | Medir primero [los flujos de vídeo ya separados](../../../QuicNet.Shared/Protocols/VoiceCallHandler.Media.cs) en F5 | Solo abrir un diseño de protocolo si el cuello persiste y se demuestra una ventaja sobre la ruta actual |
| Integrar WARP o encaminamiento por aplicación | Completar E12 y E13 y medir recuperación y cierre de forma aislada | Caso de uso explícito, pruebas de aislamiento y compatibilidad por plataforma antes de incluirlo en QuicNet |
