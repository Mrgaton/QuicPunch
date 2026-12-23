# QuicNet · Revisión de medios e interfaz

19 de diciembre de 2026 · Árbol de trabajo sobre `98e4be7`, incluidos los cambios locales anteriores. Esta revisión cubre el [plan técnico](plan-tecnico-medios-2026-12-14.md) y el [plan de interfaz](plan-interfaz-flujos-2026-12-14.md). La migración de clientes antiguos mediante una versión puente se mantiene separada.

## Cambios y comprobaciones

| Apartado | Comportamiento en el árbol de trabajo | Evidencia automatizada |
| --- | --- | --- |
| T01, U11 | Cada selector mantiene su última elección confirmada. Se limita la espera y se intenta recuperar el dispositivo anterior. La prueba de micrófono es local y se puede colgar desde los ajustes. | MediaPreferences cubre petición pendiente, 503, refresco fallido, A→B→A y dispositivo retirado. VoiceRoom, native-audio y voice-mobility cubren la llamada y el motor. |
| T02, T04 | Windows guarda los puntos de conexión por rol. Al recibir audio válido se puede usar temporalmente CABLE Output. La restauración respeta los cambios manuales detectados y conserva un registro para recuperar una operación interrumpida. | virtual-devices con dispositivos simulados, comprobación del par y restauración. La elección temporal se desactiva en el selector de micrófono. |
| T03, U10 | El emisor comprueba la confianza y el perfil del solicitante. Se vuelve a comprobar al iniciar y durante el uso. La vista local muestra origen, nivel y miniatura de la sesión activa. | virtual-devices, webui-security y VirtualDevices. Se comprueban la respuesta vacía sin caché fuera de sesión, la recuperación tras una respuesta vacía y la limpieza al detener. |
| T05, U13 | Los avisos explican el resultado por canal. Las preferencias fallidas permiten reintentar. Notificaciones reúne las muestras de sonido y el tono de salida. | notifications, AppBehavior, NotificationDefaults, MobileNotifications y VoiceRoom. |
| T06–T08, U12 | Voz conserva la tasa avanzada. El diagnóstico de vídeo distingue el motor efectivo. Hay preferencias locales y excepciones por transmisión, con recuperación por software en modo automático. | VoiceBitrate, CodecCompatibility, ScreenViewer, FfmpegTuning, native-video, platform-video, screenshare y ffmpeg-screen. |
| T09 | Película es opcional. Se limita la cola comprimida y se ajusta gradualmente el audio de pantalla con la demora observada del vídeo. Se puede volver al directo. | screen-audio, ScreenAudioPlayback, ScreenViewer y RemoteInput. Medición sintética descrita abajo. |
| U01–U05 | El selector de contactos, la edición de la ficha y los flujos de disco conservan la selección y avisan de conflictos. Se puede comenzar por ubicación o persona. | ContactPicker, ContactHome, ContactReview, ContactSignals, SavedPeerEditor, VirtualDisk y virtual-disk. El perfil de prueba de disco verifica primero el rechazo y luego autoriza una identidad temporal. |
| U06–U09 | La prueba de velocidad separa las fases y el detalle del historial. El chat conserva el contexto al conectar y expone reacciones y acciones de archivos. | SpeedTest, ChatConnection, ChatOverview, ChatIsolation, ChatOutbox, ChatSocial, ChatUsability, ChatFileControls y ChatFileTransfer. |
| U14–U15 | Se conserva la imagen anterior ante error. El borrador recupera su contador. Tor permite comparar métodos y cancelar el cambio antes de aplicarlo. | ProfileAvatar, SettingsNavigation, AppBehavior, ConnectionModes y ConnectionSettings. |
| U16–U17 | Un fallo de verificación impide instalar el paquete. La navegación antigua ofrece ir a Llamadas. La vista independiente y el protocolo de QuicWatch siguen separados. | updates, Updates, WorkspaceLayout, PhoneLayout, Responsive, WatchState y WatchRoom. Sin publicación ni instalación. |

## Resultado local

Pasaron 14 suites de C#, 21 de JavaScript y 41 de Chromium, contando una vez cada suite tras las correcciones. La compilación Debug de escritorio terminó sin errores ni avisos. La compilación de pruebas señaló seis avisos de nulabilidad CS8602 en `SecurityDiscoveryTests.cs`.

WinMM devolvió dispositivo ocupado para CABLE In 16ch. Se verificó que la salida predeterminada volvía a aceptar muestras y se omitió la medición continua de ese dispositivo ocupado. El equipo tampoco permitió verificar la aceleración AV1 por D3D11.

## Comparación de la cola de audio de pantalla

[ScreenAudioPlaybackWebTests](../../QuicPunchTests/Tests/ScreenAudioPlaybackWebTests.mjs) simula 30 minutos por margen con PCM a 48 kHz. Una vez por minuto retiene paquetes durante 0,3, 1,3 o 3,3 segundos y los entrega en ráfaga. Cuenta bloques de 10 ms con la reproducción detenida después de la precarga. Los márgenes de 1 y 3 segundos solo se usan para la comparación.

| Margen | Bloques sin reproducción | Tiempo acumulado |
| --- | ---: | ---: |
| 80 ms | 4670 | 46,7 s |
| 1 s | 2580 | 25,8 s |
| 3 s | 310 | 3,1 s |
| 5 s | 0 | 0 s |

Con 5 segundos, el percentil 95 del error de posición de la cola respecto a la secuencia ideal fue de 6,3 ms. El cálculo excluye la captura, la presentación de vídeo y la latencia del dispositivo. Sigue pendiente medir el desfase audiovisual real y contrastarlo con el objetivo de 80 ms.

## Validación pendiente antes del cierre físico

- En Windows, repetir 20 cambios con USB y Bluetooth durante llamada, en reposo y en prueba local. Verificar voz en el otro extremo y capacidad de colgar. Si se reproduce el bloqueo nativo, recoger las pilas de los hilos.
- Registrar los seis dispositivos predeterminados antes y después de instalar o cancelar VB-CABLE, reiniciar, desconectar y cambiar rutas. Repetir con una grabadora y una entrada fija. La observación periódica puede perder un cambio manual que se deshaga entre dos lecturas.
- Verificar permisos reales en Android con los roles invertidos, segundo plano, cámara, micrófono y revocación. Probar avisos audibles, USB físico para disco y versiones nativas de Linux y Android.
- Medir entre dos equipos la sincronía, memoria, cortes, pérdida, cambios de fuente, reconexión y latencia de conversación. Comprobar grupos mixtos y aceleración real por plataforma. Si hay problemas, volver a Equilibrada o al directo.
- Realizar las tareas de aceptación del plan de interfaz con usuarios, tacto y tecnologías de asistencia.
