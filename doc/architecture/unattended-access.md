# Acceso con el equipo bloqueado, apagado o sin monitor

Investigación del 30 de diciembre de 2026. **Nada de esto está implementado.**

## Resumen

- Bloquear Windows no detiene nada: los programas, la red y las llamadas siguen. Cambia el escritorio que se ve y recibe la entrada, de `Default` a `Winlogon`.
- A `Winlogon` (bloqueo, inicio de sesión, avisos de UAC) [solo acceden cuentas muy restringidas, como LocalSystem](https://learn.microsoft.com/en-us/windows/win32/winstation/desktops). QuicNet es un programa normal de tu usuario: por eso no lo ve ni lo maneja. No es un límite de Windows.
- La solución es un **servicio de acceso desatendido**, instalado una vez con permiso de administrador.

| Estado del PC | Qué hace falta |
| --- | --- |
| Monitores apagados | Ya resuelto en el código: se encienden al pedir la pantalla |
| Bloqueado o con un aviso de UAC | Servicio con LocalSystem |
| Reiniciado, sin nadie dentro | Servicio que además mantenga la conexión |
| Suspendido (S3) | Wake-on-LAN, con alguien en la misma red que lo envíe |
| Apagado | Windows no admite despertarlo; depende de la placa |
| Sin monitor | Pantalla virtual |

## Cómo lo hacen otros

**Sunshine** instala un servicio LocalSystem que [copia su propio permiso a la sesión de la consola y arranca allí el programa](https://github.com/LizardByte/Sunshine/blob/master/tools/sunshinesvc.cpp) (`DuplicateTokenEx`, `TokenSessionId`, `CreateProcessAsUserW`). Antes de capturar, el programa [se pasa al escritorio activo](https://github.com/LizardByte/Sunshine/blob/master/src/platform/windows/misc.cpp) (`OpenInputDesktop`, `SetThreadDesktop`). Para la captura [hace falta LocalSystem](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput) en el escritorio seguro. También [mantiene encendida la pantalla](https://github.com/LizardByte/Sunshine/blob/master/src/platform/windows/display_base.cpp) con `ES_DISPLAY_REQUIRED`.

**AnyDesk y Parsec** están instalados en este PC como servicios LocalSystem, igual que Sunshine.

**RDP** no captura la pantalla. Crea un terminal remoto con [su propio controlador de pantalla virtual](https://learn.microsoft.com/en-us/windows/win32/termserv/consoles-vs-terminals) y el inicio de sesión lo hace Windows. Por eso funciona bloqueado y sin monitor; a cambio, la pantalla física queda bloqueada.

`Ctrl + Alt + Supr` no se puede simular con la entrada normal: [`SendSAS`](https://learn.microsoft.com/en-us/windows/win32/api/sas/nf-sas-sendsas) exige un servicio (o una aplicación firmada con `uiAccess`) y la directiva que lo permite.

## Pantalla virtual

No sirve contra el bloqueo: el permiso es del escritorio, no del monitor. Sirve para un PC sin monitor y para dar al móvil una pantalla con su tamaño. Es un [controlador indirecto (IddCx)](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/indirect-display-driver-model-overview) que se instala como administrador. Hay uno firmado y con licencia MIT ([Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)); [Apollo](https://github.com/ClassicOldSong/Apollo), derivado de Sunshine, incluye el suyo.

## Wake-on-LAN

Windows lo [admite desde suspensión (S3) e hibernación pedida por el usuario](https://learn.microsoft.com/en-us/troubleshoot/windows-client/setup-upgrade-and-drivers/wake-on-lan-feature), no desde apagado. El paquete se envía dentro de la red local: desde fuera lo tendría que emitir otro equipo encendido de casa (por ejemplo, otro QuicNet).

En este PC (30 de diciembre): solo existe S3, enchufado no se suspende nunca, y el único adaptador con permiso para despertarlo es el Realtek, que está desconectado. Los conectados (Wi‑Fi y Mellanox) no lo tienen.

## Opciones para QuicNet

| Opción | A favor | En contra |
| --- | --- | --- |
| **Servicio propio** | Misma aplicación y conexión, desde el móvil | Código privilegiado nuevo; hay que diseñarlo con cuidado |
| RDP a través de QuicNet | Lo pone Windows | La VPN de QuicNet no existe en Android: faltaría reenviar el puerto. Pide contraseña, y este PC tiene activado el inicio solo con Windows Hello |
| Sunshine + Moonlight | Ya instalado en el PC | Otra aplicación; desde fuera de casa hay que abrirle camino |
| No bloquear el PC | Sin código | Cualquiera delante del PC lo usa |

## Diseño propuesto

**Fase 0, prototipo.** Un servicio de prueba que, con el PC bloqueado, guarde una imagen de la pantalla y escriba en el cuadro del PIN. Sin red. Confirma captura y entrada en este equipo antes de construir nada.

**Fase 1, bloqueo y UAC con la sesión ya iniciada.** QuicNet sigue llevando la conexión. El servicio lanza en la sesión de la consola un ayudante que solo captura, codifica y aplica entrada, y que actúa cuando el escritorio activo es `Winlogon`. Se puede partir del [servicio de la VPN](../core/vpn-policy-and-orchestration.md#servicio-uso-diario-sin-elevación): `WindowsBrokerService.RunService`, canal restringido al SID e instalación protegida.

**Fase 2, tras reiniciar.** Sin sesión iniciada no hay QuicNet: la conexión y la identidad tendrían que vivir en el servicio. Es mucho más grande y se decide aparte.

**Fase 3, pantalla virtual**, opcional.

### Reglas de seguridad de la fase 1

- **Los binarios van en `%ProgramFiles%`.** QuicNet se instala en `%LOCALAPPDATA%\Programs`, que cualquier programa del usuario puede modificar: un servicio que ejecutara algo de ahí regalaría LocalSystem. Incluye FFmpeg y las bibliotecas, y la actualización la verifica el servicio.
- **El servicio comprueba quién manda, no se fía de QuicNet.** Si bastara con que el programa del usuario lo pidiera, un programa malicioso podría aceptar avisos de UAC y hacerse administrador. El móvil autorizado se registra una vez con UAC, firma cada sesión con su clave de identidad y autentica la entrada; QuicNet solo transporta.
- Desactivado de fábrica, solo para contactos administradores y con la verificación en dos pasos si está activada.
- Aviso visible en el PC y `Ctrl + Alt + F12` para cortar, también en la pantalla de bloqueo.
