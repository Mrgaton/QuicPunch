# VPN por zonas y servicio de adaptador

QuicNet tiene una sola red privada: las **zonas**. La VPN anterior (LAN automática o avanzada, `vpn.json` y su protocolo) se retiró en diciembre de 2026; un `vpn.json` existente se queda en disco y no se usa.

## Zonas

Cada zona es una subred IPv4 privada con su propietario y hasta 128 dispositivos; este equipo admite 32 zonas. La pertenencia y las direcciones las firma el propietario ([`SignedVpnZone`](../../QuicNet.Shared/Vpn/SignedVpnZone.cs)) con una vigencia máxima de siete días que se renueva sola mientras su aplicación está en marcha. La invitación (`qzone1.…`) va dirigida a un dispositivo concreto, y aceptarla no convierte a los demás miembros en contactos ni les da acceso a otras aplicaciones.

Al generar la invitación para un contacto conectado, también se le entrega ([`VpnInvitationHandler`](../../QuicNet.Shared/Vpn/VpnInvitationHandler.cs)). El permiso `vpn` que tenga en su equipo quien invita decide: con Permitir entra en la zona solo, con Preguntar aparece una petición con el nombre de la zona y con Denegar se descarta. El código se puede seguir enviando a mano, y es la única vía si el otro equipo tiene una versión anterior. [Permisos](permissions.md).

| Perfil | Comportamiento |
| --- | --- |
| Juegos | Admite broadcast y multicast dentro de la zona, para el descubrimiento de partidas. |
| Servicios | Solo conexión directa por IP. |

Cada dispositivo solo acepta de un miembro paquetes con su dirección de la zona y dirigidos a la IP local. Además, en cada equipo se decide qué puede abrir aquí cada miembro, a qué velocidad, desde qué redes se conecta y qué tráfico de fuera de la zona pasa por él ([`VpnZoneSettings`](../../QuicNet.Shared/Vpn/VpnZoneSettings.cs)). Ese tráfico solo circula si los dos extremos lo aceptan. El MTU se acuerda con cada miembro: el menor de los dos.

Todo ello es también un archivo `.conf` que se edita, se importa y se exporta: [Redes privadas como archivos de configuración](../architecture/vpn-config.md).

El código está en [`VpnZoneWorkspace`](../../QuicNet.Shared/Vpn/VpnZoneWorkspace.cs) (edición y configuración en `vpn-zones.json`, con las órdenes en `.Commands.cs` y los archivos en `.Config.cs`), [`VpnZoneProtocol`](../../QuicNet/Vpn/VpnZoneProtocol.cs) (sesiones y paquetes), [`VpnPeerGate`](../../QuicNet/Vpn/VpnPeerGate.cs) (acceso, límites y acuerdo por equipo), [`VpnZoneTunnel`](../../QuicNet/Vpn/VpnZoneTunnel.cs) (un adaptador por zona) y [`VpnPolicy`](../../QuicNet.Shared/Vpn/VpnPolicy.cs) (filtro de orígenes, destinos y rutas).

API local, con las protecciones de origen y CSRF de la WebUI:

- `GET`/`POST /api/vpn/zones`: vista (incluido `requiresAdmin`) y cambios.
- `POST /api/vpn/zones/invitation`: revisar un código antes de aceptarlo.
- `GET /api/vpn/zones/stats`: conexión, velocidad, consumo, MTU y paquetes cortados de cada equipo.
- `GET`/`POST /api/vpn/zones/config`: leer el archivo de una zona y revisar qué cambiaría uno editado. Para aplicarlo, la acción `import` de `/api/vpn/zones`.

## Servicio: uso diario sin elevación

Crear interfaces virtuales y modificar rutas requiere privilegios del sistema operativo. Se separan esas operaciones en un servicio que un administrador instala una vez; la aplicación normal se comunica con él usando un canal local autenticado.

En Windows se usa una named pipe restringida al SID autorizado y a SYSTEM. El cliente verifica que el proceso servidor sea el servicio registrado en SCM. En Linux se usa un socket Unix de propietario y modo restringidos, y se comprueban las credenciales del proceso en ambos extremos. El servicio admite un propietario y una sesión de adaptador simultánea. Sus binarios y política administrativa quedan protegidos contra escrituras del usuario normal.

El servicio acepta ajustes de interfaz, listas CIDR y paquetes IPv4. El cliente no puede elegir ejecutables, comandos, adaptadores ni archivos que el servicio deba ejecutar o cargar. El servicio vuelve a validar la política al abrir cada sesión y aplica un segundo filtro de paquetes antes de inyectarlos.

Publicar en una carpeta separada, por ejemplo:

```powershell
dotnet publish QuicNet/QuicNet.csproj -c Release --self-contained false -o publish-vpn
[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
```

Guardar el SID del usuario que ejecutará QuicNet. Desde una consola administrativa:

```powershell
.\scripts\install-vpn-broker.ps1 -PublishDirectory .\publish-vpn -OwnerSid 'S-1-5-21-...'
```

El script instala `QuicNetVpnBroker` bajo LocalSystem y copia los binarios a `%ProgramFiles%/QuicNet.Vpn`. Las publicaciones dependientes del framework requieren el runtime .NET correspondiente instalado para el sistema; se puede usar una publicación autónoma para distribuirlo junto al ejecutable. Cerrar la sesión elevada de QuicNet y abrir la aplicación como usuario normal después de instalar el servicio.

En Linux, publicar para Linux y ejecutar una vez como root:

```sh
sudo sh scripts/install-vpn-broker.sh /ruta/a/publish-vpn "$(id -u)"
```

El instalador crea la unidad `quicnet-vpn-broker.service`, los binarios en `/opt/quicnet-vpn` y la política en `/etc/quicnet/vpn-broker.json`. Requiere systemd, `iproute2`, acceso a `/dev/net/tun` y, si se autoriza reenvío, `sysctl`. El UID debe corresponder a una cuenta existente; reinstalar para otro usuario requiere editar primero el propietario de la política. La aplicación se abre después con el usuario normal. Para comprobar el servicio: `systemctl status quicnet-vpn-broker` y `journalctl -u quicnet-vpn-broker`.

### Implementación Linux

Compatibilidad verificada del backend x64 en Ubuntu 24.04, Arch rolling y Fedora 44: [matriz, dependencias y configuración del firewall](../audits/vpn-linux-distros-2026-10-18.md). Las pruebas en contenedores validan su espacio de usuario; SELinux/AppArmor, firewall y el servicio instalado requieren además comprobarse en un sistema completo.

Se usa el [TUN nativo del kernel](https://kernel.org/doc/html/latest/networking/tuntap.html) con `IFF_TUN | IFF_NO_PI`: entrega paquetes IP directamente al transporte QUIC existente. Mantiene la misma política, identidad y formato de paquetes de Windows. Una cola corresponde al único bucle de captura actual; multiqueue añadiría coordinación sin lectores adicionales que lo aprovechen.

Los descriptores no bloqueantes tienen `CLOEXEC` para no heredarlos en procesos `ip`/`sysctl` y están protegidos por `SafeFileHandle` durante cada operación. El cierre concurrente no puede reutilizar un descriptor que todavía está leyendo o esperando. `poll` limita la espera de cancelación/cierre a intervalos de 50 ms, sin asignaciones de memoria por paquete. Se reintenta `EINTR`; `EAGAIN`/`ENOBUFS` al inyectar descartan ese paquete por congestión sin derribar la sesión. EOF, errores permanentes y eventos de desconexión marcan la sesión como averiada para activar la recuperación existente.

La configuración usa `iproute2` con argumentos separados, diagnóstico de stderr y plazos limitados. Se comprueban nombres de interfaz, IPv4 y máscaras contiguas antes de ejecutar comandos. La [dirección broadcast se configura explícitamente](https://man7.org/linux/man-pages/man8/ip-address.8.html) para la LAN; cambiar la dirección retira la anterior. Se rechaza reutilizar un TUN existente y el dispositivo no persistente desaparece al cerrar el último descriptor.

El servicio conserva root para autenticar el servidor mediante `SO_PEERCRED`, pero systemd limita sus capacidades a `CAP_NET_ADMIN`, `CAP_CHOWN`, `CAP_DAC_OVERRIDE` y `CAP_FOWNER`, restringe familias de sockets y protege el sistema y los directorios personales. `CAP_CHOWN` permite entregar el socket Unix al UID autorizado. Una conexión con UID incorrecto se cierra sin detener el servicio. También se reconoce `CAP_NET_ADMIN` efectivo para ejecución directa; el servicio es el método recomendado para uso diario sin elevar la interfaz gráfica.

## Política administrativa

Ruta Windows: `%ProgramData%/QuicNet/vpn-broker.json`. Ruta Linux: `/etc/quicnet/vpn-broker.json`. El archivo lo puede editar el administrador. Por defecto limita el adaptador, las rutas y los destinos a la LAN virtual `10.0.0.0/24`, con reenvío desactivado. La aplicación puede restringir esos permisos, pero no ampliarlos.

Ejemplo para permitir además compartir la LAN anterior:

```json
{
  "owner": "S-1-5-21-...",
  "adapterName": "QuicPunchAdapter",
  "allowedAddresses": ["10.0.0.0/24"],
  "allowedRoutes": ["10.0.0.0/24", "192.168.50.0/24"],
  "allowedDestinations": ["10.0.0.0/24", "192.168.50.0/24"],
  "minimumPrefixLength": 24,
  "allowBroadcast": true,
  "allowForwarding": true
}
```

En Linux, `owner` es el UID numérico expresado como texto y el adaptador por defecto es `qp-tun0`. Los límites se comprueban sobre el prefijo completo: permitir una IP inicial no autoriza una red más amplia. `minimumPrefixLength` limita la amplitud de la red conectada de la interfaz. Un cambio de archivo administrativo cierra la sesión actual y vuelve a cargar la política; la aplicación reconecta cuando el servicio esté disponible.

Para una salida por defecto, autorizar `0.0.0.0/0` en las rutas del cliente y los destinos del ordenador de salida, junto al reenvío y las rutas de retorno/NAT apropiados. Antes de instalar rutas amplias se preservan rutas `/32` por el enlace físico para los endpoints de transporte conocidos, evitando que QUIC y STUN se enruten a su propio túnel. Se limita esta lista a 256 endpoints y se notifica si se supera. No se reemplazan rutas ajenas; solo se retiran las rutas añadidas por la sesión.

En Windows la consulta de la ruta física usa [GetBestRoute de IP Helper](https://learn.microsoft.com/windows/win32/api/iphlpapi/nf-iphlpapi-getbestroute), evitando arrancar un proceso de PowerShell por cada endpoint. Se ha comprobado la consulta nativa sin modificar la tabla de rutas.

## Validación y límites actuales

El filtro de datos valida versión, longitud, checksum IPv4, origen autorizado, destino y sesión vigente. Rechaza las opciones IPv4 de source routing que podrían alterar el destino después de comprobar la política. Las rutas usan el prefijo más específico y se rechazan orígenes que suplanten a otro miembro o a las IP locales.

El túnel soporta IPv4. IPv6 no se anuncia ni se configura. Una ruta `0.0.0.0/0` tampoco configura DNS ni desvía IPv6.

Pruebas reproducibles:

```sh
dotnet run --project QuicPunchTests -- --test-vpn-policy
dotnet run --project QuicPunchTests -- --test-vpn-config
dotnet run --project QuicPunchTests -- --test-vpn-orchestration
dotnet run --project QuicPunchTests -- --test-vpn-broker
node scripts/test-web.mjs --browser --filter=VpnZones
```

Pruebas específicas de Linux, sin dependencias gráficas ni bibliotecas QUIC:

```sh
# Validaciones y E/S de sesión; no modifica interfaces del sistema.
dotnet run --project QuicPunch.Vpn.Tests
# Requiere Linux, .NET 11, iproute2, util-linux (unshare/runuser), nobody y sudo/root.
bash scripts/test-vpn-linux.sh
```

El segundo comando usa espacios de nombres privados de red y montaje, con `/run` temporal. Comprueba TUN real, UDP en ambos sentidos, broadcast, MTU, cambio de IP a `/32`, rutas por defecto y bypass físico de endpoints, reenvío y limpieza. También comprueba cancelación, cierre concurrente, congestión, fallos de captura y cero bytes administrados asignados por la E/S en 1000 pares lectura/escritura. Un cliente con UID `nobody`, sin `CAP_NET_ADMIN`, intercambia paquetes reales con el broker root; un UID incorrecto es rechazado. Validado en Ubuntu/WSL2 x64; las operaciones TUN/rutas también se ejecutaron correctamente bajo las restricciones systemd del instalador. Estas pruebas no equivalen a una prueba entre dos equipos Linux físicos ni instalan el servicio en el equipo.

La prueba de orquestación usa nodos QUIC reales y adaptadores simulados. La del broker comprueba el transporte local bidireccional, lecturas parciales y desconexiones, sin modificar interfaces ni rutas del sistema.
