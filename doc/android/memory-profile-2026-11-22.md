# Perfil de memoria de QuicNet en Android

22 de noviembre de 2026

QuicNet tiene tres oportunidades de ahorro con evidencia directa. Abrir WebView añadió unos 237 MiB de memoria proporcional al conjunto de procesos en una prueba con el servicio ya activo. El catálogo geográfico cargado al arrancar añadió 59 MiB en la comparación de medianas de un prototipo. El historial de chat también aumenta la RAM del servicio según el volumen de texto, aunque nadie haya abierto una conversación. El objetivo es que el servicio pueda recibir, enviar y abrir conexiones con el menor estado posible, y que la interfaz y las herramientas multimedia se activen cuando hagan falta.

## Memoria por fase

Se usó un emulador Android 17 x86-64, .NET 11 CoreCLR y WebView de Google. QuicNet tenía WAN y «Continuar en segundo plano» activos, Tor apagado y ningún contacto guardado. Las muestras son PSS en MiB. PSS reparte el coste de páginas compartidas entre los procesos que las usan, por lo que permite sumar el proceso principal y el renderizador con menos doble recuento que RSS. Las cifras de Release corresponden al APK x64 de pruebas, que carece del actualizador de producción ARM64. [Métricas de memoria de Android](https://developer.android.com/topic/performance/memory/guide/concepts)

| Compilación y fase | Proceso principal | WebView | Total |
| --- | ---: | ---: | ---: |
| Instrumentada, servicio recién iniciado sin crear WebView | 313 | 0 | 313 |
| Instrumentada, Inicio abierto en ese mismo proceso | 447 | 103 | 550 |
| Instrumentada, pantalla apagada tras visitar las herramientas | 448 | 107 | 555 |
| Instrumentada, tarea retirada de Recientes | 467 | 0 | 467 |
| Release, Inicio abierto, dos lecturas | 363–366 | 107–108 | 471–473 |
| Release, pantalla apagada | 358 | 101 | 459 |
| Release, tarea retirada de Recientes | 382 | 0 | 382 |

El servicio siguió activo en todas las fases. Android liberó el renderizador al quitar la tarea. Parte de Chromium quedó mapeada en el proceso principal. Además, al terminar un proceso puede cambiar la parte de las páginas compartidas que Android atribuye a los demás. Para evaluar la liberación hay que comparar la suma de los procesos y observar varios ciclos. [Ciclo de vida de WebView y sus procesos](https://developer.android.com/topic/performance/memory/guide/webview-memory)

En Release, el proceso principal tenía unos 81 MiB residentes en la región anónima contigua a `libxamarin-app.so`. El código generado del SDK reservaba 85.710.848 bytes para descomprimir ensamblados. También aparecían 45 MiB del almacén de ensamblados, 41 MiB del APK de WebView y 19 MiB en `memfd:doublemapper`. El perfil separado de Perfetto estimó unos 37 MiB de reservas nativas vivas interceptadas por `libc.malloc` en su última muestra. Esa vista y el heap administrado son subconjuntos de lo que mide PSS. Los mapeos paginados, el código y las regiones anónimas explican parte de la diferencia. [Perfil de reservas nativas con Perfetto](https://perfetto.dev/docs/data-sources/native-heap-profiler)

## Qué carga el servicio y cuándo necesita hacerlo

Los saltos de esta tabla son diferencias entre marcas de una ejecución instrumentada sin interfaz. Incluyen las páginas de código que se tocan por primera vez y el trabajo concurrente. Las comparaciones A/B aíslan las decisiones que conviene priorizar.

| Momento y evidencia | Qué ocurre | Cuándo hace falta |
| --- | --- | --- |
| Entrada del servicio, 168 MiB de PSS y cerca de 1 MiB en objetos .NET | Android y CoreCLR ya están cargados. Cargar MsQuic añade unos 12 MiB de PSS en esa marca. | Identidad, permisos de contactos, transporte seleccionado, recepción y reconexión deben estar listos al iniciar el nodo. |
| Constructor del núcleo, de 180 a 208 MiB de PSS | Inicializa identidades WAN y Tor, descubrimiento, buzón Nostr, NAT y reputación IP. La carga de reputación coincidió con unos 6 MiB adicionales de memoria administrada. | La reputación debe estar lista antes de admitir tráfico WAN. El objeto y la base del buzón pueden esperar si el chat directo es el único consumidor. La identidad Tor puede diferirse hasta que una ruta, ajuste o enlace la requiera, respetando la identidad guardada. |
| Módulos de interfaz en el servicio | Construye perfiles, disco, notificaciones, chat, voz y rutas. Con el historial vacío, estos módulos añadieron poco en sus marcas individuales. | Deben conservarse la persistencia de mensajes, la bandeja de salida y los avisos. Las rutas HTTP de herramientas, sus cachés y sus recursos pueden esperar a una petición local o remota autorizada. |
| Geolocalización, de 221 a 275 MiB de PSS en su marca | `LocalIpGeolocation` toca `EmbeddedCatalog.Default` al construirse. El ensamblado geográfico contiene 27,4 MiB de recursos y código. El salto dejó prácticamente igual el tamaño estimado del heap administrado. | Solo para mostrar una ubicación aproximada o un diagnóstico. Una IP, su geolocalización y el permiso para conectar son datos independientes. |
| Inicio del nodo | Activa listeners, descubrimiento, NAT, observadores de red y recuperación de contactos. La muestra subió de unos 278 a 341 MiB durante el arranque detallado y se estabilizó cerca de 313 MiB. | Disponibilidad P2P. Conviene medir el pico y el estado estable por separado, con WAN y Tor en ejecuciones diferentes. |
| Primera página de WebView | Inicio cargó 33 etiquetas de script y mostró unos 2.524 elementos HTML montados. DevTools midió 2,1 MiB de objetos JavaScript y unos 8 MiB de heap del motor que aloja el DOM. Inicio llamó a seis rutas de voz y vídeo, incluidas `/api/voice/native-video` y `/api/voice/media-capabilities`. Los mapas de Inicio ya contenían FFmpeg. | La página inicial necesita navegar, mostrar contactos, mensajes recientes y avisos. Los dispositivos de audio, los codecs, la captura y el control remoto pueden esperar a abrir la función pertinente. |

Fuentes del arranque y de la interfaz. [Servicio Android](../../QuicPunch.AndroidProbe/AndroidConnectionService.cs#L170) · [Constructor del núcleo](../../QuicPunch/QuicPunch.cs#L186) · [Servidor local](../../QuicNet.Shared/WebUi/WebUiServer.cs#L132) · [Geolocalización local](../../QuicNet.Shared/Networking/LocalIpGeolocation.cs#L18) · [Catálogos incrustados](../../QuicNet.Geolocation/QuicNet.Geolocation.csproj#L15) · [Inicio web](../../QuicNet.Shared/wwwroot/index.html#L11) · [Inicialización de voz](../../QuicNet.Shared/wwwroot/voice.js#L1149)

## Experimentos sobre geolocalización, historial y empaquetado

**Geolocalización diferida.** En el mismo APK instrumentado alterné tres arranques de servicio con el catálogo inmediato y tres sin tocarlo hasta su primer uso. A los 11 segundos, la mediana bajó de **313 a 254 MiB de PSS**. El salto dentro del constructor pasó de unos 54,5 MiB a unos 8 KiB. El servicio quedó activo en las seis ejecuciones. Para extender ese ahorro con la interfaz abierta, la consulta de ubicación y los metadatos del catálogo deben salir de la respuesta periódica de estado. [Proyección de estado](../../QuicNet.Shared/WebUi/Modules/StatusApiModule.cs#L52)

**Historial con volumen.** Con 1.000 mensajes sintéticos de 24 KiB de texto ASCII cada uno, la lectura inicial del historial añadió unos **45 MiB de memoria administrada** respecto de la misma marca con la base vacía. El servicio lee hasta 1.000 mensajes completos al construirse, mientras que la interfaz ya tiene una API de historial paginado. La caché también participa en la sincronización entre pares y en los adjuntos. La migración debe trasladar esas lecturas a SQLite antes de retirar la cola global. [Carga inicial de chat](../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs#L63) · [Historial paginado](../../QuicNet.Shared/WebUi/ChatHistoryStore.cs#L161)

**Compresión interna de ensamblados.** Comparé dos arranques de cada variante Release, cambiando únicamente `AndroidEnableAssemblyCompression`. Con la configuración actual, Inicio ocupó **464–465 MiB de PSS total**. Sin compresión interna ocupó **499–508 MiB**. El APK pasó de 63,4 a 67,8 MiB. El búfer generado de 81,7 MiB desapareció, pero en el mapa del proceso crecieron el almacén de ensamblados y las regiones del asignador nativo de Android. Conviene conservar la opción actual con este SDK y reducir qué ensamblados y recursos se cargan.

## Orden de implementación

1. **Sacar la geolocalización de la carga base.** Mostrar la ubicación cuando la ficha de contacto o el diagnóstico la pidan. Servir la información del catálogo desde un manifiesto pequeño. En Android, probar los ficheros paginados como recursos independientes con acceso por descriptor a recursos sin compresión ZIP. Los bloques del catálogo pueden conservar su propia compresión. Limitar la caché por bytes y medir cuánto tarda la primera consulta y cuánta RAM retiene. [Acceso por descriptor en Android](https://developer.android.com/reference/android/content/res/AssetManager#openFd(java.lang.String))
2. **Mantener el chat disponible con SQLite como fuente de verdad.** Leer resúmenes e identificadores durante el arranque. Cargar texto por conversación, cursor y presupuesto en bytes. Mantener desde el servicio las escrituras, avisos, recibos, deduplicación, expiraciones y reintentos. Probar la sincronización de contactos, los adjuntos y una base existente antes de reducir la caché a un conjunto pequeño por conversación.
3. **Separar el ciclo de vida de WebView del servicio.** Aprovechar la recuperación del renderizador que ya existe. Probar una liberación tras inactividad o presión de memoria cuando no haya reproducción, captura, selectores o transferencias dependientes de la página. Conservar borradores, ruta y desplazamiento para volver. Medir cuánto se recupera en el proceso principal. Si Chromium sigue siendo el coste dominante, hacer una segunda comparación con una interfaz en otro proceso y una API local de alcance limitado. Una segunda instancia de .NET puede aumentar el pico mientras ambas viven. [Cierre y recuperación de WebView](../../QuicPunch.AndroidProbe/MainActivity.cs#L215)
4. **Cargar herramientas al entrar o aceptar su uso.** Montar solo la vista activa y cargar su JavaScript bajo demanda. Eliminar del arranque las consultas de voz, codec y control remoto. Mantener adaptadores de protocolo pequeños para ofrecer llamadas, disco o QuicWatch desde otro dispositivo sin abrir el menú. Inicializar el motor al autorizar la sesión y cerrarlo al terminar la última operación. La cámara y el micrófono conservan sus permisos y su ciclo de captura.
5. **Reducir las dependencias de arranque antes de cambiar el runtime.** Conservar la compresión actual en el SDK medido y probar un ensamblado geográfico pequeño junto a recursos independientes. Comparar el APK instalado y la descarga comprimida, PSS anónima y mapeada, primer fotograma y disponibilidad del nodo. Probar cualquier cambio de empaquetado en ARM64, incluidas actualizaciones, JNI, interoperabilidad QUIC y serialización con los contratos fuente. Fijar la versión del SDK y guardar los símbolos de cada compilación de pruebas.

## Medición y criterios de aceptación

- Usar la misma compilación Release, versión de WebView, perfil de ejecución y conjunto de datos al evaluar cada cambio. Mantener dos perfiles de datos, uno vacío y otro con historial y adjuntos generados. Aislar WAN, Tor y el servicio sin interfaz. Hacer diez arranques fríos por configuración y comparar mediana, percentil 95 y dispersión.
- Registrar PSS total y por proceso, memoria anónima, memoria mapeada, memoria intercambiada, pico de arranque, tiempo hasta el primer fotograma y tiempo hasta que el nodo puede recibir. Trazar asignaciones nativas con Perfetto y el heap administrado con EventPipe en una compilación de pruebas. Usar DevTools para comprobar DOM, heap JavaScript y peticiones por vista. [Indicadores de arranque de Android](https://developer.android.com/topic/performance/benchmarking/macrobenchmark-metrics) · [Diagnóstico .NET en Android](https://learn.microsoft.com/dotnet/core/diagnostics/dotnet-dsrouter)
- Verificar con dos pares que se pueda recibir un mensaje y una petición con la interfaz cerrada, enviar desde la bandeja de salida, abrir una conexión en ambas direcciones y recuperarse al cambiar de red. Probar llamadas, archivos y vídeo durante el cierre de la interfaz. Repetir estos escenarios en ARM64 físico con Wi-Fi, datos móviles y Doze. Comparar consumo de CPU y batería por separado.
- Guardar un resumen por versión con el dispositivo, el APK, los datos y las condiciones. Incorporar una alerta de regresión al laboratorio cuando haya una línea base física estable. Para un primer presupuesto relativo, investigar cambios repetibles de más del 10 % en PSS del servicio o en latencia de entrega, y recalibrar el umbral con la variabilidad del dispositivo.

```powershell
adb shell dumpsys meminfo -a org.quicpunch.androidprobe
adb shell dumpsys activity services org.quicpunch.androidprobe
adb shell dumpsys batterystats org.quicpunch.androidprobe
```

Los comandos usan el paquete ARM64. En el emulador de la investigación se usó `org.quicpunch.androidprobe.qa`. Las marcas, mapas de memoria y la traza de laboratorio se guardaron como resultados regenerables en `QuicPunch.AndroidProbe/obj/memory-profile`. Los prototipos se construyeron en configuraciones de pruebas. Las mediciones de consumo físico y la cifra final de Release ARM64 requieren un teléfono.
