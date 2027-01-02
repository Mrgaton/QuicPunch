# Publicar y mantener las actualizaciones de QuicNet

## Transición de clientes anteriores

La primera versión de cada canal es el puente. `release.ps1` detecta los cuatro manifiestos, verifica su firma y elige una compilación superior a todas. El puente exige Windows, Linux, Android y FFmpeg. Al preparar sin acceso al CDN, especifica `-LocalOnly -Bridge` y los tres destinos. Conserva la distribución hasta completar la activación.

El manifiesto de esquema 1 incluye `legacyBridge`, la política `rsa+mldsa65-v2`, las dos firmas sobre los mismos bytes y los dos hashes de cada archivo. El publicador activa primero la ruta v2 y después copia el mismo sobre a `latest-beta.json` para beta o `latest.json` para estable. Esa ruta anterior queda congelada. Si el proceso se interrumpe, añade `-Resume` a `release-beta.ps1` o `release.ps1`: usa la distribución original del último intento, sube solo lo que falte y comprueba lo publicado. No vuelvas a firmar. Las siguientes versiones solo cambian la ruta v2.

Para que los clientes anteriores lleguen a una versión puente más reciente, usa `-ReplaceBridge` en `release-beta.ps1` o `release.ps1`. Se prepara una compilación nueva marcada como puente y se activan las dos rutas en el mismo orden. Sin ese parámetro, la ruta anterior sigue congelada. Si se interrumpe, reanuda con `-Resume -ReplaceBridge`.

El primer salto depende de la RSA instalada en v1. Desde el puente, QuicNet y el portal exigen ambas firmas sin volver a los manifiestos antiguos. Si solo existe beta v2, el portal permite seleccionarla expresamente. Los pares deben actualizar ambos extremos y añadirse de nuevo. La aplicación guarda el perfil nuevo en `profile-v2`, dentro de la carpeta de datos, y avisa antes de configurarlo. Solo se copian el nombre, la foto y los ajustes del perfil anterior. Las identidades, contactos y conversaciones se quedan en él. En el primer arranque se desactiva la actualización automática de la versión antigua (`updates/automatic.txt`) y cada versión usa sus propios ajustes. El aviso enlaza a `versiones-anteriores.html`, que ofrece las últimas betas v1; conserva esos archivos en el CDN. Esto incluye las identidades v2 que 1.2.17 creó en la carpeta original: se tratan como perfil anterior y hay que crear otra.

La clave privada ML-DSA-65 reside junto a la ruta predeterminada de firma en `release-mldsa65-private.pem`, o en la ruta externa `QUICNET_MLDSA65_SIGNING_KEY`. Recupera siempre la clave existente. Solo se incorpora al proyecto el SPKI público `QuicNet.Shared/Updates/release-mldsa65.der`. Para reconstruir el verificador web desde `scripts/download-crypto`, usa `npm ci --ignore-scripts` y `npm run build`. Las instrucciones históricas de publicación RSA quedan sustituidas por esta transición.


La distribución pública está en https://cdn.gato.ovh/QuicNet/. La carpeta correspondiente es Z:\CDN\QuicNet. Si el servidor tiene CDN dentro de otra carpeta, pasa la ruta real con -CdnRoot; la URL pública debe seguir siendo /QuicNet/.

## Publicador automático en Windows y Linux

En este equipo Windows, haz doble clic en `Publicar-QuicNet.cmd` o ejecuta `./scripts/release.ps1` desde PowerShell 7 para publicar una nueva versión estable de Windows, Linux y Android. La utilidad descubre el CDN, elige la siguiente versión y Build a partir de ambos canales, ejecuta las pruebas web y de actualización, prepara las tres plataformas, comprueba la firma Android, publica los paquetes verificados y verifica el resultado por HTTPS. Detiene el proceso si falla alguna etapa. El EXE y el BIN pasan además sus pruebas aisladas Native AOT. La compilación Linux usa Ubuntu en WSL y necesita las dependencias del entorno descritas más abajo, incluidas las bibliotecas FFmpeg 6.

Para una beta, ejecuta `./scripts/release.ps1 -Channel beta`. Si hay varios CDN, indica `-CdnRoot`. También se pueden especificar `-SigningKey`, `-AndroidKeyStore`, `-DotNetSdkVersion` y `-WslDistribution`; por defecto se usa el SDK Windows 11.0.100. La utilidad busca primero las identidades permanentes y después las copias privadas documentadas en `%USERPROFILE%/.quicnet-release-backup/`. Nunca crea claves nuevas. La comprobación HTTPS posterior a la subida puede fallar por red o caché después de que el manifiesto ya se haya publicado: comprueba el canal antes de volver a ejecutar. Las pruebas de actualización real en un PC y un móvil siguen requiriendo dispositivos de prueba.

Para publicar rápidamente una beta de las tres plataformas sin ejecutar pruebas, haz doble clic en `Publicar-Beta-QuicNet.cmd` o ejecuta `./scripts/release-beta.ps1`. No hace falta ninguna opción ni responder nada. Detecta el CDN y las claves existentes, calcula la siguiente versión y conserva las comprobaciones de firma e integridad de los archivos. Admite las mismas opciones de CDN, claves, SDK y WSL que `release.ps1`. La copia al CDN puede tardar varios minutos; espera a que el comando termine antes de iniciarlo de nuevo.

Lo que la beta resuelve sola:

- **Licencias del SDK de Android:** se aceptan al volver a descargarlo. Para impedirlo, `-AcceptAndroidSdkLicenses:$false`.
- **Linux ARM64:** se incluye si WSL está [preparado](#preparar-wsl-para-arm64); si no, avisa y publica sin él.
- **Bibliotecas nativas de Android:** si no corresponden al código actual, se rehacen en WSL antes de compilar.
- **Subida interrumpida:** se reintenta dos veces con los mismos paquetes antes de pedir `-Resume`.
- **Versión en git:** al terminar confirma `Release.props` y los puentes nativos recompilados, sin subir el commit. Con `-NoCommit` no lo hace. Si el intento falla antes de preparar los paquetes, `Release.props` vuelve a como estaba.
- **Copias de trabajo:** trae de la carpeta principal lo que git ignora y falta (bibliotecas nativas, Tor y la clave de registros de `.env`).
- **Rutas largas:** publica a través de un enlace `.qp-…` en el perfil del usuario, que quita al terminar, porque CMake y MSBuild fallan al pasar de 260 caracteres.

Solo se hacen a mano, una vez por equipo: instalar los SDK de .NET en Windows y WSL, el NDK de Android en WSL (`~/.cache/QuicNet/android-ndk-r27c`), preparar ARM64 y recuperar las claves de firma.

Lo que tarda menos y por qué (los tiempos de cada fase quedan en `.artifacts/release-status.json`):

- Windows y Android se compilan a la vez. Android usa una copia de las fuentes en `.artifacts/android-source`, que conserva su `bin/` y `obj/`, porque las dos compilaciones compartirían las carpetas `obj/`.
- La subida envía varios archivos a la vez con escrituras grandes, relee cada uno para verificarlo y reintenta los que fallen. Los que no cambian respecto a una versión anterior (fuentes multimedia y avisos) se enlazan en el CDN en lugar de subirse.
- La APK se comprime a nivel 9 (ya es un archivo comprimido); los ejecutables, a 19.
- Las fuentes multimedia solo se vuelven a empaquetar, con WSL, si cambian `native/media` o sus scripts.
- El SDK y el JDK de Android están en la carpeta temporal. Si les faltan programas se reponen solos; las `platform-tools`, desde el SDK instalado en el equipo.

`-SkipLinux` publica solo Windows y Android (si se interrumpe, reanuda con `-Resume -SkipLinux`). El manifiesto del canal deja de incluir Linux, así que los clientes y la página de descargas de Linux no encuentran esa beta y el actualizador de Linux muestra un error hasta la siguiente versión con las tres plataformas. No sirve para un puente.

El publicador prepara el SDK y el JDK de Android en `%TEMP%\QuicPunch\release-dependencies\` (fuera del repositorio), el runtime Tor de Android y el archivo de fuentes multimedia. El workload Android de .NET y las herramientas de compilación de Windows y Ubuntu son requisitos del equipo. Si a ese JDK le faltan programas (una limpieza puede borrar unos y dejar otros), la publicación lo borra y lo vuelve a descargar. Si el equipo vacía la carpeta temporal, la beta las vuelve a descargar sola. Una versión estable pide la aceptación expresa:

```powershell
./scripts/release.ps1 -AcceptAndroidSdkLicenses
```

El acceso directo `Publicar-QuicNet.cmd` también admite este parámetro. Las identidades de firma se leen de sus ubicaciones permanentes.

Con PowerShell 7, `./scripts/publish-updates.ps1` compila el escritorio del sistema actual y Android, incrementa versión/Build, firma y publica. Busca automáticamente `CDN/QuickPunch`, `CDN/QuicPunch` o `CDN/QuicNet` en unidades Windows locales, externas y de red, y en puntos de montaje Linux detectados con findmnt (incluidos NFS), /mnt, /media y /run/media. La búsqueda es limitada, sin recorrer todos los archivos. Si encuentra más de una carpeta exige `-CdnRoot`; nunca elige arbitrariamente entre servidores. Conserva la ruta pública `/QuicNet/` por compatibilidad con clientes instalados.

```powershell
# Windows + Android, incremento automático y descubrimiento del CDN
./scripts/publish-updates.ps1
# Añadir Linux, compilado y probado dentro de Ubuntu en WSL
./scripts/publish-updates.ps1 -WithLinux
# Preparar sin escribir en el CDN; publicar luego los mismos bytes
./scripts/publish-updates.ps1 -Version 1.1.12 -Build 14 -WithLinux -LocalOnly
./scripts/publish-updates.ps1 -Version 1.1.12 -Build 14 -WithLinux -SkipBuild
```

En Linux también puedes ejecutar `bash scripts/publish-updates.sh`, con los mismos parámetros, por ejemplo `-Channel beta`. Requiere .NET SDK 11 fijado, PowerShell 7, clang/gcc, cmake, make, nasm, perl y las dependencias de MsQuic descritas en el workflow nativo; para Android, el workload y SDK/JDK. `ANDROID_HOME`, `JAVA_HOME`, `-AndroidSdkDirectory` y `-JavaSdkDirectory` permiten elegir las instalaciones. `-AndroidKeyStore` debe apuntar al mismo keystore de los dispositivos existentes; no crees una identidad nueva. Las claves de publicación permanecen fuera del CDN.

Native AOT requiere el sistema de destino: Linux compila Linux (x64 y ARM64) y Android; Windows compila Windows y Android. Para publicar las tres plataformas desde Linux, importa la carpeta generada por el builder Windows con `-WindowsArtifact /ruta/desktop`; desde Windows se admite `-LinuxArtifact /ruta/linux` o `-WithLinux`. Cada carpeta contiene el binario probado y `build-info.json`; se comprueban plataforma, versión, Build, canal y SHA-256 antes de firmar. `-Platforms linux-x64,android-arm64` permite seleccionar explícitamente los destinos. No se presentan binarios JIT como AOT ni se mezclan Builds de equipos distintos. En WSL se usa una copia de fuentes y caché nativa persistentes en el disco Linux para evitar la lentitud de NTFS/NFS.

También se puede separar la preparación de la copia al servidor. Tras ejecutar `publish-updates.ps1 -LocalOnly`, `publish-prepared-updates.ps1 -Distribution /ruta/cdn -CdnRoot /montaje/cdn/QuicNet` publica los mismos paquetes y el mismo manifiesto firmado desde Windows o Linux. No recompila, no requiere las claves privadas ni el SDK Android en el equipo que copia. Verifica la clave pública de los clientes, las rutas, tamaños y hashes de todos los artefactos, conserva las versiones inmutables y reemplaza el manifiesto al final mediante un renombrado. `-Channel beta` selecciona el manifiesto beta. Es útil si una unidad NFS funciona desde Linux pero el cliente de Windows no responde; la copia debe ejecutarse como el usuario con permisos de escritura en el servidor. `scripts/test-prepared-publisher.ps1` comprueba alteraciones, rutas, versiones y fallos sin tocar el CDN.

## Linux ARM64

`linux-arm64` es una plataforma añadida, con sus propias entradas `linux-arm64` y `ffmpeg-linux-arm64` en el manifiesto. Es opcional: una versión sin ella es válida, no cambia nada para Windows, Android y Linux x64, y los equipos ARM64 conservan la que tienen (su actualizador muestra un error hasta la siguiente versión que la incluya). `publish-prepared-updates.ps1` rechaza una versión que solo lleve una de las dos entradas.

Cada instalación pide el paquete de la arquitectura de su propio proceso (`ReleaseIdentity.DesktopPlatform`), nunca el de la otra, y rechaza una entrada cuyo archivo se llame como el de la otra arquitectura. Al preparar la versión se lee además la cabecera ELF del ejecutable, de FFmpeg y de cada biblioteca incluida (`scripts/ReleaseArchitecture.psm1`).

Se compila en cruzado desde x64:

```powershell
# En Linux, dentro del contenedor Ubuntu 24.04 (podman): no depende de la distribución del equipo
./scripts/publish-updates.ps1 -Platforms linux-x64,linux-arm64 -Channel beta -LocalOnly
# En Windows, dentro de WSL, junto a las demás plataformas
./scripts/publish-updates.ps1 -WithLinux -WithLinuxArm64 -Channel beta -LocalOnly
# Importar un paquete ARM64 ya preparado
./scripts/publish-updates.ps1 -WithLinux -LinuxArm64Artifact /ruta/linux-arm64 -LocalOnly
```

En Linux, los paquetes de escritorio se compilan en el contenedor de `scripts/linux-release.Dockerfile` si está `podman`, también los de x64: así funcionan en cualquier distribución con la glibc de Ubuntu 24.04 o posterior. `-LinuxBuild host` compila en el propio sistema; úsalo solo en Ubuntu 24.04. En WSL hacen falta los paquetes cruzados que instala ese mismo archivo: consulta [Preparar WSL para ARM64](#preparar-wsl-para-arm64).

La identidad del binario ARM64 se comprueba ejecutándolo, así que el equipo necesita `qemu-user-static` registrado en binfmt; sin él la preparación se detiene en lugar de omitir la comprobación. La prueba del ejecutable también pasa en el emulador: `build-desktop-release.ps1` carga `scripts/qemu-dontfrag.c`, que ignora la única opción de red que qemu no admite y no se distribuye.

### Preparar WSL para ARM64

Solo hace falta una vez por equipo, en Ubuntu 24.04 y como root. `release-beta.ps1 -WithLinuxArm64 -CheckOnly` dice si ya está; sin esa opción, la beta lo omite con un aviso.

1. Ejecuta los pasos de `scripts/linux-release.Dockerfile`: añade la arquitectura y el repositorio arm64 e instala los paquetes. En un Ubuntu que uses para más cosas, extrae de `libglib2.0-dev:arm64` solo `usr/lib/aarch64-linux-gnu`, para no sobrescribir los archivos de x64.
2. Instala `qemu-user-static` y `binfmt-support`. WSL desactiva `systemd-binfmt`, así que el emulador no se registra solo. `binfmt-support` sí funciona y conserva el registro al reiniciar:

```bash
update-binfmts --install qemu-aarch64 /usr/libexec/qemu-binfmt/aarch64-binfmt-P --offset 0 \
  --magic '\x7f\x45\x4c\x46\x02\x01\x01\x00\x00\x00\x00\x00\x00\x00\x00\x00\x02\x00\xb7\x00' \
  --mask '\xff\xff\xff\xff\xff\xff\xff\x00\xff\xff\xff\xff\xff\xff\xff\xff\xfe\xff\xff\xff' \
  --credentials yes --fix-binary yes --preserve yes
```

## Zstandard y página de descarga

Desde 1.1.12 (Build 14), cada plataforma incluye un `.zst`, comprimido con nivel **19**, ventana máxima **27 (128 MiB)** y búsqueda de coincidencias a larga distancia. Windows y Linux usan un binario Native AOT; Android conserva su APK firmada. El manifiesto mantiene los campos anteriores y añade `compressed: {algorithm, url, sha256, size, windowLog}` dentro de cada artefacto. Su firma cubre ambos conjuntos de hashes y tamaños. **El CDN solo guarda los `.zst`**: el ejecutable o APK original nunca se sube. `url`, `sha256` y `size` siguen describiendo el archivo original, que el actualizador y la página de descargas reconstruyen desde `compressed` y comprueban con esos valores. `versiones-anteriores.html` hace lo mismo: descarga el `.zst`, lo descomprime en el navegador (`previous.js`) y comprueba el SHA-256 que la propia página publica.

El actualizador valida la firma y la URL HTTPS, limita el tamaño y ventana, verifica el SHA-256 comprimido, descomprime a un temporal con límite de salida y verifica de nuevo tamaño/SHA-256 antes de instalar. Un fallo no expone un archivo parcial al instalador. Windows y Linux mantienen sustitución, confirmación de arranque y restauración; Linux conserva el permiso de ejecución. Android sigue requiriendo la confirmación de instalación del sistema.

La raíz del CDN contiene `index.html`: permite elegir Android, Windows, Linux o Linux ARM64 y Estable/Beta. Solo propone ARM64 si el navegador lo indica (client hints de Chromium o un agente de usuario `aarch64`); Chromium se presenta como x86_64 en todos los Linux, así que en caso de duda propone el PC de 64 bits. Beta elige la compilación más reciente entre pruebas y releases. Usa WebCrypto para RSA y SHA-256, el verificador local para ML-DSA-65 y SHA3-384 y un worker WebAssembly para descomprimir en el dispositivo antes de guardar el EXE/APK/BIN; no necesita una API ni dependencias de terceros durante la visita. El decodificador zstddec y sus licencias se alojan en el mismo CDN. El uso desde móvil y PC se comprueba con `DownloadPageBrowserTests.mjs`.

Los recursos del portal se publican en `web-assets/<versión-build-hash>/` para no recibir JavaScript antiguo por la caché inmutable del CDN. El hash incluye todos los recursos publicados; las rutas antiguas `download-assets/` deben conservarse mientras puedan existir páginas en caché que las referencien. La documentación de infraestructura permanece en el repositorio y no se incluye en nuevas publicaciones. Si Cloudflare responde a los canales con `cf-mitigated: challenge`, la página ofrece «Verificar navegador» y «Reintentar»: la comprobación se completa manualmente en una pestaña del servidor, nunca se intenta resolver o eludir desde el script. La verificación automática de la publicación comprueba por HTTPS las firmas y los seis archivos; las pruebas del navegador usan además un servidor aislado para comprobar la descompresión completa y este caso de protección.

Linux x64 y ARM64 usan Ubuntu 24.04 como base de compilación. Tras descargar el BIN, ejecuta `chmod +x QuicNet-linux-x64.bin` (o `QuicNet-linux-arm64.bin`) y ábrelo. Photino usa GTK 3 y WebKitGTK 4.1. Si la ventana no puede abrirse, QuicNet [explica el motivo y permite reintentar](../webui-and-apps/startup-and-notifications.md#la-ventana-es-siempre-la-de-quicnet). El parámetro `--browser` permite abrir directamente el navegador. El visor de pantallas requiere la ventana de QuicNet; en Wayland la ventana usa XWayland.

El BIN incluye las bibliotecas del visor y un ejecutable FFmpeg estático con H.264 por CPU, así que ver y compartir pantalla no requiere instalar ni descargar nada, tampoco en modo temporal. Si el sistema tiene un FFmpeg con x11grab, libx264 y mjpeg, QuicNet lo prefiere para aprovechar sus codificadores de GPU. En la ventana de escritorio también puedes elegir otro binario. El artefacto `ffmpeg-linux-x64` (`ffmpeg-linux-arm64` en ARM64) se publica aparte, también solo como `.zst`; las versiones que no saben descomprimirlo tienen que actualizar QuicNet, que ya lo incluye. También se incluye un sustituto de `libnuma`, que solo se carga si el sistema no la tiene.

## Desinstalar QuicNet en Windows

Abre el EXE de distribución una vez desde su ubicación definitiva. En **Configuración → Aplicaciones → Aplicaciones instaladas → QuicNet**, elige **Desinstalar**. Si mueves el EXE, ábrelo de nuevo para actualizar la ruta. Las sesiones temporales y las compilaciones de desarrollo no cambian esta entrada.

Por defecto se conservan el perfil y los archivos. Puedes borrar por separado el perfil actual (configuración, identidad, contactos e historial) y los archivos que QuicNet guarda en `Received files`, `Sent files` y `ChatOutbox` dentro de `%APPDATA%\QuicPunchV17\profile-v2`. Las descargas externas, las carpetas compartidas fuera del perfil y los perfiles anteriores se conservan. Si borras la identidad, necesitarás una copia de seguridad para recuperarla.

QuicNet solicita el cierre de la aplicación y retira el inicio automático y la asociación `qp://` de esa copia. Si se configuró el inicio elevado, Windows puede pedir autorización para quitar la tarea y la copia protegida. Windows PowerShell elimina el EXE tras salir.

## Sesión temporal de escritorio

Usa una compilación x64 que admita `--temporary`. Desde CMD, con el ejecutable en la carpeta actual, ejecuta:

```bat
QuicNet.exe --temporary
```

En Linux, con el binario en la carpeta actual:

```sh
chmod u+x ./QuicNet && ./QuicNet --temporary
```

Los lanzadores del repositorio permiten descargar y ejecutar en un solo comando. Pasa la URL HTTPS del ejecutable para ese sistema y el SHA-256 del mismo artefacto obtenido del manifiesto de publicación verificado. Linux puede descargar con `wget` o Python 3, aunque no tenga `curl`. Las publicaciones actuales solo existen como `.zst`: pasa esa URL con el SHA-256 del ejecutable original y ten `zstd` instalado, o descarga desde la página y ejecútalo con `--temporary`.

```bat
scripts\quicnet-temporary.cmd "URL_HTTPS_DE_LA_PUBLICACION" "SHA256_VERIFICADO"
```

```sh
sh scripts/quicnet-temporary.sh "URL_HTTPS_DE_LA_PUBLICACION" "SHA256_VERIFICADO"
```

Cada sesión empieza con una identidad nueva. Comparte con tu contacto la invitación generada en la sesión y copia las invitaciones que recibas en QuicNet. La aplicación guarda la identidad, los chats, los archivos recibidos y el perfil web en una carpeta temporal privada. Para terminar la sesión, cierra la ventana en Windows o pulsa Ctrl+C en la terminal de Linux. El lanzador espera a que el proceso termine y borra la carpeta. Si el lanzador hizo la descarga, también borra su copia del ejecutable.

La sesión funciona con permisos de usuario y requiere la ventana integrada (WebView2 en Windows y GTK 3 con WebKitGTK 4.1 en Linux). Mantiene desactivados el inicio automático, el registro de enlaces de invitación, las actualizaciones y la apertura automática de puertos del router. Usa este modo con permiso del propietario. El sistema y la red pueden conservar sus propios registros, y un apagado o cierre forzado del lanzador puede interrumpir la limpieza.

La captura X11 usa `x11grab`. La captura Wayland abre el selector ScreenCast del escritorio y lee el flujo PipeWire autorizado. El ejecutable incluye FFmpeg y el asistente de captura; el escritorio aporta el portal y PipeWire, sin GStreamer. El control remoto sigue disponible en X11. El selector de Wayland depende del entorno de escritorio.

Para preparar Linux instala las cabeceras de X11, Xext, XCB, XCB SHM, XCB XFixes y GLib/GIO, más GCC, pkg-config, meson, ninja y nasm. El builder verifica el codificador H.264 y las miniaturas JPEG antes de generar el manifiesto. Mantén `ffmpeg-linux-source.tar.gz` junto al ejecutable FFmpeg. El publicador preparado verifica y copia ambos archivos antes de publicar el manifiesto.

En **Ajustes → Actualizaciones** puedes ver la ruta del BIN activo. La instalación directa desde Descargas requiere permiso de escritura en esa carpeta. **Instalar para mi usuario** usa `$XDG_DATA_HOME/QuicNet/bin/QuicNet`, con `~/.local/share` como ubicación predeterminada, y añade un acceso al menú. La actualización confirma el arranque cuando la interfaz se conecta, en la ventana de QuicNet o en el navegador. Los fallos posteriores al reinicio se muestran en Ajustes y los detalles quedan en `updates/install.log`.

## Canales estable y beta

En Ajustes → Actualizaciones puedes elegir **Estable** o **Beta**. La elección se guarda en `updates/channel.txt`, independientemente de la instalación automática. Las instalaciones nuevas de una compilación beta usan Beta por defecto; las estables y las instalaciones anteriores continúan en Estable. Una elección guardada tiene prioridad al actualizar.

- Estable consulta `latest-v2.json`. Hasta la primera estable v2 puede devolver 404.
- Beta consulta `latest-v2-beta.json` y `latest-v2.json`, y elige el Build mayor de ambos. Una beta llega solo a los usuarios de Beta; una release estable llega a Estable y Beta si es más reciente que su instalación. Ante un mismo Build se prefiere la estable. Publicar beta nunca reemplaza `latest.json`.
- El canal forma parte del contenido firmado y se valida contra el feed de origen. Los manifiestos antiguos sin canal se consideran estables. Si un feed falla, Beta puede usar una publicación válida del otro; nunca instala un manifiesto con firma o canal incorrectos.
- La suscripción a Beta se guarda incluso sin tocar el selector y se conserva al instalar una release estable. Así esos dispositivos recibirán también las siguientes betas. `CurrentChannel` describe la compilación instalada, `Channel` la suscripción y `LatestChannel` la actualización ofrecida.
- Cambiar de canal descarta cualquier paquete pendiente del canal anterior y comprueba el nuevo. Durante una descarga o instalación no se permite cambiarlo.
- No hay degradaciones automáticas (solo una [versión elegida por el usuario](#fijar-una-versión)): al volver de Beta a Estable, se conserva la versión instalada hasta que haya una estable con Build superior. Los números Build siguen aumentando entre ambos canales y plataformas.
- Las descargas e instalaciones automáticas respetan la preferencia de cada dispositivo. Una nueva release puede sustituir una beta pendiente de instalar; si falla la comprobación, se conserva cualquier descarga ya verificada.

Para preparar una prueba, elige un Build superior al de **los dos** manifiestos publicados:

~~~powershell
./scripts/publish-updates.ps1 -Version 1.1.11 -Build 13 -Channel beta -LocalOnly
./scripts/publish-updates.ps1 -Version 1.1.11 -Build 13 -Channel beta -SkipBuild -CdnRoot 'Z:\CDN\QuicNet'
~~~

Los archivos beta quedan en `.artifacts/releases/1.1.11-13-beta/cdn`, con artefactos bajo `releases/1.1.11-13-beta/`. La APK muestra `1.1.11-beta`; la identidad de paquete y las claves se conservan. El publicador verifica también el canal del EXE y la APK al reutilizar archivos con `-SkipBuild`.

Para publicar después una estable, recompila con un Build superior y `-Channel stable` (también es el valor predeterminado):

~~~powershell
./scripts/publish-updates.ps1 -Version 1.1.11 -Build 14 -Channel stable -LocalOnly
./scripts/publish-updates.ps1 -Version 1.1.11 -Build 14 -Channel stable -SkipBuild -CdnRoot 'Z:\CDN\QuicNet'
~~~

En compilaciones manuales, `-p:ReleaseChannel=beta` marca el canal. `Release.props` conserva `stable` por defecto; publicar una prueba no cambia ese valor. No copies el manifiesto beta sobre el estable para promocionar una versión: recompila y publica una estable con Build nuevo. Los clientes antiguos necesitan actualizarse primero a una versión que incluya el selector para poder optar al canal beta.

## Historial de distribución

La versión 1.1.19 (Build 21), estable, incorpora el cierre del panel de estado al hacer clic fuera. Mantiene los clics dentro del panel, el cierre con Escape y el botón de cerrar, y devuelve el foco al botón que lo abrió. Corrige la comprobación de arranque para usar la biblioteca QUIC propia en lugar de exigir el soporte de System.Net.Quic. Distribuye el código actual para Windows x64 y Linux x64 Native AOT y Android ARM64, conservando las identidades de firma.

La versión 1.1.18 (Build 20), estable, distribuye las correcciones de fiabilidad de videollamadas y pantalla: detección FFmpeg con contenedor y metadatos reales, negociación de la descripción del códec, recuperación del decodificador, descarte de fotogramas dependientes tras congestión, cancelación del inicio y aislamiento de vistas previas desconectadas. Conserva la identidad Android para actualizar instalaciones existentes. Las pruebas Chromium y de escritorio no acreditan todavía la reproducción en un móvil físico.

La versión 1.1.17 (Build 19), estable, mejora la pantalla Red privada: cabecera y aviso de permisos compactos, interruptores accesibles, gráfico de tráfico separado de las cifras y distribución adaptable. Corrige los estados de contactos manuales, impide iniciar conexiones sin permisos locales, conserva los campos mientras se editan y respeta una MTU válida de 1500; las MTU inválidas se rechazan sin sustituirlas silenciosamente. Conserva las identidades de firma y las distribuciones Windows/Linux Native AOT y Android ARM64.

La versión 1.1.16 (Build 18), estable, distribuye una nueva compilación del código actual para Windows x64 y Linux x64 Native AOT y Android ARM64. Conserva las identidades de firma, el canal estable y los paquetes normales y Zstandard verificados mediante el manifiesto firmado.

La versión 1.1.15 (Build 17), estable, reúne la actualización de IP y puerto tras verificar anuncios firmados, el aislamiento de contactos WAN/Tor, el cierre de conversaciones conservando su historial, la corrección de la previsualización FFmpeg y el visor de pantalla completa con controles superpuestos y zoom. Renueva el selector de presencia y sus SVG. El laboratorio de localización añade un catálogo GeoNames local con pueblos y municipios, ajuste de varias referencias de latencia, localidades candidatas, procedencia y discrepancias explícitas; no presenta el municipio como confirmado. Conserva las identidades de firma y distribuye Windows x64 y Linux x64 Native AOT y Android ARM64.

La versión 1.1.12 (Build 14), estable, añade Tor y su descubrimiento apagados por defecto, categorías de Ajustes con Mi perfil inicial, ubicación local opcional de contactos y RTT en sus tarjetas. Publica Windows x64 y Linux x64 Native AOT y Android ARM64 con la misma identidad Android. Incorpora descarga Zstandard, página de descargas con verificación local y el publicador con detección de discos/montajes. La primera compilación Linux verifica MsQuic/OpenSSL PQC, BBR y datagramas reales, SQLite, API y recursos web desde un único ejecutable.

La versión 1.1.11 (Build 13) reúne la interfaz adaptable, ajustes instantáneos de inicio/segundo plano y notificaciones, timbre recurrente, mejoras de chats y selector de captura, correcciones de audio y WebCodecs, gráficas de red y actualizaciones separadas en Estable/Beta. Estado y control del actualizador comparten WebSocket; los errores web llegan a la consola nativa con contexto y trazas. FFmpeg pasa a ser una dependencia opcional instalada por separado. Windows conserva la distribución Native AOT y Android conserva el paquete y certificado existentes.

La primera publicación conjunta es 1.1.1 (Build 3), con Windows x64 Native AOT y Android ARM64. La APK inicial Build 2 puede descubrirla con el mismo feed y la misma clave de firma. La versión 1.1.2 (Build 4) incorpora FFmpeg al EXE AOT, corrige la salida de audio Windows y añade el selector visual a los ajustes de captura. La preparación 1.1.3 (Build 5) añade seudónimos y saneamiento de certificados Tor, separación de identidad en chat/Watch y bloqueo de alternativas WAN para Tor. La publicación 1.1.4 (Build 6) reúne esas mejoras y corrige la cancelación de sondas del speedtest, conserva el historial de pruebas interrumpidas y utiliza la media de subida y bajada en el indicador simultáneo. La publicación 1.1.5 (Build 7) corrige los anuncios propios de Android mediante metadatos JSON generados: la APK desactiva la reflexión y antes podía escuchar a otros sin publicar su propia identidad. Los errores de creación del anuncio quedan en el registro. La publicación 1.1.6 (Build 8) prepara BBR antes del handshake en Windows y Android, corrige ECN aplicado demasiado tarde y restaura el puente de datagramas del EXE Native AOT. La prueba de publicación exige un handshake real con BBR y datagramas bidireccionales dentro del EXE AOT. La publicacion 1.1.7 (Build 9) elimina la espera artificial de Flush en Android, conserva la prioridad nativa de los streams de control y corrige ACK_FREQUENCY para respetar el minimo anunciado por el receptor y evitar PROTOCOL_VIOLATION entre Windows y Android. La publicacion 1.1.8 (Build 10) distribuye nuevamente el codigo actual con las correcciones QUIC verificadas. La publicación 1.1.9 (Build 11) incorpora nombre editable, fotos de perfil AVIF cuadradas con recorte y codificación de máximo esfuerzo, controles WAN/Tor en Inicio, filtros de contactos con contadores y ajustes de audio/vídeo solo durante las llamadas. La publicación 1.1.10 (Build 12) añade avatares animados con esfuerzo AVIF 2 y límite de 320 KiB, separa el puerto LAN de los candidatos WAN, conserva hasta ocho puertos explícitos y corrige la búsqueda de puertos y las reconexiones Android. Cambia la cabecera UDP a PNci: ambos extremos deben actualizarse. Las siguientes versiones deben usar Build 13 o superior. Windows conserva los datos y una copia del EXE anterior; Android mantiene el certificado de la APK instalada.
## Instrucciones para agentes

1. Lee este documento y conserva los cambios existentes del usuario. No cambies la identidad del paquete Android (org.quicpunch.androidprobe), su clave de firma ni la clave pública del actualizador.
2. Comprueba Release.props y ambos manifiestos publicados. Si se solicita una prueba, usa `-Channel beta`; reserva `-Channel stable` para una publicación definitiva. Elige una versión X.Y.Z y un Build entero MAYOR que todos los anteriores de ambos canales. Windows y Android comparten Build; Android lo usa como versionCode.
3. El publicador usa el SDK estable 11.0.100. Para compilar desde Windows con WSL, instala el SDK seleccionado en ambos entornos. Puedes seleccionar otro SDK con `-DotNetSdkVersion` si incluye los workloads necesarios. Ejecuta las pruebas de las funciones modificadas y la suite `--test-updates`. Instala las herramientas C++ de Native AOT, .NET 11, Android SDK/JDK y los nativos QUIC del proyecto si faltan. No omitas un error de compilación ni lo ocultes convirtiendo el PC a JIT.
4. Desde PowerShell 7, en la raíz del repositorio:

~~~powershell
./scripts/publish-updates.ps1 -Version 1.1.11 -Build 13 -LocalOnly
~~~

El script compila el PC en Native AOT, incorpora las DLL nativas, sin incluir FFmpeg, prueba el EXE sin archivos auxiliares y compila/firma una APK ARM64. Después genera latest.json firmado con hashes y tamaños de los dos archivos. Guarda todo en .artifacts/releases/1.1.11-13/cdn. Revisa los resultados antes de publicar.

5. Para publicar esa misma compilación:

~~~powershell
./scripts/publish-updates.ps1 -Version 1.1.11 -Build 13 -SkipBuild -CdnRoot 'Z:\CDN\QuicNet'
~~~

SkipBuild reutiliza los artefactos, verifica su identidad, genera el manifiesto y sube ambos archivos antes de cambiar latest.json mediante renombrado. No actualices latest.json a mano ni publiques un EXE de bin/Debug. Una versión publicada es inmutable: para corregirla incrementa Build. Si Z: no responde, conserva la distribución local y vuelve a ejecutar esta orden cuando esté disponible.

6. Comprueba desde fuera de la red local que latest.json y ambos archivos se descargan por HTTPS y coinciden con los hashes firmados. Prueba una actualización real en un PC y móvil de prueba. El script verifica las copias del disco del servidor; eso no confirma su exposición HTTP.

## Claves de publicación de logs

Añade `CORE_LOGS_POST_KEY=<clave>` al `.env` de la raíz de QuicNet. Usa la clave de solo publicación de `quic-net` que figura en `LOGS_DISCORD_POST_KEYS` del `.env` de CoreServer. La compilación integra esa clave para errores y `feedback` en Windows, Linux y Android. La clave se puede extraer del binario distribuido y solo permite enviar a los canales aprovisionados de esa categoría.

## Claves y continuidad de Android

La versión 1.1.14 (Build 16) integra el motor de geolocalización y el laboratorio de Ajustes → Localización: análisis automático por IP con caché persistente y un mínimo de cinco minutos entre ejecuciones, pruebas manuales coordinadas, registros y mapa cargados únicamente al abrir el panel, y capa opcional de municipios y calles. Conserva las firmas originales y utiliza sus copias permanentes fuera de las carpetas de compilación. Incluye Windows x64 y Linux x64 Native AOT, y Android ARM64.

El cliente verifica una firma RSA-3072/SHA-256 del contenido exacto del manifiesto. La clave pública está en QuicNet.Shared/Updates/release-public.pem y se incorpora a ambos clientes. La clave privada se guarda fuera del repositorio y del CDN: `%LOCALAPPDATA%/QuicNet/signing/release-private.pem` en Windows; en Linux, `QuicNet/signing/release-private.pem` dentro de la carpeta de datos del usuario (`$XDG_DATA_HOME`, normalmente `~/.local/share`). `Get-DefaultReleaseSigningKeyPath` en `scripts/ReleaseSecrets.psm1` devuelve la ruta exacta. Puedes pasar `-SigningKey` con otra ruta permanente de esa misma clave. El publicador rechaza claves y keystores dentro del repositorio, del CDN o de carpetas `artifacts`/`.artifacts`, así como rutas que atraviesen enlaces.

Haz una copia de seguridad privada: sin esa clave los clientes instalados no aceptarán nuevas publicaciones. No regeneres la clave para resolver una clave perdida. Una rotación requiere un mecanismo de transición firmado por la clave anterior. Si recuperas una copia de la antigua clave, que se guardaba en `.artifacts/update-signing/private.pem`, trasládala a la ubicación permanente y comprueba que corresponde a `release-public.pem` antes de publicar. No sobrescribas una clave permanente existente sin verificarla.

`.artifacts/` está reservada exclusivamente para archivos temporales y regenerables, incluidos los paquetes preparados para publicar. No contiene identidades, credenciales ni datos únicos. `./scripts/clean-project.ps1 -WhatIf` muestra la limpieza prevista; sin `-WhatIf` también elimina `.artifacts/`. Guarda fuera de esa carpeta cualquier resultado que quieras conservar. La limpieza se detiene para esa carpeta si detecta la antigua clave de firma, para permitir su traslado antes de borrarla.

Los scripts de publicación usan `bin/updates/` como salida intermedia de compilación. No crean carpetas `.codex-*` en cada proyecto. La limpieza elimina las carpetas antiguas de ese tipo cuando solo contienen `bin/` y/o `obj/`, además de `.codex-build/`, las carpetas `bin/obj` y las cachés de Visual Studio. Conserva `.codex/` y cualquier carpeta `.codex-*` cuyo contenido no reconozca como compilación.

Las APK actuales conservan la identidad del keystore de desarrollo original. Su copia permanente se guarda en `%LOCALAPPDATA%/QuicNet/signing/android-release.keystore`, junto a la clave del manifiesto, fuera del repositorio, del CDN y de las cachés. `Get-DefaultAndroidSigningKeyStorePath` devuelve esa ruta en la carpeta de datos del usuario. El publicador la utiliza por defecto cuando existe; para instalaciones todavía no migradas busca el keystore original en `%LOCALAPPDATA%/Xamarin/Mono for Android/debug.keystore` o `~/.android/debug.keystore`. Copiar el archivo no cambia la identidad: se comprueba el SHA-256 del certificado contra `QuicNet.AndroidApp/signing-certificate.sha256`. No generes otro keystore ni cambies el certificado de una instalación existente: Android rechazará la actualización.

La carpeta de firma y los archivos privados tienen permisos restringidos al propietario, SYSTEM y Administradores en Windows. Las copias privadas verificadas están en `%USERPROFILE%/.quicnet-release-backup/`, igualmente restringidas y fuera de las carpetas de limpieza. Incluyen la misma clave RSA y el mismo keystore; no son identidades nuevas. Conserva estas copias como datos privados y no las añadas al control de versiones ni al CDN.

Para un keystore personalizado usa -AndroidKeyStore y -AndroidKeyAlias. Las contraseñas se suministran por QUICNET_ANDROID_STORE_PASS y QUICNET_ANDROID_KEY_PASS, nunca se suben al CDN. Si no se indican, se usan las credenciales estándar del keystore de desarrollo. Guarda también una copia privada de ese keystore.

## Fijar una versión

En Ajustes → Actualizaciones → Fijar versión se puede fijar la instalada o elegir otra publicada. La lógica es común a Windows, Linux y Android (`AutoUpdateService.Versions.cs`).

- Con una versión fijada no se descarga ni se instala nada por sí solo: ni al arrancar, ni por inactividad, ni un paquete que ya estuviera preparado. Elegir detiene una cuenta atrás o una descarga en curso. La comprobación sigue informando de la última publicada, sin avisos fuera de Ajustes. La fijación se guarda en `updates/pin.json`; si está dañado, se conserva la versión instalada. «Quitar fijación» vuelve al comportamiento normal.
- Instalar la versión elegida es siempre un paso explícito. Bajar de versión exige además confirmar el aviso de datos (`updates.pin` con `confirmDowngrade`). Un manifiesto o un índice manipulado no pueden forzarlo: solo un comando local fija una compilación, y cada manifiesto se verifica con las dos firmas, el canal, los hashes y la identidad del paquete, como cualquier actualización.
- La lista sale de `versions-v2.json`, de los canales publicados, del puente anterior y de los manifiestos que este equipo ya había visto (`updates/history/`). El índice es `{"schema":1,"releases":[sobres firmados]}`: no lleva firma propia porque cada sobre la lleva, así que el CDN puede ocultar versiones, pero no inventarlas ni cambiarlas. Solo se ofrecen compilaciones desde la 50 (1.2.19), la primera con el perfil y la doble firma actuales.
- `ReleaseDataFormat` de `Release.props` viaja como `dataFormat` en cada manifiesto. Súbelo cuando una versión guarde datos que las anteriores no entiendan: la aplicación avisa antes de volver a una de formato menor. Si un cambio impide además abrirlos, sube `ReleaseIdentity.DataFloor` y esas versiones dejan de poder elegirse. Antes de bajar se copian `ui-settings.json`, `peers.v2.db` y `permissions.json` a `updates/backup-<compilación>/`; no se copian claves ni el historial del chat.
- Las versiones sin `dataFormat` (hasta la 1.2.30) no conocen la fijación. Al instalar una, la actualización automática se desactiva para que no la sustituya; «Quitar fijación» la recupera. Si el usuario la vuelve a activar dentro de la versión antigua, la fijación se descarta.
- Android no instala un `versionCode` inferior sin desinstalar, y desinstalar borra los datos: allí solo se puede fijar la instalada o una posterior.

El publicador mantiene `versions-v2.json` al subir cada versión (`scripts/ReleaseHistory.psm1`): conserva hasta 40 cuyos paquetes de aplicación sigan en el CDN. Para añadir publicaciones anteriores cuyo manifiesto firmado conserves (no necesita claves privadas):

~~~powershell
./scripts/add-version-history.ps1 -Manifests (Get-ChildItem .artifacts/releases/*/cdn/latest-v2-beta.json)
~~~

Sin índice, hoy solo se pueden recuperar las compilaciones con manifiesto firmado publicado: la que anuncia cada canal y el puente (1.2.19, compilación 50). Los paquetes de las intermedias siguen en el CDN, pero sin su manifiesto no se pueden ofrecer.

## Formato y seguridad

Cada manifiesto contiene payload y signature en Base64. payload es JSON UTF-8 con schema:1, channel (`stable` o `beta`), version, build, publishedAt y artifacts.win-x64 / artifacts.android-arm64. Cada artefacto tiene url relativa, sha256 y size. La firma cubre los bytes exactos de payload, sin reserializarlos. Los manifiestos existentes sin channel siguen siendo válidos para Estable.

Los clientes comprueban al abrir (tras 5 segundos) y cada 15 minutos. Ante un error reintentan cada minuto. Las comprobaciones manuales no requieren reiniciar. Los clientes rechazan firmas incorrectas, archivos alterados o demasiado grandes, redirecciones HTTP, rutas fuera de /QuicNet/ y Build antiguos que el usuario no haya [elegido](#fijar-una-versión). El SHA-256 de una descarga debe coincidir antes de exponerla al instalador. HTTPS conserva su validación normal de certificados; no se desactiva.

El CDN actual devuelve un año de caché inmutable. El cliente añade ?check= seguido de la ventana UTC de un minuto al pedir latest.json para no quedarse en un manifiesto antiguo. Si administras las reglas del servidor, también puedes excluir latest.json de la caché. No se envía Cache-Control: no-cache en la solicitud porque las pruebas contra este CDN activaban un desafío Cloudflare con ese encabezado. Los artefactos de releases/ son inmutables y sí pueden almacenarse en caché.

La configuración automática se puede desactivar en Ajustes → Actualizaciones. Se guarda en la carpeta de datos del nodo, updates/automatic.txt. La instalación conserva los datos, contactos y ajustes.

Al encontrar una actualización, el cliente comprueba la inactividad cada 30 segundos. La descarga empieza al acumular 5 minutos de inactividad sin llamadas. Antes de instalar se vuelve a comprobar el estado y, si el dispositivo vuelve a usarse, el archivo verificado queda listo para la siguiente pausa. Windows mide la actividad de la sesión, Linux usa X11 o los servicios compatibles del escritorio, y Android cuenta el tiempo con el dispositivo en reposo. La instalación manual está disponible desde Ajustes.

La excepción es el arranque: si una comprobación de los primeros 3 minutos encuentra una versión nueva, con la instalación automática activada y sin llamadas, se descarga sin esperar a la inactividad y se instala tras una cuenta atrás de 10 segundos (`RestartInSeconds` en el estado). «Ahora no» envía `updates.postpone` y vuelve a aplicarse la regla de inactividad. No se ofrece cuando la plataforma exige confirmar la instalación, cuando esa descarga ya falló ni en el primer arranque tras actualizar. Si la ventana estaba minimizada, el reinicio automático la deja minimizada (`--background`).

La interfaz recibe el estado y progreso del actualizador por el mismo WebSocket que el estado general, sin polling HTTP. Comprobar, instalar, listar y fijar versiones, cambiar de canal y activar o desactivar la instalación automática son comandos de esa conexión. Al reconectar recibe una instantánea completa; los cambios de progreso se agrupan y llevan revisión para descartar respuestas antiguas. La consulta del manifiesto y la descarga del CDN siguen usando HTTPS con los intervalos indicados arriba.

Windows x64: la distribución es un solo QuicNet.exe AOT. Extrae bibliotecas a %LOCALAPPDATA%/QuicNet/native/<hash>; no requiere que el usuario distribuya DLLs. Un proceso auxiliar espera a que termine el original, vuelve a verificar la descarga, sustituye el EXE, lo reinicia y espera una confirmación de arranque. Conserva QuicNet.exe.previous y restaura la versión anterior si el arranque falla. Si una instalación falla, marca esa descarga con .failed para evitar un bucle de reinstalaciones automáticas; una publicación nueva puede instalarse y el botón Instalar permite reintentar expresamente. El registro queda en updates/install.log. La carpeta del EXE debe permitir escritura al usuario; si no, la actualización falla conservando el original. Las versiones de desarrollo JIT permiten consultar/descargar pero indican que se necesita la distribución AOT para la sustitución automática. WebView2 Runtime sigue siendo necesario para la ventana de Windows.

Android ARM64: desde Android 12, QuicNet solicita la actualización de su propio paquete en segundo plano si tiene permiso para instalar desde esta fuente. Android comprueba el certificado de la APK y decide si permite la instalación sin intervención. Si hace falta un permiso o una confirmación, el archivo queda preparado y el botón Instalar inicia el flujo del sistema.

## Recuperación

Si una publicación tiene un problema funcional, distribuye la corrección con un Build mayor. Para volver al código de una versión anterior, recompílalo con un Build nuevo; los clientes no se degradan por modificar latest.json; cada usuario puede [volver a una versión publicada](#fijar-una-versión) por su cuenta. En PC también puedes cerrar QuicNet y restaurar manualmente QuicNet.exe.previous.

Las aplicaciones ya instaladas sin este actualizador necesitan instalar manualmente una primera versión con el sistema nuevo. A partir de esa versión podrán descubrir las siguientes.

## JSON y Native AOT

Los DTOs con nombre conservan las propiedades de los mensajes anteriores. Los atributos JsonSerializable en los contextos generan los metadatos durante la compilación; las llamadas al serializador usan esos contextos o las opciones cuyo TypeInfoResolver los referencia. Para añadir mensajes, declara su DTO y regístralo en el contexto de su componente. No añadas objetos anónimos que dependan de fabricar convertidores durante la ejecución.

La prueba --test-aot-json compara los bytes con System.Text.Json y prueba la lectura de vuelta. También verifica que el almacén de contactos/ACLs mantenga el formato y lea archivos antiguos. El EXE publicado ejecuta estas comprobaciones con --release-smoke-test, comprueba sus bibliotecas nativas, HTTP, WebSocket y cambios de ajustes sobre datos temporales. El publicador exige que pase, también con -SkipBuild.

El número de publicación y la versión del protocolo son conceptos distintos. Compilar en AOT conserva el formato de comunicación. Si se cambia ese formato de forma incompatible, actualiza explícitamente la versión de cabecera del protocolo y las pruebas de rechazo de versiones distintas.

### FFmpeg en cada plataforma

El ejecutable de Linux incluye un FFmpeg estático y la prueba AOT exige que funcione. Windows y Android no incluyen el programa FFmpeg: la prueba rechaza `ffmpeg.exe` como recurso y permite ejecutar la aplicación sin él. Todas las plataformas incluyen las bibliotecas nativas del visor.

En Audio y vídeo se comprueba que una instalación externa responde a `-version`. Si falta, se muestran comandos para copiar, enlaces de instalación y «Ya lo he instalado · comprobar». Los comandos nunca se ejecutan desde el servidor. Windows recomienda `winget install --id yt-dlp.FFmpeg --exact --source winget` y ofrece Gyan.FFmpeg como alternativa. Se detectan las instalaciones WinGet de usuario/sistema y el PATH actualizado, incluso si Explorer conserva el anterior. También se admite `QUICNET_FFMPEG_PATH` y una instalación junto al EXE.

En Linux, la guía de instalación solo aparece en compilaciones de desarrollo sin el FFmpeg incluido. Utiliza `/etc/os-release` o `/usr/lib/os-release` para identificar la distribución. Debian y Ubuntu usan apt, Arch y derivados usan pacman, y Fedora usa ffmpeg-free mediante dnf con información sobre códecs adicionales. Fedora Atomic y las distribuciones desconocidas muestran una guía general. En X11, FFmpeg habilita la captura del escritorio o de un monitor. Android utiliza su motor integrado.

Verificación: `dotnet run --project QuicPunchTests -- --test-ffmpeg-installation`, `--test-aot-json`, `--test-updates`, y las pruebas web de instalación, captura y ajustes. Validar además el EXE AOT desde una carpeta sin FFmpeg; si falta, la guía debe ser accesible y el resto de la aplicación debe arrancar.
