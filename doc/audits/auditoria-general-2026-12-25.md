# Auditoría general: conexión, datos, llamadas, privacidad y tecnología

25 de diciembre de 2026. Revisión del código tal como está hoy en `master`, con los cambios sin confirmar incluidos. **No se ha cambiado código, ni se han ejecutado pruebas ni mediciones.**

Cada hallazgo indica cómo se sabe:

- **Leído**: se ve directamente en el código.
- **Deducido**: consecuencia del código que no se ha reproducido.
- **Estimado**: cifra calculada, no medida.

## Resumen

La base es buena y está al día en lo difícil: QUIC con cifrado híbrido poscuántico, un stream por fotograma, colas acotadas, Zstandard en las actualizaciones y permisos por contacto. Los problemas se concentran en cuatro sitios:

1. **Fugas y falsas seguridades concretas.** El historial envía a los contactos la ruta local de los archivos (A1), y la interfaz puede decir que has dejado de enviar voz o pantalla cuando no es así (A2).
2. **El chat mezcla todo en un solo stream.** Los archivos comparten cola con los mensajes, y una espera de 5 a 10 s cierra el canal entero (A8, B1).
3. **El establecimiento de la conexión gasta más de lo necesario.** Hay firmas y mensajes que nadie usa, reenvíos sin memoria y una pérdida que obliga a repetirlo todo (A9 a A11).
4. **Dos piezas ya hechas siguen apagadas:** la migración QUIC y el relé. Son lo que más mejoraría la estabilidad (C1, C2).

### Qué haría primero

| Orden | Qué | Por qué | Tamaño |
| --- | --- | --- | --- |
| 1 | A1, A2 | Privacidad, y se arreglan en pocas líneas | Pequeño |
| 2 | A8, A12, A18 | Cortes del chat, de la conexión y de la VPN sin motivo visible | Pequeño o medio |
| 3 | A19 | Sin esto, quien tenga una conexión lenta no se actualiza nunca | Pequeño: el patrón ya existe en el proyecto |
| 4 | A9, A10, A11 | Conexión más rápida y con pérdidas | Medio |
| 5 | B1, B2, B3 | Archivos, disco y vídeo conjunto mucho más rápidos | Medio |
| 6 | B6, B7 | Eco en escritorio y audio de Android, lo más notable en una llamada | Medio |
| 7 | C1, C2 | Migración y relé | Grande, con plan ya escrito |

---

## A. Fallos de la implementación actual

### Privacidad

**A1. La ruta local de tus archivos llega a tus contactos.** *Leído.* La oferta de un archivo propio se guarda con la ruta completa del disco ([ChatApiModule.Files.cs:92](../../QuicNet.Shared/WebUi/Modules/ChatApiModule.Files.cs#L92)). Al sincronizar el historial se devuelve ese mensaje sin limpiar ([ChatApiModule.cs:137](../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs#L137)) y se envía en cada reconexión ([ChatHandler.cs:326](../../QuicNet.Shared/Protocols/ChatHandler.cs#L326)). La ruta suele contener el nombre de usuario del sistema. También ocurre por Tor, donde rompe el anonimato.
*Arreglo:* quitar `path` antes de enviar y no guardarlo dentro del mensaje. Los historiales ya sincronizados lo conservarán en el otro equipo.

**A2. La interfaz puede afirmar que ya no envías cuando sigues enviando.** *Leído.*
- «Dejar de enviar mi voz» marca el estado antes de llamar y no lo deshace si falla ([voice.js:1669](../../QuicNet.Shared/wwwroot/voice.js#L1669)). Lo mismo pasa al silenciar a un contacto ([voice.js:1652](../../QuicNet.Shared/wwwroot/voice.js#L1652)). La función equivalente para la pantalla sí lo deshace ([voice.js:1720](../../QuicNet.Shared/wwwroot/voice.js#L1720)).
- Al dejar de compartir, el error se ignora y se muestra igualmente «Has dejado de compartir la pantalla» ([voice.js:2151](../../QuicNet.Shared/wwwroot/voice.js#L2151)).

Es improbable, porque la orden va al propio equipo, pero es el peor error posible en ese botón. *Arreglo:* confirmar con la respuesta y, si falla, decirlo y dejar el estado anterior.

**A3. «Eliminar» y «mensajes temporales» no borran del disco.** *Leído.* La base del chat no activa `secure_delete` ni se compacta, así que el texto puede quedar recuperable en el archivo. El buzón sí lo hace ([SqliteMailboxStore.cs:55](../../QuicPunch/Discovery/SqliteMailboxStore.cs#L55)). *Arreglo:* copiar ese ajuste.

**A4. La identidad de Tor se sustituye sin avisar.** *Leído.* Si `tor_identity.key` no se puede leer, se crea otra encima ([QuicPunch.TorLifecycle.cs:104](../../QuicPunch/QuicPunch.TorLifecycle.cs#L104)) y tus contactos pierden tu dirección. Además se guarda en claro y sin limitar permisos ([QuicPunch.TorLifecycle.cs:219](../../QuicPunch/QuicPunch.TorLifecycle.cs#L219)). El relé ya lo hace bien: se niega a reemplazar una identidad dañada y la escribe solo para su dueño.

**A5. El historial sincronizado no comprueba el autor.** *Leído.* Todo lo recibido se guarda como mensaje del contacto ([ChatApiModule.cs:154](../../QuicNet.Shared/WebUi/Modules/ChatApiModule.cs#L154)). Si pierdes tu base, tus propios mensajes vuelven como suyos. Un contacto también puede insertar mensajes con la fecha que quiera. *Arreglo:* enviar el autor, marcar lo recuperado como «recuperado del contacto» y acotar las fechas.

**A6. En Linux, «reiniciar como administrador» crea archivos que cualquiera puede leer y modificar.** *Leído.* El guion usa `umask 0000` y desactiva el aislamiento de WebKit ([LanApiModule.cs:169](../../QuicNet.Shared/WebUi/Modules/LanApiModule.cs#L169)). *Arreglo inmediato:* `umask 077` y devolver la propiedad al usuario. El de fondo es C8.

**A7. Una invitación a una sala de vídeo se acepta sola.** *Leído.* Un contacto con ese permiso te mete en su sala sin preguntar si no estás en otra ([RoomCoordinator.cs:375](../../QuicNet.Shared/Watch/Services/RoomCoordinator.cs#L375)). *Arreglo:* mostrar una invitación.

### Conexión

**A8. Una espera corta cierra el canal entero.** *Leído.* Es el mismo defecto en dos capas: si se cancela una escritura a medias, no se puede seguir usando el stream y se cierra.
- **Chat:** 10 s para enviar un mensaje ([ChatApiModule.Outbox.cs:195](../../QuicNet.Shared/WebUi/Modules/ChatApiModule.Outbox.cs#L195)) y 5 s para una reacción. Al vencer se cierra el stream ([ChatHandler.cs:118](../../QuicNet.Shared/Protocols/ChatHandler.cs#L118)). Como los archivos usan el mismo canal, una reacción durante una transferencia lenta puede cortar las dos cosas.
- **Conexión completa:** el límite de 3 s de un mensaje de control ([QuicPeerMultiplexer.cs:199](../../QuicPunch/Multiplexer/QuicPeerMultiplexer.cs#L199)) cierra todo el transporte, llamada incluida ([QuicPeerMultiplexer.cs:931](../../QuicPunch/Multiplexer/QuicPeerMultiplexer.cs#L931)).

*Arreglo:* el límite debe afectar solo a la espera del turno. Una vez empezada la trama, terminarla con el tiempo de vida del canal, o usar una cola con un único escritor.

**A9. El mensaje ACK no sirve para nada y se firma en cada saludo.** *Leído.* Quien lo recibe lo descarta siempre ([AckHandler.cs:21](../../QuicPunch/PacketHandler/AckHandler.cs#L21)), porque nadie activa `AcceptSharedPeers`. Quien lo envía ya va sin contactos ([HelloHandler.cs:169](../../QuicPunch/PacketHandler/HelloHandler.cs#L169)). Cuesta una firma ML-DSA y unos 3,4 KB por saludo ([HelloHandler.cs:213](../../QuicPunch/PacketHandler/HelloHandler.cs#L213), [HelloHandler.cs:319](../../QuicPunch/PacketHandler/HelloHandler.cs#L319)). *Arreglo:* dejar de enviarlo.

**A10. Cada reintento parece un mensaje nuevo.** *Leído.* El mismo registro firmado se publica con otro identificador cada 150–500 ms ([QuicPunch.Connections.cs:90](../../QuicPunch/QuicPunch.Connections.cs#L90), [ControlExchange.cs:108](../../QuicPunch/Security/ControlExchange.cs#L108)). El receptor lo descarga y verifica otra vez, y la tabla de ofertas puede expulsar las que aún valen. *Arreglo:* publicar una vez y reenviar la misma oferta.

**A11. Perder un paquete obliga a repetir el mensaje entero.** *Leído; las cifras son estimadas.* Los fragmentos se recomponen con una máscara, pero no hay forma de pedir los que faltan ([ControlExchange.cs:202](../../QuicPunch/Security/ControlExchange.cs#L202)). Con unos 10 paquetes por mensaje y un 5 % de pérdida, llega completo un 60 % de las veces. *Arreglo:* que `Fetch` incluya la máscara de los fragmentos recibidos.

**A12. Un error de red puede dejar sorda la conexión o gastar CPU sin parar.** *Leído; el efecto es deducido.* Con `InvalidArgument` el bucle de recepción termina y no vuelve ([QuicPunch.Receive.cs:144](../../QuicPunch/QuicPunch.Receive.cs#L144)). Con cualquier otro `SocketException` repetido, vuelve a intentarlo sin pausa. *Arreglo:* espera creciente y recrear el socket.

**A13. Un reloj desajustado impide conectar.** *Leído.* La petición se descarta si llega más de 25 s antes o 5 s después ([HandshakeHandler.cs:43](../../QuicPunch/PacketHandler/HandshakeHandler.cs#L43)). La corrección horaria puede tener una hora ([PreciseTime.cs:104](../../QuicPunch/Helpers/PreciseTime.cs#L104)). El diagnóstico lo avisa, pero la conexión no se recupera. *Arreglo:* usar el reto reciente como prueba de actualidad y ampliar el margen.

**A14. Si se llena la memoria de envío, falla en vez de esperar.** *Leído.* Con la cola de un stream llena se espera; con el límite global alcanzado se devuelve un error ([qp_transport.c:985](../../QuicPunch.AndroidProbe/native/qp_transport.c#L985)) que llega como `IOException` ([MsQuicBridgeTransport.cs:614](../../QuicPunch/Tor/MsQuicBridgeTransport.cs#L614)). Varios envíos grandes a la vez pueden cortarse.

**A15. Cerrar un stream bloquea un hilo hasta 1,5 s.** *Leído.* La espera es nativa y síncrona ([qp_transport.c:1060](../../QuicPunch.AndroidProbe/native/qp_transport.c#L1060)), y `DisposeAsync` también la hace ([MsQuicBridgeTransport.cs:636](../../QuicPunch/Tor/MsQuicBridgeTransport.cs#L636)). Con un stream por fotograma y mala red, puede agotar los hilos disponibles.

**A16. Los paquetes mal formados de cualquiera generan errores con traza completa.** *Leído.* Ocurre en [HelloHandler.cs:328](../../QuicPunch/PacketHandler/HelloHandler.cs#L328) y [QuicPunch.Receive.cs:153](../../QuicPunch/QuicPunch.Receive.cs#L153). Llenan el registro y, si has aceptado los informes, también se envían. *Arreglo:* contarlos y registrar un resumen.

**A17. La lista de contactos se reescribe entera sin que cambie nada.** *Leído.* Cada anuncio renovado lleva la hora como revisión ([PeerDiscoveryManager.Announcements.cs:43](../../QuicPunch/Discovery/PeerDiscoveryManager.Announcements.cs#L43)), y esa revisión cuenta como cambio del contacto ([PeerStore.cs:101](../../QuicPunch/Helpers/PeerStore.cs#L101)). El guardado es inmediato y espera al disco ([PeerStore.cs:761](../../QuicPunch/Helpers/PeerStore.cs#L761)). Son, por contacto conectado, uno cada 1–2 min, más otro por actividad cada minuto. *Arreglo:* guardar la revisión aparte y agrupar los guardados.

### Estabilidad

**A18. Una ráfaga puede tirar la VPN en Windows.** *Leído; el efecto es deducido.* Si el búfer de Wintun se llena se lanza una excepción ([WintunSession.cs:72](../../QuicPunch.Vpn/Windows/WintunSession.cs#L72)) que termina la sesión del servicio ([VpnBrokerHost.cs:106](../../QuicPunch.Vpn/Broker/VpnBrokerHost.cs#L106)). En Linux el paquete simplemente se descarta, que es lo correcto.

**A19. Las actualizaciones no terminan en conexiones lentas.** *Leído.* Hay 10 minutos para toda la descarga ([AutoUpdateService.cs:377](../../QuicNet.Shared/Updates/AutoUpdateService.cs#L377)), siempre se empieza de cero ([AutoUpdateService.cs:385](../../QuicNet.Shared/Updates/AutoUpdateService.cs#L385)) y el parcial se borra ([AutoUpdateService.cs:415](../../QuicNet.Shared/Updates/AutoUpdateService.cs#L415)). El APK ocupa 72,5 MB: hace falta cerca de 1 Mbit/s sostenido. *Arreglo:* copiar lo que ya hace la descarga del modelo de voz, que reanuda y solo limita la inactividad ([SpeechModelStore.cs:238](../../QuicNet.Shared/Speech/SpeechModelStore.cs#L238)).

**A20. Los cierres inesperados no dejan rastro.** *Leído.* La excepción solo se escribe en la consola ([Program.cs:69](../../QuicNet/Program.cs#L69)), y en las versiones publicadas la consola está anulada ([Program.cs:124](../../QuicNet/Program.cs#L124)). El aviso remoto exige haberlo aceptado. *Arreglo:* escribirla en un archivo local de forma síncrona.

**A21. El registro no tiene límite total y puede morir en silencio.** *Leído.* Rota cada 50 MB, pero no borra los antiguos, y un error de escritura detiene el trabajador. *Arreglo:* tope de espacio y reintento.

**A22. Android arranca y cierra el nodo en el hilo principal.** *Leído; el bloqueo es deducido.* Ocurre en [AndroidConnectionService.cs:222](../../QuicNet.AndroidApp/AndroidConnectionService.cs#L222) y [AndroidConnectionService.cs:555](../../QuicNet.AndroidApp/AndroidConnectionService.cs#L555). En un móvil lento puede salir «La aplicación no responde».

### Menores

- **A23.** Consultar el estado lo modifica: pintar la lista renueva «visto por última vez» ([StatusPeerProjection.cs:52](../../QuicNet.Shared/WebUi/Modules/StatusPeerProjection.cs#L52)). *Leído.*
- **A24.** Código sin uso: `ResumptionTicket`, que se copia y guarda pero nunca se usa, y el reinicio con `--elevated` ([Program.cs:384](../../QuicNet/Program.cs#L384)), que nadie interpreta. *Leído.*
- **A25.** Textos rotos en [PeerStore.cs:896](../../QuicPunch/Helpers/PeerStore.cs#L896) y [PeerStore.cs:1043](../../QuicPunch/Helpers/PeerStore.cs#L1043) («VersiÃ³n»), y varios errores de la API en inglés. *Leído.*
- **A26.** El buzón Nostr está desactivado en la aplicación ([ChatHandler.cs:22](../../QuicNet.Shared/Protocols/ChatHandler.cs#L22)), pero su código se suscribe al canal público `quicpunch-global` para luego descartarlo ([NostrMailbox.cs:569](../../QuicPunch/Discovery/NostrMailbox.cs#L569)). Conviene corregirlo antes de reactivarlo. *Leído.*

---

## B. Arreglos rápidos y mejoras acotadas

### Datos y archivos

**B1. Los archivos del chat van sin comprimir y por el canal de los mensajes.** *Leído.* Comparten stream y prioridad, así que un archivo grande retrasa los mensajes. Antes de ofrecerlo, además, se copia entero ([ChatApiModule.Files.cs:54](../../QuicNet.Shared/WebUi/Modules/ChatApiModule.Files.cs#L54)).
- Un stream propio por archivo, con prioridad baja.
- Zstandard nivel 1–3 por bloques. Probar el primero y desactivarlo si no gana un 3–5 %: fotos, vídeos y `.zip` no comprimen.
- Negociarlo como capacidad para no romper versiones anteriores.

**B2. El disco virtual está limitado por la latencia.** *Leído; la cifra es estimada.* Pide un bloque de 128 KiB y espera la respuesta antes de pedir el siguiente ([DiskRead.cs:25](../../QuicNet.Shared/VirtualDisk/DiskRead.cs#L25)). Cada bloque viaja como Base64 dentro de JSON, un 33 % más ([VirtualDiskHandler.cs:105](../../QuicNet.Shared/VirtualDisk/VirtualDiskHandler.cs#L105)). Con 50 ms de ida y vuelta, el techo es de unos 2,5 MB/s por rápida que sea la línea. *Arreglo:* tramas binarias y de 8 a 16 peticiones en vuelo.

**B3. El vídeo conjunto tiene el mismo problema.** *Leído.* Baja un bloque de 1 MiB cada vez con un único turno ([MediaLibrary.cs:37](../../QuicNet.Shared/Watch/Services/MediaLibrary.cs#L37)), sin adelantarse y con 4 MiB de memoria. *Arreglo:* de 4 a 8 bloques por delante y caché en disco. El reloj de la sala se mide una sola vez por conexión: conviene repetirlo y quedarse con la muestra de menor latencia.

**B4. El historial se reenvía entero en cada reconexión.** *Leído.* Hasta 1.000 mensajes, uno por trama y sin comprimir ([ChatHandler.cs:331](../../QuicNet.Shared/Protocols/ChatHandler.cs#L331)). *Arreglo:* mandar la última posición conocida, enviar solo lo nuevo y comprimir el lote. Aquí el texto repetitivo sí comprime muy bien.

**B5. Base de datos del chat.** *Leído.* Abre una conexión por operación y no usa WAL. Con `journal_mode=WAL`, `synchronous=NORMAL` y una conexión mantenida irá mucho más suelta. FTS5 permitiría buscar en todo el historial, no solo en lo cargado.

### Llamadas

**B6. En Windows y Linux no hay cancelación de eco ni de ruido.** *Leído.* Quien use altavoces devuelve la voz del otro. Android sí la tiene, por el origen `VoiceCommunication` ([AndroidAudioBackend.cs:43](../../QuicNet.AndroidApp/AndroidAudioBackend.cs#L43)). Windows usa además la interfaz `waveIn`/`waveOut`, muy antigua. *Arreglo:* WASAPI en Windows, `module-echo-cancel` en Linux, y el módulo de audio de WebRTC (AEC3) si se quiere el mismo resultado en todas partes.

**B7. Android no se comporta como una app de llamadas.** *Leído.* No pide el foco de audio, no cambia al modo de comunicación y no permite elegir auricular, altavoz o Bluetooth. La música no se pausa y una llamada telefónica choca con la tuya. *Arreglo:* la biblioteca Core-Telecom de Jetpack resuelve casi todo.

**B8. Opus supone siempre un 10 % de pérdida.** *Leído.* Es un valor fijo ([OpusVoiceCodec.cs:56](../../QuicPunch/Helpers/OpusVoiceCodec.cs#L56)), aunque la pérdida real ya se mide para la redundancia. Sin pérdidas se malgastan bits en protección. *Arreglo:* pasarle la medida. Faltan también DTX, para no enviar en silencio, y estéreo en el sonido de la pantalla.

**B9. La calidad de la pantalla solo reacciona a pérdidas fuertes.** *Leído.* Hace falta un 8 % de pérdida en varios intervalos, no baja de un tercio del bitrate y no reduce resolución ([ScreenBandwidthController.cs:30](../../QuicNet.Shared/Video/ScreenBandwidthController.cs#L30)). *Arreglo:* usar también el aumento de latencia y bajar resolución. El vídeo va además con la misma prioridad que otros datos ([VoiceCallHandler.Media.cs:258](../../QuicNet.Shared/Protocols/VoiceCallHandler.Media.cs#L258)); debería ir por encima de los archivos.

**B10. Colores alterados con el codificador FFmpeg.** *Leído.* Solo el codificador nativo de Windows indica BT.709; el visor lo da por supuesto desde 720p. Ya señalado en la [investigación de streaming](investigacion-streaming-pantalla-2026-12-22.md) y sigue abierto.

### Batería y consumo

**B11. Demasiados temporizadores despiertan el equipo.** *Leído.* Presencia cada 3 s, revisión de contactos cada 2 s, avatar y VPN cada 1 s, mantenimiento cada 250 ms y una baliza LAN firmada cada 2 s. En el móvil es el principal gasto en reposo. *Arreglo:* reaccionar a cambios y agrupar el resto en un reloj común adaptable.

**B12. Los anuncios gastan datos.** *Estimado.* Unos 20–25 KB cada 35–55 s a cinco relés son 9–10 MB por hora. *Arreglo:* anunciar al cambiar de red y, si no, cada varios minutos.

**B13. Cada conexión QUIC crea su propio grupo de hilos.** *Leído.* Se abre un registro de MsQuic por conexión ([qp_transport.c:594](../../QuicPunch.AndroidProbe/native/qp_transport.c#L594)). La documentación recomienda uno por aplicación, porque cada uno crea sus propios hilos. *Arreglo:* uno compartido con contador de usos.

**B14. El servidor web local reenvía y reprocesa todo.** *Leído.* `no-store` en todas las respuestas ([WebUiServer.cs:908](../../QuicNet.Shared/WebUi/WebUiServer.cs#L908)) y búsqueda lineal de cada recurso. *Arreglo:* índice en memoria y `ETag` para los estáticos.

### Seguridad y privacidad

**B15. El límite por dirección se esquiva con IPv6.** *Leído.* Cuenta direcciones sueltas, y cualquiera dispone de millones. Con la tabla llena rechaza a los nuevos ([IpRateLimiter.cs:49](../../QuicPunch/Helpers/IpRateLimiter.cs#L49)). *Arreglo:* agrupar por /64, como ya hace el `AddressLimiter` del relé.

**B16. La aplicación se identifica sin necesidad.** *Leído.* Se presenta a los relés como `QuicPunch-Discovery/1.0` ([NostrDiscovery.cs:201](../../QuicPunch/Discovery/NostrDiscovery.cs#L201)) y etiqueta sus anuncios. Un relé puede listar los equipos que se anuncian. *Arreglo:* quitar ambas marcas.

**B17. Copia de identidad protegida con PBKDF2.** *Leído.* 600.000 vueltas ([PqIdentity.cs:420](../../QuicPunch/Helpers/PqIdentity.cs#L420)) no es inseguro, pero una tarjeta gráfica lo ataca bien. *Arreglo:* Argon2id con un identificador nuevo; el formato ya lo admite.

**B18. Borrar contactos desconectados no enseña cuáles.** *Leído.* Pide confirmación, pero no dice cuántos ni permite deshacer. Alguien caído un minuto se pierde con su confianza.

**B19. El adaptador VPN sin aislar abre todo el tráfico entrante.** *Leído.* Crea una regla de cortafuegos general y marca la red como privada ([WindowsVpnAdapter.cs:91](../../QuicPunch.Vpn/Windows/WindowsVpnAdapter.cs#L91)). Si el proceso muere, la regla se queda. *Arreglo:* limitarla y limpiarla al arrancar.

---

## C. Problemas de diseño

**C1. La migración QUIC está hecha pero apagada.** *Leído.* `EnableActiveMigration` es `false` ([PeerTransportOptions.cs:7](../../QuicPunch/PeerTransportOptions.cs#L7)) y nadie lo cambia. Al pasar de wifi a datos se reconecta en vez de continuar. Según el [encargo de movilidad](encargo-movilidad-llamadas-2026-12-21.md), los huecos ya están cerrados y activarla es decisión tuya. *Propuesta:* activarla en beta y medir cortes. El paso siguiente es **QUIC multipath**: mantener wifi y móvil a la vez.

**C2. Si no hay camino directo, solo queda Tor.** *Leído.* Con dos NAT difíciles o UDP bloqueado, una llamada por Tor no es viable. El [relé propio](../architecture/public-relay.md) tiene programadas las fases R0 a R2 y es de buena calidad, pero la aplicación no lo usa. *Propuesta:* adelantar **R5** y conectar por el relé desde el primer momento, para pasar luego a directo sin cortar. Es el enfoque de iroh. Para llamadas hará falta R4 (UDP).

**C3. El saludo inicial va firmado, pero no cifrado.** *Leído.* Quien observe la red ve identidad, certificado, nombre y direcciones locales ([HelloHandler.cs:211](../../QuicPunch/PacketHandler/HelloHandler.cs#L211)), además de cabeceras fijas que delatan la aplicación. Permite seguir a una persona entre redes. *Propuesta:* cifrar el primer mensaje para el destinatario, cuya clave ya se conoce por la invitación, con un esquema híbrido como el del relé.

**C4. Conectar cuesta muchas idas y vueltas.** *Estimado: 15 o más.* Cada mensaje firmado necesita unas 2,5, y se encadenan saludo, negociación, perforación, QUIC y autenticación, esta última en unos siete pasos. Con 100 ms de latencia es más de un segundo y medio. *Propuesta:* solapar perforación y negociación, y unir la autenticación en dos mensajes. C3 y C4 conviene hacerlos juntos, porque ambos cambian el protocolo.

**C5. Las llamadas en grupo envían una copia a cada persona.** *Leído.* Con cinco personas subes cuatro vídeos iguales, y el que peor conexión tiene baja la calidad de todos. *Propuesta:* dos calidades simultáneas o AV1 por capas temporales. Después, que un participante con buena línea reenvíe, cifrado de extremo a extremo.

**C6. No hay mensajes sin conexión ni aviso en Android.** *Leído.* Ambos deben estar conectados. Android depende de un servicio siempre vivo, que gasta batería y que algunos fabricantes matan. *Propuesta:* un buzón cifrado y UnifiedPush para despertar la app. Si se reactiva el buzón Nostr, necesita secreto hacia adelante: hoy usa una clave válida un año.

**C7. El historial se guarda sin cifrar.** *Leído.* La identidad está protegida y los mensajes no. *Propuesta:* SQLCipher o cifrado por campo, con la clave en el almacén del sistema.

**C8. Para VPN y discos se ofrece ejecutar la aplicación entera como administrador.** *Leído.* Ya existe un servicio pequeño y bien restringido. *Propuesta:* usar solo ese y retirar el reinicio elevado.

**C9. La VPN está hecha paquete a paquete.** *Leído.* Solo IPv4 y un paquete por datagrama. A través del servicio se añaden dos escrituras en una tubería por paquete ([VpnBrokerHost.cs:67](../../QuicPunch.Vpn/Broker/VpnBrokerHost.cs#L67)). *Propuesta:* lotes, memoria compartida e IPv6. El servicio podría configurar la red con la API de Windows en lugar de `netsh` y PowerShell.

**C10. El disco depende de un componente retirado de Windows.** *Leído.* Se monta con WebClient, que Microsoft marcó como obsoleto en 2023 y ya no arranca por defecto. *Propuesta:* WinFsp o Projected File System.

---

## D. ¿Usa lo último?

| Área | Hoy | Alternativa actual | Opinión |
| --- | --- | --- | --- |
| Cifrado del transporte | TLS 1.3 con X25519 + ML-KEM-768 | — | **Al día** |
| Firmas | ML-DSA-65 | — | **Al día.** Lo mejorable es cuántas se hacen (A9, A10) |
| Actualizaciones | Zstandard 19, ventana de 128 MB | Diferencias entre versiones | Mejorable: solo se descarga completo |
| Registros | Zstandard | — | **Al día** |
| Anuncios | Brotli 5 | Zstandard con diccionario | Ganancia mínima. No tocar |
| Mensajes, historial y archivos | **Sin comprimir** | Zstandard | **Cambiar en historial y archivos** (B1, B4). En un mensaje suelto apenas ahorra |
| Disco virtual | JSON + Base64 | Tramas binarias | **Cambiar** (B2) |
| Resumen de archivos | SHA-256 | BLAKE3 en árbol | Útil para verificar por partes al reanudar. No urgente |
| Códec de voz | Concentus, Opus en C# | libopus 1.6.1 | **Cambiar**, ver abajo |
| Pérdidas de voz | FEC y copias propias | DRED | **Cambiar** junto con lo anterior |
| Eco y ruido en escritorio | Nada | WebRTC AEC3, RNNoise | **Añadir** (B6) |
| Códec de vídeo | H.264, HEVC, VP9 y AV1 | AV1 por hardware con herramientas de pantalla | Bien. Falta AV1 en el codificador nativo |
| Transporte de vídeo | Un stream por fotograma con paridad | Media over QUIC | Misma idea. Aún es borrador: no adoptar el formato |
| Congestión | BBR de MsQuic | BBRv3 | Aún experimental en el IETF. Esperar a MsQuic |
| Varias rutas | No | QUIC multipath | Seguir. Antes, activar la migración (C1) |
| Atravesar NAT | Protocolo propio | Borradores de NAT traversal en QUIC | El propio cubre más casos. No cambiar |
| Mensajes sin conexión | NIP-17, apagado | MLS (Marmot) o Double Ratchet | Decidir antes de reactivarlo (C6) |
| Contraseña de la copia | PBKDF2 | Argon2id | Cambiar (B17) |
| Audio de Windows | `waveIn`/`waveOut` | WASAPI | **Cambiar** (B6) |

No he encontrado Deflate, MD5, RC4 ni otros algoritmos rotos en uso. Gzip solo aparece al leer el paquete de Tor y un catálogo. SHA-1 solo se admite como variante al comprobar los registros públicos de certificados ([CertificateTransparencyLog.cs:349](../../QuicPunch/Security/CertificateTransparencyLog.cs#L349)); conviene retirarlo.

### Voz: el cambio con más recorrido

**DRED** mete en cada paquete hasta un segundo de audio pasado con cerca de 1/50 del bitrate. Hoy la redundancia propia envía copias completas, que cuestan el 100 % o el 200 % más y cubren mucho menos tiempo. Con DRED, un corte de medio segundo podría recuperarse casi sin coste.

Hace falta cambiar Concentus por la biblioteca nativa. El proyecto ya distribuye bibliotecas nativas en las tres plataformas, así que el camino existe. Tres advertencias:
- DRED sigue siendo un borrador, y el de Opus 1.6 no es compatible con el de 1.5: hay que negociar la versión.
- El modelo aumenta el tamaño del paquete y el uso de CPU en el móvil.
- La ampliación de banda de Opus 1.6 solo actúa con voz a bitrate bajo; a 96 kb/s no aporta nada.

---

## Lo que está bien y conviene no tocar

- Sellado de identidad ligado al canal, con revocación y protección contra versiones antiguas.
- Colas acotadas que descartan lo viejo antes que lo nuevo.
- Redundancia de voz que sube y baja sola con histéresis.
- Actualizaciones con doble firma, comprobación de arranque y vuelta atrás.
- Servicio de la VPN con dueño, política de administrador y filtro de paquetes.
- Acceso a la interfaz local con billete de un uso, cookie, CSRF y comprobación de origen. No he encontrado inyección de HTML en lo revisado.
- DNS cifrado con direcciones fijas y sin recurrir al del sistema.
- Modo solo Tor con una única puerta de salida, y diagnóstico de conexión en lenguaje claro.

De la [auditoría de seguridad](auditoria-seguridad-2026-12-20.md) siguen abiertos el manifiesto de actualización sin caducidad y `'unsafe-inline'` en la interfaz ([WebUiServer.cs:912](../../QuicNet.Shared/WebUi/WebUiServer.cs#L912)).

## Qué se ha revisado y qué no

**Línea a línea:** todo el núcleo `QuicPunch` (conexión, cifrado, descubrimiento, multiplexor, Tor y puente nativo), protocolos de chat, llamadas, disco y vídeo conjunto, API y servidor local, actualizaciones, la VPN entera y el protocolo del relé.

**Solo en parte:**
- Interfaz web: `voice.js` casi entero y secciones de `chat.js`, `dashboard.js` y `app.js`. Sin leer `experience.js`, `virtual-disk.js`, `remote-input.js`, `speech.js` y otros menores.
- Android: faltan el visor de vídeo, el control remoto y parte de la captura.
- Escritorio: ventana, dispositivos virtuales y lector de pantalla.
- Relé, rutas y WARP: el servidor principal y lo esencial. No forman parte de lo que usa hoy la aplicación, salvo las rutas.

**No se ha hecho:** ejecutar pruebas, medir rendimiento, probar en dispositivos ni auditar las pruebas. Las cifras marcadas como estimadas deberían medirse antes de invertir en ellas, sobre todo A11, B2 y C4.

## Fuentes

Consultadas mediante buscador; no se han leído los documentos completos.

- Opus: [versión 1.6](https://opus-codec.org/release/stable/2025/12/15/libopus-1_6.html), [novedades](https://opus-codec.org/demo/opus-1.6), [descargas](https://opus-codec.org/downloads/) y [borrador de DRED](https://datatracker.ietf.org/doc/draft-ietf-mlcodec-opus-dred/).
- QUIC: [multipath, borrador 21](https://datatracker.ietf.org/doc/draft-ietf-quic-multipath/) (enviado para publicarse; no he confirmado que tenga número de RFC), [NAT traversal](https://datatracker.ietf.org/doc/draft-seemann-quic-nat-traversal/) y [la variante de iroh](https://datatracker.ietf.org/doc/draft-bruynooghe-n0-quic-nat-traversal/).
- [BBRv3](https://datatracker.ietf.org/doc/draft-ietf-ccwg-bbr/) y [Media over QUIC](https://datatracker.ietf.org/doc/draft-ietf-moq-transport/), ambos borradores.
- [API de MsQuic](https://microsoft.github.io/msquic/msquicdocs/docs/API.html): un registro por aplicación.
- Android: [Core-Telecom](https://developer.android.com/develop/connectivity/telecom/voip-app/telecom) y [UnifiedPush](https://f-droid.org/es/2022/12/18/unifiedpush.html).
- Windows: [cancelación de eco en WASAPI](https://learn.microsoft.com/windows/win32/api/audioclient/nn-audioclient-iacousticechocancellationcontrol) (desde Windows 11 y solo si el micrófono la ofrece) y [retirada de WebClient](https://learn.microsoft.com/en-us/answers/questions/1609470/inquiry-about-the-deprecation-of-webclient-webdav).
- [Contraseñas, OWASP](https://cheatsheetseries.owasp.org/cheatsheets/Password_Storage_Cheat_Sheet.html), [Zstandard en .NET 11](https://learn.microsoft.com/dotnet/core/whats-new/dotnet-11/libraries) y [revisión de Marmot](https://leastauthority.com/white-noise-marmot-protocol-review-summary-report/).


## Estado de los arreglos (2026-12-25, sin confirmar en Git)

**Hechos:** A1–A26, B1–B7, B10–B19, Argon2id con el vector de la RFC 9106 y las fugas menores de `HandshakeHandler` y `TorQuicConnectionManager`. Quedan en inglés los errores CSRF y «Not found». De B9 está todo menos bajar la resolución.

**`--test-wan-mobility` (resuelto):** cada respuesta STUN enumeraba todas las interfaces de red, unos 75 ms dentro de un bloqueo, y con carga se agotaba el plazo de la prueba. La lista de direcciones locales se conserva ahora 2 s. También gastaba CPU y batería fuera de las pruebas.

**Fallo nuevo encontrado al repetir pruebas (resuelto):** cuando varias transferencias llenaban la memoria compartida del puente, la que recibía se cancelaba con el error -2. Ahora se detiene, QUIC frena al emisor y continúa al quedar memoria.

**Eco y ruido (B6):** en Windows el micrófono se abre en modo de comunicaciones y el sistema aplica sus efectos; en Linux se usa `module-echo-cancel`. Hay un interruptor en los ajustes del micrófono. Abrir el dispositivo en este modo y consultar sus efectos está probado sin grabar; nadie ha escuchado el resultado. En este modo Windows puede bajar el volumen de otras aplicaciones durante la llamada.

**Android (A22, B7):** el nodo arranca fuera del hilo principal y la llamada usa modo de comunicación, foco de audio y elección de salida. El código compila contra las bibliotecas de referencia de Android; no se ha generado el APK ni se ha probado en un teléfono.

**Migración QUIC (C1):** activa por defecto. Solo se mueve el cliente y solo hacia un servidor con puerto abierto o IPv4 pública directa. También lo intenta cuando la red antigua sigue asignada pero no responde. Pasa en Windows y en el laboratorio de Linux, con puerto abierto y cerrado. Sin medir en dispositivos reales.

**Puente nativo:** recompilado para Windows, Linux x64 y Android ARM64, con la procedencia al día. El de Android x86_64 (emulador) no está en este equipo y se genera al necesitarlo.

**Opus 1.6.1 con DRED (B8):** compilado dentro del puente nativo de las tres plataformas, sin negociar versión. Medido con voz sintetizada y ráfagas de 10 a 50 ms que suman un 5 % de pérdidas: de 151 tramas inventadas se pasa a 6 con el resumen en paquetes alternos (+17 kb/s); una copia completa costaba +73 kb/s. Durante las pausas se deja de enviar casi todo.
- El resumen cubre 120 ms y no un segundo: para usarlo hay que esperar al paquete siguiente, y esperar más retrasaría la conversación.
- **Pantalla:** Opus nativo y estéreo, pero sin DRED, porque su modelo solo describe voz. Conserva las copias completas.
- **Micrófono virtual:** usa datagramas, DRED en paquetes alternos y el búfer de las llamadas.
- Probado en Windows y Linux. En Android solo se ha compilado: falta medir CPU y batería en un teléfono. Nadie ha escuchado el resultado en una llamada real.

**Pendientes:** llamadas en grupo (C5, [plan](plan-llamadas-grupo-2026-12-25.md)), y con ellas bajar la resolución. `-Tests all` completo está sin ejecutar.
