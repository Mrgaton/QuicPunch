# Pools privados de descubrimiento

Un pool es un grupo pequeño cuyos miembros se encuentran entre sí sin anunciarse en público. Esta página explica qué publica hoy el descubrimiento, qué hacen otras redes, qué se ha elegido y qué se sigue viendo desde fuera.

Estado: **en pruebas**, en Ajustes → Privacidad → Pools privados. El descubrimiento público se mantiene y los dos funcionan a la vez. Sin pools, nada cambia: ni lo que se publica ni los valores predeterminados. La forma de crearlos, los nombres y las claves no son definitivos.

## Qué es público hoy

El descubrimiento público viene desactivado. El de la conexión directa se activa al responder a la pregunta inicial, y el de Tor pide aceptar un aviso. **Una vez activado, es público del todo:**

- [`NostrDiscovery`](../../QuicPunch/Discovery/NostrDiscovery.cs) publica un evento de tipo 27227 en cinco relés, al conectar y después cada 45 a 135 segundos. La etiqueta del canal (`CreateChannelTag`) sale de un texto fijo, así que es la misma para todos los usuarios. Cualquiera puede suscribirse.
- El contenido es JSON sin cifrar ([`WanAnnouncement` y `TorAnnouncement`](../../QuicPunch/Discovery/PeerDiscoveryManager.Announcements.cs)).
- El tipo 27227 es efímero: los relés [no deberían guardarlo](https://raw.githubusercontent.com/nostr-protocol/nips/master/01.md), pero nada se lo impide.

| Quién mira | Conexión directa | Tor |
| :--- | :--- | :--- |
| Un desconocido suscrito al canal | IP, puertos, nombre, identidad permanente y horas de conexión. Con el tiempo, los cambios de dirección | Dirección .onion, seudónimo, identidad Tor permanente y horas de conexión |
| El relé | Lo anterior y la IP que se conecta a él | Lo anterior y un nodo de salida de Tor |

Además, `AutoConnectDiscoveredPeers` vale `true` en [`PeerTransportOptions`](../../QuicPunch/PeerTransportOptions.cs): la aplicación abre sesión con los desconocidos que encuentra. No les da permisos ni confianza, pero les confirma que el equipo está ahí.

Las dos identidades no aparecen juntas en ningún anuncio, y cada red publica por su cuenta: un cambio en la conexión directa, o pegar una invitación, solo anuncia en la red afectada. Por eso hay un método por red (`PublishWanNostrDiscoveryAsync` y `PublishTorNostrDiscoveryAsync`) y ninguno para las dos.

Queda una pista que esto no evita: con los dos descubrimientos públicos activos, ambas identidades aparecen al abrir QuicNet y desaparecen al cerrarlo. Quien vigile los relés durante días puede relacionarlas por el horario. Para evitarlo hay que activar solo uno.

### Lo que ya existía

La biblioteca tenía [salas](../discovery/nostr-signaling.md#rooms) (`UsePool`, `JoinRoomAsync`), que QuicNet no usa. De ellas se aprovechan el canal derivado y el cifrado ([`DiscoveryGroup`](../../QuicPunch/Discovery/DiscoveryGroup.cs)), pero tal cual no sirven aquí:

- Un nodo está en una sola sala, que además decide quién puede abrir sesión. Entrar en una dejaría fuera a los contactos que no estén.
- La clave sale de un nombre que se puede adivinar, y no cambia nunca.
- Los anuncios van firmados con la clave Nostr permanente, así que el relé relaciona la sala con el canal público y con el buzón.
- WAN y Tor comparten sala.

## Qué hacen otras redes

| Red | Cómo se encuentran los equipos | Qué se aplica aquí |
| :--- | :--- | :--- |
| [Servicios onion v3](https://spec.torproject.org/rend-spec/deriving-keys.html) | Publican con claves que cambian cada día. Solo las calcula quien conoce la dirección | **La rotación diaria del canal** |
| [Hyperswarm](https://docs.pears.com/building-blocks/hyperswarm) | Un tema de 32 bytes. Conocerlo basta para entrar | **El secreto aleatorio de 32 bytes**, pero sin publicar la dirección en una tabla abierta |
| [Nostr NIP-59](https://raw.githubusercontent.com/nostr-protocol/nips/master/59.md) | Envuelve los mensajes con una clave de un solo uso | **La clave de un solo uso** y la identidad real dentro del cifrado |
| [Yggdrasil](https://yggdrasil-network.github.io/configurationref.html) y [cjdns](https://raw.githubusercontent.com/cjdelisle/cjdns/master/doc/configure.md) | Una contraseña limita quién se descubre en la red local. Las claves permitidas van aparte | **Encontrar y autorizar son cosas distintas** |
| [Tox](https://toktok.ltd/spec.html) | Un número en la dirección, que se cambia para cortar solicitudes no deseadas | **Renovar la clave** para que una invitación deje de valer |
| [Nebula](https://nebula.defined.net/docs/config/pki/) | Expulsa por lista de huellas, que debe llegar a cada equipo | Sin un servidor central, expulsar siempre exige avisar al resto |
| [Tailscale](https://tailscale.com/docs/concepts/control-data-planes) y [ZeroTier](https://docs.zerotier.com/controller/) | Un servidor de control conoce y autoriza a cada miembro | Se descarta: habría que mantener un servicio que lo ve todo |
| [Syncthing](https://docs.syncthing.net/users/security.html) | Un servidor traduce identidad a dirección y ve quién busca a quién | Se descarta por lo mismo |
| BitTorrent ([BEP 5](https://www.bittorrent.org/beps/bep_0005.html), [BEP 44](https://www.bittorrent.org/beps/bep_0044.html)) y [Kademlia de libp2p](https://github.com/libp2p/specs/blob/master/kad-dht/README.md) | Una tabla distribuida responde a cualquiera que pregunte | Se descarta: enseña la IP a equipos ajenos y BEP 44 admite unos 1000 bytes, cuando un anuncio con identidad poscuántica ronda los 27 000 |
| [Rendezvous de libp2p](https://github.com/libp2p/specs/blob/master/rendezvous/README.md) | Puntos de encuentro por nombre, que cualquiera puede consultar. El abuso queda sin resolver | Se descarta: es lo que ya da el canal público |

[Veilid](https://veilid.com/docs/private-routing/) oculta la IP con rutas privadas. En QuicNet ese papel lo cumple Tor. De Briar solo se pudieron leer extractos de su [especificación](https://code.briarproject.org/briar/briar-spec/), así que no se usa como referencia.

## El diseño

**Un pool es un secreto aleatorio de 32 bytes para una sola red**, la directa o Tor. La red forma parte de la invitación y de todas las claves derivadas, y nunca se publican juntas las dos identidades. Quien quiera las dos crea dos pools.

Solo sirve para encontrarse. No interviene en las sesiones, los permisos, la confianza ni la red local, y convive con el canal público.

| Pieza | Cómo funciona |
| :--- | :--- |
| Canal y cifrado | Se derivan del secreto y del día ([`DiscoveryPool`](../../QuicPunch/Discovery/DiscoveryPool.cs)). Cambian cada 24 horas, a una hora distinta en cada pool |
| Clave Nostr | Aleatoria en cada arranque y cada día. No se guarda |
| Identidad | El certificado, la clave Nostr permanente y la dirección viajan firmados dentro del cifrado |
| Repetición | La firma incluye una marca que depende del pool, del día y de la clave de un solo uso. Un miembro no puede volver a publicar el anuncio de otro |
| Tamaño | Se rellena en bloques de 2048 bytes para que la longitud no distinga a nadie |
| Tor | Circuitos propios para cada pool. Si Tor no está listo, no se conecta. No reacciona a los cambios de la conexión directa |
| Arranque | Si ya hay otro anuncio en marcha, espera hasta 15 segundos al azar para no coincidir |

### Crear, invitar, expulsar

- **Crear** genera el secreto. **Invitar** copia un código `qp://pool/…` que lo contiene: quien lo tenga es miembro y puede invitar a otros. Se puede pegar en Ajustes o donde se pegan las invitaciones de contacto. Antes de entrar, la aplicación dice de qué red es y qué verán los demás.
- **Expulsar es renovar la clave.** Se crea un secreto nuevo y hay que enviar la invitación a quien se quede. La persona expulsada conserva la identidad y la última dirección que vio, así que conviene bloquearla también.
- **Pausar** cierra el canal sin perder el pool. **Salir** borra el secreto.

Los secretos se guardan en `discovery-pools.json`, dentro del perfil. Si el archivo está dañado se avisa y no se sobrescribe. La API local (`/api/pools`) solo entrega la invitación cuando se pide, y ni los nombres ni los secretos llegan a los registros.

### Qué ve cada parte

| Quién | Ve | No ve |
| :--- | :--- | :--- |
| Un miembro | Nombre, identidad y dirección de los demás: IP en un pool directo, .onion en uno Tor. Y sus horas de conexión | La otra identidad de cada uno |
| El relé, pool directo | Las IP conectadas, cuáles comparten canal, y cuándo y cuánto publican | Nombres, identidades y el contenido |
| El relé, pool Tor | Que alguien publica desde Tor, cuándo y cuánto | Lo anterior y las IP |
| Un desconocido | Si vigila el tipo 27227, que hay un canal cifrado con cierta actividad | A quién pertenece o si es el mismo de ayer |

### Lo que se sigue filtrando

- **En un pool directo, el relé relaciona un día con otro por la IP.** Quien necesite ocultarla debe usar un pool Tor.
- El buzón sin conexión ([`NostrMailbox`](../../QuicPunch/Discovery/NostrMailbox.cs)) se suscribe con la clave Nostr permanente. Un relé puede unir esa clave con la IP y, por la IP, con el pool. Los pools no lo empeoran ni lo arreglan.
- El secreto no caduca. Quien lo consiga y haya guardado anuncios antiguos puede leerlos.
- La actividad de un pool permite estimar cuántos miembros tiene.

### Abuso

- Sin el secreto, lo que se publique en el canal no se descifra y se descarta.
- Un miembro malicioso puede inventarse identidades o publicar mucho. Se recuerdan como máximo 256 miembros por pool, se responde una vez cada 5 segundos y los candidatos se cuentan aparte de los públicos. La solución es renovar la clave.
- Hay 4 pools por red como máximo, porque cada uno abre su conexión con cada relé.
- Encontrar a alguien no le da nada. La aplicación puede abrir una sesión con otro miembro, igual que con un descubierto público, pero sigue siendo un desconocido hasta que lo aceptes.

### Compatibilidad

El anuncio público no cambia. Las versiones anteriores no ven los pools y rechazan `qp://pool/…` como invitación no válida.

## Límites y siguientes pasos

1. **Repartir la clave renovada.** Hoy hay que enviarla a mano. Se podría mandar por las sesiones ya autenticadas a quien se quede.
2. **Dueño del pool.** Una clave de administración que firme quién entra evitaría que cualquier miembro invite. Añade certificados, caducidad y recuperación, y no compensa hasta que haya grupos grandes.
3. **Invitación por QR**, con el [lector y el generador](../../QuicNet.Shared/wwwroot/invitation-codes.js) actuales.
4. **Red local.** La baliza LAN no usa los pools.
5. **Diagnóstico.** Con el descubrimiento público apagado indica «Descubrimiento: apagado» aunque haya un pool activo.

### Otra idea: salas públicas para conocerse

Anotada, sin diseñar ni empezar. En lugar de grupos cerrados con clave, lugares públicos, parecidos a servidores, donde la gente se descubra y **solo pueda hablar**: sin archivos, pantalla, control ni redes privadas hasta añadirse como contactos. Un pool no sirve para esto, porque su secreto lo tendría todo el mundo y enseña a cada miembro la dirección de los demás. Antes de diseñarlas hay que decidir:

- Quién aloja la sala: un servidor propio, los relés de Nostr o un equipo de un usuario.
- Cómo hablar sin enseñar la IP a desconocidos. Lo natural es que los mensajes pasen por la sala y solo se conecten directamente quienes se añadan.
- Qué identidad se muestra. Una por sala evitaría que se relacione con la de los contactos.
- Quién modera, y cómo se limitan el correo basura y los menores de edad.

Sin comprobar: Tor y relés reales, y Android. Las pruebas usan un relé local y un proxy de prueba.

## Código y pruebas

Los canales, la rotación y los miembros están en [`PeerDiscoveryManager.Pools.cs`](../../QuicPunch/Discovery/PeerDiscoveryManager.Pools.cs), el archivo en [`DiscoveryPoolStore.cs`](../../QuicPunch/Discovery/DiscoveryPoolStore.cs), la API en [`PoolsApiModule.cs`](../../QuicNet.Shared/WebUi/Modules/PoolsApiModule.cs) y la interfaz en [`pools.js`](../../QuicNet.Shared/wwwroot/pools.js).

```powershell
./scripts/test.ps1 -Tests pools,rooms,discovery-announcements
node scripts/test-web.mjs --browser --filter=Pools
```
