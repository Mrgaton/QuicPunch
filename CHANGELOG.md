# Changelog de QuicNet

## Sin publicar

- **Importante: identidad nueva, hay que volver a añadir los contactos.** QuicNet usa ahora identidades poscuánticas, incompatibles con las anteriores. Actualiza los dos equipos y añadid de nuevo el contacto. Se copian el nombre, la foto y los ajustes del perfil; las identidades, los contactos y las conversaciones se quedan en el perfil anterior.
- **Verificación en dos pasos para administradores.** Al hacer administrador a un contacto puedes exigir un código de tu app de autenticación: escaneas un QR, guardas los códigos de recuperación y eliges cuánto dura cada acceso. Sin el código, ese contacto solo tiene los permisos de un amigo. Contactos avisa de los administradores que todavía entran sin código. El código lo comprueba el equipo protegido, así que hay que actualizarlo; el administrador también necesita la versión nueva para escribirlo.
- **Mensajes.** Nuevo diseño de la conversación, con emojis Twemoji y selector completo con categorías, recientes, búsqueda y tono de piel. El clip abre un menú para elegir fotos y vídeos, cámara, audio, archivo o nota de voz, y enviar es un botón con icono.
- **Solo Tor.** Con la conexión directa desactivada, QuicNet ya no envía nada fuera de Tor, tampoco durante el arranque ni al cambiar de modo. Con Tor activado, abrir un enlace, un archivo recibido o un instalador muestra antes un aviso con cuenta atrás, y descargar Tor requiere tu permiso.
- **Voz a texto.** El micrófono de la barra de escritura dicta el mensaje y cada nota de voz se puede transcribir. Todo se procesa en el equipo, con la gráfica cuando es compatible, tras una descarga única y opcional (430 MB la versión ligera, 696 MB la completa). Usa Parakeet Ultra en dos calidades y entiende mejor las frases cortas, que antes podían salir en otro idioma. Al mantener pulsado el micrófono se eligen el idioma, el modelo, el uso de la gráfica, la pausa, el filtro de ruido y la puntuación, y se puede grabar una frase de referencia. Quien ya tuviera el modelo anterior debe descargar el nuevo.
- **Menús contextuales.** El clic derecho, o una pulsación larga en el móvil, ofrece acciones propias en Contactos, Mensajes, Llamadas, Ajustes y herramientas en lugar del menú del navegador.
- **Llamadas más estables.** La voz usa Opus 1.6: cada paquete puede llevar un resumen de lo último que has dicho, y con él se reconstruyen los cortes cortos de la conexión con mucho menos consumo de datos que antes. Cuando nadie habla casi no se envía nada. En Ajustes → Conexión, la protección de la voz se llama ahora «Media» y «Alta».
- **Sonido de la pantalla en estéreo.** Al compartir la pantalla, el sonido llega en estéreo. Si el otro equipo tiene una versión anterior, lo oye en mono.
- **Micrófono virtual.** Se oye con menos retardo y aguanta mejor las pérdidas, también mientras compartes la cámara. Los dos equipos deben actualizarse para notarlo.
- **Android.** «Fotos y vídeos» abre la galería del sistema y «Hacer una foto», la cámara.
- **Android.** Los datos de QuicNet, incluidas las claves de identidad, ya no entran en las copias de seguridad ni en el traspaso a otro móvil.
- **Actualizaciones.** La pantalla se ha rediseñado: muestra primero el estado y su acción, explica los errores con palabras sencillas y deja el mensaje original en «Detalles técnicos». Con las actualizaciones automáticas desactivadas ya no aparece el aviso de versión pendiente fuera de Ajustes.
- **Ajustes.** Se rediseñan todos los apartados con una estructura común: la etiqueta y su explicación a la izquierda, el control a la derecha. El menú lateral incorpora iconos, el texto pequeño crece y las conexiones directa y Tor se muestran una debajo de otra.
- **Interfaz local.** Solo la ventana o el navegador que abre QuicNet puede usar la interfaz. Para volver a entrar tras reiniciar, ábrela desde la aplicación.
- **Invitaciones.** Un enlace `qp://` abre el diálogo de invitación relleno y ya no guarda el contacto por sí solo.
- **Archivos recibidos.** «Abrir» se limita a documentos, imágenes, audio y vídeo; el resto se muestra en su carpeta. En Windows quedan marcados como descargados de Internet y los SVG ya no se previsualizan.
- **Pantalla compartida en Linux.** El ejecutable incluye FFmpeg y el asistente de Wayland, también en modo temporal: ya no hace falta instalar FFmpeg ni GStreamer. En Wayland también puedes ver las pantallas de tus contactos. QuicNet arranca en sistemas sin `libnuma` y las sesiones temporales funcionan aunque `/tmp` no permita ejecutar programas.
- **Redes que bloquean.** Si no puedes conectar, Contactos dice por qué: portal de acceso, proxy, inspección TLS, DNS cifrado bloqueado, hora incorrecta, sin internet o UDP bloqueado. También explica qué puedes hacer y permite comprobarlo otra vez.
- **Arranque.** Si Windows tiene reservados los puertos cercanos al habitual, la interfaz se abre en otro puerto libre.
- **Sin DNS cifrado.** Si la red no deja llegar a ningún servidor de DNS cifrado, QuicNet prueba las direcciones que lleva incluidas para el descubrimiento, el buzón y las actualizaciones hasta que una responde. No sirve si la red bloquea los servidores por su nombre.
- **Windows, avisos al arrancar con el equipo.** El icono de la bandeja, del que dependen los avisos, se vuelve a crear si la barra de tareas aún no estaba lista o si el Explorador se reinicia. Al pulsar un aviso, la ventana se restaura en primer plano y conserva el estado maximizado, también si arrancó minimizada.

## 1.2.5 (Build 36)

- **Interfaz.** Se simplifican Contactos, Mensajes, Llamadas y Ver juntos. Se mejora el contraste y se añaden estados de carga, reintento del historial y confirmación al copiar invitaciones.
- **Comentarios e informes de errores.** QuicNet incorpora las claves de envío disponibles al compilar para Windows, Linux y Android. Si la configuración local es inválida, usa la integrada. Ajustes explica qué se envía al equipo de QuicNet.

## 1.2.0 (Build 31) · 22 de noviembre de 2026

- **Audio, vídeo y red privada.** WinMM admite ráfagas de finalización de búferes del controlador. El visor conserva el encuadre ampliado al ocultar sus controles. La VPN espera a que el adaptador y el túnel puedan recibir tráfico. Las aperturas simultáneas mantienen un solo túnel y los primeros paquetes viajan por el flujo fiable hasta que el otro equipo confirma que recibe datagramas.
- **Android e interfaz.** El permiso de micrófono se solicita al usarlo y el de avisos desde Notificaciones. Actualizaciones distingue la versión instalada de la publicada. Disco virtual y Mensajes ofrecen acceso directo al alta de contactos. Los controles de llamada aparecen al iniciar la sesión y los rótulos del menú de escritorio son más legibles.
- **Control remoto.** El menú de la llamada permite iniciar la captura y solicitar el control en un solo paso. Los contactos con perfil de administrador pueden recibir ratón y teclado automáticamente. Al revocar el perfil se retira el control, y los demás contactos necesitan confirmación local.
- **Captura en Windows.** La pantalla compartida puede componer varios monitores mediante DXGI y usar codificación nativa NVENC en equipos compatibles.
- **Contactos y estado.** Se redujo el trabajo necesario para actualizar el panel de estado con muchos contactos. La interfaz reutiliza la información de red de cada actualización y mantiene compatibles los datos que reciben los clientes.
- **Ver juntos.** Escritorio y Android comparten el arranque y el cierre de la función, incluidos el registro de protocolos y la liberación de sus recursos.

## 1.1.26 (Build 29) · 19 de noviembre de 2026

- **Control remoto.** En el menú del contacto durante una llamada, **Solicitar control remoto** puede iniciar la captura y pedir el control en un solo paso. Si el dispositivo receptor tiene al contacto guardado como administrador, concede ratón y teclado automáticamente y retira ese control si se revoca el perfil. Los demás contactos requieren confirmación local. Android sigue solicitando el permiso del sistema para capturar la pantalla completa.

## 1.1.23 (Build 26) · 19 de noviembre de 2026

- **Pantalla compartida.** Corregida la pantalla negra al maximizar vídeo en Android. El visor permite ampliar con la rueda o con dos dedos, arrastrar la imagen y volver al encuadre original. La barra de controles se oculta tras tres segundos de inactividad. El selector de códec refleja inmediatamente los cambios entre CPU y GPU.
- **Control remoto.** Solicita el control de un escritorio compartido desde Windows, Android o Linux X11. La persona que comparte aprueba cada sesión y puede detenerla en cualquier momento. El visor añade teclado completo, selección entre los monitores compartidos y portapapeles de texto bidireccional con permiso de ambos equipos.
- **Compatibilidad.** Android requiere activar el servicio de accesibilidad de QuicNet y compartir toda la pantalla para recibir control. La escritura en campos de texto requiere Android 13 o posterior. La captura y el control remoto en Linux están disponibles en X11.
- **Mensajes y llamadas.** Los borradores se guardan por conversación en el dispositivo. Puedes abrir, compartir o usar una invitación desde Inicio, Mensajes o Llamadas y volver al selector con el contacto incorporado.
- **Interfaz.** Nuevo icono de QuicNet. El menú **Más** reúne Disco virtual, Red privada, Prueba de velocidad y Tu estado en móviles. Se reorganizaron los controles y mensajes de ayuda de estas herramientas y de Ver juntos.
- **Actualizaciones.** Se muestra una fase de verificación diferenciada. Puedes cambiar la preferencia de instalación automática durante la descarga. Si la desactivas antes de que empiece la instalación, la descarga sigue disponible para instalarla manualmente.

## 1.1.22 (Build 24) · 18 de noviembre de 2026

- La actualización automática espera 15 minutos de inactividad y se aplaza mientras haya una llamada en curso. Si se vuelve a usar el dispositivo durante la descarga, el paquete verificado queda preparado para la siguiente pausa.
- Windows mide la inactividad de la sesión. Android cuenta el tiempo con el dispositivo en reposo.
- Desde Android 12, QuicNet puede solicitar la instalación en segundo plano. Cuando Android exige permiso o confirmación, el paquete queda listo para instalar desde Ajustes.
- El panel de actualizaciones muestra cuándo la app espera a que el dispositivo quede inactivo. Se mantiene la instalación manual desde Ajustes.

[Cambios desde 1.1.21](https://github.com/Mrgaton/QuicPunch/compare/a7b47c3f1949fc929fd5539563a7a3550ceede3d...b614ace)
