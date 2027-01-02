# Acceso con el equipo bloqueado, apagado o sin monitor

## Resumen

- No hay un servicio aparte. Lo hace el [daemon que ya existe](engine.md): el guardián que arranca y vigila el núcleo.
- En Windows, la pantalla de bloqueo y los avisos de administrador están en otro escritorio (`Winlogon`), al que [solo acceden cuentas muy restringidas, como LocalSystem](https://learn.microsoft.com/en-us/windows/win32/winstation/desktops). Con **Ajustes → Inicio y segundo plano → Iniciar con permisos adicionales**, el guardián arranca con esa cuenta y presta esa pantalla al núcleo.
- El protocolo entre equipos no cambia. Para quien mira es la misma transmisión y el mismo control: sirve cualquier móvil, Linux o Windows, también con versiones anteriores de QuicNet.
- El núcleo sigue con tu usuario y tu clave de identidad sigue protegida como antes.

| Estado del PC | Qué pasa |
| --- | --- |
| Monitores apagados | Se encienden al pedir la pantalla |
| Bloqueado o con un aviso de UAC | Se ve y se maneja, con los permisos adicionales activados |
| Reiniciado, sin nadie dentro | Sin hacer: [el núcleo arranca al iniciar sesión](engine.md#sin-hacer-antes-de-iniciar-sesión) |
| Suspendido (S3) | Sin hacer: Wake-on-LAN, con alguien en la misma red que lo envíe |
| Apagado | Windows no admite despertarlo; depende de la placa |
| Sin monitor | [Pantalla virtual](../protocols/ffmpeg-screen-sharing.md#virtual-screen) |

**Estado, 2 de enero de 2027.** Probado sin permisos de administrador: el canal, el relevo entre escritorios, el control dentro de una llamada y la captura real de un monitor por este camino. **Falta probarlo con una versión instalada y el equipo bloqueado de verdad**, que necesita autorizar la tarea en Windows.

## En cada plataforma

El núcleo solo conoce una función, `VoiceCallHandler.ConnectSecureDesktop`: si alguien le presta la pantalla bloqueada, la usa. Cada sistema arranca el daemon con su mecanismo normal.

| Sistema | Quién arranca el daemon | Pantalla bloqueada |
| --- | --- | --- |
| Windows | Programador de tareas, con la cuenta del sistema; el guardián arranca el núcleo con la tuya | La presta el guardián |
| Linux, X11 | Inicio de sesión XDG, o systemd con permisos adicionales | No hace falta nada: el bloqueo es una ventana más de la misma pantalla. Sin comprobar |
| Linux, Wayland | Igual | Depende del escritorio, que puede cortar la captura al bloquearse. Sin comprobar |
| Servidor Linux | systemd | No tiene pantalla |
| Android | Su propio servicio en primer plano | Solo como visor. Android no deja capturar ni manejar el bloqueo de otro modo |

## Cómo funciona en Windows

```text
 Programador de tareas
   └─ guardián (cuenta del sistema, sin pantalla) ── --managed-startup SID
        ├─ núcleo (tu cuenta, tu sesión) ── identidad, red, permisos, pantalla normal
        └─ --secure-desktop (cuenta del sistema, tu sesión) ── solo mientras alguien mira la pantalla bloqueada
```

1. El núcleo captura la pantalla como siempre. Al bloquearse el equipo Windows le quita la imagen y [`ReopeningScreenReader`](../../QuicNet.Shared/Video/ReopeningScreenReader.cs) la vuelve a abrir.
2. Si `DisplayWake.DesktopLocked` dice que el escritorio activo es el protegido, [`VoiceCallHandler.SecureDesktop.cs`](../../QuicNet.Shared/Protocols/VoiceCallHandler.SecureDesktop.cs) comprueba los permisos del contacto y abre un [`SecureDesktopReader`](../../QuicNet.Shared/Video/SecureDesktop/SecureDesktopReader.cs).
3. El [guardián](../../QuicNet/Engine/EngineGuard.Windows.cs) arranca en tu sesión el papel `--secure-desktop` y une los dos canales.
4. Ese papel ([`SecureDesktopSession`](../../QuicNet.Shared/Video/SecureDesktop/SecureDesktopSession.cs), [`WindowsSecureDesktop`](../../QuicNet/Engine/WindowsSecureDesktop.cs)) se pasa al escritorio activo, captura y codifica con la misma biblioteca y aplica el ratón y el teclado. También se puede empezar a compartir con el equipo ya bloqueado.
5. Al desbloquear termina solo y el núcleo sigue con su captura. El control remoto no se corta.

Necesita NVENC o un codificador de Media Foundation, y H.264 o HEVC: FFmpeg como proceso no funciona en ese escritorio. `Ctrl + Alt + Supr` no se puede enviar.

## Canal local

Un canal con nombre de Windows en cada tramo, núcleo ↔ guardián ↔ pantalla. El guardián copia los bytes sin interpretarlos. Cada mensaje:

```text
[tipo: 1 byte][longitud: 4 bytes, little endian][contenido]
```

| Tipo | Sentido | Contenido |
| --- | --- | --- |
| 16 `Start` | Núcleo → pantalla, el primero | JSON `{contact, options, encoder}`. `options` es `ScreenEncoderOptions` |
| 1 `Ready` | Pantalla → núcleo | JSON `{width, height}` |
| 2 `Frame` | Pantalla → núcleo | `[clave: 1 byte][tiempo en µs: 8 bytes, little endian][unidad H.264 o HEVC en Annex B]` |
| 3 `End` | Pantalla o guardián → núcleo, el último | `[motivo: 1 byte][texto UTF-8]` |
| 17 `Input` | Núcleo → pantalla | JSON, de 1 a 16 `RemoteDesktopInput`, igual que en el control remoto |
| 18 `Release` | Núcleo → pantalla | Vacío. Suelta todo lo pulsado |
| 19 `Rate` | Núcleo → pantalla | JSON `{bitrate, fps, bufferMs}` |
| 20 `KeyFrame` | Núcleo → pantalla | Vacío. Pide una imagen completa |

Motivos del final, que son también el código de salida del papel: 0 cerrado por el núcleo, 1 desbloqueado, 2 rechazado, 3 cortado por alguien delante del equipo, 4 fallo. Los dos extremos son siempre el mismo ejecutable, así que el formato no lleva versión.

## Seguridad

- **Desactivado de fábrica.** Lo activa Windows con su aviso de administrador. Una tarea creada por una versión anterior no cambia sola: hay que desactivar la opción y volver a activarla.
- **Solo para quien ya puede manejar el equipo sin que nadie lo acepte delante** (permiso `input`, con su verificación en dos pasos si está activada). Aceptar un control una vez no incluye la pantalla bloqueada.
- **El ejecutable está en `%ProgramFiles%\QuicNet-<SID>`**, igual que las bibliotecas que extrae: un programa sin permisos no puede cambiar lo que arranca con la cuenta del sistema.
- **El guardián solo atiende al núcleo que arrancó**, comparando su número de proceso, y nunca desde la red. El núcleo comprueba de la misma manera que quien contesta es su guardián.
- **La cuenta del sistema no tiene red ni identidad.** El guardián arranca procesos y copia bytes; el papel de la pantalla solo existe mientras se usa.
- **Aviso visible** en la pantalla bloqueada con el nombre del contacto, y `Ctrl + Alt + F12` lo corta durante cinco minutos.

**Lo que hay que saber antes de activarlo.** Con esta opción el núcleo entero corre como administrador, como ya ocurría. Un programa malicioso con tu usuario puede usar [el canal local](engine.md#el-canal-local) y, a través de él, esos permisos: la opción quita valor a los avisos de UAC frente a programas que ya se ejecutan en tu cuenta. El PIN o la contraseña de Windows siguen haciendo falta para desbloquear.

## Por qué no un servicio aparte

Se escribió y se retiró. Un servicio propio obligaba a instalar y actualizar otra copia, a una lista de contactos duplicada y a mensajes nuevos entre equipos para que el servicio no tuviera que fiarse del núcleo. El guardián ya existe, ya se autoriza una vez y ya vive en una carpeta protegida.

Tampoco corre todo el núcleo con la cuenta del sistema: no podría abrir la clave de identidad, cifrada con tu cuenta, y cada archivo y cada consola remota tendrían más permisos de los necesarios.

## Comprobarlo

- `--test-secure-desktop`: la sesión completa con un escritorio falso, el guardián con procesos reales y los impostores.
- `--test-screenshare`: bloqueo y desbloqueo en mitad de un control, contacto sin permiso y corte desde el equipo.
- `--test-secure-desktop-live`: captura el monitor principal por este camino y enseña el aviso unos segundos. Solo cuando se pida.
- A mano, con una versión instalada: activa la opción, cierra sesión y vuelve a entrar, mira el equipo desde el móvil, bloquéalo con `Win + L`, escribe el PIN, abre algo como administrador y acepta el aviso.

## Cómo lo hacen otros

**Sunshine** instala un servicio LocalSystem que [copia su propio permiso a la sesión de la consola y arranca allí el programa](https://github.com/LizardByte/Sunshine/blob/master/tools/sunshinesvc.cpp) (`DuplicateTokenEx`, `TokenSessionId`, `CreateProcessAsUserW`). Antes de capturar, el programa [se pasa al escritorio activo](https://github.com/LizardByte/Sunshine/blob/master/src/platform/windows/misc.cpp) (`OpenInputDesktop`, `SetThreadDesktop`). Para la captura [hace falta LocalSystem](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput) en el escritorio seguro. También [mantiene encendida la pantalla](https://github.com/LizardByte/Sunshine/blob/master/src/platform/windows/display_base.cpp) con `ES_DISPLAY_REQUIRED`.

**AnyDesk y Parsec** están instalados en este PC como servicios LocalSystem, igual que Sunshine.

**RDP** no captura la pantalla. Crea un terminal remoto con [su propio controlador de pantalla virtual](https://learn.microsoft.com/en-us/windows/win32/termserv/consoles-vs-terminals) y el inicio de sesión lo hace Windows. Por eso funciona bloqueado y sin monitor; a cambio, la pantalla física queda bloqueada.

`Ctrl + Alt + Supr` no se puede simular con la entrada normal: [`SendSAS`](https://learn.microsoft.com/en-us/windows/win32/api/sas/nf-sas-sendsas) exige un servicio (o una aplicación firmada con `uiAccess`) y la directiva que lo permite.

## Pantalla virtual

QuicNet ya la incluye ([guía](../protocols/ffmpeg-screen-sharing.md#virtual-screen)). No sirve contra el bloqueo: el permiso es del escritorio, no del monitor. Sirve para un PC sin monitor y para dar al móvil una pantalla con su tamaño. Es un [controlador indirecto (IddCx)](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/indirect-display-driver-model-overview) que se instala como administrador. Hay uno firmado y con licencia MIT ([Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)); [Apollo](https://github.com/ClassicOldSong/Apollo), derivado de Sunshine, incluye el suyo.

## Wake-on-LAN

Windows lo [admite desde suspensión (S3) e hibernación pedida por el usuario](https://learn.microsoft.com/en-us/troubleshoot/windows-client/setup-upgrade-and-drivers/wake-on-lan-feature), no desde apagado. El paquete se envía dentro de la red local: desde fuera lo tendría que emitir otro equipo encendido de casa (por ejemplo, otro QuicNet).

En este PC (30 de diciembre): solo existe S3, enchufado no se suspende nunca, y el único adaptador con permiso para despertarlo es el Realtek, que está desconectado. Los conectados (Wi‑Fi y Mellanox) no lo tienen.
