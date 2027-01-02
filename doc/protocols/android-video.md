# Pantalla Android y cámara

En una llamada, **Compartir pantalla** abre el consentimiento de MediaProjection de Android. Android 14+ permite elegir una aplicación o toda la pantalla. La captura mantiene una notificación con **Dejar de compartir**, usa un servicio `mediaProjection` y no reutiliza permisos entre sesiones. La revocación del sistema o el final de la llamada libera proyección, pantalla virtual, superficie y codificador. La rotación conserva la actividad; Android adapta la región capturada a la superficie del codificador manteniendo la proporción.

MediaCodec produce H264 sobre una Surface, sin leer píxeles por JavaScript ni instalar FFmpeg. La salida Annex B se convierte a NAL con longitud de cuatro bytes y descriptor AVC, usando los mismos paquetes, comprobación del decodificador, consentimiento por contacto y transporte QUIC existentes. La vista previa recibe esos paquetes por el WebSocket local. La cola existente limita el retraso y espera al siguiente fotograma clave cuando descarta fotogramas. Se desactivan B-frames y se solicita un fotograma clave cada segundo. El perfil inicial limita la captura a 1280 × 1280 y hasta 60 FPS. La pantalla incluye vídeo; el audio continúa por el micrófono de la llamada, sin capturar el audio interno de otras aplicaciones.

**Activar cámara** funciona en Windows/WebView2 y Android/WebView con `getUserMedia`, únicamente vídeo. El micrófono sigue perteneciendo al backend de llamadas. Se reutiliza WebCodecs con 720p, 30 FPS y negociación del códec; el selector muestra los dispositivos tras conceder permiso. Android incluye un control frontal/trasera. Los permisos WebView solo se conceden al origen local de QuicNet y requieren permiso Android. La cámara se utiliza con la aplicación visible.

Hay una transmisión de vídeo por emisor: cambiar entre cámara y pantalla detiene y libera la anterior. El byte opcional 11 del mensaje de inicio identifica cámara (`1`); la ausencia identifica pantalla. Los clientes antiguos pueden reproducirla como una pantalla. Los paquetes de vídeo no cambian.

## Cambiar la calidad mientras se comparte

Cambiar el códec, la resolución, los FPS o la tasa, también desde el equipo de un contacto autorizado, sustituye solo el codificador: se conservan el consentimiento y la pantalla virtual. El tamaño elegido es un límite, así que un teléfono vertical a 1440p envía como mucho 2560 píxeles de alto y nunca amplía su pantalla.

Una pantalla virtual solo entrega fotogramas cuando cambia algo. Sin más, una pantalla quieta se quedaría con la primera imagen del codificador, que es la menos nítida. Por eso se pide a MediaCodec que repita el último fotograma tras 100 ms sin cambios ([`repeat-previous-frame-after`](https://developer.android.com/reference/android/media/MediaFormat#KEY_REPEAT_PREVIOUS_FRAME_AFTER)): las repeticiones afinan la imagen. FFmpeg no expone esa clave; la añade `native/media/patch_ffmpeg.py`.

## Al apagar la pantalla

Desde Android 15 QPR1, el sistema [termina la captura cuando el teléfono se bloquea](https://developer.android.com/media/grow/media-projection). Apagar la pantalla no la corta por sí solo, pero el botón de encendido suele bloquear al instante. QuicNet avisa con «Pantalla en pausa» y vuelve a pedir el consentimiento al abrir la aplicación con el teléfono desbloqueado. Una aplicación no puede concederse una excepción. La persona sí puede evitar el corte:

- **Retrasar el bloqueo.** En los ajustes de bloqueo del teléfono, desactiva que el botón de encendido bloquee al instante y elige un margen mayor. Durante ese margen, cualquiera que coja el teléfono puede usarlo.
- **Eximir solo a QuicNet.** Con la depuración USB activada, `adb shell appops set org.quicpunch.androidprobe PROJECT_MEDIA allow`. Se deshace con `default` en lugar de `allow`. Con este permiso Android puede dejar de mostrar su consentimiento, también cuando la captura la pide un contacto autorizado: revisa antes quién tiene permiso para ver la pantalla.

Las excepciones están en [`MediaProjectionStopController`](https://github.com/aosp-mirror/platform_frameworks_base/blob/main/services/core/java/com/android/server/media/projection/MediaProjectionStopController.java); el fabricante puede cambiarlas. Con la pantalla apagada no hay imagen nueva que enviar.

## Verificación

- Compilar el proyecto Android real para verificar manifiesto y wrappers Java, además del proyecto de pruebas de escritorio.
- `dotnet QuicPunchTests/bin/Test/net11.0/QuicPunchTests.dll --test-platform-video`: SPS/PPS, configuración AVC, NAL, entradas malformadas y fotograma H264 sintético real. Genera `.artifacts/android-video-fixture.json` para la prueba de navegador.
- `--test-screenshare`: transmisión QUIC, incluida la identificación de cámara.
- `--test-aot-json`: contratos compartidos sin reflexión.
- `node QuicPunchTests/Tests/CameraBrowserTests.mjs`: cámara sintética en escritorio/móvil, dispositivos, frontal/trasera, permisos denegados, vista previa, selección del camino MediaProjection y limpieza. Nunca accede a cámaras ni pantallas reales. La prueba H264 indica explícitamente si Chromium carece de decodificador; `QUICNET_REQUIRE_H264=1` exige esa prueba.
- `node QuicPunchTests/Tests/ScreenCaptureBrowserTests.mjs`: regresión del capturador WebCodecs existente.

La autorización MediaProjection, los codificadores del fabricante y la reproducción entre un teléfono físico y Windows requieren una prueba en esos dispositivos. Una compilación o una cámara sintética no verifican ese recorrido físico.

Referencia de permisos y ciclo de vida: [Android MediaProjection](https://developer.android.com/media/grow/media-projection).
