# Redes privadas como archivos de configuración

Cada zona de la [VPN](../core/vpn-policy-and-orchestration.md) es también un archivo `.conf` con la forma de los de WireGuard. Donde WireGuard pone claves, aquí van identidades de QuicNet. La pantalla, el archivo y las órdenes cambian lo mismo: [`VpnZoneWorkspace`](../../QuicNet.Shared/Vpn/VpnZoneWorkspace.cs).

No es compatible con el protocolo de WireGuard: un archivo suyo no conecta con sus servidores. Si se importa uno, el error dice qué claves hay que cambiar.

## El archivo

```ini
# Lo que empieza por # es tuyo y se conserva.
[Interface]
Name = Casa
Type = services
Address = 10.20.0.1/24
MTU = 1420
Allow = icmp, tcp/443
Forward = 192.168.1.0/24
DownloadLimit = 100M

[Zone]
Id = 6f0c2c1e-...
Owner = 64 dígitos hexadecimales
AddressRequests = false
Isolated = false

[Peer]
Name = Portátil
Identity = 64 dígitos hexadecimales
AllowedIPs = 10.20.0.2/32, 192.168.50.0/24
Allow = tcp/22
AllowedEndpoints = 203.0.113.0/24
UploadLimit = 5M
Until = 2027-02-01
```

| Clave | Dónde | Significado |
| --- | --- | --- |
| `Name`, `Type`, `Address` | `[Interface]` | Nombre, `games` o `services`, e IP de este equipo con la máscara de la zona |
| `MTU` | ambas | En `[Interface]`, el máximo del adaptador. En `[Peer]`, fija el de ese equipo |
| `Allow` | ambas | Qué pueden abrir aquí: `all`, `none`, `icmp`, `tcp/22`, `udp/27000-27050`. La de un `[Peer]` sustituye a la general |
| `Forward` | ambas | Redes de este equipo que se ofrecen a los demás. `none` en un `[Peer]` lo excluye |
| `UploadLimit`, `DownloadLimit` | ambas | `500K`, `20M`, `1G` bit/s. En `[Interface]`, entre todos |
| `Identity` | `[Peer]` | Quién es. Sustituye a `PublicKey` |
| `AllowedIPs` | `[Peer]` | Su IP en la zona y las redes que salen por él |
| `AllowedEndpoints` | `[Peer]` | Direcciones reales, IPv4 o IPv6, desde las que puede conectarse |
| `Enabled`, `Until` | `[Peer]` | Bloqueado en este equipo, y fecha en que deja de estar permitido |
| `Owner`, `AddressRequests`, `Isolated`, `Invitation` | `[Zone]` | Solo las decide el propietario |

- **No contiene claves privadas.** La identidad sigue en el perfil. Sí revela la red: direcciones, equipos y puertos.
- **La lectura es estricta.** Una clave desconocida, repetida o mal escrita se rechaza con su número de línea. Ignorarla haría creer que una regla se aplica.
- **Los nombres no pueden añadir líneas.** Los eligen otros equipos, así que se limpian y se escriben entre comillas cuando hace falta.
- **Al cambiar algo desde la pantalla**, el archivo conserva los comentarios y el orden.

Lo lee y lo escribe [`VpnConfigFile`](../../QuicNet.Shared/Vpn/VpnConfigFile.cs).

## Editar, importar y exportar

Los archivos están en `<perfil>/vpn/*.conf`. Editar uno **no cambia nada por sí solo**: la aplicación lo detecta, enseña qué cambiaría y espera a que se aplique. Un archivo nuevo en esa carpeta se ofrece igual. Lo que está en uso es siempre `vpn-zones.json`.

| Quién importa | Qué ocurre |
| --- | --- |
| El propietario de la zona | La actualiza y avisa a los miembros |
| Un miembro | Cambia solo lo suyo: acceso, límites, rutas y MTU. Lo del propietario se rechaza |
| El equipo al que va dirigida su `Invitation` | Entra en la zona |
| Cualquiera, sin `[Zone]` | Crea una zona nueva |

El propietario puede exportar el archivo de cada miembro: lleva su invitación y solo sirve en ese equipo.

Las mismas operaciones desde una consola, con `quicnet vpn`: `show`, `up`, `down`, `join`, `check`, `reload` y `export` ([`EngineCommands.Vpn`](../../QuicNet.Shared/Hosting/EngineCommands.Vpn.cs)).

## Los dos tienen que estar de acuerdo

Por un equipo solo pasa tráfico de fuera de la zona si coinciden las dos configuraciones: quien lo usa como salida lo pide en `AllowedIPs` y quien la ofrece lo permite en `Forward`. Cada lado anuncia lo que ofrece y lo que usa (marcador de control `0x24`, [`VpnTrafficTerms`](../../QuicNet/Vpn/VpnTrafficTerms.cs)) y cada lado comprueba cada paquete.

1. Una ruta pedida no se instala en el sistema hasta que el otro la acepta por primera vez.
2. Una vez acordada se queda instalada. Si el otro deja de ofrecerla o se desconecta, el tráfico **se corta** en vez de salir por fuera de la VPN.
3. Un equipo con una versión anterior no anuncia nada, así que no puede acordar rutas. El tráfico normal de la zona sigue funcionando con él.

## Lo que se aplica a cada equipo

Todo esto lo hace [`VpnPeerGate`](../../QuicNet/Vpn/VpnPeerGate.cs), que es local y no depende de que el otro colabore:

- **Acceso.** Un filtro con estado ([`VpnFlowFilter`](../../QuicNet/Vpn/VpnFlowFilter.cs)) deja pasar lo permitido y las respuestas a lo que se abrió desde aquí.
- **Velocidad.** Un cubo por equipo y otro por zona, en cada sentido ([`VpnRateLimit`](../../QuicNet/Vpn/VpnRateLimit.cs)). Lo que sobra se descarta, y TCP se adapta.
- **MTU.** Cada extremo mide el máximo de su camino y lo anuncia (`0x23`); con cada pareja se usa el menor de los dos ([`VpnPathMtu`](../../QuicNet/Vpn/VpnZoneProtocol.Mtu.cs)). Ya no hay una medición manual para toda la zona.
- **Consumo.** Totales por equipo, guardados entre sesiones, y velocidad del último minuto y medio ([`VpnUsage`](../../QuicNet.Shared/Vpn/VpnUsage.cs)).

El propietario decide además las direcciones de cada miembro, si pueden pedir otra y si se ven entre sí. En las zonas nuevas, cambiar de IP está **apagado**.

Una ruta amplia necesita que el equipo de salida sepa devolver el tráfico (ruta de vuelta o NAT), y que la [política del servicio](../core/vpn-policy-and-orchestration.md#política-administrativa) la autorice.

## Lo que no hace

| Falta | Motivo |
| --- | --- |
| IPv6 dentro de la zona | El adaptador, la política y el servicio son solo IPv4 |
| `DNS` | Cambiar la resolución del sistema exige ampliar el protocolo del servicio |
| Bloquear todo lo que no vaya por la VPN | Necesita reglas del cortafuegos del sistema, también en el servicio. Las rutas acordadas sí se cortan |
| NAT automático | Igual: hoy se configura a mano en el equipo de salida |
| `PostUp` y similares | No se añadirán. Un archivo recibido de otra persona ejecutaría órdenes en el equipo |

## Pruebas

`--test-vpn-config` cubre el formato, la importación, el filtro, los límites y el acuerdo. `--test-vpn-orchestration` lo comprueba entre tres nodos QUIC reales con adaptadores simulados. La pantalla, `VpnZonesBrowserTests.mjs`.
