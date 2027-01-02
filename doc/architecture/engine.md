# Un núcleo siempre encendido y una ventana que se conecta a él

QuicNet es un solo programa para Windows y Linux. Un **núcleo** tiene la identidad, los contactos y las conexiones, y está siempre en marcha. La ventana, las órdenes y el navegador se conectan a él: se abren, se cierran o fallan sin que se corte nada. Hay **una identidad por equipo**, la misma para hablar con la gente y para administrar servidores.

```text
  ventana ───────┐
  órdenes ───────┤ canal local ──> NÚCLEO: identidad, contactos, permisos, conexiones, ──QUIC──> contactos
  navegador ─────┘ (solo tu           chat, disco, administración, llamadas, avisos             y servidores
                    usuario)             ▲
                                     guardián, o systemd en un servidor
```

Android es aparte y ya funcionaba así: un servicio con el núcleo y una actividad que se conecta.

## Procesos

El mismo ejecutable hace un papel u otro según con qué argumento se arranca:

| Se ejecuta | Qué es |
| --- | --- |
| `quicnet` | Abre la ventana. Si el núcleo no está en marcha, lo arranca |
| `quicnet status`, `invite`, `remote`… | Órdenes para el núcleo en marcha ([`EngineCommands`](../../QuicNet.Shared/Hosting/EngineCommands.cs)) |
| `quicnet start`, `stop`, `restart` | Lo arranca sin ventana, lo cierra o lo reinicia |
| `quicnet engine` | El núcleo en primer plano, para systemd u otro supervisor. [Servidores](../deployment/server.md) |
| `--engine-guard`, `--engine-core`, `--window`, `--managed-startup`, `--secure-desktop` | Internos: guardián, núcleo, ventana, guardián con permisos y captura de la pantalla bloqueada. No se escriben a mano |

En un PC Linux, la versión publicada enlaza la orden `quicnet` en `~/.local/bin` si no había otra. En Windows la orden es el propio `QuicNet.exe`.

- **Guardián** ([`EngineGuard`](../../QuicNet/Engine/EngineGuard.cs)). Un proceso mínimo que arranca el núcleo y le pregunta cada diez segundos si sigue ahí. Si se cae, lo levanta con una espera creciente, de uno a sesenta segundos. Si se congela, lo sustituye en unos dos minutos. Si muere el guardián, el núcleo sigue hasta que se cierre.
  En Windows, con los permisos adicionales, lo arranca el Programador de tareas con la cuenta del sistema ([`EngineGuard.Windows.cs`](../../QuicNet/Engine/EngineGuard.Windows.cs)). Arranca el núcleo con la tuya cuando entras, lo espera si cierras la sesión y le [presta la pantalla bloqueada](unattended-access.md).
- **Núcleo** ([`EngineCore`](../../QuicNet/Engine/EngineCore.cs)). Un bloqueo en el perfil impide que haya dos con la misma identidad.
- **Ventana** ([`WindowProcess`](../../QuicNet/Engine/WindowProcess.cs)). No abre el perfil ni conoce la clave. Si falla, el núcleo la vuelve a abrir una vez; si falla otra vez en un minuto, lo avisa. Si es el núcleo el que se reinicia, la ventana espera hasta noventa segundos y se reconecta.

La sesión temporal usa un solo proceso: no deja nada en marcha al cerrar.

En un PC el núcleo corre con tu usuario y arranca al iniciar sesión. No es un servicio del sistema porque en Windows [los servicios no pueden interactuar con el usuario](https://learn.microsoft.com/en-us/windows/win32/services/interactive-services): no tendría tu pantalla, tu sonido ni tus archivos.

**Un servidor es otro equipo, con su propia identidad.** Tu PC usa siempre la suya y el servidor la reconoce como administradora. Copiar tu clave al servidor no: dos equipos a la vez con una clave se pisan las conexiones, y quien entre en el servidor sería tú.

## Qué va en cada lado

| Parte | Dónde | Por qué |
| --- | --- | --- |
| Identidad, red, permisos, chat, disco, administración | Núcleo | |
| Micrófono, altavoces, captura de pantalla, ratón y teclado | Núcleo | La llamada sigue al cerrar la ventana |
| Bandeja, avisos, tono de llamada | Núcleo | Tienen que salir sin ventana |
| Página, menús y diálogos | Ventana, servidos por el núcleo | Su versión es siempre la del núcleo |
| Elegir un archivo, portapapeles | Ventana, a petición del núcleo | Necesitan una ventana |
| Vídeo nativo | Ventana | Se pinta encima de la página |

El núcleo envía los fotogramas **comprimidos** y la ventana los descodifica ([`NativeVideoRuntime.Relay.cs`](../../QuicNet.Shared/Video/NativeVideoRuntime.Relay.cs)). Si la ventana no da abasto, se descartan hasta el siguiente fotograma completo, que se pide enseguida.

## El canal local

- **La ventana y las órdenes** usan `control.sock`, un socket de Unix en la carpeta del perfil, en los dos sistemas ([`ControlChannel`](../../QuicNet.Shared/Hosting/ControlChannel.cs), [`WindowLink`](../../QuicNet.Shared/Hosting/WindowLink.cs)). Lo protegen los permisos de la carpeta y, en Linux, el núcleo comprueba además qué usuario se conecta. No hay puerto.
- **La página** va por HTTP y WebSocket en `127.0.0.1`, con una clave. Un navegador no puede usar otra cosa. `quicnet url` da un enlace que sirve una vez; la clave ya no se guarda en `desktop-url.txt`.

Quien pueda usar el canal maneja tu QuicNet, y por eso es solo de tu usuario. Un programa que ya se ejecute como tú también puede.

## Cerrar, salir y actualizar

- **Cerrar la ventana** deja el núcleo en marcha y libera la memoria del motor web. Con «Continuar en segundo plano» desactivado, el núcleo termina con la ventana.
- **Salir**, en la bandeja, o `quicnet stop` cierran todo.
- **Actualizar** un PC: se cierra la ventana, se sustituye el ejecutable y arranca la versión nueva, que tiene que confirmar que su página abre; si no, se vuelve a la anterior. En un servidor lo hace [un proceso de root](../deployment/server.md#actualizaciones).

## Sin hacer: antes de iniciar sesión

Hoy el núcleo de un PC arranca al iniciar sesión.

**Linux.** systemd puede [arrancar los servicios de un usuario con el equipo y mantenerlos al salir](https://man.archlinux.org/man/loginctl.1.en.raw) (`loginctl enable-linger`). El núcleo es el mismo proceso antes y después de entrar. La ventana le pasa al conectarse los datos de la sesión gráfica, como ya hace el [inicio con permisos](../../QuicNet/ElevatedStartup.Linux.cs).

**Windows.** No hay equivalente:

| Opción | Problema |
| --- | --- |
| Tarea sin contraseña guardada | [No da acceso a los archivos cifrados](https://learn.microsoft.com/en-us/windows/win32/TaskSchd/security-contexts-for-running-tasks) y la clave de identidad está cifrada con tu cuenta: no debería poder abrirla (deducido) |
| Servicio con tu contraseña | Hay que guardarla y deja de valer al cambiarla |
| Servicio y ayudante en tu sesión, conectados siempre | Obliga a partir llamadas, captura y control en dos procesos. Mucho código y más retraso |
| **Relevo** | Un corte de segundos al entrar y al salir |

Se propone el **relevo**, como opción desactivada de fábrica. Un servicio con [cuenta virtual](https://learn.microsoft.com/en-us/windows-server/identity/ad-ds/manage/understand-service-accounts), sin contraseña ni privilegios, ejecuta el núcleo mientras nadie ha entrado. Al iniciar sesión suelta el perfil y lo toma el núcleo del usuario; al salir, al revés. Las sesiones cortadas se retoman con la recuperación que ya existe. Antes de entrar hay mensajes y administración, pero no pantalla ni sonido.

Su coste es de seguridad: la clave deja de estar cifrada con tu cuenta y pasa a estarlo [con el equipo](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata), protegida por los permisos del archivo, igual que hoy en Linux. Por eso se pregunta y no se activa solo. La pantalla de bloqueo con la sesión iniciada [ya se puede ver](unattended-access.md).

## Comprobarlo

- `--test-engine`: canal, ventana, pérdida de vídeo, órdenes y actualización de servidores.
- `scripts/test-engine-desktop.sh RUTA`: procesos reales en un escritorio invisible. Mata la ventana, el núcleo y el guardián y comprueba qué sigue en marcha.
- `scripts/test-engine-server.sh RUTA`: dos servidores en redes aisladas.

## Sin comprobar

- **Windows.** El guardián y el núcleo se han probado con procesos reales en un perfil temporal: caída, reinicio, vigilancia y cierre. La bandeja, el paso de foco, los avisos de permisos y el guardián con la cuenta del sistema, no.
- El vídeo nativo en una llamada real entre dos procesos: retraso y memoria frente a la versión anterior.
- El ejecutable de escritorio en un servidor sin GTK. Solo enlaza con las bibliotecas básicas, así que debería arrancar.
- **Órdenes en la consola de Windows.** El programa es de ventana y la consola no espera a que termine: la respuesta sale después del indicador. En PowerShell, `& QuicNet.exe status | Out-Host` sí espera.
