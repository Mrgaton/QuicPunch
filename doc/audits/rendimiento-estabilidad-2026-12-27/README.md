# Auditoría de rendimiento y estabilidad de QuicNet

**27 de diciembre de 2026 · Windows · `master` sobre `bf85ab4` con cambios locales · [1.2.25, compilación 56](../../../Release.props#L3)**

El primer cambio que haría es corregir el descubrimiento LAN. Se perdió una dirección IPv4 válida en esta máquina por un error al consultar IPv6. En paralelo prepararía una prueba de regresión para el bloqueo del chat al sincronizar en ambos sentidos y otra para los borrados interrumpidos. Son problemas que pueden dejar al usuario sin conexión, sin progreso o con datos incoherentes aun cuando las suites habituales terminen en verde.

Los hallazgos y cifras de este informe corresponden a la auditoría inicial. Los experimentos usaron ensamblados de prueba, datos sintéticos y directorios temporales. La [primera implementación de E1–E5 y R1–R2](04-verificacion.md) recoge los cambios posteriores, los resultados y las limitaciones. No se ha publicado una distribución como parte de esta intervención.

| Plan | Contenido | Primera decisión |
| --- | --- | --- |
| [1. Errores de estabilidad y de datos](01-errores.md) | 13 tareas con causas, pruebas y aceptación | Resolver E1–E5 antes de ampliar prestaciones |
| [2. Rendimiento y consumo de recursos](02-rendimiento.md) | 7 líneas de trabajo, consultas alternativas y métricas | Comenzar por índices del historial y carga del chat |
| [3. Funciones nuevas y experimentos](03-funciones.md) | 5 propuestas con entregas parciales, pruebas y reversión | Añadir diagnóstico local y pruebas prolongadas primero |

## Qué está comprobado

| Situación | Resultado observado | Alcance de la evidencia |
| --- | --- | --- |
| Descubrimiento en un equipo con varias interfaces | 4 de 5 IPv4 aptas devueltas por el código real | E1. Inventario local, sin sondeo externo |
| Dos equipos recuperan historial en paralelo | Tras leer 68 bytes por lado, ambos escritores quedaron ocupados sin progreso | E2. Lógica de chat con canales acotados, sin QUIC real |
| Vaciar el chat con una página pendiente | Reaparece un mensaje al liberar la respuesta, tanto en carga inicial forzada como en paginación | E3. Funciones de producción en Node con dependencias simuladas |
| Abortar un borrado en SQLite | El mismo identificador queda en las tablas de mensajes y ocultos | E4. Motor y métodos del proyecto sobre base desechable |
| Reintentar una descarga cuyo rango recibe 416 | Dos peticiones idénticas conservan el mismo parcial | E6. Receptor del actualizador con HTTP simulado |
| Doce lecturas remotas de vídeo pendientes | 12 MiB contabilizados frente a 8 MiB previstos por caché | E8. Medición del contador de reservas, no de la RAM total |
| Cargar los últimos 1.000 mensajes entre 100.000 | Mediana de 100,264 a 1,236 ms al añadir un índice en la copia de prueba | R1. Lectura de la base, sin incluir arranque del resto del programa |
| Fusionar páginas del chat | 1, 21 y 82 ms con 20, 100 y 200 contactos | R2. Tiempo JavaScript acumulado sin navegador |

E5, E7, E9, E12 y E13 se derivan de rutas concretas del código y necesitan reproducirse antes de decidir el arreglo definitivo. E10 y E11 son problemas de verificación. Los riesgos de saturación, batería y esperas nativas del segundo plan tienen experimentos propuestos, sin atribuirles incidencia en producción.

## Orden de implementación

| Entrega | Trabajo | Criterio para avanzar |
| --- | --- | --- |
| 0. Recuperar la referencia de pruebas | E10, E11 y casos mínimos que fallen para E1–E4. Iniciar el arnés corto de F5 | Distinguir regresiones del producto de aserciones antiguas y mensajes del registro |
| 1. Conexión y datos | E1, E3, E4 y E5 en cambios independientes. Preparar E2 con prueba en ambos sentidos | Se conservan las familias de red útiles, el borrado es atómico, la vista no resucita contenido y se respeta la ventana de instalación |
| 2. Sesiones y recuperación | E2, E6–E9. Añadir F1 en los puntos de espera. Revisar E12 y E13 antes de integrar componentes opcionales | Progreso con presión en ambos sentidos, cancelación limpia y cuotas verificadas |
| 3. Rendimiento | R1 tras E4, R2 tras E3, luego R3–R7 según los perfiles | Mejora repetible de la métrica elegida sin degradar integridad, p95 o consumo en reposo |
| 4. Producto | F2 y F3 tras estabilizar persistencia y descargas. F4 como piloto independiente | Flujo completo en escritorio y Android, prueba prolongada F5 y retirada de la opción sin perder datos |

Trabajar en `master` por cambios pequeños y reversibles. Mantener compatibilidad con pares anteriores, contratos JSON AOT, autorización por contacto, separación WAN/Tor, instalación firmada y asociación de archivos de la instalación normal. No activar rutas nuevas ni migraciones destructivas como parte de una optimización.

## Cobertura del repositorio

Se inventariaron los 16 proyectos de [la solución](../../../QuicPunch.slnx), incluidos los archivos nuevos visibles fuera de Git. La búsqueda transversal cubrió más de 800 archivos C#, C, C++, JavaScript y scripts con `rg`, excluyendo dependencias web de terceros y `precached/`. Se siguieron los flujos desde los productores hasta los consumidores y se profundizó en cancelación, límites de memoria, escrituras, bloqueo, reintentos, temporizadores y recuperación. Esta revisión por flujos no equivale a certificar cada línea, plataforma o binario. El árbol tenía 393 entradas locales al iniciar y siguió cambiando durante el análisis.

| Área | Puntos revisados y conclusión | Comprobación o limitación |
| --- | --- | --- |
| QuicPunch y puente nativo | [Descubrimiento](../../../QuicPunch/Discovery/PeerDiscoveryManager.Lan.cs), [recepción](../../../QuicPunch/QuicPunch.Receive.cs#L141), [multiplexor](../../../QuicPunch/Multiplexer/QuicPeerMultiplexer.cs#L911), [Nostr](../../../QuicPunch/Discovery/NostrDiscovery.cs#L193), [Tor](../../../QuicPunch/Tor/TorRuntimeManager.cs#L502) y [control de flujo](../../../QuicPunch.AndroidProbe/native/qp_transport.c#L1055). E1, E2 y R6 | Suites de reconexión, movilidad, multiplexor, privacidad y salida. Sin topología WAN ni Tor real |
| QuicNet.Shared y WebUI | [Chat](../../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs), [SQLite](../../../QuicNet.Shared/WebUi/ChatHistoryStore.cs), [WebSocket](../../../QuicNet.Shared/WebUi/WebUiWebSocketHub.cs), [estado](../../../QuicNet.Shared/WebUi/Modules/StatusPeerProjection.cs), [permisos](../../../QuicPunch/Helpers/PeerStore.cs), disco, dictado, actualizaciones y Watch. E2–E8 y R1–R4 | Suites de API, contratos, archivos, permisos, voz, chat y navegador. Sin biblioteca personal del usuario |
| QuicNet y AndroidApp | [Arranque](../../../QuicNet/Program.cs), [ventana](../../../QuicNet/DesktopWindowManager.cs#L249), [servicio](../../../QuicNet.AndroidApp/AndroidConnectionService.cs#L249), [captura móvil](../../../QuicNet.AndroidApp/AndroidScreenCapture.cs#L70) y [audio](../../../QuicNet.AndroidApp/AndroidScreenAudioCapture.cs#L40). Verificar en F5 parada durante arranque y reutilización del permiso de captura | Host de pruebas Windows y Chromium. Sin APK en teléfono, interacción real con Wayland ni medición de batería |
| Audio, vídeo y código nativo | [Control de llamada](../../../QuicNet.Shared/Protocols/VoiceCallHandler.cs#L252), [colas multimedia](../../../QuicNet.Shared/Protocols/VoiceCallHandler.Media.cs), [FFmpeg](../../../QuicNet.Shared/Video/FfmpegScreenEncoder.cs#L556), [runtime](../../../QuicNet.Shared/Video/NativeVideoRuntime.cs#L878), [Windows](../../../native/media/windows_screen_encoder.cpp#L288) y [Linux](../../../native/media/linux_screencast.c#L59). E9, E10 y R7 | Suites de códecs, pantalla, dispositivos y audio. Sin matriz completa GPU, controladores ni captura prolongada |
| QuicPunch.Vpn y Vpn.Tests | [Protocolo](../../../QuicNet/Vpn/VpnZoneProtocol.cs#L444), [broker](../../../QuicPunch.Vpn/Broker/BrokerVpnAdapter.cs#L131), [anillo Windows](../../../QuicPunch.Vpn/Windows/WintunSession.cs#L74) y [pruebas Linux](../../../QuicPunch.Vpn.Tests/Program.cs). R5 | Política y orquestación locales. Sin adaptador elevado ni TUN de laboratorio |
| Relay y Relay.Protocol | [Circuito](../../../QuicNet.Relay/Circuit.cs#L69), [cliente](../../../QuicNet.Relay.Protocol/RelayClient.cs#L107) y tiempos de cierre. F4 requiere integración | Cuatro suites locales del relé. Sin despliegue público |
| Routing, Routing.Cli, Warp y Warp.AddOn | [Pasarela](../../../QuicNet.Routing/Gateway/LocalGateway.cs#L58), [CLI](../../../QuicNet.Routing.Cli/Program.cs#L125), [UDP](../../../QuicNet.Warp/WarpClient.Udp.cs#L26) y [ciclo de vida del añadido](../../../QuicNet.Warp.AddOn/UdpRelay.cs#L62). E12 y E13 | `app-routing,warp,warp-addon`. Sin cuenta externa ni aislamiento Linux real |
| MsQuicProbe, NativeBuilder y ReleaseTools | [Sonda](../../../QuicNet.MsQuicProbe/Program.cs#L13), [lector de procesos](../../../QuicPunch.NativeBuilder/Program.cs#L494), [plazos de transferencia](../../../QuicNet.ReleaseTools/Program.cs#L6) y [reanudación](../../../scripts/ReleaseFinish.psm1). R7 | Solo prueba local de reanudación. Sin firmar, instalar ni publicar |
| QuicPunchTests y scripts | [Registro de suites](../../../QuicPunchTests/Program.cs), [clasificador](../../../QuicPunchTests/TestOutput.cs#L71), [ejecutor C#](../../../scripts/test.ps1) y [ejecutor web](../../../scripts/test-web.mjs). E10 y E11 | Detalle a continuación |

### Cambios desde la auditoría anterior

Al contrastar [el informe del 25 de diciembre](../auditoria-general-2026-12-25.md) con este árbol ya encontré defensas que aquel informe proponía. No conviene programarlas otra vez.

- [El receptor UDP](../../../QuicPunch/QuicPunch.Receive.cs#L141) aplica esperas y recuperación. [La migración activa](../../../QuicPunch/PeerTransportOptions.cs#L8) está habilitada por defecto. Esto no demuestra que todos los cambios de red funcionen.
- [ChatSession](../../../QuicNet.Shared/Protocols/ChatHandler.Session.cs#L65) separa cancelar una espera de interrumpir una trama. Hay [flujos de archivo y compresión negociados](../../../QuicNet.Shared/Protocols/ChatHandler.FileStreams.cs#L7), [historial incremental](../../../QuicNet.Shared/Protocols/ChatHandler.History.cs#L53) y [WAL y borrado seguro](../../../QuicNet.Shared/WebUi/ChatHistoryStore.Maintenance.cs#L11). E2 afecta a la coordinación entre lectura y escritura.
- [QuicWatch](../../../QuicNet.Shared/Watch/Services/MediaLibrary.cs#L63) ya anticipa bloques. [El registro](../../../QuicPunch/Helpers/RotatingFileLogger.cs#L25) tiene retención y límite total. [Wintun](../../../QuicPunch.Vpn/Windows/WintunSession.cs#L74) contempla desbordamiento.
- [Android](../../../QuicNet.AndroidApp/AndroidConnectionService.cs#L233) desplaza el arranque pesado fuera del hilo principal y [la actualización](../../../QuicNet.Shared/Updates/AutoUpdateService.cs#L414) ya admite reanudación y un plazo por inactividad. E5 y E6 identifican condiciones distintas.

## Pruebas ejecutadas

```powershell
pwsh -NoProfile -File ./scripts/test.ps1 -Tests all
node scripts/test-web.mjs --web --browser
pwsh -NoProfile -File ./scripts/test-release-finish.ps1
node scripts/check-development-guide.mjs QuicPunchTests/bin/Test/net11.0/QuicPunchTests.dll
```

- **C#** con SDK 11.0.101 y configuración Test. Compilación del proyecto de pruebas con 0 errores y 0 avisos. Pasaron 87 suites distintas. Hay 88 líneas `OK` porque [warp-addon](../../../QuicPunchTests/Tests/WarpTests.AddOn.cs#L71) repite en otro proceso con el grupo de hilos de Windows. Las seis etiquetas `skipped=1` proceden de texto libre, ver E11. No equivalen a validar las capacidades de laboratorio.
- **Fuera de `all`** quedaron las pruebas de enlace entre equipos, NAT de laboratorio, red restringida, relé en red, escucha WAN, Wintun elevado, Tor y cascada, descarga real del modelo de voz y WARP en vivo. El script también excluye `vpn-wintun`, que no figura con ese nombre en la lista compilada.
- **JavaScript y Chromium** con Node 24.14.1. Primera ejecución de 90 suites con 88 correctas. Durante la revisión cambiaron `app.js`, `experience.js` y pruebas de navegador, incluida la incorporación de `ConnectionLossBrowserTests`. La segunda ejecución dio **89/91**. Pasaron 21/21 de JavaScript y 68/70 de Chromium. En ambas persistieron los dos fallos de E10 tras la repetición individual.
- **Sensibles a la carga en la segunda ejecución.** [AppBehavior](../../../QuicPunchTests/Tests/AppBehaviorBrowserTests.mjs#L69) falló al desmarcar la vista previa durante un fallo de guardado simulado. [ChatUsability](../../../QuicPunchTests/Tests/ChatUsabilityBrowserTests.mjs#L235) agotó 30 s esperando la coordenada del control flotante tras arrastrarlo. Ambas pasaron a solas. Revisar la sincronización con la restauración del control y el fin del gesto antes de aumentar plazos.
- **Publicación simulada y documentación.** Pasaron la prueba de selección de la última preparación de beta y la comprobación de la guía de desarrollo con los nombres de suites del ensamblado. El verificador general excluye los informes históricos, por lo que se revisaron aparte las referencias locales de esta carpeta.

## Experimentos

Las recetas son para datos desechables. No requieren las bases ni los perfiles reales. Los pequeños programas de comprobación se retiraron tras ejecutarlos. Para integrarlos, convertir las recetas en casos de las suites indicadas en los planes.

1. **E1.** Invocar `PeerDiscoveryManager.GetLanInterfaces(false)` en el ensamblado Test. Recorrer por separado adaptadores activos con los mismos filtros de tipo, nombre, estado DAD, índice y `Utilities.IsValidPeerAddress`. Comparar por dirección sin imprimir identificadores. En la ausente, consultar IPv6 por separado. La carga directa dentro de PowerShell falló al inicializar el módulo. La comprobación válida se ejecutó con `dotnet exec`, las dependencias y el runtime del proyecto de pruebas.
2. **E2.** Usar dos `ChatHandler`, `QuicConnection.CreateDummy` y el adaptador `Duplex` de `ChatDeliveryTests`. Cruzar dos `Pipe` con pausa a 4 MiB y reanudación a 2 MiB. Ofrecer en ambos lados lotes disjuntos de 5 y después 120 mensajes. Cada contenido es Base64 de 45.000 bytes pseudoaleatorios, semilla 23, con compresión negociada. A 1 y 3 s, el caso pequeño había leído y escrito unos 232 kB por extremo con ambos bloqueos libres. En el grande cada lado había leído 68 bytes e intentado escribir 4.225.500 y 4.225.573 bytes respectivamente. Los dos bloqueos seguían ocupados, sin cambio entre muestras. Cancelar liberó ambos. El umbral es del simulador, no una predicción de cuántos mensajes bloquean una red concreta.
3. **E3 y R2.** Ejecutar en Node las funciones de `chat.js` extraídas sin editar, con DOM y repintado simulados. Retener `QP.api`, llamar a `onRealtimeChatCleared` y resolver la página con un mensaje anterior. Repetir con `loadConversation(peer,true)` y `loadOlderMessages`. Para medir `mergeHistory` usar páginas de 50 filas por contacto, ID de 0 a 49 y marcas temporales intercaladas `i + j × contactos`. Reiniciar la colección cada vez y tomar la mediana de cinco vueltas tras una de calentamiento.
4. **E4 y R1.** Crear un `ChatHistoryStore` real en un archivo temporal y dos mensajes en conversaciones distintas. Añadir un disparador `BEFORE DELETE ON messages` que ejecute `RAISE(ABORT,'test')`. Llamar a `DeletePeer` y `DeleteExpired`. El recuento de la unión por `peer_id,message_id` entre tablas pasó de 0 a 1 y a 2. Quitar el disparador y vaciar solo la base sintética. Para tiempos, insertar 100.000 filas en una conversación, ID decimal de ocho dígitos, 200 caracteres por mensaje, tiempo entero `i/2`, sin caducidad y una acción cada cinco filas. Mediana de nueve ejecuciones tras calentamiento. La sonda auxiliar C# emitió dos avisos de resolución de referencias de .NET 10 a 11 al compilar directamente con Roslyn. La compilación normal no los emitió.
5. **R1, control independiente.** Repetir las sentencias de mensajes y acciones en SQLite 3.50.4 en memoria, esquema reducido sin disparadores de adjuntos, mismo conjunto, `now=60000`, cursor `(5000, '00010000')` y 101 filas. Contrastar `EXPLAIN QUERY PLAN` y la igualdad de las filas de la página profunda. [Variantes SQL y resultados](02-rendimiento.md). Los tiempos de cada motor se comparan solo dentro de su propio ensayo.
6. **E6.** Simular un objeto de 20 bytes con un parcial de 10 y un manejador HTTP local que devuelve 416 si hay rango y 200 si falta. Llamar dos veces a `ReceiveAsync` con el mismo archivo y registrar rango, estado y tamaño. Se probó exclusivamente la recepción, sin instalar ni consultar el CDN.
7. **E8.** Reutilizar `ControlledStream` de [WatchReliabilityTests](../../../QuicPunchTests/Tests/WatchReliabilityTests.cs#L308), un manifiesto de 64 MiB y bloques de 1 MiB. Lanzar 12 lecturas en offsets 0, 2, …, 22 MiB sin completar escrituras. Con las doce tareas pendientes, `RetainedBytes` indicó 12.582.912 bytes. Cancelar y esperar cierre. Esta cuenta incluye trabajo pendiente y excluye las copias de salida de cada lector.

## Límites

No se hicieron pruebas de carga sostenida, mediciones energéticas, instalación Native AOT, validación de una versión publicada, revisión de binarios de terceros ni ensayos de campo en múltiples redes. Las pruebas de navegador usan el entorno de previsualización. El plan F5 cubre la diferencia entre este diagnóstico reproducible y una evaluación de uso prolongado en dispositivos reales.
