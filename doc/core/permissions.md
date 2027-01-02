# Permisos de los contactos

Cada equipo decide qué puede pedirle o hacer en él cada contacto de confianza. Los permisos limitan lo que empieza el contacto, nunca lo que empieza el usuario, y son direccionales: concederlos aquí no da nada en el otro equipo. Sin confianza no hay permisos.

## Valores

| Valor | Qué ocurre |
| --- | --- |
| Denegar | Se rechaza sin aviso ni petición |
| Preguntar | Aparece una petición y decide el usuario |
| Con código | Permitido mientras el contacto tenga abierto un pase de dos pasos; sin él, se pregunta |
| Permitir | Se acepta sin intervención |

Lo que no admite preguntas pasa de «Con código» sin pase a denegado. El catálogo está en [`PermissionCatalog`](../../QuicPunch/Permissions/PermissionCatalog.cs), con el nombre, el riesgo y los valores que admite cada permiso:

| Permiso | Id | Contacto | Administrador |
| --- | --- | --- | --- |
| Mensajes | `chat` | Permitir | Permitir |
| Llamadas | `voice` | Preguntar | Con código |
| Contestar sin avisar | `voice.silent` | Denegar | Con código |
| Ver vídeos juntos | `watch` | Preguntar | Permitir |
| Ver la pantalla | `screen.view` | Preguntar | Con código |
| Ajustar la transmisión | `screen.configure` | Denegar | Con código |
| Oír el sonido del equipo | `audio.listen` | Preguntar | Con código |
| Leer tu portapapeles | `clipboard.read` | Preguntar | Con código |
| Escribir en tu portapapeles | `clipboard.write` | Preguntar | Con código |
| Controlar ratón y teclado | `input` | Preguntar | Con código |
| Usar esta cámara | `camera` | Preguntar | Con código |
| Usar este micrófono | `microphone` | Preguntar | Con código |
| Prestarte su micrófono | `microphone.lend` | Preguntar | Con código |
| Abrir tus carpetas compartidas | `disk.connect` | Preguntar | Permitir |
| Explorar todos los archivos | `disk.explore` | Denegar | Con código |
| Ver el estado del equipo | `system.view` | Denegar | Con código |
| Administrar el sistema | `system.manage` | Denegar | Con código |
| Redes privadas | `vpn` | Preguntar | Permitir |
| Pruebas de velocidad | `speedtest` | Preguntar | Permitir |

Un protocolo registrado por otro programa sin `IProtocolHandler.Capability` usa `protocol:<guid>` y pregunta. Una función nueva se añade al catálogo y aparece sola en Ajustes. El id no puede pasar de 16 bytes. QuicNet no ejecuta comandos a distancia; si se añade, debe nacer en Denegar y con código. Reiniciar servicios o el equipo es posible solo donde se instala la [administración del sistema](../architecture/system-administration.md). Quien controla el ratón y el teclado ya puede hacer las dos cosas, y la interfaz lo advierte.

## De dónde sale cada decisión

Gana la primera regla que exista: excepción temporal del contacto, excepción del contacto, perfil asignado, perfil «Contacto» y catálogo.

- **Perfiles.** Solo vienen dos, que son niveles de confianza: «Contacto», para quien no tiene otro, y «Administrador». Se pueden editar y restablecer, pero no borrar. Lo que dependa de un uso concreto (jugar, un servidor VPN) no se incluye de fábrica: se resuelve con excepciones o con un perfil propio, que se crea en Ajustes → Permisos partiendo de otro. Un perfil propio hereda de «Contacto» lo que no cambia; al partir de «Administrador» se copian todos sus valores de ese momento.
- **Excepciones.** Se eligen en la ficha del contacto, para siempre o por un tiempo. Por ejemplo, permitir `vpn` y denegar `input` deja que un servidor te añada a su red sin poder tocar el equipo.
- **Respuestas recordadas.** Una petición se puede contestar solo esta vez, durante una hora o siempre, tanto al aceptar como al rechazar.
- **Equipo sin nadie delante.** Lo que se preguntaría se deniega, para no dejar peticiones esperando en un servidor. Lo permitido sigue igual.
- **Denegar** corta también lo que ya estaba en marcha, incluidos los enlaces de una zona VPN cuando la denegación es de ese contacto o de su perfil. Perder solo el pase de dos pasos cierra lo que dependía de él.

Las reglas se guardan en `permissions.json`, junto a la agenda, y se pueden editar a mano en un servidor: el cambio se aplica sin reiniciar. Si el archivo no se puede leer, se mantienen las reglas en uso; si ocurre al arrancar, no se concede nada salvo los mensajes, y Ajustes lo avisa.

Conceder algo de riesgo medio o alto muestra antes qué podrá hacer el contacto. Los avisos salen del catálogo (`Warning`).

## Verificación en dos pasos

Un código TOTP (RFC 6238, seis cifras cada 30 segundos) de cualquier app de autenticación. Solo se pide para los permisos que valen «Con código»; una VPN o una prueba de velocidad permitidas no lo necesitan. Es opcional: se puede quitar a un contacto, con la advertencia correspondiente, y entonces «Con código» equivale a Permitir para él.

- **Quién decide.** El equipo protegido. El código se escribe en el otro equipo y viaja por la conexión QuicNet autenticada (protocolo `00000000-0000-0000-0000-00000000000c`). Un código correcto abre un pase de 15 minutos, 1 hora u 8 horas.
- **Dónde vale el pase.** Se elige por contacto: la **misma dirección IP** (por defecto), **solo esa sesión** o **cualquier conexión**. Quien robe la clave y llegue desde otro sitio no hereda el pase. En IPv6 se compara la red `/64`. Por Tor no hay dirección que comparar, así que los dos primeros solo valen para la sesión. Un cambio de red sin corte conserva la sesión; reconectar desde otra IP pide otro código.
- **El pase** vive solo en memoria y con reloj monotónico. Termina al caducar, al reiniciar, con **Cerrar acceso**, al retirar la confianza o a los dos minutos de perder la conexión.
- **Límites.** Cada código sirve una vez. Tras cinco fallos se bloquea 1, 2, 4… minutos, hasta 60, también después de reiniciar. Al configurar se entregan ocho códigos de recuperación de un solo uso.
- **Secretos.** Se guardan junto a la agenda (`.2fa`), cifrados con DPAPI en Windows y con permisos `0600` en los demás sistemas. Si el archivo no se puede leer, nadie obtiene el pase y se guarda una copia `.unreadable`.
- **Configuración.** El QR no se muestra mientras se comparte la pantalla o alguien controla el equipo. Se puede usar una clave propia en Base32 de 16 a 64 caracteres; las demasiado cortas o repetitivas se rechazan. Cambiar o quitar la verificación pide un código válido.

Dar sin código un permiso que ve o controla el equipo a un contacto con dos pasos exige un código, aunque el cambio se haga en varios pasos (`PeerStore.LosesCode`). En un perfil se rechaza y hay que decidirlo en la ficha del contacto. Quitar permisos nunca pide código. Con el móvil perdido se usa un código de recuperación o se borra el contacto y se añade de nuevo. La verificación protege el acceso desde fuera, no de quien ya maneja este equipo.

## Paso desde versiones anteriores

Al abrir una agenda antigua, un administrador sin código pasa al perfil Administrador sin verificación y conserva lo que tenía; uno con código, al mismo perfil con ella. Los «permisos automáticos» se convierten en excepciones. Una versión anterior que abra después la misma agenda trata a todos como contactos normales.

La confianza se guarda aparte (`Trusted`). `UntrustPeer` retira la autoridad y cierra las sesiones conservando el contacto y sus reglas, que no tienen efecto hasta que `TrustPeer` la devuelva. Importar un código de contacto nunca concede permisos.

## API local

Con las protecciones de origen y CSRF de la WebUI:

- `GET`/`POST /api/permissions`: catálogo, perfiles y cambios (`rule`, `add`, `rename`, `reset`, `remove`, `unattended`).
- `POST /api/permissions/contact`: valores de un contacto y cambios (`profile`, `rule` con `minutes` opcional, `reset`). Responde 403 con `codeRequired` si falta el `code`.
- `POST /api/admin-2fa/setup`, `confirm`, `configure`, `require`, `disable` (`waive` para entrar sin código) y `close`.
- `POST /api/admin-access` (`peerId`, `action`, `code`), en el equipo que quiere entrar.
- `POST /api/respond-petition` admite `remember`: `once`, `hour` o `always`.

`/api/status` publica en cada contacto guardado `access` (perfil y número de excepciones) y `verification`, sin secretos.

Pruebas: C# `--test-permissions`, `--test-admin-2fa`, `--test-webui-security`, `--test-screenshare`; navegador `Permissions`, `AdminVerification`.

## Control remoto de pantalla en una llamada

Con la pantalla del contacto a la vista, **Solicitar control remoto** pide el ratón y el teclado desde Windows, Android o Linux. Antes de verla, **Pedir que comparta pantalla** ofrece pedir también el control. El botón queda en gris, con el motivo, si el emisor anuncia `ControlIssue`: control desactivado al compartir (`disabled`), falta el permiso de accesibilidad (`accessibility`), comparte una ventana (`source`) o su sistema no lo admite (`platform`). Las versiones que no lo anuncian se tratan como antes. El dispositivo que comparte aplica el permiso `input`: con él permitido el control empieza solo; si no, se confirma allí. El portapapeles requiere que ambos lo activen. Detener el control, cerrar la llamada, finalizar la captura o retirar el permiso termina el control concedido automáticamente.

### Ratón

El equipo controlado dice qué admite en el campo `mouse` de la acción `allow`: 0, tres botones y rueda vertical; 1, además botones laterales, rueda horizontal y fracciones de paso; 2, además movimientos relativos. Quien controla no envía más de lo anunciado. Las versiones que no lo mandan se tratan como 0, así que siguen funcionando igual en los dos sentidos.

Los movimientos relativos (`relative`, `dx`, `dy`) son para juegos y programas 3D: el navegador captura el puntero y se envía cuánto se mueve, no dónde está. `--test-screenshare` cubre los límites, `RemoteMouseBrowserTests.mjs` la captura y `--test-linux-capture` los dispositivos de Linux.

Con el equipo de Windows bloqueado, el control sigue si el contacto tiene el permiso `input` y el equipo inicia QuicNet [con permisos adicionales](../architecture/unattended-access.md).

### Tamaño del texto y las ventanas

Desde el móvil, el menú de la barra de control ofrece **Normal**, **Grande** y **Máximo** cuando el equipo controlado usa Windows y el contacto tiene el permiso `screen.configure`. Cambia la escala de Windows de las pantallas compartidas, al momento y sin cerrar sesión, y no altera su resolución: la captura y el control siguen igual. El máximo lo fija Windows para cada pantalla. Los programas que no se adaptan a un cambio de escala se ven borrosos mientras dura.

El equipo controlado comprueba el permiso en cada cambio y responde con el tamaño real. Al terminar el control por cualquier motivo vuelve a la escala anterior, salvo que alguien haya elegido otra en ese equipo. Antes de cambiarla la guarda en `%LOCALAPPDATA%/QuicNet/display-scale`; si QuicNet se cierra de golpe, la restaura al volver a abrirse. La de la pantalla virtual vuelve justo antes de apagarla, porque Windows no cambia la de una pantalla apagada. Nunca escribe el porcentaje personalizado de Windows (`LogPixels` y `Win8DpiScaling`), que vale para todas las pantallas y solo se aplica al iniciar sesión; mientras está activo, la opción no aparece. Windows no documenta estas llamadas (`WindowsDisplayScales.cs`): si dejan de funcionar, la opción no aparece. Viaja como acción `scale` del control remoto, que las versiones anteriores ignoran.

`--test-display-scale` prueba la lógica sin tocar las pantallas. `--test-display-scale-live` cambia un momento una pantalla secundaria real y solo se ejecuta si se pide.

### Pantalla con la forma del dispositivo

Con el mismo permiso `screen.configure`, el selector de pantalla del control remoto ofrece dos modos: las pantallas del equipo y **Adaptada a este dispositivo**, un escritorio con la forma del móvil. Mientras se usa, los monitores del equipo se apagan y todo el escritorio pasa a esa pantalla; al elegir otra pantalla, colgar o dejar de compartir, vuelven como estaban. También vuelven si alguien mueve el ratón o pulsa una tecla en ese equipo, lo que además termina el control, o si el móvil deja de dar señales durante un minuto. Girar el móvil gira también el escritorio. Cómo funciona por dentro está en la [guía de la pantalla compartida](../protocols/ffmpeg-screen-sharing.md#virtual-screen).

En Windows hace falta un controlador, incluido en QuicNet, que se instala la primera vez que alguien lo pide. El contacto no puede instalarlo por su cuenta: QuicNet abre una ventana en el equipo controlado, delante de las demás, y alguien pulsa **Instalar**. Quien ya controla el equipo puede hacerlo a distancia desde la imagen normal. Después Windows pide permiso de administrador en su escritorio protegido, que no se puede ver ni pulsar a distancia: esa vez alguien tiene que aceptarlo delante del equipo. No aparece si QuicNet ya se ejecuta como administrador. Mientras está a la vista la imagen se detiene, y continúa sola al cerrarse. La desinstalación de QuicNet retira también el controlador.

En Linux funciona sin instalar nada en un escritorio X11 cuyo servidor admita escalado; con Wayland, o si no lo admite, la opción no aparece.

Si hace falta iniciar una captura en Android, el dispositivo debe tener habilitado el servicio de accesibilidad de QuicNet y aceptar el diálogo de captura de pantalla completa del sistema. Si el contacto debe iniciar la captura manualmente, una vez que aparezca el vídeo el solicitante puede volver a pedir el control desde el visor. El inicio de captura para control desde el menú requiere que el emisor anuncie la versión 5 del protocolo de pantalla. Las versiones 3 y 4 siguen admitiendo solicitar el control desde una pantalla compatible ya compartida.

**Pedir que comparta pantalla** y **Pantalla y calidad de envío** abren la misma ventana y los mismos ajustes que compartir la pantalla propia (`call-remote-screen.js` solo aporta los datos del otro equipo). La ventana consulta al emisor: pantallas, backend actual, códecs/encoders probados, resoluciones máximas, FPS, rangos de bitrate/calidad/GOP/buffer, permisos y configuración actual. La interfaz filtra encoders por códec y habilita calidad VBR solo para NVENC disponible. La captura web ofrece los controles que su backend implementa.

El receptor envía ajustes y revisión esperada; el emisor valida permiso, destinatario, valores, disponibilidad y revisión. No se permite cambiar remotamente la fuente ni los destinatarios de una captura existente. Un perfil nativo negocia su configuración exacta con los decodificadores antes de emitir. La captura web aplica el cambio en la pestaña que posee la captura, negocia el perfil y confirma el resultado; otras pestañas no alteran esa transmisión. La respuesta devuelve el perfil efectivo, incluyendo resolución/FPS reales. Un fallo devuelve error; nunca se confirma éxito antes de la aplicación. Un cambio concurrente requiere volver a consultar las opciones.

Las órdenes/respuestas viajan como frames `0x29`/`0x2A` por la llamada autenticada, correlacionadas por identidad y RequestId. La versión de control se anuncia como noveno byte opcional de las capacidades de pantalla, conservando los ocho bytes originales. Un cliente anterior mantiene la petición básica de pantalla y muestra que necesita actualizarse para configurar remotamente.

La captura administrativa nativa funciona sin WebUI en el emisor cuando Windows y FFmpeg disponen de un encoder operativo; el receptor sigue necesitando su decodificador. Si solo hay captura web, se necesita la acción local requerida por el navegador. Retirar el perfil/permisos impide nuevas órdenes y detiene la captura nativa iniciada por ese peer si ya no tiene permiso para pedir pantalla. Los ajustes locales y remotos nativos se serializan para evitar reinicios simultáneos.

La API local usa `POST /api/voice/screen-share/remote` (`peerId`, `action`, `revision`, `settings`) para consultar/aplicar; los endpoints `browser-state` y `browser-result` publican estado y confirmación del backend web. Ninguno se expone fuera del servidor local.

La petición remota de pantalla viaja por la sesión de voz autenticada; no existe un endpoint de red abierto para activar la captura.

`--test-screenshare` prueba frames y control remoto sobre sesiones reales. `--test-peer-acl`, `--test-multiplexer` y `--test-ffmpeg-screen` cubren los componentes correspondientes.
