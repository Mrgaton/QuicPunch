# Inicio, segundo plano y notificaciones

En Ajustes, «Inicio y segundo plano» y «Notificaciones» aplican y guardan cada cambio automáticamente en `ui-settings.json`, sin botón de guardar. Inicio y segundo plano están activados por defecto en instalaciones nuevas; se respetan los valores guardados, incluidos los desactivados. Windows sincroniza el registro de inicio con la preferencia al abrir la aplicación. «Probar notificación» espera a que se apliquen los cambios y utiliza las mismas reglas que un aviso real.

Ajustes abre «Mi perfil» y separa Apariencia, Notificaciones, Inicio y segundo plano, Actualizaciones, Conexión y Tor, Permisos, Contactos guardados y Diagnóstico de red. En escritorio utiliza un menú lateral con flechas arriba/abajo e Inicio/Fin; en móvil, un selector de categorías. La URL `settings.html?section=notifications` permite enlazar cada apartado y conserva la navegación atrás/adelante. Los controles permanecen montados al cambiar de categoría para conservar ediciones pendientes. Tor y su descubrimiento Nostr están apagados por defecto; las activaciones guardadas se respetan en Windows y Android.

La interfaz mantiene los controles disponibles durante el guardado y serializa las peticiones para que los cambios rápidos no se sobrescriban. El volumen agrupa movimientos durante 150 ms. Un fallo conserva la elección en pantalla, muestra el error y permite reintentar; no indica que se haya aplicado. Las tarjetas se adaptan al ancho y las reglas por función y contacto mantienen columnas alineadas.

En escritorio, la ventana es [un proceso aparte del núcleo](../architecture/engine.md), que tiene las conexiones, la bandeja y los avisos. Con «Continuar en segundo plano», QuicNet arranca sin molestar: no crea la ventana hasta que se abre y, al cerrarla, termina su proceso y el motor web. Las conexiones y las llamadas siguen, pero el vídeo entrante no se ve hasta volver a abrir. La excepción es el primer arranque tras actualizar, que carga la página minimizada para confirmar la versión y después la cierra. El icono de la bandeja abre la aplicación con doble clic y tiene un [menú con el clic derecho](#menú-de-la-bandeja-en-windows). En Linux también se vuelve desde la bandeja (StatusNotifierItem), un aviso o abriendo QuicNet otra vez; si no hay bandeja, un aviso lo explica al cerrar. Las compilaciones de desarrollo y las sesiones temporales quedan fuera del registro de inicio.

## La ventana es siempre la de QuicNet

Las tres plataformas muestran la misma interfaz (`QuicNet.Shared/wwwroot`, servida en local) dentro de la aplicación: WebView2 en Windows y WebKitGTK en Linux, los dos a través de Photino, y Android WebView. Ninguna abre el navegador por su cuenta. Si la ventana falla, se explica el motivo y se puede reintentar: con un cuadro de diálogo en Windows, un aviso con botones en Linux y la pantalla «Reintentar» en Android. En el escritorio, «Usar el navegador» es una opción de ese mensaje. Volver a abrir QuicNet también reintenta la ventana. La única excepción es un Linux sin servicio de avisos, donde no hay otra forma de mostrar nada: ahí se abre el navegador. La regla está en [`DesktopWindowManager.Failure.cs`](../../QuicNet/DesktopWindowManager.Failure.cs).

`--browser` sigue abriendo el navegador a propósito. En el ejecutable único de Linux, `Photino.Native.so` se resuelve desde la carpeta donde se extrae: no tiene SONAME y buscarla por su nombre fallaría.

## Menú de la bandeja en Windows

El menú se monta en cada clic con lo que esté pasando, y sirve con la ventana cerrada:

- **Llamadas.** Contestar o rechazar una entrante, cancelar una saliente y, durante la llamada, silenciar el micrófono, dejar de oírla, dejar de compartir la pantalla o la cámara y colgar. Van las primeras y solo aparecen cuando hacen falta.
- **Mensajes y contactos.** Conversaciones con mensajes sin leer y contactos conectados, para escribirles o llamarlos. Llamar abre la ventana en Llamadas, donde se ve si contestan.
- **No molestar.** 30 minutos, 1 hora, 4 horas, hasta las 8:00 o sin límite. Con el modo activo, la misma opción lo quita.
- **Actualizaciones.** Si hay una versión nueva, la instala y reinicia. Con una llamada en curso abre Ajustes → Actualizaciones, que pregunta antes de colgar.

Hasta terminar la configuración inicial solo ofrece abrir y salir. `DesktopTrayMenu` decide el contenido, `WebUiServer.Tray.cs` lee el estado y ejecuta las acciones con las mismas funciones que la interfaz, y `TrayMenuTheme` lo dibuja con la paleta de `theme.css` (la de Tor cuando es la única red). El menú sigue siendo el de Windows, con su teclado y su texto para lectores de pantalla; con el contraste alto activado conserva el aspecto del sistema. Si cambian la paleta o los iconos de la interfaz, actualiza `TrayMenuTheme.cs` y `TrayMenuIcons.cs`. Lo comprueba `--test-tray-menu`.

## Inicio con permisos adicionales

En una distribución de escritorio, abre **Ajustes → Inicio y segundo plano**, activa **Iniciar con el sistema** y después **Iniciar con permisos adicionales**. Autoriza el cambio en el diálogo del sistema. Se aplicará la próxima vez que inicies sesión. La opción está desactivada por defecto. Desactivarla devuelve el inicio al modo normal. Quitar el inicio automático también retira la configuración de permisos adicionales. La VPN y los montajes automáticos conservan sus propios ajustes.

- **Windows** usa normalmente `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. El modo con permisos adicionales sustituye esa entrada por una tarea `QuicNet-<SID>` del Programador de tareas. Requiere que la misma cuenta sea administradora. La tarea arranca el guardián con la cuenta del sistema y él arranca toda la aplicación en tu sesión, con tu cuenta y los privilegios más altos. Así quien ya puede manejar el equipo sin preguntar lo hace también [con la pantalla bloqueada](../architecture/unattended-access.md). Una tarea creada antes de enero de 2027 no lo incluye: desactiva la opción y vuelve a activarla. Usa una copia en `%ProgramFiles%\QuicNet-<SID>\QuicNet.exe`. Las actualizaciones afectan a la copia que está en ejecución. Al quitar la tarea, QuicNet recupera la ruta de inicio original si el ejecutable sigue allí. Conserva la copia protegida. [Windows puede separar las letras de unidad según el nivel de permisos](https://learn.microsoft.com/en-us/troubleshoot/windows-client/networking/mapped-drives-not-available-from-elevated-command). Si solo necesitas permisos para la VPN, puedes usar el [servicio de adaptador](../core/vpn-policy-and-orchestration.md) y mantener el escritorio con permisos normales.
- **Linux** usa el inicio de sesión XDG. Con systemd y un agente de polkit, la autorización instala `quicnet-login-<UID>.path` y `quicnet-login-<UID>.service`. La entrada XDG entrega los datos de la sesión gráfica mediante un archivo privado en `/run/user/<UID>`. Si systemd no responde en ocho segundos, QuicNet intenta el inicio normal y lo registra. El servicio conserva la cuenta del escritorio para FUSE, sonido y notificaciones. Concede `CAP_NET_ADMIN` a la aplicación y sus procesos hijos. Autoriza solo una instalación de confianza en una ruta estable. El administrador puede ajustar las capacidades mediante un archivo de configuración complementario de systemd. La aplicación no recibe permisos generales de root. Los avisos usan `org.freedesktop.Notifications`, con `notify-send` como reserva, y el sonido `paplay` o `aplay`.

## Llamadas en Android

Completa la configuración inicial, activa el inicio automático y el segundo plano y permite las notificaciones de llamadas. Tras reiniciar y desbloquear, `BOOT_COMPLETED` inicia el servicio `connectedDevice` si has activado el inicio automático. La actualización del paquete también comprueba esa preferencia. El servicio muestra una notificación permanente sin abrir la interfaz ni el micrófono. Con segundo plano activo, [Android puede recuperar el servicio](https://developer.android.com/reference/android/app/Service#START_STICKY) si libera memoria. QuicNet comprueba de nuevo la preferencia antes de reconectar. «Desconectar» lo detiene. Las restricciones de batería, una detención forzada y los controles del fabricante pueden impedir el arranque o retrasar los avisos.

Android limita el [uso del micrófono desde servicios iniciados en segundo plano](https://developer.android.com/develop/background-work/services/fgs/service-types). Se solicita al abrir la app; no se intenta eludir esa restricción.

### Contestar una llamada

La notificación de una llamada entrante tiene los botones Contestar y Colgar:

- **Móvil en uso.** Aparece sobre la aplicación que tengas abierta. Contestar abre QuicNet y pide el micrófono si hace falta.
- **Móvil bloqueado o con la pantalla apagada.** Android enciende la pantalla y abre `IncomingCallActivity`, que muestra quién llama. Con el micrófono ya permitido se contesta sin desbloquear; si no, primero pide el desbloqueo. Después la misma pantalla sirve para colgar o abrir QuicNet.
- **Durante la llamada.** La notificación permanente del servicio pasa a «En llamada», con el contacto, la duración, Silenciar y Colgar. Al terminar vuelve a «QuicNet activo».

Android 12 y posteriores [rechazan una notificación con diseño de llamada](https://developer.android.com/develop/ui/views/notifications/call-style) que no venga de un servicio en primer plano ni tenga pantalla completa, por eso la aplicación declara `USE_FULL_SCREEN_INTENT`. Desde Android 14 la persona puede retirar ese permiso: la llamada sigue llegando como notificación y Ajustes → Notificaciones lo indica. Si el sistema rechaza el diseño de llamada, se usan los mismos botones en una notificación normal.

La pantalla de llamada muestra el nombre aunque el bloqueo oculte el contenido de las notificaciones. Para que no se vea, desactiva la vista previa en Ajustes → Notificaciones.

## Reglas de los avisos

- **Uno por asunto.** `AppNotice.Tag` indica de qué trata el aviso; el siguiente con la misma etiqueta sustituye al anterior y no repite el sonido durante 30 segundos (3 en un chat). El vídeo de cada contacto tiene la suya.
- **Un vídeo que se reinicia no es una noticia.** Girar el móvil, cambiar de códec o de pantalla y recuperar la llamada vuelven a empezar la transmisión, pero `VideoNews` solo avisa del primer inicio. Tampoco avisa de lo que has pedido tú.
- **Se retira lo que ya no es cierto.** Al terminar el vídeo, la solicitud o la llamada, `Withdraw` quita su notificación del sistema y descarta la que aún esperaba en la cola.
- **Sin copias.** Con QuicNet delante, el aviso se ve dentro y el sistema solo añade el sonido.
- **Las llamadas siguen a la persona.** Dentro de QuicNet hay una tarjeta en cualquier página, también sobre un vídeo a pantalla completa. Si sales mientras suena, pasa al sistema: notificación en Android, ventana propia en Windows (`WindowsCallWindow`) y aviso con botones en Linux. En Windows, un juego o una presentación a pantalla completa deja solo el aviso normal.
- **Alguien nuevo solo interrumpe si te busca.** Un equipo sin confianza entra en «Por revisar» tras 5 minutos seguidos conectado, sin aviso. `ContactReviewNotifier` avisa, una vez por identidad mientras QuicNet siga abierto, si además lleva 15 minutos seguidos y ha intentado algo contigo: abrir un chat, una llamada u otra función, o enviar su estado, cosa que la aplicación solo hace con los contactos de confianza (`PeerInfo.SoughtContact`). Durante una llamada el aviso queda en la lista de la campana. El interruptor «Avisar si un desconocido quiere contactar» apaga solo ese aviso, no la lista.
- **Llamada perdida.** Si nadie contesta queda un aviso sin sonido, que desaparece al volver a hablar con ese contacto.

Las notificaciones de mensajes, llamadas entrantes, archivos descargados, pantalla compartida y avisos del sistema pasan por `AppNotificationService`. Las reglas se aplican en C#, por lo que siguen funcionando sin una web abierta. Los mensajes duplicados no repiten avisos; la cola nativa está limitada y descarta avisos antiguos.

Las llamadas que requieren aceptación reproducen una melodía de unos 8 segundos que se repite hasta responder, rechazar, cancelar o caducar. Un único reproductor nativo atiende las solicitudes pendientes, sin duplicar el timbre por pestaña ni repetir ventanas del sistema. El volumen y las reglas de llamadas, contacto, foco, horario y «No molestar» se vuelven a comprobar; cambiar un ajuste interrumpe el tono en curso. Las llamadas aceptadas automáticamente conservan el aviso breve. Windows usa WAV/WinMM, Linux `paplay`/`aplay` y Android MediaPlayer con uso de tono de llamada y los controles del sistema.

Se puede configurar: activación global, avisos del sistema, avisos dentro de la app, sonido, tres tonos y volumen, vista previa privada, avisos mientras la app tiene foco, no molestar indefinido o temporal, horario silencioso y reglas independientes de aviso/ventana/sonido por función y contacto. Las reglas de contacto usan la huella del certificado y se conservan tras reconectar. Los permisos y canales de Android tienen prioridad; silenciar avisos no rechaza llamadas ni revoca confianza. Las solicitudes siguen accesibles desde Inicio y las sesiones desde Llamadas.

La API local aplica la protección CSRF a las acciones de guardado, presencia, prueba de notificaciones y apertura de los ajustes de batería. El estado de foco caduca si el cliente desaparece. Los cambios del host y la persistencia se validan. Si falla el registro de inicio, se conserva la preferencia anterior.

La verificación incluye `--test-notifications`, `--test-webui-security`, `--test-aot-json`, pruebas web y `AppBehaviorBrowserTests.mjs`. La compilación de escritorio usa la configuración `Test` para evitar los binarios `Debug` bloqueados por una instancia abierta. `IncomingCallCardBrowserTests.mjs` cubre la tarjeta de llamada. Se compilaron los APK Debug ARM64 y x64 con el SDK Android 37 y JDK 25. Quedan pendientes las pruebas de reinicio y recepción de avisos en un teléfono físico, incluida la pantalla de llamada sobre el bloqueo y la notificación «En llamada».

### Foto del contacto

El aviso de un contacto lleva su foto, o sus iniciales si no tiene, redonda y con el logotipo de QuicNet en la esquina. `notice-pictures.js` la dibuja en la interfaz, en PNG, porque Windows y Linux no abren siempre el AVIF del perfil, y la envía a `/api/app/notice-pictures`. `NoticePictures` guarda una por contacto de confianza en `notice-pictures/`, así que los avisos la tienen también con la ventana cerrada. Un contacto nuevo sale sin foto hasta que la interfaz se abre una vez. Al borrarlo o dejar de ser de confianza, su foto se borra, y en Android también el acceso directo de la conversación.

Con «Mostrar nombre y contenido» desactivado tampoco se entrega la foto. Windows la recibe como imagen grande del globo, Linux en `image-path` y la ventana de llamada en su círculo. En Android los mensajes se publican como conversación (`MessagingStyle` y un acceso directo que no aparece en el icono de la aplicación), y es el sistema quien añade el logotipo.

## Consumo de QuicNet en Android

En **Ajustes → Inicio y segundo plano → Batería en Android** se abre la ficha de QuicNet. Entra en **Batería** para consultar la estimación que calcula el teléfono. El nombre del apartado puede variar según el fabricante.

Con «Continuar en segundo plano» activo, el servicio recibe mensajes y peticiones, reintenta los envíos pendientes e inicia conexiones cuando encuentra al destinatario. La página solo envía el latido de presencia mientras tiene foco. Cada túnel QUIC tiene un único bucle de latido periódico y la bandeja de salida consulta primero qué contactos tienen mensajes pendientes. Solo carga el texto de un contacto cuando hay un chat conectado con él.

Android espera avisos del puente MsQuic para conexiones, lecturas y datagramas. El puente anterior comprobaba la lectura cada 5 ms y los flujos entrantes cada 10 ms mientras esperaba datos. Las lecturas copian directamente al búfer del consumidor, y el receptor de datagramas ya no ocupa un hilo dedicado por túnel. Las bibliotecas nativas antiguas conservan su mecanismo de espera.

Mientras la interfaz está oculta, Android revisa el mantenimiento de pares cada 2 s y envía el latido del túnel cada 10 s si no tiene sesiones de aplicación. El descubrimiento Nostr conserva las suscripciones y los anuncios. Sus WebSocket pasan de un latido cada 10 s a uno cada 30 s. El buzón Nostr permanece apagado mientras el chat del host utilice entrega directa y bandeja de salida local. Así se evitan hasta cinco conexiones adicionales y el temporizador de reintentos de ese buzón. [Consumo de la radio móvil](https://developer.android.com/develop/connectivity/network-ops/network-access-optimization)

Mide con el mismo teléfono, versión de Android, red, contactos y duración. Toma lecturas al abrir, después de dejar la app en segundo plano y tras varios ciclos de abrir y volver a Inicio. Compara el PSS (memoria proporcional) del proceso de la app y del renderizador de WebView por separado. Si Tor está activo, incluye su proceso en la comparación. Para batería, compara el consumo estimado, el tiempo de CPU, los bloqueos de suspensión y la actividad de radio durante intervalos equivalentes con la pantalla apagada. [Memoria en Android](https://developer.android.com/topic/performance/memory/guide/tools-overview) · [Estadísticas de batería con ADB](https://developer.android.com/tools/dumpsys#batterystats)

```powershell
adb shell dumpsys meminfo -a org.quicpunch.androidprobe
adb shell dumpsys activity processes
adb shell dumpsys batterystats org.quicpunch.androidprobe
```

En una prueba con el emulador Android 17 x64, APK Debug, WAN activo y Tor apagado, el proceso principal ocupó 537 MiB de PSS con Ajustes abierto y 536 MiB con la pantalla apagada. El renderizador WebView ocupó 104 y 107 MiB respectivamente. Al quitar la tarea de Recientes, el renderizador terminó y el servicio siguió activo. Android atribuyó unos 171 MiB del proceso principal al heap nativo y 158 MiB a bibliotecas mapeadas con la interfaz abierta. La prueba no midió consumo físico ni comparó con un APK anterior.

En una comparación posterior de dos APK Debug en ese emulador, con la pantalla apagada y sin contactos guardados, el tiempo de CPU del proceso principal bajó de 5,73 a 1,37 s en sendas muestras de 28 s. La memoria proporcional del proceso principal fue de 532 y 533 MiB. El buzón pasó de tres relés conectados a cero y el descubrimiento siguió activo. La prueba de transporte en el APK actual verificó TLS, flujo entrante, lectura y datagramas mediante eventos nativos. La comparación incluye una muestra por versión y mide CPU en el emulador. El ahorro de batería en un teléfono y la entrega durante Doze necesitan una medición física.

Verifica en Wi-Fi y en datos móviles con dos pares. Prueba la recepción con la pantalla bloqueada, un envío encolado con el destinatario desconectado, la apertura de un túnel nuevo desde cada lado y la recuperación al cambiar de red. Registra el tiempo hasta la entrega y hasta la apertura. Repite la recepción en Doze para distinguir la vida del servicio de la disponibilidad efectiva de red.

Doze puede suspender la red aunque se vea la notificación del servicio. Para mejorar la entrega inmediata en reposo, una opción futura es usar un aviso push de alta prioridad para mensajes o llamadas visibles y abrir el túnel P2P al despertar. Requiere infraestructura de señalización y una prueba de entrega y privacidad. Si ambos pares pueden estar desconectados, también se necesita un mecanismo que conserve la solicitud hasta que tengan red. [Doze y mensajería push en Android](https://developer.android.com/training/monitoring-device-state/doze-standby)
