# Auditoría funcional y de experiencia de QuicNet 1.1.26

20 de noviembre de 2026 · Compilación 29 · Código local basado en `d7abdf2`, incluidos los cambios que ya estaban en la copia de trabajo.

En Windows, QuicNet abrió todas las secciones principales y permitió guardar el perfil, consultar actualizaciones, enviar una notificación de prueba y reproducir un MP4 en una sala propia. Los fallos más relevantes fueron la pérdida de bloques de audio en WinMM y el salto del vídeo ampliado en pantalla completa. La prueba de calidad de red por datagramas falló dos veces en su preparación. La VPN automática falló en la primera ejecución y superó la segunda.

En Android, la APK ARM64 se instaló, pero el traductor ARM64 de las imágenes x86-64 provocó un cierre durante el arranque en Android 15 y 16. El recorrido de interfaz móvil se realizó también en Chrome dentro del emulador Android 15, conectado al servidor de prueba de Windows. Ese recorrido sí permitió evaluar el diseño móvil con datos reales del servidor, mientras que las funciones nativas de la APK quedaron bloqueadas.

## Hallazgos técnicos

### 1. La APK se cierra al arrancar en el emulador x86-64 · Bloqueante en este entorno

**Reproducción.** Instalar la APK ARM64 y abrirla en una imagen Google APIs x86-64 con traducción ARM64. El binario Debug falló en API 35 y 36. La compilación Release local, firmada para pruebas, también falló en API 35 con los permisos concedidos. En API 36 se observó el diálogo de micrófono antes del cierre.

**Impacto.** El usuario vuelve a la pantalla anterior o al lanzador, sin poder llegar a Contactos. En este PC bloquea la validación de mensajes, llamadas, archivos y el resto de flujos nativos de Android.

**Causa observada.** `SIGABRT` en `Arm64WriteToFpsr` de `libndk_translation.so`, con `libcoreclr.so` ARM64 en la pila. Las dos variantes de compilación reproducen la misma firma. Falta una ejecución comparable en un dispositivo ARM64 para atribuir el alcance a esa arquitectura. La prueba con Mono quedó descartada por el SDK de .NET 11, que devolvió `NETSDK1242`. Las imágenes API 36.1 y 37 ensayadas por separado reiniciaban `surfaceflinger` antes de ofrecer una sesión estable para instalar la app. [Documentación de Google sobre la traducción de binarios ARM](https://android-developers.googleblog.com/2020/03/run-arm-apps-on-android-emulator.html)

**Criterio de corrección.** Verificar tres arranques en frío hasta que Inicio responda, con permisos concedidos y denegados. Repetir con ARM64 nativo y con una imagen x86-64 soportada o una APK x86-64 de pruebas, incluidas sus bibliotecas nativas.

### 2. WinMM pierde bloques al reproducir audio continuo · Alta

**Reproducción.** Ejecutar `--test-native-audio` en este Windows. Falló dos veces, a los 6,4 y 7,9 s, con `Continuous 10ms WinMM playback dropped audio.` La prueba breve de arranque sí completó sus búferes de silencio.

**Impacto.** Existe riesgo de cortes o chasquidos durante audio continuo en este equipo. La prueba detectó pérdida en el backend. Queda pendiente cuantificar la frecuencia y escuchar una llamada real.

**Causa observada.** El backend descarta muestras cuando todos los búferes están ocupados y también registra errores de envío. La aserción agrupa los descartes y los errores de reproducción, por lo que falta registrar qué condición concreta disparó cada fallo y si depende del dispositivo predeterminado o del controlador. [Prueba](../../../QuicPunchTests/Tests/NativeAudioServiceTests.cs#L290) · [Backend WinMM](../../../QuicPunch/Audio/WindowsWaveAudioBackend.cs#L413)

**Criterio de corrección.** Reproducir audio continuo sin descartes con salida predeterminada y otra salida activa. Registrar los errores de `waveOutWrite`, la ocupación de búferes y los intervalos de entrega.

### 3. El contenido ampliado salta al ocultarse los controles de vídeo · Alta

**Reproducción.** En `VoiceFullscreenBrowserTests`, ampliar y desplazar una transmisión en pantalla completa, pasar de 360 × 844 a 844 × 390 y esperar a que desaparezca la barra. La misma aserción falló en la tanda completa y en una repetición independiente. En la segunda ejecución, una coordenada de la imagen pasó de −76 a −117, un desplazamiento de 41 px CSS.

**Impacto.** Se mueve la región que la persona estaba inspeccionando. En una pantalla compartida puede hacer que pierda de vista el texto o el elemento ampliado justo al quedarse quieta.

**Causa observada.** La geometría enviada al visor cambia al pasar de controles visibles a inactivos. El recorte sí debe ampliarse, pero el fotograma debe conservar su desplazamiento y escala. El cálculo que ajusta el encuadre y el que aplica el recorte son los puntos de diagnóstico. La prueba usa la interfaz real de Chromium con un visor nativo simulado. [Prueba](../../../QuicPunchTests/Tests/VoiceFullscreenBrowserTests.mjs#L159) · [Geometría del visor](../../../QuicNet.Shared/wwwroot/native-video.js#L39)

**Criterio de corrección.** Después de ampliar, desplazar o rotar, ocultar y volver a mostrar la barra conservando las coordenadas del fotograma. Solo debe variar la región visible.

### 4. La prueba de velocidad no completa la validación de calidad por datagramas · Media

**Reproducción.** Ejecutar `--test-speedtest` en Windows. Falló dos veces, a los 32,0 y 31,4 s, al habilitar datagramas para las sondas de calidad. En la misma suite pasaron subida, bajada, bidireccional, fases completas, cancelación, historial y alternativa mediante flujo fiable. La prueba independiente de datagramas del transporte nativo también pasó.

**Impacto.** Queda sin validar de extremo a extremo la ruta de pérdida y latencia por datagramas que acompaña a la medición de velocidad. Los datos disponibles apuntan a la preparación de la suite con `System.Net.Quic`, por lo que todavía no demuestran un fallo de todas las mediciones en producción.

**Causa observada.** Tras la conexión de calentamiento, `EnableDatagramsOnConfigurationCache()` devuelve falso en ese camino de prueba. [Prueba y preparación](../../../QuicPunchTests/Tests/SpeedTestTests.cs#L328)

**Criterio de corrección.** Ejecutar el escenario de calidad sobre el transporte de producción y comprobar que distingue medición por datagramas, alternativa fiable y ausencia de datos.

### 5. La VPN automática puede quedar establecida sin que llegue el primer tráfico · Media, intermitente

**Reproducción.** Ejecutar `--test-vpn-orchestration`. En la primera corrida se abrió la sesión de VPN sobre QUIC y se verificó el permiso. El paquete IPv4 esperado no alcanzó el adaptador de prueba antes del plazo. La suite terminó a los 29,7 s. La repetición pasó en 23,9 s.

**Impacto.** Según el primer resultado, el usuario puede ver la conexión establecida y seguir sin poder acceder al otro equipo. Ocurrió en una integración con QUIC real y adaptadores de prueba. Falta confirmarlo con tráfico sobre Wintun en una sesión elevada.

**Causa observada.** El registro contiene un fallo de escritura en un flujo QUIC y acceso a un objeto ya liberado durante la ejecución fallida. La relación causal y el orden entre aceptación, conexión del adaptador y escritura aún requieren instrumentación. [Prueba de entrega IPv4](../../../QuicPunchTests/Tests/VpnOrchestrationTests.cs#L170)

**Criterio de corrección.** Repetir inicio simultáneo y reconexiones, midiendo desde la aceptación hasta el primer IPv4 recibido. Verificar que la interfaz refleja cuándo el túnel está listo para tráfico.

### 6. La prueba de transferencia Tor puede elegir un tercero · Media para la fiabilidad de QA

**Reproducción.** Iniciar `--test-tor` con descubrimiento WAN activo y otros procesos QuicNet al alcance. Dos procesos de prueba completaron el arranque de Tor y la conexión inicial al servicio onion. La prueba eligió después al primer interlocutor con un cifrador disponible. En dos ejecuciones eligió a otro interlocutor, mostró que su identidad Tor no coincidía con la esperada y aun así intentó abrir la sesión. El otro interlocutor rechazó el protocolo.

**Impacto.** La suite da un fallo que no permite concluir si la transferencia Tor funciona. También mezcla sesiones de diagnóstico con contactos que están fuera del caso.

**Causa observada.** La selección usa `FirstOrDefault(p => p.PeerCipher != null)`. La comparación con el identificador esperado se registra, pero la prueba continúa cuando es falsa. Al aislar WAN y filtrar por los dos identificadores Tor se verificó el enlace correcto. La suite todavía recibió `Authorized: False, HandlerFound: True` al abrir su protocolo personalizado. Confía en los certificados, pero carece de un paso que otorgue permiso a esa sesión concreta. Aislar el descubrimiento, comprobar las identidades y conceder el permiso explícito al nodo de prueba. [Selección de contactos de la suite](../../../QuicPunchTests/Tests/TestTorFileShare.cs#L112) · [Autorización de sesiones](../../../QuicPunch/QuicPunch.cs#L86)

**Comprobación aislada.** En una copia temporal de la suite, con WAN desactivado, identidades fijadas y autorización limitada al nodo de prueba esperado, se transfirieron **102.400 bytes** con SHA-256 coincidente y se recibió un datagrama virtual por Tor. La ejecución tardó 68,9 s, incluidos 45 s de espera programada para que se propagara el servicio onion.

## Hallazgos de interfaz y facilidad de uso

### 7. Android pide micrófono antes de que el usuario inicie una llamada · Media

En la primera apertura de la APK Debug de API 36, el primer aviso del sistema fue «Allow QuicNet to record audio?». Todavía no se había hecho nada que usara el micrófono. `OnCreate` solicita micrófono y notificaciones si faltan. Esto añade fricción a quien solo quiere mensajería y no da contexto para decidir. Solicitar micrófono desde una llamada, nota de voz o prueba de audio. Solicitar notificaciones al configurar avisos, con una explicación previa y una ruta de recuperación tras denegarlas. [Código de arranque](../../../QuicPunch.AndroidProbe/MainActivity.cs#L160)

### 8. Actualizaciones puede mostrar dos «últimas versiones» y mezcla idiomas · Media

En el perfil de prueba se veían a la vez la instalada **1.1.26, compilación 29**, la publicada **1.1.25, compilación 28** y «Tienes la última versión». La ausencia de una actualización posterior es coherente. La frase da a entender que instalada y publicada son la misma. Además, con la página en español, WebView2 mostraba «11/20/2026, 8:39:04 AM». El formateo toma la configuración del motor al llamar a `toLocaleString()` sin idioma. Distinguir «Instalada» de «Última publicada en Estable», usar «No hay una actualización posterior» para ese estado y formatear la fecha en el idioma de la interfaz. [Captura móvil](capturas/emulador-chrome-settings.png) · [Código del formateo](../../../QuicNet.Shared/wwwroot/updates.js#L64)

### 9. Disco virtual explica el requisito y deja al usuario sin un camino directo · Media

Al abrir Disco virtual sin contactos autorizados, «Compartir archivos» y «Activar recepción · 24 h» están deshabilitados. El texto pide añadir un contacto y autorizarlo «en Contactos», pero queda como párrafo, sin un enlace al flujo concreto. «Ver mis carpetas» permite consultar un estado vacío que vuelve a remitir al propietario, incluso al elegir «Este dispositivo». Es fácil interpretar que el propio equipo no puede compartir. Añadir acciones contextuales para añadir o autorizar un contacto, y explicar desde dónde se comparte cuando el equipo seleccionado es el propio. [Captura](capturas/windows-disk.png) · [Vista](../../../QuicNet.Shared/wwwroot/views/virtual-disk.html)

### 10. El estado inicial de Mensajes compite consigo mismo · Baja

En escritorio, la lista ofrece «Nueva conversación» y explica cómo elegir un contacto. En paralelo, el panel vacío repite la invitación a empezar y ofrece «Añadir un contacto». Con cero contactos autorizados, «Nueva conversación» abre otro selector vacío y desde allí vuelve a ofrecer añadir un contacto. El contenido ocupa dos áreas con instrucciones parecidas y crea un paso extra en el primer uso. Mostrar «Añadir un contacto» como acción dominante con cero contactos. Pasar a «Nueva conversación», búsqueda e historial en cuanto exista un contacto elegible. [Captura](capturas/windows-chat.png)

### 11. Llamadas reserva una barra de controles completa antes de conectar · Baja

En Chrome del emulador, a 412 px CSS de ancho, el estado sin llamada incluye una columna fija con micrófono, audio, cámara, pantalla, ajustes y el botón rojo de salida. Cámara, pantalla y salida aparecen deshabilitados. La columna resta espacio al contenido y el texto «La cámara y la pantalla las activas tú» puede llevar a buscar un control todavía inactivo. Conservar acceso a ajustes, y mostrar los controles de sesión al conectar o acompañar los deshabilitados de una condición visible y accesible. [Captura](capturas/emulador-chrome-calls.png)

### 12. Las categorías del menú de escritorio quedan demasiado pequeñas · Baja

En la ventana de Windows, los rótulos «Tu espacio» y «Herramientas» se mostraron a **9 px CSS**, en mayúsculas y con espaciado entre letras. Ayudan a localizar grupos de acciones, pero cuesta distinguirlos de un vistazo a tamaño normal. Darles un tamaño más legible o simplificar la agrupación y comprobar cómo se lee con escalado del sistema. [Captura](capturas/windows-settings.png)

## Rendimiento observado

| Medición | Resultado | Interpretación |
| --- | --- | --- |
| Carga local de 13 rutas y subsecciones en WebView2, a 1304 × 821 px CSS | HTTP 200 en todas. `DOMContentLoaded` entre **54 y 131 ms**, media de **77 ms**. | La carga del documento no mostró un cuello de botella local. La medición se hizo con el proceso activo, sin cronometrar el arranque en frío. |
| Carga local de 8 rutas en Chrome del emulador, a 412 × 786 px CSS | HTTP 200 en todas. `DOMContentLoaded` entre **375 y 467 ms** en la pasada final. Sin desbordamiento horizontal del documento. | Tiempo del navegador Android y del backend Windows en este equipo. La APK nativa quedó fuera de esta medición. |
| Ver juntos en Windows, MP4 H.264 generado para la prueba | La sala aceptó un vídeo de 8 s. La reproducción avanzó **1,51 s** tras aproximadamente 1,5 s de espera y el anfitrión pudo cerrar la sala vacía. | Validación local de creación, apertura por ruta y reproducción. Queda pendiente medir el desfase entre dos dispositivos. |
| Vídeo nativo en Windows | Pasó decodificación H.264, HEVC, VP9 y AV1. La ruta D3D11 para AV1 registró un fallo de aceleración en este equipo. | La decodificación disponible pasó. Falta medir CPU, fotogramas perdidos y latencia de AV1 cuando la aceleración no está disponible. |

## Cobertura por función

| Área | Verificado en Windows y pruebas automatizadas | Límite de la comprobación |
| --- | --- | --- |
| Inicio, invitaciones, presencia, identidad y confianza | Inicio y filtros visibles. Apertura de «Mi código», Escape y retorno del foco. Suites de invitaciones, revisión, presencia, certificados, historial y reconexión. | Sin pareja Windows–Android y sin intercambio con un contacto personal. |
| Mensajes y adjuntos | Selector real sin contactos. Suites de chat, borradores, formato, búsqueda, emoji, bandeja de salida, lectura multimedia, recepción, aislamiento, transferencias vacías y reanudación. Transferencias de integración sobre QUIC. | Sin mensajería, notas de voz o transferencia de archivos entre la APK y Windows. |
| Llamadas, micrófono y cámara | Selector, retorno de foco y ajustes de dispositivos en WebView2. Pruebas de Opus, recuperación de voz, audio nativo y compatibilidad de cámara. | Sin llamada real con otro equipo ni captura física evaluada. El fallo recurrente de WinMM se detalla arriba. |
| Compartir pantalla y control remoto | Pruebas de captura, FFmpeg, audio de pantalla, ajustes del visor y flujo de consentimiento de control remoto. | Sin sesión real de teclado, ratón o portapapeles entre equipos. |
| Ver juntos | Sala real propia con archivo H.264 reproducido. Pruebas de estado de sala, UI y fiabilidad de medios locales. | Sin sincronización, invitaciones ni saltos de reproducción medidos entre dos equipos. |
| Red privada | Restablecimiento de MTU a 1420 desde la interfaz. Pruebas de políticas, broker, orquestación y permisos. | Sin instalación elevada de Wintun ni tráfico con un segundo equipo. |
| Velocidad | Selección real de modo y duración. Pruebas de subida, bajada, cancelación e historial sobre canales locales. | Queda pendiente la ruta integrada de calidad mediante datagramas y la prueba entre dispositivos. |
| Disco virtual | Sección real, estado sin autorizaciones y consulta de carpetas propias. Suites de disco, concesión de carpetas y transferencias. | Sin montaje WebDAV, diálogo de exploración elevado o acceso cruzado entre aplicaciones instaladas. |
| Perfil, notificaciones y aplicación | Nombre guardado y persistente al recargar, confirmación `Prueba enviada`, páginas de presencia, avisos y segundo plano; suites de avatar y comportamiento. | Sin comprobar recepción visible en el centro de notificaciones, inicio con el sistema, suspensión o notificaciones Android con pantalla apagada. |
| Conexión, WAN, Tor y diagnóstico | Estado WAN, opciones Tor, telemetría, mapeos STUN/NAT, registro y suites de descubrimiento, IPv6, recuperación y QUIC nativo. Dos servicios onion reales transfirieron un flujo y un datagrama virtual en la variante aislada de la suite. | Sin matriz real de redes domésticas, móviles, NAT y VPN. |
| Actualizaciones | «Buscar ahora» devolvió «Al día». Pruebas de lógica de actualizaciones y de la interfaz. | Sin aplicar una actualización del EXE o de una APK con la firma de publicación. |
| Android | Compilaciones locales Debug y Release instaladas. Chrome del emulador recorrió Inicio, Mensajes, Llamadas, Ver juntos, Red privada, Velocidad, Disco virtual, Actualizaciones y el menú Más. | Cierre nativo antes de completar el arranque. Quedaron pendientes WebView de la APK, teclado y botón Atrás nativos, selector de archivos, notificaciones, VPN, cámara, micrófono, servicios en segundo plano y comunicación Windows–Android. |

## Entorno y evidencia

- Suites originales de navegador y web: **55/56** en Chromium y **21/21** en Node. Suites .NET: **53/57** en la primera ejecución de cada una. La suite de cascada Tor registró un caso omitido. La VPN automática se recuperó en la repetición. Velocidad, audio y la selección del interlocutor Tor fallaron de nuevo.
- Windows x64 con .NET 11.0.100. Revisé el ejecutable local con `--release-smoke-test` y usé una variante de la ventana Photino/WebView2 con un perfil aislado. La variante redirigía la carpeta del perfil y omitía la escritura del registro de protocolo `qp:` y la aplicación del inicio automático al arrancar. La compilación de escritorio verificada usaba JIT.
- Android Emulator con WHPX, imágenes Google APIs x86-64 con ABI traducida `arm64-v8a`, perfil Pixel 6 y Android 15/16. La comparación móvil en Chrome usó el servidor real de la instancia Windows a través de un puente ADB local. Los casos de navegador automatizados emplearon sus propios datos y simulaciones.
- El recorrido se hizo sobre el estado local del código. La revisión visual y funcional no empleó la identidad de publicación ni requirió aplicar actualizaciones o elevar la instancia de escritorio.
- [Resultados de las suites y extractos de diagnóstico](RESULTADOS.txt) · [Capturas de Windows y Chrome en el emulador](capturas/)

### Comandos de reproducción desde la raíz del proyecto

```powershell
./scripts/test.ps1 -Tests native-audio,speedtest,vpn-orchestration
./scripts/test.ps1 -Browser -BrowserFilter VoiceFullscreen
./scripts/test.ps1 -Web -Browser
dotnet build QuicPunch.AndroidProbe/QuicPunch.AndroidProbe.csproj -c Debug
dotnet build QuicPunch.AndroidProbe/QuicPunch.AndroidProbe.csproj -c Release -p:AndroidPackageFormats=apk
```
