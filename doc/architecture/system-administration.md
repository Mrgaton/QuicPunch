# Administración del sistema

**Borrador con una primera versión en uso.** Permite ver el estado de un equipo y cambiar sus servicios desde otro, con los [permisos](../core/permissions.md) de QuicNet. Está en la aplicación («Estado y servicios del equipo», en el menú del contacto) y en [`quicnet remote`](../deployment/server.md).

## Principios

1. **Decide el equipo administrado.** El permiso se comprueba en cada petición, y otra vez justo antes de un cambio.
2. **Operaciones con nombre, no órdenes.** No hay ninguna que ejecute un texto. Un terminal será otro protocolo con otro permiso.
3. **El nodo de la red no tiene privilegios.** Quien lo comprometa no obtiene root, sino lo que permita una lista que el nodo no puede escribir.

## Protocolo

Sesión virtual `00000000-0000-0000-0000-00000000000e`, una por petición, sobre la conexión autenticada. Cada mensaje es un byte de versión (1), la longitud en 32 bits y un JSON ([`SystemProtocol.cs`](../../QuicNet.Shared/Administration/SystemProtocol.cs)). Máximos: 4 KB la petición y 1 MB la respuesta.

| Operación | Permiso | Qué hace |
| --- | --- | --- |
| `access` | Ser de confianza | Dice qué admite ese equipo y qué puede hacer quien pregunta |
| `status` | `system.view` | Sistema, memoria, discos, carga y problemas del nodo |
| `services`, `service` | `system.view` | Lista de servicios y detalle de uno |
| `logs` | `system.view` | Últimas líneas de un servicio, hasta 500 |
| `service.start`, `service.stop`, `service.restart` | `system.manage` | Cambia un servicio |
| `power.reboot`, `power.off` | `system.manage` | Reinicia o apaga |

El resultado es `ok`, `denied`, `code` (falta el código de dos pasos), `unsupported` o `failed`. Una operación desconocida contesta `unsupported`: se pueden añadir sin cambiar de versión, y quien pregunta mira antes `access`.

Los dos permisos nacen en Denegar y el perfil «Administrador» los tiene «Con código». Los registros de un servicio pueden contener datos privados, y por eso ver también exige permiso.

Windows y Android solo ofrecen `status`. Los servicios necesitan systemd.

## Cambios con privilegios

```text
contacto ──QUIC──> núcleo (usuario quicnet) ──/run/quicnet/admin.sock──> quicnet admin-helper (root) ──> systemctl
                   permiso y código                                      /etc/quicnet/admin.conf
```

systemd abre el socket, al que solo accede el usuario `quicnet`, y lanza un proceso por petición, sin red. Ese proceso vuelve a validar la operación y el nombre, y solo actúa si están en `admin.conf`:

```ini
services=nginx postgresql
power=no
```

Sin ese archivo no se cambia nada. Un asterisco permite todos los servicios. Una línea que no entiende detiene al ayudante en lugar de ignorarse. Nunca para `quicnet`, que dejaría el equipo sin acceso, aunque sí puede reiniciarlo. En un escritorio normal el ayudante no está instalado: se ve el estado, pero no se cambia nada.

Se descartaron `sudo` con reglas y polkit: el primero necesita quitar `NoNewPrivileges` al nodo, y el segundo no está en todos los servidores.

Cada petición queda en el registro con el contacto y el resultado (`[ADMIN]`). La aplicación avisa de los cambios hechos en su equipo.

## Lo siguiente

- **Terminal (SSH).** Otro protocolo y otro permiso, más peligroso: con un terminal sobra la lista de servicios. Los permisos, el código y el registro ya sirven.
- **Actualizaciones del sistema.** Encajan como operaciones nuevas del ayudante (`updates.list`, `updates.apply`), con tareas largas que sobrevivan a un corte. No están hechas.
- **Red de servidores.** Un nodo ya puede administrar a otro con `quicnet remote`. Falta agrupar equipos y repartir los permisos sin repetirlos en cada uno.
