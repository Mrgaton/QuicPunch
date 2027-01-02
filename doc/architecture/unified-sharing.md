# Compartir en una conexión

Estado: **fases 1 y 2 implementadas** (panel, sonido del equipo sin pantalla y portapapeles). El resto es diseño. Fecha: 2027-01-02.

## Lo que ya funciona

| Pieza | Código |
| --- | --- |
| Acuerdo entre los dos equipos, permiso y flujo de sonido | [`VoiceCallHandler.Shares`](../../QuicNet.Shared/Protocols/VoiceCallHandler.Shares.cs) |
| Portapapeles de la conexión: los dos permisos, lo que no sale y los ecos | [`VoiceCallHandler.Clipboard`](../../QuicNet.Shared/Protocols/VoiceCallHandler.Clipboard.cs) |
| Portapapeles del sistema | [`DesktopSessionClipboard`](../../QuicNet/DesktopSessionClipboard.cs), [`AndroidSessionClipboard`](../../QuicNet.AndroidApp/AndroidSessionClipboard.cs) |
| Una sola captura para la pantalla y para quien solo oye | [`VoiceCallHandler.ScreenAudio`](../../QuicNet.Shared/Protocols/VoiceCallHandler.ScreenAudio.cs) |
| Reproducción en estéreo sin ventana, con volumen propio | [`NativeAudioService.Sounds`](../../QuicPunch/Audio/NativeAudioService.Sounds.cs), [`StereoPlayoutBuffer`](../../QuicPunch/Audio/StereoPlayoutBuffer.cs) |
| Rutas, evento y avisos | [`VoiceApiModule.Shares`](../../QuicNet.Shared/WebUi/Modules/VoiceApiModule.Shares.cs) |
| Panel **Compartir** | [`call-shares.js`](../../QuicNet.Shared/wwwroot/call-shares.js) |

- **Quién lo empezó decide cuándo se corta.** Lo que envía su dueño solo lo paran las personas. Lo que se aceptó al preguntar se corta si el permiso pasa a Denegar. Lo que empezó solo, por tener el permiso, se corta en cuanto deja de estar permitido. Se comprueba en cada paquete y al cambiar los permisos.
- **Al reconectar** sigue lo que había, tras volver a comprobar el permiso. Al colgar se olvida.
- **Época propia**: el sonido usa épocas con el bit alto a uno, así que empezar o parar una pantalla no lo interrumpe.
- **Quien ya oye el equipo no recibe otra vez el sonido con la pantalla.** Mientras se ve esa pantalla en la ventana, suena allí, sincronizado; si no, lo reproduce el núcleo.

Del portapapeles:

- **Cada sentido necesita el sí de los dos equipos.** Quien empieza ya lo ha dado; el otro decide con `clipboard.read` si se lo piden y con `clipboard.write` si se lo ofrecen. Si los dos pulsan a la vez, nadie tiene que contestar.
- **Solo sale texto copiado después de empezar.** Lo anterior se envía a mano con **Enviar lo copiado**. También se descarta lo que había al abrir otra ventana.
- **No sale lo marcado como privado**: en Windows, `ExcludeClipboardContentFromMonitorProcessing`, `Clipboard Viewer Ignore` y, a cero, `CanUploadToCloudClipboard` o `CanIncludeInClipboardHistory`; en Linux, `x-kde-passwordManagerHint`; en Android, `EXTRA_IS_SENSITIVE`. Tampoco a mano. Quien copia ve el motivo; el contacto no.
- **Lo recibido no se reenvía**, ni a quien lo mandó ni a los demás contactos.
- **El texto va en partes de 16 KiB**, hasta 1 MiB, y si se copia otra cosa a mitad solo se termina la última.
- **Desde el control remoto** se usan estos mismos flujos. Permitir el portapapeles al aceptar el control basta, y termina con él. Las versiones anteriores siguen con su protocolo, de 8192 caracteres.

Límites de estas fases:

- **Android** solo puede enviar su sonido junto con la pantalla, y el panel lo dice. Oír el de otro equipo sí funciona, pero en mono.
- Se envía todo lo que suena en el equipo menos QuicNet. Elegir otro origen es la fase 5.
- La llamada sigue abriendo el micrófono (fase 3).
- El portapapeles lleva solo texto. Las imágenes quedan para más adelante; los archivos van por el chat o el disco virtual.
- **Android** escribe lo que recibe, pero el sistema solo le deja leer con QuicNet delante: enviar es siempre con el botón.
- **Linux** necesita la ventana de QuicNet abierta. Con Wayland, el sistema solo enseña el portapapeles a la ventana activa, así que en segundo plano puede no enviar ni recibir hasta que se vuelva a ella.
- Falta probarlo entre equipos reales: eco, calidad y retardo del sonido, y portapapeles en Wayland y Android.

Una llamada es una conexión activa entre dos equipos. Por ella debe poder ir cualquier cosa de un equipo al otro (micrófono, sonido del equipo, cámara, pantalla, portapapeles, control), en los dos sentidos, desde un solo menú y con los [permisos por contacto](../core/permissions.md).

## 1. Qué había antes de la fase 1

El motor ya tiene casi todas las piezas, pero cada una tiene sus reglas, su estado y su sitio en la interfaz:

| Qué | Cómo funciona hoy | Qué lo limita |
| --- | --- | --- |
| Micrófono | Se abre siempre al empezar la llamada ([`VoiceCallHandler`](../../QuicNet.Shared/Protocols/VoiceCallHandler.cs), `OnCallEstablished`) | No hay conexión sin micrófono. Silenciarlo no cierra el dispositivo |
| Sonido del equipo | Captura sin eco en Windows, Linux con PipeWire y Android ([`SystemAudioCapture`](../../QuicNet.Shared/Video/SystemAudioCapture.cs)), en estéreo | Solo existe como acompañamiento de la pantalla: `StartSystemAudioAsync` falla sin ella y el receptor descarta el sonido. Si la pantalla la pide el contacto, va sin sonido. No se puede pedir |
| Pantalla y cámara | Comparten un único hueco de vídeo (`LocalVideoKind`) | O una o la otra |
| Portapapeles (antes de la fase 2) | Texto de hasta 8192 caracteres, dentro de la sesión de control ([`VoiceCallHandler.RemoteInput`](../../QuicNet.Shared/Protocols/VoiceCallHandler.RemoteInput.cs)) | Hace falta compartir pantalla y además controlar. No tiene permiso propio |
| Cámara o micrófono del otro como dispositivo de este PC | Otro protocolo, con su propia sesión y su propia ventana ([guía](../protocols/virtual-devices.md)) | Una sola sesión en total, y no se relaciona con la llamada |

En la interfaz, lo que envío está en la barra inferior y en **⋯**; lo que pido son frases sueltas en **⋯** («Pedir que comparta pantalla», «Usar su cámara o micrófono», «Solicitar control remoto»). No hay ningún sitio que responda a «¿qué está saliendo de mi equipo ahora mismo?».

## 2. El modelo

Una **conexión** contiene **flujos**. Un flujo es siempre la misma cosa, sea sonido o portapapeles:

```
flujo = qué  ·  de quién a quién  ·  origen  ·  destino  ·  quién lo empezó  ·  estado
```

- **Origen**: el dispositivo concreto. En el sonido: un micrófono, una entrada de línea o todo lo que suena en el equipo. En la pantalla: un monitor o una ventana.
- **Destino**: por defecto, los altavoces o la ventana de la llamada. También puede ser un dispositivo virtual (`CABLE Output`, cámara de OBS). Así, «usar su micrófono en mis programas» deja de ser otra función: es el mismo flujo con otro destino.
- **Estado**: `apagado`, `esperando respuesta`, `activo`, `reconectando` o `no disponible`, este último siempre con el motivo.

Reglas:

1. **Enviar lo mío no pide permiso al otro.** Lo decido yo, y el otro puede dejar de recibirlo.
2. **Pedir lo suyo lo decide su equipo**, con sus permisos. El mío solo muestra la respuesta.
3. **Excepción: lo que cambia algo en el equipo que recibe.** Escribir en su portapapeles o entrar en su micrófono virtual también requiere su permiso, aunque sea yo quien envía.
4. **Cada flujo se corta por separado** desde cualquiera de los dos lados, y ninguno enciende otro. Pedir el sonido nunca abre el micrófono.
5. **Lo que sale de mi equipo se ve siempre**, también con la ventana cerrada (bandeja, aviso de Android).
6. **El estado vive en el núcleo**, no en la página: cerrar la ventana no pierde ni para un flujo.

Como máximo hay un flujo de cada tipo por emisor y contacto. Varias fuentes de sonido a la vez quedan fuera de la primera versión.

## 3. Permisos

Se reutilizan los del [catálogo](../../QuicPunch/Permissions/PermissionCatalog.cs) y se añaden cuatro:

| Flujo que pide el contacto | Permiso | Contacto | Administrador |
| --- | --- | --- | --- |
| Oír el micrófono | `microphone` | Preguntar | Con código |
| **Oír el sonido del equipo** | `audio.listen` (nuevo, riesgo alto) | Preguntar | Con código |
| Ver la cámara | `camera` | Preguntar | Con código |
| Ver la pantalla | `screen.view` | Preguntar | Con código |
| Ratón y teclado | `input` | Preguntar | Con código |
| **Leer el portapapeles** | `clipboard.read` (nuevo, riesgo alto) | Preguntar | Con código |
| **Escribir en el portapapeles** | `clipboard.write` (nuevo, riesgo medio) | Preguntar | Con código |
| Prestar su micrófono a este equipo | `microphone.lend` | Preguntar | Con código |
| **Conectar para compartir** | `share.connect` (nuevo, riesgo bajo, §6) | Preguntar | Permitir |

- Leer y escribir el portapapeles van separados porque el riesgo es distinto: leer puede sacar contraseñas; escribir puede cambiar lo que vas a pegar.
- El sonido del equipo no se deduce de `screen.view` ni de `microphone`: descubre llamadas de otros programas, vídeos y avisos. Quien tenga hoy permitida la pantalla no gana el sonido.
- Los nuevos entran en `ControlCapabilities` ([`StatusPeerProjection`](../../QuicNet.Shared/WebUi/Modules/StatusPeerProjection.cs)), salvo `clipboard.write` y `share.connect`. `PeerStore.LosesCode` ya los cubre, porque mira qué pide código en el perfil Administrador.
- Denegar, o perder el pase de dos pasos, corta el flujo al momento si se concedió sin preguntar, igual que hoy el control remoto.
- Una petición sin contestar caduca a los 45 segundos. Un mismo contacto no puede repetirla durante 10 segundos.

## 4. Protocolo

Un tipo de trama nuevo en la sesión de voz, `0x33`, con JSON fiable y acotado:

| Mensaje | Uso |
| --- | --- |
| `hello` | Versión y tipos que admite, con el motivo de los que no. Sin nombres de dispositivos |
| `request` / `reply` | Pedir un flujo. La respuesta es `active`, `waiting`, `denied`, `busy` o `unavailable` |
| `sources` | Lista de orígenes, solo si el permiso del flujo ya está concedido: los nombres de dispositivos y ventanas son privados |
| `state` | Qué está enviando cada uno. Lleva revisión, para descartar mensajes viejos |
| `stop` | Cortar, desde cualquiera de los lados |
| `offer` | Ofrecer el portapapeles propio, que el otro equipo tiene que aceptar. Con `resume`, tras reconectar |
| `content` | Una parte del texto, con el identificador del flujo |

**Compatibilidad.** Las versiones anteriores ignoran una trama desconocida. Si no llega `hello`, el menú ofrece lo que ya funciona con ellas (voz, cámara, pantalla, control) y el resto aparece en gris con «Ana tiene que actualizar QuicNet». Las tramas de vídeo, control y voz no cambian.

**Sonido del equipo.** Se mantiene la trama `0x30`, con su Opus estéreo y sus copias ante pérdidas. Cambian dos cosas:

- El receptor la acepta si hay pantalla **o** un flujo de sonido anunciado. El emisor solo la manda sin pantalla a quien envió `hello`.
- La época de medios (`BeginMediaEpoch`) empieza hoy con la pantalla. Sin ella, el sonido iría por el flujo fiable de control y una pérdida lo detendría. Un flujo de sonido tiene que abrir su propia época.

## 5. Piezas que hay que cambiar

### Reproducir en el núcleo

Hecho en la fase 1. El sonido de una pantalla se reproduce en la página, a través del WebSocket, y sin ventana no suena. Para oír otro ordenador en segundo plano pasa al mezclador de [`NativeAudioService`](../../QuicPunch/Audio/NativeAudioService.cs), que en Windows y Linux ahora sale en estéreo; la voz se reparte a los dos lados y no cambia.

Mientras acompañe a una pantalla, sigue en la página, que lo sincroniza con la imagen. Al empezar o terminar la pantalla cambia de sitio sin que suenen los dos a la vez.

### Elegir el origen del sonido

| Origen | Windows | Linux | Android |
| --- | --- | --- | --- |
| Todo el equipo, sin QuicNet | Ya está (compilación 20348 o posterior) | Ya está (PipeWire) | Ya está, pero el sistema pide permiso de captura cada vez |
| Micrófono o entrada de línea | Dispositivos de entrada, sin cancelación de eco y en estéreo | Igual | Micrófono |
| Una salida concreta | Captura del dispositivo. Incluye la voz de la llamada si suena por él, y entonces **se rechaza** con el motivo | Monitor de la salida, con la misma regla | No |
| Un solo programa | Mismo mecanismo que el actual, en modo inclusión | Enlazar solo su nodo | No |

Una interfaz de sonido con música no puede ir por el códec de voz: usa el codificador del sonido del equipo, sin supresión de ruido.

**Eco entre dos equipos que se oyen a la vez:** no se forma, porque la captura excluye a QuicNet y a sus procesos hijos, incluida la ventana. Con «una salida concreta» sí podría, y por eso se rechaza.

### Abrir el micrófono solo si se usa

`AudioService.Start` abre a la vez la entrada y la salida. Se separan: la salida se abre si hay algo que oír, y la entrada si hay un flujo de micrófono. **Silenciar** sigue siendo inmediato y deja el dispositivo abierto; **apagar** lo cierra.

### Portapapeles

Hecho en la fase 2, salvo las imágenes.

- Sale de la sesión de control y pasa a ser de la conexión, con un sentido o los dos.
- Solo se envía lo que se copie **después** de activarlo. Lo que ya había no sale.
- **No se envía lo que otro programa marca como privado.** Los gestores de contraseñas usan en Windows `ExcludeClipboardContentFromMonitorProcessing` y `CanUploadToCloudClipboard` a cero ([formatos](https://learn.microsoft.com/en-us/windows/win32/dataxchg/clipboard-formats)). Hoy no se comprueba, tampoco durante el control remoto.
- En Windows se pregunta por el número de secuencia en lugar de leer el contenido cada segundo.
- Límite de texto: de 8192 caracteres a 1 MiB. Después, imágenes PNG. Los archivos siguen yendo por el chat o el disco virtual.
- El contenido nunca se escribe en los registros ni en el historial.
- **Android** no deja leer el portapapeles en segundo plano desde la versión 10. Allí recibir es automático y enviar es un botón, **Enviar lo copiado**, con la aplicación delante. En Linux con Wayland hay que comprobar si pasa lo mismo.

El control remoto conserva su botón de portapapeles, que activa estos mismos flujos.

## 6. Conectar sin llamar

Para oír el sonido de mi otro ordenador no debería hacer falta «llamarle» y que su micrófono se abra. Se propone una conexión que nace **sin enviar nada**:

- Protocolo nuevo con el mismo gestor de sesión y el permiso `share.connect`. Por sí sola no da acceso a nada: cada flujo pide el suyo. Por eso puede estar permitida a un administrador sin código.
- No suena como una llamada. En la ficha del contacto aparece junto a **Llamar** como **Compartir**.
- Si alguno enciende el micrófono hacia el otro, pasa a ser una llamada y se aplica el permiso `voice`, con su aviso.
- Solo hay una conexión por contacto: llamar a alguien con quien ya se comparte añade la voz a la misma.

El permiso `voice` no cambia de significado, porque quien lo concedió aceptó que se oiga su micrófono.

## 7. Interfaz

La barra queda en **Micrófono · Cámara · Compartir · Audio · Ajustes · Colgar**. **Compartir** sustituye a **Pantalla** y abre un panel con una sola lista y dos sentidos:

```
 Compartir con  [ Ana ▾ ]
                              Yo → Ana          Ana → yo
 Micrófono                    ● activo          ● activo
 Sonido del equipo            ○ [Todo ▾]        Pedir
 Cámara                       ○                 Pedir
 Pantalla                     ○ [Elegir…]       ● activo
 Portapapeles                 ○                 Esperando…
 Ratón y teclado              ○                 Pedir
```

- **Con varias personas**, «Todos» vale para enviar. Para recibir, controlar y usar el portapapeles hay que elegir a una.
- **El mismo panel** se abre desde **⋯** con esa persona ya elegida, y sustituye a las frases sueltas. En **⋯** quedan el volumen, silenciar, cómo veo su vídeo y colgar.
- **Lo que sale**, resumido siempre en la llamada, la ventana flotante y la bandeja: «Ana oye el sonido de este equipo · Dejar de compartir».
- **Lo que no se puede** aparece en gris y dice por qué al pulsarlo.
- **El sonido recibido** tiene su propio volumen, separado de la voz.
- **Petición entrante**: una sola tarjeta para todos los tipos, con *Solo esta vez*, *Una hora* y *Siempre*, como las demás peticiones.
- **En móvil**, los dos sentidos son dos pestañas en vez de dos columnas.

## 8. API local

- `GET /api/voice/shares`: por contacto, los flujos en los dos sentidos, su estado y qué admite cada lado.
- `POST /api/voice/shares`: `peerId`, `kind`, `direction` y `action`. `kind` es `audio` o `clipboard`. Las acciones son `start` y `stop` al enviar (y `send` para lo ya copiado) y `request` y `stop` al recibir (y `volume` para el sonido). `source` y `destination` llegarán con sus fases.
- Evento `shares`, con revisión.
- Aceptar o rechazar usa `/api/respond-petition`, como las demás peticiones: así ofrece ya *Solo esta vez*, *Durante 1 hora* y *Siempre*. La petición se ve en Inicio y en la propia llamada.

El micrófono, la cámara, la pantalla y el control siguen con sus rutas; el panel las llama. Queda pendiente que la página deje de llevar la cuenta de qué se comparte (`nativeSharing`, `localVideoKind`).

## 9. Fases

Cada una se puede publicar sola.

| Fase | Qué se consigue | Tamaño | Riesgo principal |
| --- | --- | --- | --- |
| **1. Panel y sonido del equipo** (hecha) | Compartir y pedir el sonido sin pantalla; panel nuevo con todo lo que ya existe; se oye sin ventana | Grande | Pasar la salida a estéreo sin empeorar la voz |
| **2. Portapapeles** (hecha, solo texto) | En los dos sentidos, sin controlar el equipo, y sin enviar lo privado | Mediano | Diferencias entre sistemas |
| **3. Conectar sin llamar** | Ningún micrófono abierto si no se pide | Mediano | Permisos y paso a llamada |
| **4. Dispositivos virtuales como destino** | Cualquier flujo se puede usar en otros programas; desaparece la ventana aparte | Mediano | Dos protocolos conviviendo con versiones anteriores |
| **5. Más orígenes** | Una salida concreta, un solo programa, cámara y pantalla a la vez | Grande | Dos vídeos a la vez cambian el protocolo de vídeo |

## 10. Pruebas

- **Permisos**: cada tipo con los cuatro valores, revocar en marcha, pase que caduca y petición que nadie contesta. Ninguna respuesta puede encender un tipo distinto del pedido.
- **Sonido**: sin pantalla, con ella, y al empezarla y terminarla; en los dos sentidos a la vez sin eco; pérdidas; sin ventana abierta.
- **Voz**: la prueba de ritmo del mezclador (`--test-native-audio`) antes y después del cambio a estéreo.
- **Portapapeles**: lo previo no sale, lo marcado como privado tampoco, lo recibido no vuelve, y nada aparece en los registros.
- **Compatibilidad**: una sesión con un contacto que no envía `hello`.
- **Interfaz**: panel con una y con tres personas, teclado, móvil y motivos de lo no disponible.
- **Con equipos reales**: dos ordenadores y un móvil. El eco y la calidad no se pueden dar por buenos solo con pruebas.

## 11. Decisiones pendientes

1. **Conexión sin micrófono (§6).** Recomiendo hacerla, en la fase 3. La alternativa es una llamada con el micrófono silenciado, que es menos trabajo pero sigue sonando como llamada y abre el micrófono del otro equipo.
2. **Portapapeles continuo o a mano.** Recomiendo continuo mientras esté activado, con el indicador a la vista. La alternativa es enviar solo al pulsar un botón.
3. **«Siempre» para el sonido del equipo y leer el portapapeles.** Recomiendo ofrecerlo, con el mismo aviso de riesgo que la pantalla: es lo que permite usarlo entre tus propios equipos.
