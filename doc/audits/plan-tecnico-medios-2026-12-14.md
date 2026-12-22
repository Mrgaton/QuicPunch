# QuicNet · Plan 1 de 2 · Estabilidad, permisos y medios

14 de diciembre de 2026 · [Plan 2 de interfaz y flujos](plan-interfaz-flujos-2026-12-14.md) · [Mapa de desarrollo](../architecture/development-map.md)

**Objetivo común.** Poder elegir una persona o dispositivo, iniciar una tarea y detenerla sin perder el control de la aplicación ni alterar el equipo de forma inesperada. La opción habitual debe funcionar con pocos pasos. La configuración avanzada debe seguir disponible donde cambie el resultado.

**Primera entrega recomendada.** Resolver T01 y T02 antes de activar cambios automáticos del micrófono. Si falla el cambio de audio, tiene que seguir siendo posible colgar, recuperar la salida y hablar. T03 se puede abordar en paralelo. T04 depende de los tres.

## Estado de la implementación

Consulta la [revisión del 19 de diciembre](estado-medios-interfaz-2026-12-19.md) para ver los cambios, las pruebas y qué falta validar. Las casillas conservan el orden del plan original.

El diagnóstico de cada apartado describe el punto de partida. Los cambios están en el árbol de trabajo. Este plan se mantiene como guía de aceptación.

- **T01 a T04.** El cambio de dispositivo tiene un plazo de espera y muestra si falla. La instalación conserva las entradas y salidas de Windows. Al recibir audio se puede usar el micrófono virtual como entrada temporal. El emisor consulta los permisos del administrador y mantiene los permisos del sistema.
- **T05 y T06.** Hay muestras de sonido, motivos de silencio y perfiles de voz con ajuste avanzado. El límite de voz elegido se guarda aparte del utilizado durante la llamada.
- **T07 a T09.** La selección automática considera compatibilidad y aceleración. Se puede ajustar la recepción por vídeo y volver al directo. Película añade cinco segundos de margen al vídeo y al audio compartido, con un límite de memoria.

Queda por validar con equipos físicos la instalación y retirada del dispositivo virtual, la desconexión y los cambios manuales de ruta, incluyendo Bluetooth. También hace falta una sesión prolongada entre dos equipos para valorar la sincronía y la recuperación ante cortes.

## Cómo usar los dos planes

Cada casilla es una unidad de trabajo independiente. Abrir un cambio por casilla, reproducir antes, añadir una prueba que detecte el fallo, implementar y registrar la evidencia de cierre. Los números U remiten al plan de interfaz. P0 bloquea una tarea esencial o afecta al sonido del sistema. P1 afecta al uso habitual. P2 amplía capacidades o mejora la presentación. Las prioridades y umbrales son propuestas de este informe.

| Orden | Trabajo | Prioridad | Requisito y consumidor |
| --- | --- | --- | --- |
| [ ] T01 | Recuperar el control al cambiar audio | P0 | Independiente · U11 |
| [ ] T02 | Proteger el sonido al instalar VB-CABLE | P0 | Independiente · U10 |
| [ ] T03 | Verificar la aceptación de administradores | P1 | Independiente · U04, U10 |
| [ ] T04 | Usar el micrófono remoto como predeterminado temporal | P1 | T01–T03 · U10 |
| [ ] T05 | Distinguir prueba de sonido, entrega y silencio | P1 | T01 para probar salidas · U13 |
| [ ] T06 | Simplificar la calidad de voz | P2 | U11 |
| [ ] T07 | Automatizar aceleración y selección de códec | P1 | U12 |
| [ ] T08 | Dar al receptor control sobre la reproducción | P1 | U12 · reutilizar T07 |
| [ ] T09 | Reproducción diferida para películas | P2 | T07–T08 · U12 |

**Base de la revisión.** Árbol de trabajo sobre `d36e40e`, incluidos los cambios locales existentes. «Verificado» identifica código inspeccionado o una comprobación que se describe. «Comunicado» recoge la incidencia observada por el usuario. Las hipótesis requieren reproducción. No se modificaron controladores, permisos, preferencias ni dispositivos reales. Estos planes describen trabajo pendiente.

## T01 · El cambio de micrófono o salida deja la aplicación bloqueada

**Comunicado.** Al cambiar ambos dispositivos se quedan en gris, sin resultado ni error. El usuario también observó una congelación completa.

**Verificado.** [setDevice en voice.js](../../QuicNet.Shared/wwwroot/voice.js) deshabilita el selector hasta terminar el envío y el refresco. En error espera otra consulta antes de mostrarlo. [QP.api](../../QuicNet.Shared/wwwroot/app.js) pone 15 s a lecturas ordinarias y el POST de dispositivo carece de plazo propio. En Chromium, con dos opciones ficticias por selector y ambas respuestas retenidas, los dos seguían bloqueados tras 16,2 s. Al devolver 503 se habilitaron. El navegador seguía atendiendo consultas.

[VoiceApiModule](../../QuicNet.Shared/WebUi/Modules/VoiceApiModule.cs) abre el dispositivo si hay llamada o prueba de retorno. [NativeAudioService](../../QuicPunch/Audio/NativeAudioService.cs) invoca el cambio y notifica bajo `_stateLock`. Ya intenta recuperar el anterior en ciertos fallos. [WindowsWaveAudioBackend](../../QuicPunch/Audio/WindowsWaveAudioBackend.cs) tiene cierres y reinicios síncronos. Una espera del controlador, una contención entre hilos y una respuesta HTTP perdida son hipótesis distintas.

1. **Aislar.** Registrar un identificador efímero y tiempos de envío, recepción, espera del bloqueo, parada, apertura, notificación y refresco. Separar ausencia de respuesta, bloqueo del hilo de interfaz y bloqueo nativo. Capturar pilas locales si se reproduce. Sin audio, nombres ni identificadores persistentes en el registro.
2. **Proteger la interfaz.** Un estado por entrada y salida con valor confirmado, solicitado y revisión. Mostrar «Cambiando…» en la fila. Proponer un límite inicial de 8 s, ajustable tras medir. Al vencer, liberar el control, indicar «No se pudo confirmar el cambio» y consultar el estado efectivo con plazo propio. Mostrar el error antes de recargar la lista. Ignorar respuestas antiguas.
3. **Proteger el motor.** Serializar transiciones incompatibles, acortar las secciones bloqueadas y notificar después de liberar el bloqueo. Mantener el recurso anterior hasta confirmar el nuevo cuando el controlador lo permita. Si exige cierre previo, restaurar al fallar e informar por separado si la restauración falla. Un aborto HTTP no cancela necesariamente WinMM. Evitar reaperturas concurrentes y liberar búferes solo cuando termine su uso. Si la llamada nativa se atasca de forma reproducible, aislarla en un proceso recuperable antes de declarar resuelto el bloqueo.
4. **Conciliar.** Al volver una respuesta tardía, comprobar el dispositivo real y aplicar solo la última intención válida. Distinguir «preferencia guardada» en reposo de «dispositivo funcionando» tras comprobar captura o reproducción. Mantener accesibles colgar, detener la prueba y volver al predeterminado.

**Cierre.** Automatizar POST pendiente, 503, refresco fallido, cambio A→B→A y dispositivo retirado. Probar en Windows con auriculares USB y Bluetooth, en reposo, llamada y prueba de retorno. Durante 20 cambios seguidos deben seguir respondiendo chat y colgar, sin duplicar flujos. Verificar que se oye y se recibe voz en el otro extremo. El caso web y el bloqueo nativo se cierran con evidencias separadas.

## T02 · Instalar el controlador sin perder el sonido de Windows

**Comunicado.** Tras instalar VB-Audio, el usuario perdió escucha y voz. **Verificado.** [El instalador](../../QuicNet.Shared/Video/WindowsVirtualDeviceInstaller.cs) valida el paquete y lanza el asistente externo. No se ha identificado una orden de QuicNet que cambie el predeterminado. [Windows puede volver a elegir el dispositivo al cambiar los disponibles](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/default-audio-endpoint-selection). Medir antes de atribuir la causa.

[WindowsVirtualDevices](../../QuicNet.Shared/Video/WindowsVirtualDevices.cs) envía muestras a `CABLE Input`. [VB-Audio documenta](https://vb-audio.com/Cable/) que ese extremo es de reproducción y `CABLE Output` es el que las aplicaciones leen como micrófono. El filtro `!IsDefault` excluye la entrada sintética «default» de WinMM. Los dispositivos numerados aparecen con ese indicador a falso incluso cuando Windows usa uno de ellos.

1. Crear un adaptador de audio Windows que lea por usuario los identificadores estables de captura y reproducción en los roles consola, multimedia y comunicaciones. Usar [GetDefaultAudioEndpoint](https://learn.microsoft.com/en-us/windows/desktop/api/Mmdeviceapi/nf-mmdeviceapi-immdeviceenumerator-getdefaultaudioendpoint) y observar [OnDefaultDeviceChanged](https://learn.microsoft.com/en-us/windows/win32/api/mmdeviceapi/nf-mmdeviceapi-immnotificationclient-ondefaultdevicechanged). Evitar índices WinMM para restaurar tras enchufar o reiniciar.
2. Antes de abrir el instalador, guardar una instantánea local por operación, fuera de cachés. Detectar instalación ya existente y respetar a quien ya usaba el cable. Mantener verificación del paquete y elevación limitada al asistente. Explicar el posible cambio y ofrecer abrir Sonido si hace falta.
3. Volver a enumerar tras salida, cancelación, error y reinicio pendiente. Comparar por rol al estabilizarse los dispositivos. Si un rol saltó al cable recién instalado, el anterior sigue disponible y la operación es inequívoca, restaurarlo y verificarlo. Ante cambios manuales o ambiguos, mostrar ambos nombres y pedir elección. Nunca adivinar el dispositivo original.
4. **Requisito de viabilidad para T02 y T04.** Validar aparte una vía de escritura compatible con las versiones de Windows y Native AOT admitidas. Las interfaces citadas sirven para leer y observar. Si la escritura no es fiable, abrir Sonido con instrucciones concretas, verificar al regresar y dejar explícitamente pendiente la automatización. No escribir en el registro para simular una selección.
5. Para instalaciones previas sin instantánea, ofrecer «Comprobar sonido», elegir altavoces y micrófono físicos y probar cada uno. No iniciar una sesión al instalar.

**Cierre.** En Windows limpio y en un equipo con VB-CABLE previo, registrar seis valores antes y después de instalar, cancelar, reiniciar y desconectar el USB. Comprobar reproducción en otro programa y voz en QuicNet. Conservar elecciones deliberadas, detectar el cable aunque sea el predeterminado y no volver a ofrecer instalación si ya está instalado.

## T03 · Autorización del dispositivo que comparte

**Verificado.** [VirtualDeviceHandler.ServeAsync](../../QuicNet.Shared/Protocols/VirtualDeviceHandler.cs) comprueba confianza y consulta el perfil del certificado del solicitante en el dispositivo que comparte. Un administrador entra en `starting`. El resto espera en `pending` hasta 45 s. [virtual-devices.js](../../QuicNet.Shared/wwwroot/virtual-devices.js) abre el diálogo para solicitudes entrantes pendientes. [La suite actual](../../QuicPunchTests/Tests/VirtualDeviceTests.cs) incluye un administrador con ambos recursos. **Pendiente** localizar por qué apareció una petición en el caso comunicado.

| El PC pide al móvil | Resultado esperado |
| --- | --- |
| El móvil reconoce al PC como administrador | Sin confirmación de QuicNet. Indicador y «Detener» en el móvil |
| Solo el PC reconoce al móvil como administrador | El móvil decide si permite el acceso |
| Contacto de confianza ordinario | Aceptar, rechazar o caducar. Sin captura previa |
| Se retira la confianza o el perfil que habilitó el acceso automático | Interrumpir la sesión afectada y liberar recursos |
| El sistema exige permiso, primer plano o desbloqueo | Explicar la acción local necesaria y permitir cancelar |

1. Reproducir con dos instalaciones y roles invertidos, tras guardar, reiniciar y reconectar. Distinguir ventana de QuicNet, solicitud del sistema y mensaje genérico del PC. Comprobar que la ficha rápida y [el editor guardado](../../QuicNet.Shared/wwwroot/dashboard.js) escriben el mismo perfil que lee el emisor, incluida la identidad activa WAN o Tor.
2. Correlacionar persistencia, decisión de sesión, fase mostrada y preparación de captura. Registrar únicamente decisión, recurso, fase y duración. Corregir el primer punto divergente. Evitar una segunda lógica de confianza en JavaScript.
3. [AndroidConnectionService](../../QuicPunch.AndroidProbe/AndroidConnectionService.cs) espera primer plano y solicita permiso de micrófono. Revisar también [la captura de cámara](../../QuicPunch.AndroidProbe/AndroidScreenCapture.cs). Dar salida a la espera y mostrar «Abre QuicNet en el móvil» solo si se sabe que es necesario. Mantener los [requisitos de Android](https://developer.android.com/develop/background-work/services/fgs/restrictions-bg-start). Si hace falta transmitir más estados, hacerlos opcionales y probar una versión anterior.
4. Probar cada fila para cámara, micrófono y ambos, con y sin llamada, incluyendo sesión ocupada, revocación durante el arranque y permisos denegados. Comprobar que nunca empieza una captura después de cancelar.

**Cierre.** Cero confirmaciones internas para el administrador reconocido, con permisos del sistema concedidos y dispositivo preparado. Los demás mantienen su decisión. Ambas partes identifican qué se comparte y pueden detenerlo.

## T04 · Micrófono temporal de Windows durante la sesión

**Decisión propuesta.** Al solicitar micrófono desde el PC, ofrecer marcada «Usar como micrófono predeterminado mientras dure la conexión», visible antes de empezar. Recordar la elección local. Una petición remota por sí sola no cambia los predeterminados.

| Momento | Operación |
| --- | --- |
| Preparar | Identificar el par exacto del cable. Guardar la captura previa por rol justo antes del cambio. Abrir la salida del puente por identificador explícito |
| Recibir | Esperar audio válido y salida operativa en `ReceiveAsync`. En sesión mixta esperar también la cámara. El mensaje `Ready` por sí solo no basta |
| Activar | Elegir **CABLE Output** solo para los roles de captura previstos y verificar cada uno. Mantener los altavoces intactos. Si falla a mitad, revertir lo aplicado y ofrecer selección manual |
| Mantener | Mostrar origen, nivel y estado real. Si el usuario cambia un rol, cederlo hasta la siguiente sesión. Evitar que la propia llamada recapture la voz remota y la devuelva al móvil |
| Finalizar | En parada local o remota, revocación, caída, suspensión, error o cierre, restaurar una sola vez los roles que todavía pertenecen a la operación. Si se detiene el micrófono, restaurar aunque continúe la cámara |
| Recuperar | Conservar un registro mínimo y atómico de cambios pendientes. Tras caída del proceso, conciliar al reiniciar. Si falta el original o hay duda, ofrecer elegirlo. Borrar el registro al resolver |

**Límites.** Una aplicación con entrada elegida explícitamente puede mantenerla. Mostrar cómo elegir `CABLE Output` allí. Para cámara ofrecer vista previa y «Elige OBS Virtual Camera en tu aplicación». [Los ajustes de cámara de Windows](https://support.microsoft.com/en-us/windows/hardware/camera/manage-cameras-with-camera-settings-in-windows-11) no acreditan un selector global aplicable a todas las aplicaciones. Validar por separado cualquier automatización de cámara. Una sesión de solo vídeo debe dejar el audio intacto.

**Cierre.** Matriz con grabadora que sigue el predeterminado, aplicación con entrada fija y llamada de QuicNet. Comprobar audio real, ausencia de eco y vuelta al original ante cada salida, cambio manual intermedio, dos sesiones sucesivas y cierre forzado. Verificar que una limpieza tardía de A nunca pisa B. Sin una vía de escritura validada, la alternativa manual se registra como cobertura parcial.

## T05 · Notificación silenciosa y tonos de llamada

**Verificado.** [TestNotification](../../QuicNet.Shared/Notifications/AppNotificationService.cs) considera foco, silencio, permisos, reglas, canales y volumen. Puede devolver «Prueba enviada» con una ventana sin sonido y antes del resultado de la entrega nativa. El tono saliente tiene su propia preferencia y la condición local `CanPlay` no consulta el horario. [NotificationAudio](../../QuicNet.Shared/Notifications/NotificationAudio.cs) sintetiza los tonos. El timbre entrante mezcla 440 y 660 Hz. La causa del silencio percibido sigue abierta.

1. Reproducir con salida física y con cable seleccionado. Registrar en pruebas decisión, canal, resultado del reproductor y salida efectiva. Separar falta de entrega, ventana sin audio y reproducción enviada al dispositivo equivocado.
2. **Escuchar sonido** debe reproducir una muestra explícita al volumen indicado, con parada inmediata y sin enviar un aviso. A volumen cero, explicar el silencio. En No molestar, pedir una acción explícita para la muestra sin alterar el estado. **Probar notificación** debe atravesar las políticas reales y explicar el resultado por canal. No afirmar que se oyó algo a partir de una petición aceptada.
3. Compartir la decisión de silencio entre llamada entrante, tono saliente y avisos automáticos. No molestar y horario silencioso tienen precedencia sobre el tono saliente. Conservar su preferencia al salir del silencio y permitir llamar y recibir una llamada sin tono.
4. Sustituir los tonos por recursos originales o con licencia documentada. Prototipar dos variantes con ataque suave, pausa, timbre entrante reconocible, espera saliente más discreta y aviso breve. Igualar volumen percibido, revisar picos y cortes, escuchar en auriculares, portátil y móvil. Usar el mismo recurso para muestra y reproducción real.

**Cierre.** Probar aplicación enfocada y en segundo plano, reglas por contacto y función, permiso denegado, volumen cero, salida ocupada, silencio temporal y llamada aceptada o cancelada. Ningún bucle continúa al colgar. El aviso de prueba indica el motivo de cada canal omitido. Validar audibilidad en equipos reales.

## T06 · Presets de voz sin falsas máximas

**Verificado.** [El selector Opus](../../QuicNet.Shared/wwwroot/index.html) llama «Máxima calidad» a 96 kbps y ofrece hasta 300 kbps. El estado de voz distingue la tasa solicitada de la efectiva.

1. Proponer «Automática» para conexiones nuevas, «Ahorrar datos» y «Más detalle». Mantener el valor avanzado existente al migrar. Reutilizar la adaptación comprobada del motor y validar sus límites antes de etiquetarla automática. Hasta entonces mostrar «Voz recomendada» con un valor probado.
2. Comparar habla y contenido con detalle bajo pérdida y ancho de banda limitado. Seleccionar límites con esas mediciones, sin prometer estéreo ni asociar automáticamente más tasa con mejor voz. Reservar kbps exactos y tasa efectiva para Avanzado. Separar audio de pantalla.
3. Verificar que el perfil persiste, que los clientes antiguos reciben valores válidos y que un ajuste manual se puede restablecer. Probar cambios durante llamada y reconexión.

## T07 · Hardware primero y un códec comprensible

**Verificado.** [voice.js](../../QuicNet.Shared/wwwroot/voice.js) ya cruza disponibilidad local y máscaras de receptores. [NativeVideoRuntime](../../QuicNet.Shared/Video/NativeVideoRuntime.cs) en modo automático intenta hardware compatible y contempla software si falla la apertura. [El codificador FFmpeg](../../QuicNet.Shared/Video/FfmpegScreenEncoder.cs) y la ruta web tienen capacidades diferentes. En [WebCodecs](https://www.w3.org/TR/2026/WD-webcodecs-20261007/) la preferencia por hardware es una indicación. No afirmar que se está usando GPU sin evidencia.

1. Hacer que la reproducción normal elija automáticamente hardware comprobado para el perfil real y pase a software si falla o se queda sin imágenes. Retirar el selector de motor del uso normal. Migrar preferencias forzadas antiguas con una opción de diagnóstico local reversible. Evitar reintentos de GPU en bucle durante la misma transmisión.
2. Para enviar, filtrar por codificadores disponibles y decodificación común de los destinatarios reales. Priorizar estabilidad, aceleración comprobada, resolución y velocidad sostenibles en la red actual. Diferenciar capacidad desconocida de incompatibilidad. Si faltan datos, partir de la ruta compatible existente, solicitar capacidades y verificar recepción.
3. Aplicar una recomendación única. Revaluar ante incorporación, salida o degradación sostenida con margen para evitar cambios continuos. Conservar la última opción funcional. Si no hay intersección, indicar quién no podría ver el vídeo antes de cambiar la sesión. Mantener el códec manual como herramienta avanzada compatible.
4. Medir primer fotograma, fotogramas tardíos, pausas, CPU, sincronía y cambios de motor en Windows, Linux y Android. Probar GPU ausente, fallo de inicialización, fallo tras varios segundos, receptor antiguo y grupo mixto.

**Cierre.** Se puede compartir con una sola acción tras elegir la fuente. La imagen se recupera en software ante fallo compatible, sin reiniciar la llamada. El diagnóstico diferencia capacidad anunciada, intento y uso efectivo.

## T08 · Preferencia local y ajuste durante una llamada

**Verificado.** [native-video.js](../../QuicNet.Shared/wwwroot/native-video.js) guarda `qp_native_playback`. Los controles existen en la interfaz de llamada. [ScreenControl](../../QuicNet.Shared/Protocols/VoiceCallHandler.ScreenControl.cs) gestiona cambios del emisor. Son responsabilidades diferentes.

1. Exponer la preferencia local en Ajustes → Voz y vídeo y compartir la misma fuente de estado con la llamada. Migrar el valor anterior. La elección local se aplica a lo que recibe ese dispositivo.
2. Durante la llamada permitir «Solo esta transmisión» y «Volver a mi preferencia». Si el motor actual solo acepta un valor global, introducir primero estado por flujo y probar dos receptores simultáneos antes de anunciar ese alcance.
3. Los controles que modifican el envío de otra persona conservan los permisos actuales y muestran a quién afectan. Ningún cambio local debe enviar una orden remota.

**Cierre.** Dos receptores eligen prioridades distintas sobre la misma fuente. La elección permanente sobrevive al reinicio y la excepción desaparece al cerrar. Probar navegación entre Ajustes y llamada, cambios remotos autorizados y rechazo.

## T09 · Película con más margen para cortes

**Verificado.** El límite de recepción nativa es 500 ms y 96 fotogramas. [El audio de pantalla](../../QuicNet.Shared/wwwroot/screen-audio-buffer.js) acota su objetivo a 40–500 ms. El búfer de codificación es otro control. Subir el máximo del formulario a cinco segundos dejaría rutas incompatibles.

1. Prototipar un modo voluntario «Película» para pantalla y su audio asociado, nunca para conversación, micrófono virtual o control remoto interactivo. Evaluar objetivos de 1, 3 y 5 s. Aclarar que el margen reduce interrupciones y por sí mismo no aumenta la resolución.
2. Presupuestar por tiempo y bytes. Guardar preferentemente paquetes comprimidos con sus marcas de tiempo antes de decodificar. A 12 Mbps, cinco segundos son unos 7,5 MB de vídeo comprimido por flujo, más audio y sobrecostes. Evitar almacenar segundos de imágenes descomprimidas. Limitar memoria total y contemplar móviles.
3. Compartir reloj de presentación para imagen y audio de pantalla. Precargar, reanudar tras falta de datos, descartar generaciones antiguas al cambiar de fuente y permitir «Volver al directo» desde un fotograma válido. Al iniciar control remoto, volver al directo antes de aceptar interacción.
4. Habilitar solo en rutas probadas. Comparar con Equilibrada durante 30 minutos con ráfagas de retraso, pérdida, pausa, cambio de emisor y reconexión. Medir memoria, pausas, desfase y latencia de voz. Proponer desfase absoluto inferior a 80 ms en el percentil 95 durante reproducción estable.

**Cierre.** Menos pausas en la misma traza de red, memoria acotada, conversación sin el retardo añadido y retorno a directo sin reproducir audio antiguo. Si la prueba falla, mantener los perfiles actuales en esa plataforma.

## Verificación y entrega

En cada cambio ejecutar solo las suites afectadas. Agrupar las necesarias en una llamada por compilación. Para una integración completa de estos trabajos se propone lo siguiente.

```powershell
./scripts/test.ps1 -Tests native-audio,virtual-devices,notifications,voice-mobility,native-video,platform-video,screenshare,screen-audio,ffmpeg-screen
node scripts/test-web.mjs --web --filter=VoiceBitrate --filter=ScreenAudioPlayback --filter=ScreenCapture
node scripts/test-web.mjs --browser --filter=VirtualDevices --filter=VoiceRoom --filter=ScreenViewer --filter=NotificationDefaults
```

Si cambia JSON, revisar serialización AOT, consumidores anteriores y pruebas de estado. Para cambios de plataforma registrar versión, dispositivos, estado inicial, acción, estado final y recuperación. Poder desactivar de forma independiente el cambio de predeterminado y el modo Película. Al desactivar, resolver primero cualquier restauración pendiente.

**Ejecutado en esta auditoría.** La suite de navegador VirtualDevices pasó con datos simulados. La retención del POST se comprobó aparte. El [plan de interfaz](plan-interfaz-flujos-2026-12-14.md) recoge las cinco suites y las mediciones. Las pruebas C#, de hardware, de escucha y entre equipos son criterios futuros. No se instaló software ni se hicieron llamadas reales.
