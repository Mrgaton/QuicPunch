# QuicNet en un servidor

QuicNet funciona en un servidor Linux sin escritorio con **el mismo programa** que en un PC. Allí el [núcleo](../architecture/engine.md) corre como servicio de systemd y se maneja con órdenes. Tiene su propia identidad, porque es otro equipo, y ofrece [disco virtual](../protocols/virtual-disk.md), [verificación en dos pasos](../core/permissions.md) y [administración del sistema](../architecture/system-administration.md).

## Instalar

Con el ejecutable de Linux descargado y comprobado:

```bash
sudo ./QuicNet-linux-x64.bin install --admin "nginx postgresql"
```

```bash
sudo quicnet setup --name "Servidor de casa"
```

```bash
sudo quicnet invite
```

El código de `invite` se añade en la aplicación. En el servidor se añade el código del otro equipo con `quicnet add CÓDIGO --trust` y se decide qué puede hacer con `profile`, `permit` y `code`. `quicnet help` da todas las órdenes.

`install` copia el programa en `/usr/local/lib/quicnet`, lo enlaza como `quicnet` y crea las unidades. Repetirlo con otro ejecutable lo sustituye y conserva lo permitido. `uninstall` conserva la identidad y los contactos. Para usar la interfaz desde un navegador del propio servidor, o por un túnel, `sudo quicnet url` da una dirección de un solo uso.

Sin systemd, `quicnet engine` lo arranca en primer plano para cualquier otro supervisor.

## Actualizaciones

El QuicNet instalado en el servidor también se actualiza, sin repetir `install`. `sudo quicnet update` busca una versión nueva y la instala; `sudo quicnet update auto on` deja que lo haga solo.

El servicio no puede cambiar su propio ejecutable. Descarga la versión y se la entrega a un proceso de root que systemd abre solo para eso ([`ServerUpdate`](../../QuicNet/Engine/ServerUpdate.cs)). Ese proceso no se fía del servicio: comprueba por su cuenta la firma y los dos hashes, rechaza versiones anteriores, sustituye el programa y reinicia el servicio. Si la versión nueva no arranca, vuelve a la anterior.

## Qué se mantiene solo

| Fallo | Qué ocurre |
| --- | --- |
| Arranca sin red, o el puerto o Tor fallan al arrancar | Se reintenta solo esa parte, de 5 segundos a 5 minutos, y enseguida si cambia la red |
| Una tarea interna termina con un error | Se reinicia esa tarea, con espera creciente, sin cortar las conexiones |
| Se corta una conexión | La recuperación normal: búsqueda continua del contacto en sus direcciones y en el descubrimiento |
| El programa se cierra | systemd lo arranca de nuevo, sin límite de intentos |
| El programa se congela | Deja de avisar a systemd, que lo reinicia a los dos minutos |

Estar sin Internet no es un fallo del programa: reiniciarlo cortaría lo que sí funciona en la red local. `quicnet status --json` da el estado de cada transporte y cada tarea ([`QuicPunch.Supervision.cs`](../../QuicPunch/QuicPunch.Supervision.cs)).

Sin nadie delante no se pregunta: lo que valdría «Preguntar» se rechaza en el momento.

## Seguridad

- El servicio corre como el usuario `quicnet`, sin privilegios ni capacidades, con el sistema de archivos en solo lectura y las llamadas al sistema limitadas. Las unidades están en [`SystemService`](../../QuicNet/Engine/SystemService.cs).
- Las órdenes llegan por un socket local que solo abren el dueño de la carpeta y root. La interfaz solo escucha en `127.0.0.1` y pide una clave.
- Lo que necesita root lo hace otro proceso, que solo existe mientras atiende una petición y consulta su propia lista en `/etc/quicnet/admin.conf`. Está descrito en [administración del sistema](../architecture/system-administration.md).
- `ProtectHome` oculta las carpetas personales. Para compartirlas por el disco virtual hay que abrirlas con `systemctl edit quicnet`.

## Comprobarlo

`scripts/test-engine-server.sh RUTA` levanta dos núcleos reales en redes aisladas, los conecta, administra uno desde el otro, corta la red y mata un proceso. No necesita root ni Internet. `--test-engine` cubre el ayudante de actualización con firmas, hashes y versiones incorrectas y con una versión que no arranca. **Falta probar `install` y una actualización completa en un servidor de verdad.**
