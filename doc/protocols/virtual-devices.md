# Cámara y micrófono remotos en Windows

En **Llamadas → Usar cámara o micrófono remoto**, elige un contacto de confianza y marca los dispositivos que quieras usar. Ambos equipos deben tener una versión compatible de QuicNet. Puedes usar el móvil como origen sin disponer de cámara ni micrófono en el PC.

| Dispositivo | Requisitos del PC | Qué elegir en la aplicación que recibe la señal |
| --- | --- | --- |
| Cámara | [OBS Studio](https://obsproject.com/) con la cámara virtual registrada y FFmpeg disponible para QuicNet | **OBS Virtual Camera** |
| Micrófono | [VB-CABLE](https://vb-audio.com/Cable/) con **CABLE Input** habilitado para reproducción | **CABLE Output** como micrófono |

QuicNet utiliza los controladores instalados. No instala controladores ni cambia los dispositivos predeterminados. Mantén detenida la cámara virtual dentro de OBS para que QuicNet pueda escribir en ella. Si otra aplicación envía sonido a CABLE Input también se oirá en CABLE Output. Tras instalar un componente, vuelve a abrir el selector.

## Permiso y finalización

- El origen recibe una solicitud para los dispositivos marcados. Puede aceptarla, rechazarla o dejar que caduque tras 45 segundos. El perfil **Administrador** asignado al solicitante en el origen autoriza automáticamente esos dispositivos. Los permisos del sistema operativo siguen siendo necesarios.
- En Android, abre QuicNet para que pueda iniciar la captura. Usa la primera cámara que ofrece el sistema. En Windows, el origen necesita FFmpeg para capturar la cámara. Linux puede enviar el micrófono mediante PulseAudio o PipeWire con compatibilidad PulseAudio.
- La barra de sesión indica quién comparte y qué dispositivos están activos. Pulsa **Detener** en cualquiera de los equipos para terminar. Si la conexión se pierde, vuelve a solicitar acceso. Solo se admite una sesión de dispositivos virtuales a la vez.
- El audio del micrófono viaja separado de la mezcla de llamadas. Silenciar una llamada no detiene la sesión virtual. Android utiliza el mismo servicio de captura para la cámara y la pantalla, por lo que hay que detener una antes de iniciar la otra.

## Transporte y comprobación

El protocolo QUIC `53a27f28-d25a-4633-8e6e-cb9f63610501` tiene un flujo bidireccional propio, sin buzón ni recuperación automática. La apertura permite enviar una solicitud de versión 1 con una máscara de cámara (1), micrófono (2) o ambos (3). El origen valida al solicitante y devuelve un byte de estado. Solo el estado 3 habilita la transmisión. Cada trama contiene un byte de tipo, cuatro de longitud en orden de red y la carga H.264 u Opus. El receptor confirma su presencia cada dos segundos. El emisor interrumpe la captura si pasan nueve segundos sin confirmación o pierde la autorización.

La API local usa `GET /api/voice/virtual-devices/support` para los requisitos y `GET /api/voice/virtual-devices` para el estado. Los comandos POST de esta última ruta requieren CSRF. La solicitud usa `action=request`, `peerId`, `camera` y `microphone`. Para aceptar, rechazar o detener usa `accept`, `deny` o `stop` con el `id` de la sesión. El evento WebSocket `virtual_devices` incluye una revisión para descartar respuestas antiguas.

Ejecuta `./scripts/test.ps1 -Tests virtual-devices,voice-mobility` y `node scripts/test-web.mjs --browser --filter=VirtualDevices`. En Windows con OBS y FFmpeg, definir `QUICNET_TEST_OBS=1` para la primera orden permite publicar imágenes sintéticas en la cámara de OBS, leerlas desde DirectShow y probar la sesión entre dos procesos QUIC. Deja libre la cámara virtual antes de ejecutar esa variante.
