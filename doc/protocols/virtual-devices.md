# Cámara y micrófono remotos en Windows

Desde Android, abre las opciones de un contacto de confianza conectado o el menú **⋯** de la llamada y pulsa **Enviar mi micrófono al PC**. El PC tiene 45 segundos para aceptar y lo hace automáticamente si allí tiene permitido «Prestarte su micrófono». En la aplicación de Windows que vaya a usar el audio, elige **CABLE Output**. Puedes detener el envío desde el mismo menú o desde la notificación de Android.

Durante una llamada, abre **⋯** en la tarjeta de un participante y pulsa **Usar su cámara o micrófono**. El selector se abre con ese contacto seleccionado.

Sin iniciar una llamada, entra en **Llamadas → Ajustes → Audio y dispositivos → Cámara y micrófono virtuales** y elige un contacto de confianza.

Marca la cámara, el micrófono o ambos y pulsa **Solicitar acceso**. Ambos equipos deben tener una versión compatible de QuicNet. Puedes usar el móvil como origen aunque el PC no tenga cámara ni micrófono.

| Dispositivo | Requisitos del PC | Qué elegir en la aplicación que recibe la señal |
| --- | --- | --- |
| Cámara | [OBS Studio](https://obsproject.com/) con la cámara virtual registrada y FFmpeg disponible para QuicNet | **OBS Virtual Camera** |
| Micrófono | [VB-CABLE](https://vb-audio.com/Cable/) con **CABLE Input** habilitado para reproducción | **CABLE Output** como micrófono |

Si falta un componente, pulsa **Instalar** en la fila correspondiente. QuicNet pedirá confirmación y volverá a comprobar los dispositivos al finalizar. La instalación solo está disponible desde la aplicación local de Windows, fuera de sesiones temporales.

- **Cámara.** WinGet instala OBS Studio y, si falta, FFmpeg. Se solicita confirmación por separado para cada programa. Mantén detenida la cámara virtual dentro de OBS para que QuicNet pueda escribir en ella.
- **Micrófono.** QuicNet descarga el paquete oficial de [VB-CABLE de VB-Audio](https://www.vb-cable.com/), comprueba su SHA-256 y abre el asistente de Windows. Autoriza la instalación, pulsa **Install Driver** y reinicia el PC para finalizar. VB-CABLE se financia con donaciones y puedes [contribuir al proyecto](https://vb-audio.com/Cable/). Si ya tienes el controlador, habilita **CABLE Input** en las opciones de sonido y pulsa **Volver a detectar**.

Al iniciar el envío desde el móvil se conserva el micrófono predeterminado de Windows. Si otra aplicación envía sonido a CABLE Input, también se oirá en CABLE Output.

## Permiso y finalización

- El origen recibe una solicitud para los dispositivos marcados. Puede aceptarla, rechazarla o dejar que caduque tras 45 segundos. Si el origen le permite **Usar esta cámara** o **Usar este micrófono**, se autorizan sin preguntar; si deniega alguno de los pedidos, se rechaza. [Permisos](../core/permissions.md). Los permisos del sistema operativo siguen siendo necesarios.
- En Android, abre QuicNet para que pueda iniciar la captura. Usa la primera cámara que ofrece el sistema. En Windows, el origen necesita FFmpeg para capturar la cámara. Linux puede enviar el micrófono mediante PulseAudio o PipeWire con compatibilidad PulseAudio.
- La barra de sesión indica quién comparte y qué dispositivos están activos. En el PC que recibe, pulsa **Configurar** o abre **Configurar cámara y micrófono** en el menú del contacto. Al aplicar los cambios se cierra la sesión virtual y se vuelve a solicitar acceso a los dispositivos elegidos. La llamada continúa. Desmarca ambos para detener la sesión.
- Pulsa **Detener** en cualquiera de los equipos para terminar. Si la conexión se pierde, vuelve a solicitar acceso. Solo se admite una sesión de dispositivos virtuales a la vez.
- El audio del micrófono viaja separado de la mezcla de llamadas. Silenciar una llamada no detiene la sesión virtual. Android utiliza el mismo servicio de captura para la cámara y la pantalla, por lo que hay que detener una antes de iniciar la otra.

## Transporte y comprobación

Para iniciar desde el móvil, la API local acepta `action=share-microphone` y `peerId`. El origen abre el flujo con los bytes `0x82 0x02`. El PC comprueba que puede recibir el micrófono y devuelve 3 si lo autoriza. Solo entonces el móvil pide permiso al sistema, inicia la captura y responde con el estado habitual. Un receptor antiguo cierra el flujo sin abrir ningún dispositivo.

El protocolo QUIC `53a27f28-d25a-4633-8e6e-cb9f63610501` tiene un flujo bidireccional propio, sin buzón ni recuperación automática. La apertura permite enviar una solicitud de versión 1 con una máscara de cámara (1), micrófono (2) o ambos (3). El origen valida al solicitante y devuelve un byte de estado. Solo el estado 3 habilita la transmisión. Cada trama contiene un byte de tipo, cuatro de longitud en orden de red y la carga H.264 u Opus. El receptor confirma su presencia cada segundo.

El micrófono empieza en el flujo, que entienden todas las versiones, y pasa a datagramas cuando llega el saludo del receptor (un datagrama con el byte 1, repetido cada segundo). Así un fotograma grande o una retransmisión no lo retrasan. Va con el mismo formato que la voz de las llamadas y con un resumen de voz (DRED) en paquetes alternos, sin pausas, y el receptor lo reproduce con el mismo búfer adaptativo. Mientras tanto el flujo lleva cada segundo una trama vacía de tipo 4 para mantener la sesión. Por Tor, o con una versión anterior, sigue en el flujo.

 El emisor interrumpe la captura si pasan nueve segundos sin confirmación o pierde la autorización.

La API local usa `GET /api/voice/virtual-devices/support` para los requisitos y `GET /api/voice/virtual-devices` para el estado. Los comandos POST de esta última ruta requieren CSRF. La solicitud usa `action=request`, `peerId`, `camera` y `microphone`. Para aceptar, rechazar o detener usa `accept`, `deny` o `stop` con el `id` de la sesión. El evento WebSocket `virtual_devices` incluye una revisión para descartar respuestas antiguas.

Ejecuta `./scripts/test.ps1 -Tests virtual-devices,voice-mobility` y `node scripts/test-web.mjs --browser --filter=VirtualDevices`. En Windows con OBS y FFmpeg, definir `QUICNET_TEST_OBS=1` para la primera orden permite publicar imágenes sintéticas en la cámara de OBS, leerlas desde DirectShow y probar la sesión entre dos procesos QUIC. Deja libre la cámara virtual antes de ejecutar esa variante.
