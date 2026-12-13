# QuicNet · Auditoría técnica y plan de preparación para producción

**12 de diciembre de 2026 · Revisión estática · UdpPunchHoleTest**

Base Git `6218554` y estado local observado durante la revisión. Informe para ingeniería, producto, pruebas y operaciones.

[Decisión](#decision) · [Alcance](#alcance) · [Controles](#controles) · [Red](#red) · [Disco](#disco) · [Chat](#chat) · [Medios](#medios) · [Operación](#operacion) · **[Plan para el agente](#plan)** · [Validación](#validacion)

<a id="decision"></a>

## 1. Decisión ejecutiva

**Condicionaría el paso a producción a demostrar que las operaciones terminan correctamente cuando falla una parte del sistema.** Hay tres candidatos prioritarios para reproducir en laboratorio. El envío del túnel LAN puede detenerse sin que termine la sesión, el mantenimiento de descargas puede finalizar tras un fallo de disco y la limpieza de adjuntos depende de los mensajes que aún quedan en memoria. Además, el puente de disco puede declarar una unidad desconectada sin confirmar el resultado del sistema operativo. Estas conclusiones provienen de rutas del código. No se observaron incidentes en dispositivos de usuarios.

El cambio de suma de comprobación ya está en la copia revisada. En el camino moderno de escritorio, una petición ordinaria de 4 KiB calcula XXH128 sobre esos 4 KiB y recibe la suma al cerrar. **El coste desproporcionado persiste en otras capas.** Android crea una copia completa al abrir un documento. WebDAV vuelve a enumerar directorios para cada página. El chat deserializa todos los manifiestos de un contacto para localizar un archivo. En estos tres casos cambiar el algoritmo de hash dejaría intacto el trabajo dominante.

| Orden | Decisión propuesta | Evidencia para darla por terminada |
|---|---|---|
| 1 | Proteger continuidad, limpieza y veracidad del estado. N1, C1, C2 y D5 | Fallos inducidos con recuperación observable, retención comprobada después de reiniciar y desmontaje contrastado con el sistema |
| 2 | Evitar trabajo que crece con datos ajenos a la operación. D1–D3, C3, C4 y N3 | Contadores de bytes, entradas, filas y esperas. Pruebas con varios contactos y archivos grandes |
| 3 | Mantener separación entre contactos, autorizaciones y funciones por plataforma. C5, D6, D7 y X1 | Matriz de permisos, cancelación, versiones mixtas, equipos sin sesión gráfica y Android real |
| 4 | Optimizar transporte, multimedia y persistencia según mediciones. D4, N2, N4, M1–M3 y X2 | Comparación de latencia, memoria, consumo y equidad con igual carga y controles de integridad |
| 5 | Consolidar pruebas y responsabilidades. C6, X3 y X4 | Interfaz precisa, contratos reproducibles y evidencias asociadas al candidato exacto |

El orden indica qué investigar y corregir primero. El requisito de evidencia X4 debe prepararse desde el inicio. En total hay **24 fichas y 19 tareas**, incluidas la preparación y la validación final.

**Límite de producto.** Publicaría el disco como intercambio de archivos y montaje con capacidades específicas de cada plataforma. No prometería ejecución fiable de una máquina virtual activa sobre una carpeta remota. La escritura actual exige enviar un archivo secuencial completo, verificarlo y publicarlo. Una lectura por desplazamiento no implica escritura aleatoria, barreras de persistencia ni recuperación de un disco de bloques. Evaluar ese producto por separado evita arriesgar datos por una expectativa equivocada.

<a id="alcance"></a>

## 2. Alcance, método y límites

Se siguieron rutas desde la acción de la interfaz hasta almacenamiento o transporte y de vuelta, incluidos los caminos de error, la cancelación, el cierre y las pruebas relacionadas. Se consultó el [mapa del proyecto](../architecture/development-map.md), el [registro de suites](../../QuicPunchTests/Program.cs), documentación del protocolo, scripts y flujos de integración. Las referencias con números corresponden a la copia local. Los nombres de métodos permiten localizarlas si cambia la numeración.

| Superficie | Cobertura y puntos de entrada |
|---|---|
| Nodo y comunicaciones | [QuicPunch](../../QuicPunch/QuicPunch.cs), descubrimiento LAN/WAN y Nostr, selección de reconexión, multiplexación de sesiones, consentimiento, Tor, cola de correo y almacén de contactos |
| Red virtual | [Túnel LAN](../../QuicNet/Protocols/VirtualLanHandler.cs), [zonas VPN](../../QuicNet/Vpn/VpnZoneProtocol.cs), ruta de datagramas y alternativa por flujo, ciclo de vida de Wintun |
| Archivos | [Servicio](../../QuicNet.Shared/VirtualDisk/VirtualDiskService.cs), [lector](../../QuicNet.Shared/VirtualDisk/DiskRead.cs), [puente DAV](../../QuicNet.Shared/WebUi/Modules/VirtualDiskWebDav.cs), [proveedor Android](../../QuicPunch.AndroidProbe/AndroidDiskDocuments.cs), montajes, permisos y experiencia con varios contactos |
| Conversación y medios | [API de chat](../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs), SQLite, reintentos, descargas, Watch, voz, pantalla, dispositivos virtuales y fronteras de código nativo |
| Operación | [WebUI](../../QuicNet.Shared/WebUi/WebUiServer.cs), estado y eventos, diagnóstico, [servicio Android](../../QuicPunch.AndroidProbe/AndroidConnectionService.cs), host sin interfaz, catálogo IP, actualizaciones, AOT y promoción de versiones |

**Cobertura cuantitativa del inventario.** Se contaron 377 archivos y 93 315 líneas físicas de C#, JavaScript y C++ en QuicNet, QuicNet.Shared, QuicPunch, QuicPunch.Vpn, QuicPunch.AndroidProbe, QuicNet.Geolocation, QuicNet.ReleaseTools, QuicPunch.NativeBuilder y native/media, excluyendo vendor y third_party. Es el tamaño del conjunto localizable con `rg --files` en esas raíces, no una medida de cobertura de pruebas o de revisión línea a línea. También se consultaron archivos seleccionados fuera de ese inventario. Había 37 archivos modificados y cinco entradas sin seguimiento antes de crear este informe, entre ellas parte del disco, los montajes y el instalador Windows. El commit por sí solo no reproduce toda la revisión.

**Límites.** Inspección y recuentos en modo de lectura. Sin compilar, ejecutar suites, montar carpetas, abrir bases de datos del usuario, instalar controladores, usar credenciales, generar tráfico entre nodos ni publicar. Se revisó seguridad defensiva en los límites de confianza y la conservación de garantías. Quedan fuera una certificación criptográfica, pruebas ofensivas, el análisis interno de binarios y dependencias, la verificación física de batería, GPU, proveedores Android y controladores, y una evaluación visual con usuarios. Las pruebas citadas se leyeron o localizaron. No se les atribuye resultado.

**Cómo interpretar cada ficha.** «Confirmado» indica una decisión u operación visible en código. «Riesgo» identifica un resultado posible bajo condiciones concretas. «Hipótesis» exige comparar antes de invertir. Gravedad describe el impacto potencial, confianza la solidez de la evidencia. P0 bloquea la función afectada hasta validar o aislar el riesgo, P1 corresponde al siguiente ciclo y P2 queda condicionado a datos o evolución. Los esfuerzos en días-persona son estimaciones de ingeniería y pruebas dirigidas, no plazos ni resultados empíricos.

<a id="controles"></a>

## 3. Qué conservar y cómo validar la seguridad defensiva

| Control observado | Garantía que debe conservar una optimización | Prueba propuesta |
|---|---|---|
| `QuicPunch/Security/PeerAccessController.cs:54–79`, `QuicPunch/Multiplexer/QuicPeerMultiplexer.cs:297–316,690–762`, `QuicPunch/SessionRecovery.cs:82–129` | Revocación, control de acceso por protocolo y finalización del propietario anterior antes de reanudar | Decisión pendiente, pérdida de red, revocación y reconexión. Asegurar un único propietario y que una limpieza tardía no cierre su reemplazo. Existe precedente en `QuicPunchTests/Tests/SessionRecoveryTests.cs:241–261` |
| `QuicNet.Shared/WebUi/WebUiServer.cs:34,401–506` y `WebUi/Modules/VirtualDiskApiModule.Mounts.cs:20–21,206–233` | Mantener las comprobaciones de origen y CSRF aplicables, y vincular automontajes al certificado de confianza. Distinguir desconexión de revocación | Matriz de peticiones locales autorizadas y rechazadas, conexión ausente y cambio de identidad. Sin exponer URL de montaje, credenciales ni rutas en telemetría |
| `VirtualDisk/VirtualDiskService.cs:308–322,408–420,469,511–514` | Revalidar permisos y destino, conservar comprobación de conflictos, límites de cuatro transferencias por actor y 32 totales y restricciones de rutas | Revocar a mitad de operación, modificar destino, cancelar y abrir otra transferencia. Verificar límites y que el original siga intacto al fallar |
| `QuicNet.Shared/Diagnostics/CoreErrorReporter.cs:247–273,351–376` | Autorización ligada a revisión y destino, descripción acotada del error de backend, ocultación del token y cancelación al retirar consentimiento | Probar con datos sintéticos, revisar por separado diagnósticos web y comentarios manuales. Validar que la cola anterior no se envíe después de revocar |
| `QuicNet.Shared/Updates/UpdateManifest.cs:65,118–126` y `Updates/AutoUpdateService.cs:350–397` | Firma, tamaño, SHA-256 incremental de descarga, validación del contenido descomprimido y comprobación previa a la instalación | Paquete truncado, canal equivocado, interrupción, archivo cambiado entre descarga e instalación y recuperación con el candidato anterior verificado |

Las rutas abreviadas `WebUi/`, `VirtualDisk/`, `Protocols/`, `Watch/`, `Video/`, `Updates/` y `wwwroot/` parten de `QuicNet.Shared/`, salvo raíz explícita. Los hashes de transferencia, las versiones de escritura y las firmas de publicación tienen cometidos diferentes. La migración de lecturas a XXH128 no justifica sustituir las verificaciones de identidad o de actualización.

<a id="red"></a>

## 4. Red, sesiones y persistencia

### N1 · El emisor LAN puede terminar con la sesión aún activa

**P0 · Alta · Confianza alta en la secuencia, pendiente de reproducción · 2–4 días.** En `QuicNet/Protocols/VirtualLanHandler.cs:831–912,957–969,1002–1054` la cola se modifica bajo candado, pero se libera el semáforo después. El consumidor rápido extrae un paquete aunque `Wait(0)` no haya consumido señal. Si el productor publica la señal entre esa extracción y la espera siguiente, el lector lento puede recibirla con la cola vacía y devolver `null`. El emisor interpreta ese valor como fin. Además, una excepción de escritura termina en un bloque vacío. El lector de la sesión permanece en su propio bucle en las líneas 425–456. El riesgo afecta al tráfico que pasa por la cola de flujo, con posible recepción activa y salida detenida.

**Recomendación.** Publicar señal y elemento de forma coordinada, reservar el final para cierre explícito y comunicar el fallo del escritor al propietario de la sesión. Empezar por corregir la sincronización de la cola existente. Reemplazarla por un canal acotado solo si conserva la devolución exacta de cada paquete compartido y el rendimiento. Evitar esperar al propio escritor al cerrar. Probar intercalado determinista, saturación, fallo de escritura y cierre simultáneo, extendiendo `VirtualLanPoolingTests.cs:15–18`. Exigir cero finales espurios y una devolución por referencia.

### N2 · Las pérdidas locales quedan mezcladas con las de red

**P1 · Media · Confirmado, confianza alta · 2–3 días.** `QuicNet/Vpn/VpnZoneProtocol.cs:448–484,506–507` ignora el resultado de envío en la ruta normal y en la fragmentada. La cola de 128 usa `DropWrite`. `QuicPunch/Tor/TorEmulatedDatagramChannel.cs:21,42–54,79–96,109–125` usa colas de 64 con descarte del más antiguo y omite salidas de 250 ms o más. En Android, `AndroidScreenAudioCapture.cs:39–58` conserva cuatro paquetes con descarte. Son políticas razonables para datos sensibles al tiempo, pero no se distingue de forma uniforme saturación local, antigüedad y rechazo del transporte.

**Recomendación.** Contabilizar por motivo en el lugar preciso del descarte, incluido el callback de [canales acotados de .NET](https://learn.microsoft.com/en-us/dotnet/core/extensions/channels). Separar paquetes originales y fragmentos. Evitar aumentar colas o reintentar indiscriminadamente porque cambia la latencia. Comparar contadores en ráfagas con y sin datagramas y contra un receptor pausado. Publicar agregados sin identificadores persistentes ni contenido. Coste principal en el camino caliente, por lo que conviene muestrear tiempos y acumular conteos económicos.

### N3 · El reintento de correo puede dejar atrás los mensajes más antiguos

**P1 · Alta · Selección confirmada, confianza media en su frecuencia · 3–5 días.** `QuicPunch/QuicPunch.cs:1068–1089,1351–1396` visita canales secuencialmente cada ciclo, consulta hasta 1 000 mensajes en cola y otros 1 000 fallidos, ordena los resultados y después aplica espera entre intentos. `QuicPunch/Discovery/SqliteMailboxStore.cs:151–165` trae primero los más recientes. Con más de 1 000 por estado, una ventana ocupada por entradas recientes aún no elegibles puede ocultar antiguas ya elegibles. Un envío lento también retrasa los canales siguientes. El ordenamiento en memoria solo corrige el orden dentro de la ventana.

**Recomendación.** Añadir una consulta interna de trabajo elegible ordenado por próxima fecha e identificador, con lote y presupuesto temporal por canal. Mantener el contrato de consulta de historial y la deduplicación por mensaje. Recorrer páginas con desplazamiento mientras cambian los estados puede saltarse filas. Evitar paralelismo sin límite. Probar una cola sintética de 1 001 por estado, fechas iguales, revocaciones, reinicio y un canal lento. Criterio de éxito con reloj controlado y transporte disponible, toda entrada elegible avanza dentro de las rondas previstas por el tamaño de lote, sin republicar las ya aceptadas por el mismo ciclo.

### N4 · Una actualización de actividad vuelve a persistir el almacén completo

**P2 · Media · Confirmado, impacto por medir · 3–6 días.** `QuicPunch/Helpers/PeerStore.History.cs:11–55` ya reduce escrituras de actividad y uso a ventanas de un minuto por contacto. Cuando una actualización procede, `PeerStore.cs:655–683,864–907` reconcilia el conjunto y persiste el archivo con vaciado durable y sustitución. Si muchos contactos cambian juntos, se repite el trabajo sobre todos ellos. La frecuencia real depende del uso y de los cambios de conexión.

**Recomendación.** Medir primero bytes físicos y latencia de guardado para 1, 100 y 1 000 contactos. Agrupar únicamente metadatos de actividad con un plazo máximo y vaciado al cierre. Conservar persistencia inmediata de revocaciones, identidad y decisiones de confianza, y la conciliación entre procesos. Una migración completa a SQLite introduce riesgo de conversión y recuperación que solo compensaría si el agrupado resulta insuficiente. Probar escritura concurrente, caída y reapertura. El límite de pérdida admisible de actividad debe quedar explícito antes de activar la opción.

**Contexto de arquitectura.** `QuicPunch/Discovery/PeerDiscoveryManager.cs:1095–1160` distingue contactos guardados, cambios de extremos y Tor. `QuicPunch/QuicPunch.SessionRecovery.cs:57–107,244–247,302–314` ya coordina limpieza, reintentos con variación aleatoria y actualización de red. Antes de unificar estos caminos, medir por transición de red cuántas decisiones producen una conexión efectiva y cuánto tarda la sesión en recuperarse. No se ha demostrado una tormenta de reconexión. Una nueva cola global podría penalizar a contactos independientes.

<a id="disco"></a>

## 5. Disco virtual y experiencia entre plataformas

### Comportamiento real de la ruta de lectura

| Solicitud | Trabajo observado | Implicación |
|---|---|---|
| Rango normal entre versiones actuales, archivo local de escritorio | `VirtualDiskService.cs:233–260,331–335` posiciona el flujo y acumula XXH128 de los bytes devueltos. `DiskRead.cs:14–48` comprueba longitud y suma al cerrar y retiene el último bloque | El checksum cubre la secuencia transferida. Los bloques anteriores pueden haber llegado al consumidor antes de la comprobación final |
| Par antiguo | `DiskRead.cs:16–43` permite respuesta de bloque completo y recorta. En una copia total contrasta la versión SHA-256 cuando falta el modo moderno | Un rango parcial heredado no dispone del mismo control final de extremo a extremo. Mantener la compatibilidad explícita |
| Reanudación condicional | `WebUi/Modules/VirtualDiskWebDav.cs:203–228` solicita versión de contenido para `If-Range` con `Range`. Una copia completa DAV escribible puede calcular la versión en el receptor durante la copia | No reutilizar la suma de un rango como versión fuerte del archivo. Al no coincidir el validador se ignora el rango, según [RFC 9110, sección 13.1.5](https://www.rfc-editor.org/rfc/rfc9110.html#section-13.1.5) |
| Documentos Android | `QuicPunch.AndroidProbe/AndroidDiskDocuments.cs:140–159` crea una copia temporal antes de devolver el flujo | Un hash parcial puede coexistir con lectura y escritura completas en el origen |
| Transporte | `VirtualDisk/VirtualDiskHandler.cs:20–57,86–119` usa un flujo enmarcado, correlación por identificador y escritor serializado | En esta ruta los datos de archivo no viajan por el canal de datagramas de la VPN |

Hay pruebas de negociación, suma errónea o ausente, longitudes, rangos, inventario y revocación en [VirtualDiskTests.cs](../../QuicPunchTests/Tests/VirtualDiskTests.cs) líneas 229–290, 321–360 y 409–411. Las pruebas de bytes físicos y tiempos deben incorporarse por separado.

### D1 · Una lectura pequeña de Android puede copiar el documento entero

**P1 · Alta · Confirmado, confianza alta · 5–9 días.** `AndroidDiskDocuments.cs:140–159` lee hasta fin de flujo y escribe en caché con borrado al cerrar, hasta 10 GiB por documento. También se llega a `open-read` desde HEAD y desde el reconocimiento de un archivo en PROPFIND (`VirtualDiskWebDav.cs:179–184,200–209`). Para un archivo de 1 GiB y una petición de 4 KiB, la copia completa equivale a 262 144 veces el contenido solicitado en bytes leídos por esa rutina, más la escritura temporal. Es aritmética del caso, no medición física o de red.

**Recomendación.** Separar metadatos de apertura, consultar capacidades del proveedor y usar acceso posicionable solo con longitud, límites y estabilidad comprobados. Para proveedores secuenciales conservar una instantánea con cuota conjunta, espacio comprobado, cancelación y aviso de preparación. Leer siempre hasta el desplazamiento vuelve a penalizar búsquedas repetidas. Reutilizar copias sin identidad y versión fiables arriesga servir contenido antiguo. Medir bytes solicitados al proveedor, espacio máximo y primer byte. Ensayar proveedor local, remoto, tamaño desconocido, falta de espacio, cambio de permiso y cierre del servicio. Para metadatos disponibles el objetivo es cero bytes de contenido.

### D2 · Un único bloqueo encadena transferencias, verificaciones y permisos

**P1 · Alta · Confirmado, confianza alta · 6–10 días.** `VirtualDisk/VirtualDiskService.cs:70–85,238–246,265–325,372–379,408–420,503–508` protege ejecución y mantenimiento con `_gate`. En una sustitución con versión se comprueba el destino al iniciar y al publicar. El temporal se vacía y se vuelve a leer para comparar su SHA-256 con el incremental. El coste crece con archivo y destino dentro del mismo bloqueo que usan otros contactos. En Android `Publish` añade una comprobación de lo escrito por el proveedor. Las verificaciones cubren fallos distintos.

**Recomendación.** Mantener una sección breve para autorización, reservas y estado. Dar a cada transferencia un propietario, proteger la publicación por destino y revalidar permiso, ruta, versión y concesión antes de publicar. Garantizar que revocar invalide el trabajo en curso y esperar al cierre antes de liberar recursos. Medir cada pasada antes de eliminar ninguna. Una caché basada solo en fecha y tamaño perdería conflictos. Un candado por contacto tampoco protege destinos compartidos. Probar dos usuarios, dos rutas, un mismo destino, revocación y almacenamiento lento. Rechazar la nueva vía si introduce interbloqueos, publicación parcial o pérdida de una modificación local.

### D3 · Enumeración reiterada y acumulación de directorios en DAV

**P1 · Media · Confirmado, confianza alta · 3–6 días.** `VirtualDiskService.cs:476–493` y `AndroidDiskDocuments.cs:124–138` comienzan desde el inicio para aplicar `Skip`. `VirtualDiskWebDav.cs:159–198` solicita todas las páginas de profundidad uno, limita el resultado a 10 000, acumula objetos, construye XML y lo vuelve a materializar en UTF-8. Con 10 000 entradas estables y 200 por página, solo los prefijos omitidos suman 245 000 visitas. Nombres largos pueden reducir el tamaño de página. Si cambia el directorio, el desplazamiento puede repetir u omitir elementos. El bucle no rechaza explícitamente `More=true` sin progreso.

**Recomendación.** Primero exigir avance y un plazo global con error claro. Después usar cursor asociado a actor, raíz y revisión, con límite, caducidad y cierre. Para DAV valorar una instantánea acotada de metadatos y un escritor XML incremental una vez validado el límite, evitando una respuesta exitosa incompleta. Aumentar el lote por sí solo conserva el crecimiento repetido. Probar 0, 199, 200, 201, 10 000 y 10 001 entradas, Unicode, cambios durante el listado y página sin avance. Medir visitas, memoria máxima y tiempo hasta resultado.

### D4 · Cada bloque necesita una respuesta antes de pedir el siguiente

**P2 · Alta en enlaces lentos · Diseño confirmado, ganancia por medir · 7–12 días tras prototipo.** `VirtualDisk/DiskRead.cs:21–38` espera cada bloque, `VirtualDiskService.cs:10` fija 128 KiB y `VirtualDiskHandler.cs:24–26,43–57,86–119` permite ocho operaciones por sentido, con JSON sobre un flujo. `VirtualDiskModels.cs:7–16` lleva bytes en campos JSON. Para 1 GiB son 8 192 intercambios de lectura. Con una ida y vuelta hipotética de 20 ms y sin otros costes, el techo del bucle individual sería 6,25 MiB/s. La representación Base64 de 131 072 bytes ocupa 174 764 caracteres antes del resto de la trama. Ninguna cifra representa rendimiento observado.

**Recomendación.** Prototipar una petición de rango con respuesta binaria segmentada en orden, ventana acotada por bytes y control de flujo. Negociar capacidad y conservar la vía actual. No lanzar lecturas concurrentes sobre la misma posición y acumulador porque podrían alterar el orden de la suma. Evitar lectura anticipada en peticiones pequeñas. Comparar primero agrupación sobre el formato actual y luego binario. Aceptar solo con beneficio verificable por CPU o caudal, sin perjudicar voz ni primer byte, con cancelación y compatibilidad bidireccional.

### D5 · Desmontar puede producir un éxito aparente

**P0 para automontaje desatendido · Alta · Confirmado, confianza alta · 3–5 días.** `WebUi/Modules/VirtualDiskApiModule.Mounts.cs:68–74` devuelve éxito después de `RemoveAsync`. `VirtualDiskWebDav.cs:101–121` retira el token y descarta el resultado del borrado Windows. `LinuxDiskMount.cs:65–76` solicita cierre y espera dos segundos sin verificar el resultado. `wwwroot/virtual-disk.js:134–136` anuncia la desconexión. El acceso lógico puede estar revocado aunque quede una unidad huérfana o un proceso pendiente. No se infiere que siga siendo posible leer el recurso.

**Recomendación.** Separar revocación inmediata, retirada del sistema y comprobación. Guardar solo la información local necesaria para reintentar la limpieza de la unidad propia, devolver estado parcial y ofrecer reintento idempotente. No reactivar un token para deshacer el fallo. Confirmar tanto salida del proceso como ausencia de la asignación específica. Simular unidad ocupada, devolución negativa, tiempo agotado, reinicio y doble desmontaje. Cero mensajes de éxito mientras el montaje propio siga presente.

### D6 · Un contacto lento afecta a toda la vista de carpetas

**P1 · Media · Confirmado, confianza alta · 3–5 días.** `wwwroot/virtual-disk.js:44,141–185,626–629` consulta a todos los contactos conectados elegibles, espera `Promise.all` y reemplaza la selección si ya no aparece. Hay límite de diez segundos para consultar recursos y sondeo cada cinco segundos con guardas de visibilidad y actividad. Un fallo temporal puede vaciar la selección y la ruta. Tras la primera página el refresco automático de archivos cambia de comportamiento. También `VirtualDiskApiModule.Mounts.cs:66–115,244–253` mantiene un semáforo global mientras monta. Un comando Windows puede esperar 20 segundos (`VirtualDiskWebDav.cs:333–334`).

**Recomendación.** Conservar vista agregada por contacto, destacar unidades activas y actualizar resultados por grupo con concurrencia limitada. Mantener la intención de navegación al desconectar, sin mostrar contenido autorizado previamente si se perdió la autorización. Ante revocación confirmada limpiar inmediatamente. Separar reserva de montaje y ejecución externa, serializando por unidad y validando la generación al terminar. Comparar con sondeo global más espaciado, que reduciría tráfico a costa de mayor espera. Probar un contacto rápido, uno lento y otro revocado. La primera carpeta utilizable debe aparecer sin esperar al más lento.

### D7 · La capacidad real depende del origen, el cliente y el contexto de ejecución

**P1 · Alta por expectativas de escritura · Confirmado, confianza alta · 2–4 días.** `VirtualDiskService.cs:265–325` exige desplazamientos consecutivos y tamaño declarado. `VirtualDiskWebDav.cs:247–268` gestiona PUT completo. `AndroidDiskDocuments.cs:185–207` rechaza reemplazos con versión. `LinuxDiskMount.cs:34` solicita solo lectura. `QuicNet/VirtualDiskHost.cs:13–44` usa un perfil exclusivo y `VirtualDiskApiModule.Mounts.cs:125–141` evita asignar letras en Windows sin sesión interactiva. La UI ya explica requisitos de Linux y Windows (`virtual-disk.js:312`). Un único rótulo de lectura y escritura no expresa todas las combinaciones.

**Recomendación.** Proyectar capacidades efectivas por operación desde servidor y adaptador, con motivo y alternativa visible antes de enviar. Mantener permisos como autoridad del servidor. Windows puede publicar en modo servicio y necesitar un componente por sesión para montar. Linux debe identificar explícitamente la unidad de solo lectura. Android debe conservar selección de carpeta y descarga individual mediante `VirtualDiskApiModule.cs:105–117`. Para máquinas virtuales ofrecer copia de una imagen cerrada cuando quepa. Un futuro acceso de bloques requeriría exclusión de escritores, recuperación tras cortes, coherencia, persistencia y ensayos de integridad propios. No incluirlo en esta entrega.

<a id="chat"></a>

## 6. Chat, historial, adjuntos y experiencia de usuario

### C1 · Un fallo de almacenamiento puede detener todo el mantenimiento de descargas

**P0 · Alta · Ruta confirmada, confianza alta · 1–3 días.** `WebUi/Modules/ChatApiModule.cs:95,426–443` crea una tarea que cada diez segundos retira descargas inactivas durante dos minutos. El manejo de excepciones envuelve todo el bucle. `Protocols/ChatFileDownload.cs:91–117` puede fallar en el vaciado durable o al persistir un punto de reanudación. Si ocurre tras retirar una descarga, se registra el error y termina la tarea. Las siguientes descargas inactivas pierden esa supervisión. `ChatHandler.cs:416–424` ya convierte fallos del aviso remoto en un resultado booleano. El foco es el almacenamiento y la transición local.

**Recomendación.** Aislar el error por transferencia, liberar recursos en todos los caminos y conservar el último desplazamiento confirmado. Distinguir cancelación global de fallo recuperable. Registrar estado fallido o pendiente y usar espera acotada si el disco sigue lleno. Reiniciar ciegamente el bucle puede repetir trabajo o perder la entrada retirada. Probar dos descargas simultáneas con fallo en la primera, seguido de un nuevo ciclo y cierre. La segunda debe pausarse y la primera no debe ofrecer una posición no durable.

### C2 · El borrado del historial y el ciclo de vida de los adjuntos pueden divergir

**P0 para la promesa de caducidad · Alta · Diferencia confirmada, persistencia residual por verificar · 4–8 días.** `ChatApiModule.cs:72–95,210–226,231–256,583–607,916–920,1083–1103` mantiene hasta 1 000 mensajes recientes y un límite por bytes. Al caducar o vaciar una conversación, la base de historial puede eliminar más mensajes que los presentes en la cola de la que se obtiene la lista para `ForgetAttachment`. `WebUi/ChatHistoryStore.cs:420–436` opera sobre el historial completo. `Protocols/ChatTransferStore.cs:49–64` filtra registros caducados al leer, lo cual no los elimina. Hay dos bases y archivos de trabajo. Esto deja sin garantía común la retirada de manifiestos, ofertas en memoria y temporales de mensajes ya desalojados. No se ha medido retención real ni se presupone que todo adjunto sobreviva.

**Recomendación.** Definir el propietario de cada archivo y asociar persistentemente conversación, mensaje y transferencia. Registrar intención de limpieza durable antes de perder la referencia. Procesar de forma idempotente por lotes y reconciliar al arrancar. No depender de ampliar la cola. Proteger descargas finales del usuario, como ya distingue `ChatApiModule.Downloads.cs:119–125`. Si falta evidencia de propiedad, conservar el archivo y señalar el caso pendiente. Usar almacenamiento sintético con más de 1 000 mensajes, límite por bytes, caducidad durante apagado y fallo entre pasos. Verificar que se retiran solo referencias y temporales propios y que las descargas finales permanecen idénticas.

### C3 · Una búsqueda de transferencia deserializa todos los manifiestos del contacto

**P1 · Media · Confirmado, confianza alta · 0,5–1,5 días.** `Protocols/ChatTransferStore.cs:23,49–77` define clave primaria `(peer,file,upload)`, pero `Find` y `UpdateUpload` invocan `Load` y filtran después en memoria bajo bloqueo. Para una coincidencia al principio también se materializa la lista entera. Afecta a reanudación, descarte y confirmación de envíos. El coste en objetos JSON crece con el historial del contacto.

**Recomendación.** Consultar por las tres columnas, deserializar como máximo una fila y aplicar la semántica de caducidad existente. Mantener el requisito de no recrear una transferencia eliminada concurrentemente. Evitar una segunda caché que requiera invalidación. Con 0, 1 y 10 000 registros, medir deserializaciones por consulta y validar homónimos en ambos sentidos, expiración y eliminación simultánea. No requiere migración del esquema.

### C4 · Se carga trabajo de chat que se descarta inmediatamente

**P1 · Media · Confirmado, confianza alta · 2–4 días.** `WebUi/Modules/ChatApiModule.Outbox.cs:172–176` toma 16 mensajes después de que `WebUi/ChatHistoryStore.cs:7,336–351` materialice hasta 512. Es una relación máxima de 32 filas cargadas por cada fila del lote completo. `ChatApiModule.Social.cs:10` pide acciones y fijados. `ChatHistoryStore.Social.cs:27–41,89–91` vuelve a consultar hasta 8 192 acciones, después filtra fijados y recupera hasta 50 mensajes individualmente. Una fijación antigua puede quedar fuera de la ventana si abundan reacciones nuevas.

**Recomendación.** Pasar el tamaño de lote al SQL con valor predeterminado compatible. Consultar fijados por tipo antes de limitar, respetar resolución por revisión, empates, caducidad y ocultación. Cargar mensajes en una operación conjunta y conservar el orden. Reutilizar la primera página de acciones es más barato pero mantiene la posible omisión. Probar 17 y 512 pendientes y una fijación anterior a 8 192 reacciones. Medir filas y sentencias por instantánea. Como segunda optimización, comprobar con el plan SQL si el índice de `ChatHistoryStore.cs:36` necesita el desempate por identificador de las líneas 175–205. No asumir que una migración mejora los tiempos.

### C5 · La expiración pierde la identidad de la conversación en la interfaz

**P1 · Media · Confirmado, confianza alta en el contrato · 1–2 días.** La clave de `ChatHistoryStore.cs:33` incluye contacto y mensaje. `ChatApiModule.cs:240–256` emite `chat_expired` con identificadores de mensaje solos. `wwwroot/chat.js:563–576,1053` filtra toda la lista por ese identificador, aunque los no leídos sí usan clave compuesta. Si dos conversaciones comparten identificador, la vista puede ocultar un mensaje vigente de la otra. El alcance demostrado es la proyección en pantalla.

**Recomendación.** Propagar pares o grupos por contacto y actualizar el contrato JSON generado para AOT, el consumidor y las pruebas conjuntamente. Ante un evento antiguo ambiguo, reconciliar caducidad local o volver a solicitar el estado. Evitar borrar globalmente por coincidencia. Dos contactos con el mismo identificador y distinta caducidad deben conservar historial, no leídos y selección correctos después de reconectar.

### C6 · La búsqueda de conversación solo ve mensajes ya cargados

**P2 · Media · Confirmado, confianza alta · 0,5–1 día para aclarar alcance, 3–6 para búsqueda completa.** `wwwroot/views/chat.html:54,68–71` ofrece búsqueda en la conversación. `wwwroot/chat.js:1691–1706` filtra la proyección local y anuncia coincidencias antes de considerar páginas sin cargar. Un cero puede interpretarse como ausencia en todo el historial. En el mismo módulo `removeExpiredMessages` recorre los mensajes cada segundo incluso si no ha llegado un evento (`chat.js:563–576,1085`).

**Recomendación.** Indicar «en mensajes cargados» cuando haya más páginas y conservar el aviso accesible. Si la búsqueda integral es prioritaria, añadir consulta paginada por conversación con cancelación y salto al resultado. No cargar toda la conversación en el navegador. Medir antes de incorporar un índice de texto con sus costes de almacenamiento y caducidad. Probar acentos, contenido social, mensajes ocultos y expirados, teclado, lector de pantalla y pantalla estrecha. Para el temporizador, comparar con programar la próxima caducidad y reconciliar al recuperar visibilidad.

<a id="medios"></a>

## 7. Multimedia, consumo y latencia

### M1 · Watch copia y recorre el rango completo al recibir el cierre

**P1 · Media · Confirmado, confianza alta · 2–4 días.** `Watch/Protocols/MediaTransferHandler.cs:17–23,140–149,247–275,334–368` permite rangos de 1 MiB y hasta 16 peticiones de obtención globales. El emisor calcula SHA-256 incrementalmente. El receptor escribe en `MemoryStream`, copia con `ToArray` y calcula la suma al recibir el cierre. En un rango de 1 MiB coexisten al menos la capacidad del flujo y la copia de 1 MiB durante esa etapa. El pico agregado depende de la simultaneidad. Esta operación es sobre el rango, no el archivo completo.

**Recomendación.** Reservar un único búfer de longitud esperada, comprobar desplazamientos y actualizar el hash al recibir cada segmento. Entregar la propiedad tras validar longitud y comparación final. Mantener el formato y algoritmo actuales para evitar una migración innecesaria. Una alternativa de menor cambio sería aprovechar el búfer exacto del flujo, conservando el pase final. Comparar CPU por MiB, asignaciones y demora de otras solicitudes. Cubrir datos fuera de orden, cierre truncado, cancelación y duplicación. No entregar datos sin verificar.

### M2 · Un fallo de caché de vídeo bloquea incluso lecturas ya disponibles

**P2 · Media · Confirmado, beneficio por medir · 3–6 días.** `Watch/Services/MediaLibrary.cs:33–78,186–218` mantiene `_fetchLock` por medio durante la lectura de varios bloques y los viajes de red. Un salto de reproducción que necesita datos remotos puede retrasar una lectura íntegramente en caché del mismo medio. Cambiar solo el algoritmo de expulsión no resuelve la espera.

**Recomendación.** Proteger brevemente el índice y compartir una tarea en curso por bloque, con límite por medio y global. Separar cancelación individual de retirada del medio. Preservar el conteo de lectores y las cuotas de la caché. Si las trazas muestran un solo lector efectivo, conservar la implementación simple. Probar dos lectores del mismo bloque y uno de un bloque ya residente. Este último debe poder terminar mientras el origen está detenido y el primero generar una sola solicitud compartida.

### M3 · El coste de pantalla compartida se multiplica por receptor

**P2 · Media · Copias confirmadas, cuello de botella hipotético · 4–8 días.** `Protocols/VoiceCallHandler.Media.cs:159–219,320–348` copia cada unidad aceptada con `ToArray` y crea trabajo, temporizador, cabecera y flujo unidireccional por unidad y sesión. `native/media/windows_screen_encoder.cpp:262–272` también copia el paquete del codificador al búfer de salida antes de liberar el paquete nativo. Hay límites de bytes y unidades, prioridad de audio y recuperación de fotograma clave. `Video/RealtimeScreenFrameQueue.cs:14–40` ya descarta fotogramas caducos y cuenta desbordamientos.

**Recomendación.** Perfilar por separado captura, codificador, copia administrada, transporte y renderizado con 1, 4 y 8 receptores. Si dominan las copias, probar propiedad inmutable compartida con recuento de referencias por envío y límites por sesión. Mantener inicialmente flujos y prioridades. Un flujo largo por sala acoplaría receptores con latencias distintas. Probar salida de un participante, pérdida de red, cambio de época y petición de fotograma clave. Exigir devolución única de búferes, memoria estable y audio sin regresiones. No alterar ABI nativa sin demostrar beneficio adicional.

<a id="operacion"></a>

## 8. Operación, mantenibilidad y entrega

### X1 · Los tiempos de espera y estados de instalación difieren por plataforma

**P1 · Media · Confirmado, confianza alta · 2–4 días.** `Video/WindowsVirtualDeviceInstaller.cs:22–39,78–106` serializa instalaciones. Para VB-CABLE descarga el paquete a memoria, verifica el hash, extrae y espera al asistente sin cancelación explícita de esa espera para conservar los archivos. `Video/FfmpegInstallation.cs:56–73` usa tiempo límite para WinGet. `Video/LinuxFfmpegPackage.cs:116–129` limita el tamaño firmado al escribir y verifica el archivo. En Android `AndroidConnectionService.cs:289–296` espera en intervalos de 250 ms a que vuelva la actividad antes y después de solicitar permiso de captura, con token de cancelación.

**Recomendación.** Exponer estados de espera específicos y separar la cancelación de la pantalla del cierre del proceso externo. Para Windows conservar la carpeta mientras el asistente la necesite, limitar la descarga y comprobar el resultado al volver. En Android señalizar el retorno al primer plano y mostrar cómo continuar o cancelar. Un tiempo límite que mate asistentes puede interrumpir una instalación. Probar con dobles de proceso y actividad, denegación, suspensión y posterior reintento. Evitar instalaciones reales en pruebas ordinarias.

### X2 · La granularidad del progreso de actualización depende del tamaño de lectura

**P2 · Baja · Confirmado, impacto por medir · 1–2 días.** `Updates/AutoUpdateService.cs:30–45,356–372` publica estado por cada lectura de hasta 65 536 bytes. `WebUi/WebUiServer.cs:95` conecta el evento al hub. `WebUi/WebUiWebSocketHub.cs:293–296,311–342` ya combina señales, espera 75 ms y comparte proyecciones. Por tanto, no hay base para atribuir un envío WebSocket a cada bloque. Sí se ejecutan actualizaciones locales de estado y avisos previos a esa agrupación.

**Recomendación.** Contar llamadas locales, publicaciones efectivas y tiempo asignado al estado. Si resulta material, conservar bytes precisos internamente y limitar avisos de progreso por tiempo o porcentaje, emitiendo inmediatamente cambios de fase, final y error. No cambiar el tamaño de lectura para controlar la interfaz. Comparar con el comportamiento actual bajo descarga rápida, lenta y cancelada.

**Dos decisiones que conviene conservar hasta medir.** `WebUi/Modules/StatusApiModule.cs:53–204` reúne contactos, red, presencia y retención, con contenido opcional. Medir el coste de crear el estado previo a los deltas con la prueba de rendimiento registrada en `QuicPunchTests/Program.cs:71`. `QuicNet.Geolocation/IpCatalogTable.cs:102–146` ya usa páginas acotadas y resultados con límite. Una lectura fría dentro del bloqueo puede generar espera, pero sustituir la caché solo tiene sentido tras comparar series frías y calientes y concurrencia real.

### X3 · Las unidades de cambio atraviesan demasiadas responsabilidades

**P2 · Media · Estructura confirmada, coste de mantenimiento estimado · 4–8 días por primera extracción.** `wwwroot/voice.js` reúne ciclo de sala, temporizadores y configuración de captura en 3 884 líneas. `QuicPunch/QuicPunch.cs` combina coordinación del nodo, buzón y negociación en 3 339. `wwwroot/chat.js` contiene 3 062 líneas con estado, navegación y renderizado. El problema práctico es la propiedad de temporizadores y suscripciones cuando cambia la conexión o la vista. El tamaño señala dónde mirar, sin demostrar por sí mismo errores.

**Recomendación.** Separar primero el planificador de N3 con reloj y almacenamiento sustituibles o el ciclo de sala de `voice.js:1457,1751,2951–2982`, según el cambio activo. Mantener fachada, eventos y orden de arranque. Usar como precedentes los módulos parciales de chat y sesión. Una reescritura transversal dificultaría atribuir regresiones. Comparar altas y bajas de manejadores, tareas tras cerrar y contratos serializados. Extraer una responsabilidad por cambio revisable.

### X4 · El candidato publicado necesita evidencia funcional trazable

**P0 como criterio de promoción · Alta · Confirmado en los flujos inspeccionados · 2–5 días.** `.github/workflows/webui.yml:43–56` ejecuta pruebas web y cuatro filtros de navegador. Existen suites adicionales de disco, dispositivos, aislamiento y móvil. `scripts/release-beta.ps1:12` invoca el flujo rápido con `-SkipTests`. `scripts/release.ps1:49–63` condiciona pruebas y verificación posterior a esa opción. `scripts/publish-updates.ps1:139–172,180–186` conserva controles de APK, hashes e identidad AOT, y condiciona la prueba funcional. Esto delimita lo que acredita la beta rápida. No demuestra qué validaciones externas se hacen antes de promoverla.

**Recomendación.** Mantener el propósito de la beta rápida. Para producción, asociar al candidato exacto revisión, estado de fuentes, plataforma, identidad del binario, resumen de pruebas y huellas de artefactos. Ampliar filtros por rutas afectadas y ejecutar una matriz completa al promover. Evitar recompilar silenciosamente después de verificar. Coste adicional de CI y dispositivos. Si falta una plataforma o evidencia, bloquear solo la promoción, preservar el candidato anterior verificado y documentar el motivo.

<a id="plan"></a>

## 9. Plan de implementación para el siguiente agente

**Estado inicial de todas las tareas · Pendientes.** La auditoría termina con este plan. La implementación requiere un encargo posterior. Ningún cambio, prueba de ejecución, instalación ni publicación se da por hecho.

### Instrucción de arranque lista para reutilizar

> Trabaja en UdpPunchHoleTest. Lee AGENTS.md y la ficha y las dependencias de la tarea elegida en este informe. Empieza por T00 y, con el estado del proyecto documentado, por T01. Comprueba el comportamiento actual por símbolo porque la copia de diciembre tenía cambios locales. Conserva íntegros los cambios ajenos. Para cada defecto, implementa primero una prueba de regresión determinista en la suite indicada, confirma si falla por la causa descrita y realiza el cambio mínimo que mantenga los contratos. Si ya está resuelto, identifica la prueba que lo protege y registra la evidencia. Para una hipótesis de rendimiento, mide antes y después en condiciones equivalentes y descarta el cambio si no aporta valor. No mezcles migraciones, cambios de protocolo y rediseños. Detén solo la tarea afectada si no puedes conservar permisos, integridad, propiedad de datos o compatibilidad. Continúa con la siguiente tarea independiente que esté autorizada. Entrega por tarea el comportamiento anterior y nuevo, archivos, comprobaciones, resultados, riesgos pendientes y reversión. No publiques, instales controladores, toques perfiles personales ni uses claves de producción como parte de esta implementación.

### Secuencia y dependencias

Las duraciones estiman trabajo de una persona familiarizada con el proyecto con entornos disponibles. Incluyen pruebas dirigidas, no tiempos de espera de terceros. No sumar automáticamente las fichas y la tabla. Son dos vistas del mismo esfuerzo. El orden numérico propone una secuencia para un único agente. Las dependencias indican qué se puede adelantar ante un bloqueo.

| Tarea y fase | Depende de | Cambio delimitado y punto de entrada | Salida verificable y reversión |
|---|---|---|---|
| T00 · Preparación, 1–2 d | Ninguna | Registrar revisión y diferencias relevantes. Localizar suites en `QuicPunchTests/Program.cs`. Preparar dobles de reloj, almacenamiento, proceso y flujo solo según se necesiten | Guardar línea base por escenario, configuración y plataforma en resultados de prueba. Retirar instrumentación temporal sin modificar perfiles |
| T01 · P0 N1, 2–4 d | T00 | `PooledPacketQueue` y `SendLoopAsync`. Corregir señalización y propagar fin al propietario de sesión como cambios separables | Barreras y prueba de carga sin final falso, bloqueo ni pérdida de referencias. Revertir el cambio de cola y aislar la ruta de flujo si persiste |
| T02 · P0 C1, 1–3 d | T00 | `MaintainTransfersAsync` y `ChatFileDownload.PauseAsync`. Aislar fallo, garantizar cierre y distinguir cancelación | Segundo elemento y siguiente ciclo progresan. Conservar último punto durable al volver a la versión previa |
| T03 · P0 C2, 4–8 d | T02 | Trazar historial → oferta → manifiesto → archivo. Introducir asociación y limpieza recuperable. Distinguir descarga final, temporal y archivo desconocido | Reinicio en cada frontera. Ninguna descarga del usuario eliminada. Desactivar limpieza nueva y conservar el registro pendiente si hay duda |
| T04 · P0 D5, 3–5 d | T00 | Adaptadores de desmontaje en `VirtualDiskWebDav` y `LinuxDiskMount`, resultado en `ChangeMountAsync`, traducción en `virtual-disk.js` | Fallo del SO visible y reintento seguro. Si falla el adaptador, mantener revocación y pasar a limpieza manual informada |
| T05 · P0 X4, 2–5 d | T00 para definir, T01–T04 para cerrar | Diseñar comprobación del candidato en CI sin alterar el comportamiento de beta rápida. Asociar resultados a artefactos | Simulación sin publicación rechaza evidencia incompleta y admite conjunto coherente. Ante error detener promoción y revisar por vía manual |
| T06 · P1 C3 y C4, 2,5–5,5 d | T00 y coordinar esquema con T03 | Tres cambios separados. Consulta de manifiesto por clave, límite SQL de bandeja, consulta de fijados | Hasta una deserialización por búsqueda, hasta 16 pendientes por lote y coste de consultas de fijados independiente del total. Restaurar consulta anterior por operación |
| T07 · P1 C5 y mejora rápida C6, 1,5–3 d | T00 | Contrato de expiración, proyección JS y texto de búsqueda en cambios independientes | Identificadores coincidentes aislados, texto exacto y compatible con lectores de pantalla. Mantener lectura del evento anterior |
| T08 · P1 N3, 3–5 d | T00 | Consulta de elegibles y presupuesto por canal con reloj controlable. Evitar tocar el historial público | Más de 1 000 entradas por estado sin inanición en la prueba. Revertir planificador preservando estados e identificadores |
| T09 · P1 D7 y D6, 5–9 d | T04 | Resolver capacidades y actualizar vista por contacto. Primero modelo y contrato, luego interfaz y coordinación de montajes | Un recurso lento no bloquea la navegación de otro. Sin pérdida de límites por plataforma. Volver a lectura conservadora y refresco manual si hay inconsistencias |
| T10 · P1 D3, 3–6 d | T00 | Proteger progreso en DAV antes de cambiar paginación. Después cursor negociado y resultados consistentes | Listado completo o error explícito. Si falla, volver a paginación anterior manteniendo protección de avance |
| T11 · P1 D2, 6–10 d | T00, T04 | Separar estado de E/S, introducir orden de exclusión y revalidación en publicación. Mantener formato de transferencia | Dos contactos independientes progresan y un conflicto nunca sobrescribe silenciosamente. Revertir a exclusión global sin tocar datos |
| T12 · P1 D1, 5–9 d | T11 para integrar, dobles desde T00 | Distinguir metadatos, descriptor posicionable y copia acotada en `IVirtualDiskDocuments` y Android | Contadores por proveedor y limpieza tras cancelar. Replegar a instantánea acotada cuando no se garantice estabilidad |
| T13 · P1 M1 y N2, 4–7 d | T00 | Separar un cambio de propiedad de búfer en Watch de otro de observabilidad de descartes | Integridad idéntica y pérdidas explicables por causa. Recuperar receptor anterior o apagar contadores por separado |
| T14 · P1 X1, 2–4 d | T00 | Modelar asistente externo y retorno de actividad con dobles, luego verificar en equipo de prueba | Cierre y reintento coherentes, sin limpiar un asistente en uso. Replegar a guía manual |
| T15 · P2 D4, 1–2 d de experimento y 7–12 d si procede | T10–T12 | Comparar lectura actual, agrupada y respuesta binaria segmentada en entorno aislado | Solo activar por capacidad mutua. Desactivar el modo nuevo al primer fallo de integridad, compatibilidad o equidad |
| T16 · P2 N4, M2, M3, X2 | T00, T13 para medios | Cuatro experimentos independientes. Usar esfuerzos de cada ficha solo si los datos justifican implementar | Entregar comparación y decisión por experimento. Descartar cada optimización sin mejora reproducible |
| T17 · P2 C6 y X3 | T07, T08 | Búsqueda integral si se aprueba su alcance. Una extracción estructural por vez con prueba de caracterización | Contratos y ciclo de vida equivalentes. Mantener fachada anterior y revertir sin migraciones destructivas |
| T18 · Validación de candidato, 2–4 d más laboratorio | T05 y tareas incluidas en la versión | Ejecutar matriz por plataforma y comparar con T00. Registrar excepciones y funciones expresamente excluidas | Decisión documentada de avanzar, mantener en beta o deshabilitar la función afectada. Ninguna publicación automática |

### Primeros cambios, paso a paso

1. **T01, cola de túnel.** Usar [VirtualLanPoolingTests](../../QuicPunchTests/Tests/VirtualLanPoolingTests.cs). Crear un caso controlado que separe disponibilidad del elemento y señal, sin depender de pausas arbitrarias. Exigir que solo el cierre devuelva fin. Cubrir lector en espera, consumidor rápido, cola llena y cierre con referencias compartidas. Hacer que la sesión observe una excepción de escritura mediante un flujo simulado y comprobar que el propietario libera una sola vez. Medir asignaciones frente a la prueba de bombeo existente.
2. **T02 y T03, adjuntos.** Usar [ChatFileDownload](../../QuicNet.Shared/Protocols/ChatFileDownload.cs) y [ChatTransferStore](../../QuicNet.Shared/Protocols/ChatTransferStore.cs). Simular error tras el último punto de control válido. Reabrir el perfil de prueba y comparar longitud, prefijo y estado. Para limpieza, comenzar en modo de inventario sin borrar. Introducir escritura adicional compatible para la relación mensaje–transferencia antes de consumirla. Ensayar fallo después de cada persistencia. Conservar registros antiguos sin propiedad demostrada. Habilitar borrado solo para temporales identificados, con protección frente a referencias aún activas.
3. **T04, montar y retirar.** Probar primero el adaptador sin comandos del sistema. Representar por separado acceso concedido, acceso revocado, retirada pendiente y retirada confirmada. La API y la UI deben distinguir esos resultados aunque el proceso externo falle. Ejecutar después una comprobación controlada en Windows interactivo y Linux con rclone y FUSE, sin reutilizar unidades personales. Simular pérdida de confianza durante un montaje lento y comprobar que una finalización tardía no repone el recurso.
4. **T05, puerta de producción.** Elaborar un listado de evidencia por sistema, arquitectura, compilación y huella. Ensayar qué ocurre si se cambia el artefacto después de probarlo, si falta el informe móvil o si no se ejecutó una suite crítica. No usar la firma real ni realizar una publicación para probar la decisión.

### Matriz de comprobaciones para la implementación futura

Ejecutar desde la raíz y agrupar en una única llamada C# las suites que correspondan a los cambios presentes en ese momento. Los comandos muestran conjuntos orientativos que se pueden combinar. Consultar el log antes de repetir una prueba. Reutilizar binarios solo cuando correspondan al código y configuración exactos. Estos comandos **no se ejecutaron durante la auditoría**.

| Área | Suites C# para `./scripts/test.ps1 -Tests` | Filtros de navegador para `node scripts/test-web.mjs --browser` |
|---|---|---|
| N1, N2, recuperación y confianza | `lan-pooling,vpn-policy,vpn-orchestration,vpn-adapter,multiplexer,connection-recovery,session-recovery,peer-acl` | `VpnZones`, `NetworkTelemetry`, `ConnectionModes` |
| N3, N4, identidad | `nostr-mailbox,nostr-trust,tor-privacy,peer-state,peer-registry,contact-history,discovery-announcements` | `ContactHome`, `TorDiscoveryPrivacy` |
| C1–C6 | `resumable-files,critical-reliability,webui-status,aot-json` | `ChatIsolation`, `ChatOutbox`, `ChatReceipts`, `ChatSocial`, `ChatUsability` |
| D1–D7 | `virtual-disk,webui-security,aot-json,session-recovery` | `VirtualDisk`, `PhoneLayout`, `AccessibleTools` |
| M1–M3, X1 | `watch-reliability,voice-mobility,screenshare,screen-audio,native-video,platform-video,virtual-devices,ffmpeg-installation` | `WatchRoom`, `VoiceRoom`, `ScreenViewer`, `VirtualDevices` |
| X2–X4 y regresión transversal | `updates,core-logs,webui-security,webui-status,aot-json,geolocation,pqc` | `Updates`, `Diagnostics`, `DesignAudit`, `WebUiCritical` |

Ejemplo inicial para la cola y la recuperación, tras añadir los casos nuevos.

```powershell
./scripts/test.ps1 -Tests lan-pooling,vpn-policy,multiplexer,session-recovery
```

Ejemplo para contratos y navegación en una iteración posterior que cambie chat y disco.

```powershell
./scripts/test.ps1 -Tests resumable-files,critical-reliability,virtual-disk,webui-security,webui-status,aot-json
node scripts/test-web.mjs --web --filter=ChatFileTransfer --filter=WebTransportLifecycle
node scripts/test-web.mjs --browser --filter=ChatIsolation --filter=ChatOutbox --filter=VirtualDisk --filter=PhoneLayout
```

Completar con `npm run test:web` para cambios web compartidos y validar nombres con `--list` si las suites cambian. Las pruebas físicas de Wintun, dispositivos, actualización, topología de dos nodos y suspensión móvil requieren laboratorios aislados. Distinguir «omitida por falta de entorno» de «superada». No considerar Chromium de escritorio equivalente a Android real.

<a id="validacion"></a>

## 10. Cómo medir, decidir y revertir

### Diseño de medición

Usar perfiles desechables con datos sintéticos, la misma máquina, versión, configuración de compilación y condiciones de red para base y candidata. Registrar sistema, arquitectura, transporte, capacidad negociada, número de receptores y estado frío o caliente de la caché. Separar calentamiento de la serie. Alternar base y candidata, guardar el número de observaciones y repetir si la variación impide decidir. No presentar percentiles altos sin muestras suficientes. Acordar los presupuestos de producto tras obtener la base. Los siguientes tamaños son escenarios propuestos, no resultados.

| Escenario | Variables y métricas | Criterio de aceptación |
|---|---|---|
| Archivo local de 1 GiB, rango de 4 KiB al inicio, medio y final | Bytes pedidos, leídos por aplicación, hasheados, transmitidos y escritos a temporal. Primer byte y cierre verificado | En modo moderno normal, 4 096 bytes de contenido cubiertos por la suma para un rango completo de ese tamaño. Sin pasada completa previa. Separar prelectura del SO, validadores y pares antiguos |
| Archivo completo y directorio grande | Ida y vuelta local y simulada de 20 y 100 ms. Caudal útil, bytes de trama, CPU por GiB, entradas visitadas y memoria pico | Resultado idéntico bajo paginación estable. Sin bucle sin progreso. La nueva ruta debe mejorar la métrica elegida sin degradar solicitudes cortas fuera de la variabilidad observada |
| Escritorio, servicio y Android | Windows interactivo y sin sesión, Linux con y sin requisitos, Android con proveedor posicionable y secuencial. Inicio, espera, desconexión, permisos, espacio y consumo por operación | Estado mostrado acorde al recurso real, reintento tras retorno, cero montajes automáticos de identidad revocada y ninguna escritura parcial publicada |
| Conversaciones y correo | Una y varias conversaciones, 1 001 mensajes por estado, fechas idénticas y caducidad durante apagado. Filas materializadas, tiempo de cola, edad del pendiente más antiguo | Sin mezcla de contactos, referencias temporales pendientes explicadas y cola elegible con progreso. Ninguna pérdida de archivos propiedad del usuario |
| Medios junto con transferencia y VPN | Receptores rápidos y lentos, pausa, cambio de red y cierre. CPU, asignaciones, memoria residente, pausas de GC, descartes por motivo, latencia de audio y fotogramas recuperados | El tráfico masivo no impide recuperar control y audio. Sin crecimiento sostenido de recursos después de ciclos equivalentes de apertura y cierre |
| Estado y energía | 1, 100 y 1 000 contactos sintéticos. Vista visible, oculta y servicio en reposo. Trabajo por actualización, conexiones, bytes por minuto y consumo por intervalo en dispositivo | Poder atribuir el coste a un productor y comparar reposo con actividad. No inferir energía solo de CPU de escritorio |
| Interfaz | Teclado, lector de pantalla, móvil estrecho, varios contactos y permisos cambiantes. Tiempo a primera carpeta, navegación conservada y mensajes de error comprensibles | El usuario distingue desconexión, revocación, espera y retirada fallida. Puede reintentar sin exponer datos antiguos ni repetir operaciones completadas |

### Contratos, despliegue y retorno

- **Protocolo.** Ensayar versión actual con actual, anterior con actual y actual con anterior en ambos sentidos. Registrar qué capacidad se negoció. Conservar la lectura anterior durante la transición. Un fallo de integridad o de permiso cancela la operación y nunca activa una vía menos estricta.
- **Datos persistentes.** Preferir ampliaciones aditivas, lectores compatibles y pruebas de reapertura antes y después de migrar. Para operaciones destructivas demostrar propiedad en datos sintéticos y probar una interrupción entre pasos. Una reversión de código no recupera datos eliminados.
- **Plataformas.** Validar Windows y Linux en la distribución AOT candidata y Android en dispositivo físico con la versión empaquetada. Reservar la versión de desarrollo para instrumentar. Conservar la identidad de publicación, no modificar asociaciones ni arranque del equipo de desarrollo.
- **Salida gradual.** Probar primero en laboratorio, después en un grupo voluntario de beta y por último decidir la promoción. Detener ante pérdida de integridad, permisos incoherentes, datos borrados indebidamente o una sesión irrecuperable. Aislar la función o volver al último candidato verificado que pueda leer el estado persistido. Si la compatibilidad de datos es incierta, mantener la operación en modo conservador y corregir hacia adelante.

### Registro de cierre que debe entregar el siguiente agente

Para cada tarea indicar identificador, revisión de partida, comportamiento reproducido o descartado, prueba que lo demuestra, cambios por archivo, impacto en contratos, medición antes y después con entorno y tamaño de muestra, suites ejecutadas y omitidas, riesgo residual, procedimiento de reversión y siguiente dependencia liberada. Clasificar como **verificada**, **resuelta previamente**, **pendiente de laboratorio** o **bloqueada con motivo**. Un cambio de rendimiento sin evidencia comparativa sigue pendiente.

**Decisión final propuesta.** Empezar por T00–T04 y preparar T05 desde el principio. Adelantar T06 y T07 si falta hardware de montaje. Condicionar la promoción a evidencia de continuidad, integridad y permisos en las plataformas ofrecidas. Mantener fuera del primer ciclo la escritura remota de discos de máquinas virtuales y cualquier rediseño completo del transporte hasta que las mediciones lo justifiquen.
