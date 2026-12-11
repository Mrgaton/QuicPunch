# Plan de VPN por zonas en QuicNet

La pantalla Red privada tendrá zonas independientes. Creas una zona, eliges una subred e invitas a los dispositivos una vez. Cada dispositivo recibe una IP estable y puede pertenecer a varias zonas a la vez. QuicNet reutiliza sus identidades y su transporte QUIC para conectar a los miembros.

## Creación y uso cotidiano

**LAN principal** aparece siempre en primer lugar. En instalaciones nuevas está habilitada con asignación automática en `10.0.0.0/24`. Si ya tenías una VPN configurada, la tarjeta utiliza su configuración para conservar el estado de activación, las direcciones y los permisos. Cada contacto se añade de forma explícita. QuicNet envía tráfico por la sesión directa del destinatario y utiliza el MTU que ese equipo anuncia. El tráfico externo mantiene la salida del sistema.

| Perfil | Ejemplo | Asignación de IP | Acceso |
| --- | --- | --- | --- |
| Juegos | `10.0.0.0/24` | Automática al entrar, con opción de reservar una IP. | Comunicación entre miembros y descubrimiento IPv4 limitado a la interfaz de la zona. |
| Servicios | `192.168.20.0/24` | Reserva opcional para que cada servidor conserve su IP conocida. | Unicast IPv4 entre los dispositivos autorizados. |

La vista inicial muestra las zonas, el estado y la IP de este dispositivo. Desde la lista puedes abrir una zona, copiar una IP o crear una zona nueva. La vista de zona reúne los dispositivos, sus IP, los permisos y la opción de invitar. El asistente propone un rango libre y permite cambiarlo antes de guardar. La máscara, el tamaño de paquete y los detalles del adaptador aparecen en ajustes avanzados. Una zona pausada se puede editar y reanudar desde la misma pantalla.

La segunda revisión visual concentra cada tarjeta en dos filas y coloca «Crear zona» primero. El detalle da prioridad a la IP, la pausa y los miembros, con un botón de regreso a la lista. La reserva se despliega bajo demanda al crear una zona. Las capturas se pueden repetir con `QUICNET_VPN_ZONE_CAPTURES` y `node scripts/test-web.mjs --browser --filter=VpnZones`. La suite usa contactos y estados de prueba, con comprobaciones de teclado y ancho de 320 px.

Para preparar una migración, la vista muestra el prefijo, las IP, el MTU y las rutas adicionales. El grupo migrado se guarda como una zona de Servicios pausada. La configuración anterior conserva sus rutas y ACL. El propietario puede invitar a los dispositivos a la zona resultante. Para cambiar de red con el mismo prefijo, pausa la VPN anterior antes de reanudar la zona. Para revertir, pausa la zona y reactiva la VPN anterior.

En las zonas personalizadas, **Configurar rutas y salida** permite escoger los prefijos IPv4 y el miembro al que se envían. El equipo de salida configura explícitamente los destinos que comparte. `0.0.0.0/0` solicita una salida para IPv4 externo. El equipo de salida necesita una ruta de retorno en la red de destino o NAT preparado por su administrador. Si se usa el servicio privilegiado, este requiere `allowZoneRouting` y los prefijos permitidos en su política. Ofrecer rutas también requiere `allowForwarding`. El enrutamiento de una zona se guarda en cada equipo y una invitación no lo activa.

## Membresía, direcciones y aislamiento

- El propietario aprueba cada identidad y firma la revisión compartida. Las invitaciones vinculan al destinatario con el identificador de zona y la identidad del propietario. Aceptar una invitación concede acceso únicamente a esa zona VPN.
- El cliente revisa el propietario, la subred y su IP antes de aceptar. Dos miembros pueden conectarse tras el descubrimiento WAN autenticado aunque no se hayan guardado como contactos entre sí. Un bloqueo local prevalece sobre la membresía.
- El propietario asigna direcciones disponibles y registra las reservas. Si permite solicitudes de IP, un miembro puede proponer una dirección para su propio equipo. La autoridad de la zona confirma la reserva y resuelve reclamaciones concurrentes. Cambiar el nombre de un dispositivo conserva su dirección.
- Cada cliente conserva la revisión más reciente y su vencimiento. La revocación se aplica al recibir una revisión nueva. Las revisiones caducadas dejan de autorizar tráfico. El propietario renueva la política antes de que caduque y puede estar desconectado mientras se use una revisión vigente.
- Cada zona activa utiliza una interfaz IPv4 de capa 3. La identidad de la zona acompaña al paquete en datagramas y en el flujo alternativo. Tanto la salida como la entrada validan la zona, la IP asignada y la política de destinos. El reenvío hacia otras zonas o redes físicas exige una función explícita de puerta de enlace.
- Comprobar el solapamiento con zonas activas, LAN física, rutas de la VPN anterior y rutas de otras VPN antes de activar. Mostrar el prefijo en conflicto y permitir editar la zona o pausarla. Una zona que falle al aplicar cambios debe dejar las demás funcionando.

## Implementación y pruebas

1. Probar en Windows y Linux dos interfaces activas, con un mismo par en ambas. Confirmar unicast, broadcast dirigido, broadcast limitado y multicast. Probar el descubrimiento en juegos representativos y el aislamiento con el firewall y el reenvío del sistema. Cuando un juego seleccione la interfaz física, comprobar la conexión por IP e identificar qué soporte adicional necesitaría el descubrimiento.
2. Implementar el registro de zonas, las revisiones firmadas y las reservas. Probar duplicados, concurrencia, reinicios, invitaciones rechazadas, revocación, revisiones caducadas y actualización del propietario. Conservar estados de pausa e IP reservada aunque se reinicie la aplicación.
3. Negociar el protocolo de zonas entre miembros y reconciliar las sesiones con el estado del adaptador. Ampliar el servicio privilegiado para gestionar varias interfaces con su política administrativa. Verificar reconexión, cambios de revisión, cierre independiente y limpieza de rutas y reglas propias. El primer lanzamiento se dirige a Windows y Linux. Android requiere integrar la VPN en su servicio de plataforma.
4. Implementar la pantalla de zonas y el asistente. Conservar el editor anterior durante la transición. La importación debe previsualizar IP, rutas y permisos, detectar cualquier ampliación de acceso y permitir volver a la configuración original. Los clientes antiguos conservan el protocolo anterior para las conexiones configuradas en él.
5. Capturar la primera versión en escritorio y en móvil. Revisar visualmente si se entiende qué zona está activa, dónde está la IP y cómo se invita o se resuelve un error. Ajustar jerarquía, texto y distribución de acciones. Repetir capturas y completar el recorrido con teclado y a 320 px. Guardar evidencia de la lista, la creación y el detalle, con estados de error y de pausa cuando afecten al flujo.
6. Incorporar la búsqueda de MTU cuando funcione el túnel por zonas. Probarla con topologías reales y verificar que aplica y conserva el resultado sin alterar las demás zonas.

Las comprobaciones automáticas de partida son `vpn-policy`, `vpn-orchestration`, `vpn-broker`, `vpn-adapter`, `vpn-wintun` y las suites de WebUI. Las pruebas del servicio en Linux usan espacios de nombres. Las comprobaciones de contrato incluyen serialización AOT y protección de la API local. [Mapa de desarrollo](development-map.md)

Las pruebas con dos interfaces TUN en Linux y con Wintun elevado en Windows verificaron unicast, broadcast dirigido, broadcast limitado y multicast al seleccionar la interfaz. En Windows también se confirmó el cambio de MTU en la interfaz activa y que los adaptadores y las reglas propias desaparecen al cerrar las zonas.

Un servidor de OpenTTD 13.4 respondió a ambos tipos de broadcast a través del TUN de Juegos. El cliente arrancó sin enumerar esa interfaz para su búsqueda LAN y se incorporó a la partida por IPv4 a través de dos interfaces TUN en espacios de nombres separados. La vista de Juegos indica que se puede entrar con la IP del anfitrión. [Código del descubrimiento LAN de OpenTTD](https://github.com/OpenTTD/OpenTTD/blob/13.4/src/network/network_udp.cpp)

La prueba de orquestación usa tres nodos QUIC con adaptadores de prueba. Verifica dos zonas en la misma sesión, la conexión entre miembros que no son contactos, el rechazo de una petición de chat, el filtrado por identidad e IP y la revocación firmada. La integración del servicio Linux usa interfaces TUN reales en un espacio de nombres privado y verifica la coexistencia de dos zonas y la VPN anterior. Una instalación del servicio conserva los CIDR autorizados por su administrador. Para usar `192.168.20.0/24`, debe incluir ese rango en `allowedAddresses` y `allowedDestinations`. [Configuración del servicio](../core/vpn-policy-and-orchestration.md)

## Búsqueda de MTU por zona

El botón **Buscar MTU óptimo** aparece en los ajustes avanzados de la zona. Busca el mayor tamaño de paquete IPv4 que responda de forma repetible con los miembros conectados y que el adaptador local admita. El resultado común es el menor de los máximos comprobados por miembro. La pantalla indica cuántos miembros se midieron y cuál es el MTU aplicado en bytes.

Las sondas deben viajar por la sesión VPN autenticada y por el mismo mecanismo de transporte que el tráfico de la zona. Se usan intentos limitados, identificación de cada prueba y confirmaciones que permitan distinguir pérdida ocasional de un límite reproducible. La medición corresponde a los caminos activos en ese momento, incluidas las diferencias entre datagramas y flujo. El resultado no incluye miembros desconectados y puede cambiar al cambiar de ruta.

La prueba de integración mide dos caminos QUIC limitados a 1372 y 1307 bytes. El botón aplica 1307 en la zona probada. La otra zona conserva su MTU y el resultado persiste al reabrir la configuración. El servicio Linux también confirma el MTU directamente en la interfaz TUN tras aplicarlo sin reiniciar la zona.

La búsqueda conserva el valor actual mientras mide y solo guarda un resultado válido para la revisión y el conjunto de sesiones que se probaron. Si falta una conexión apta, cambia una sesión o falla la aplicación del valor, se informa en la pantalla y se conserva el anterior. El límite de recepción vigente de cada miembro forma parte de la medición.
