# Scripts

Ejecútalos desde la raíz del repositorio. `node scripts/check-development-guide.mjs` comprueba que cada script aparezca aquí.

## Desarrollo diario

| Script | Uso |
| --- | --- |
| `test.ps1` | Compila una vez y ejecuta las suites C# indicadas. [Guía de pruebas](../doc/testing/test-suite.md) |
| `restore-native-stamp.ps1` | Evita recompilar MsQuic/OpenSSL (20 min o más) si los binarios coinciden con su registro. Lo llama `QuicPunch.csproj` |
| `test-web.mjs` | Suites JavaScript y de Chromium |
| `commit-topics.mjs` | Repartir muchos cambios en commits por tema sin leer el diff entero: `digest` los resume, `apply plan --verify` compila cada commit antes de mover la rama y `baseline <ref> -- <orden>` dice si un fallo ya estaba. La cabecera explica el formato del plan |
| `preview-webui.mjs` | Interfaz con datos de ejemplo, sin red ni micrófono. `--call[=personas]`, `--sharing` y `--receiving` abren una llamada; `--chat`, una conversación con contenido de todo tipo; `--firewall` simula un firewall que bloquea la aplicación; `--network-problems`, una red que no deja conectar; `--admins`, administradores con y sin verificación en dos pasos; `--requests`, solicitudes de contactos que se pueden recordar; `--speech=<carpeta>` sirve el modelo de voz real en lugar de simular su descarga |
| `preview-call.mjs` | Datos de la llamada de ejemplo. Lo usa `preview-webui.mjs` |
| `preview-permissions.mjs` | Permisos de ejemplo, con el catálogo leído del código. Los usa `preview-webui.mjs` |
| `preview-chat.mjs` | Conversación de ejemplo. La usa `preview-webui.mjs --chat` |
| `preview-speech.mjs` | Descarga simulada de Voz a texto. La usa `preview-webui.mjs` |
| `check-development-guide.mjs` | Enlaces, mapa de desarrollo, AGENTS.md, raíz e índice de scripts |
| `clean-project.ps1` | Borra compilaciones y temporales. Admite `-WhatIf` |
| `use-local-artifacts.ps1` | Hace que `.artifacts` sea un enlace a `%TEMP%`, para no sincronizarlo. Lo llaman las pruebas y las compilaciones |

## Publicación

| Script | Uso |
| --- | --- |
| `release-beta.ps1`, `release.ps1` | Beta rápida y versión completa. Es lo único que se suele ejecutar a mano. Comprueban lo publicado al terminar y confirman la versión en git (`-NoCommit` para no hacerlo); `-Resume` acaba un intento con los paquetes ya preparados. [Guía](../doc/deployment/auto-updates.md) |
| `publish-updates.ps1`, `publish-updates.sh`, `publish-prepared-updates.ps1` | Preparar, firmar y copiar al CDN |
| `pack-warp.ps1` | Crear en `bin/packages` los paquetes NuGet de WARP, sin publicarlos. [Guía](../doc/core/cloudflare-warp.md) |
| `publish-relay-image.ps1` | Construir la imagen del relé público y subirla a ghcr.io. Necesita Docker y `gh` con permiso `write:packages`. [Guía](../QuicNet.Relay/README.md) |
| `ReleaseToolchain.psm1` | Comprueba SDK, CDN, WSL, Android y espacio antes de compilar |
| `ReleaseProgress.psm1` | Fases, tiempos, subida al CDN en paralelo y verificada, y `.artifacts/release-status.json` |
| `prepare-android-release.ps1`, `verify-android-apk.ps1` | Dependencias y comprobación del APK |
| `ReleaseFinish.psm1` | Reanudar una publicación, confirmar la versión y resumir lo publicado |
| `ReleaseWorktree.psm1` | Publicar desde una copia de trabajo o desde una ruta larga sin preparar nada a mano |
| `test-release-finish.ps1`, `test-release-worktree.ps1`, `test-prepared-publisher.ps1` | Pruebas de la publicación con carpetas temporales, sin tocar el CDN |
| `verify-published-release.ps1`, `check-candidate.mjs` | Comprobar lo publicado (`-Quick` sin descargar los paquetes) y las evidencias de una candidata |
| `add-version-history.ps1` | Añadir a la lista de versiones elegibles manifiestos firmados de publicaciones anteriores |
| `CdnDiscovery.psm1`, `ReleaseSecrets.psm1`, `ReleasePostQuantum.psm1`, `SecureDownload.psm1`, `ReleaseHistory.psm1` | Módulos que usan los anteriores |
| `ReleaseArchitecture.psm1` | Dar el nombre y la carpeta de cada plataforma y comprobar por la cabecera ELF que cada binario de Linux es x64 o ARM64, según su paquete |
| `download-page/`, `download-crypto/` | Página de descargas y su verificador de firmas |

## Compilación nativa y de Linux

| Script | Uso |
| --- | --- |
| `build-desktop-release.ps1` | Ejecutable Native AOT de Windows o Linux |
| `qemu-dontfrag.c` | Ayuda para probar en x64 el ejecutable ARM64 con qemu. La usa `build-desktop-release.ps1`; no se distribuye |
| `build-linux-wsl.ps1`, `build-linux-wsl.sh` | Lo mismo para Linux, desde Windows con WSL |
| `build-linux-container.sh`, `linux-release.Dockerfile` | Bibliotecas nativas y ejecutable de Linux x64 y ARM64 desde Linux, en un contenedor Ubuntu 24.04 con Podman |
| `build-native-wsl.sh` | MsQuic y su puente para Linux y Android, desde WSL, instalados en el repositorio |
| `build-native-media.sh` | Visor de vídeo y asistente de captura de Wayland |
| `build-linux-ffmpeg.sh` | FFmpeg estático incluido en Linux |
| `package-native-media-source.sh` | Fuentes que exige la licencia de FFmpeg |

## Instalación y diagnóstico

| Script | Uso |
| --- | --- |
| `quicnet-temporary.cmd`, `quicnet-temporary.sh` | Descargar, verificar y abrir una sesión temporal |
| `install-vpn-broker.ps1`, `install-vpn-broker.sh` | Servicio con permisos para la red privada |
| `install-quic-xdp.ps1` | Controlador XDP opcional de MsQuic en Windows |
| `collect-quic-performance.ps1` | Mediciones de una aplicación abierta |

## Datos incluidos en la aplicación

| Script | Uso |
| --- | --- |
| `generate-native-video-probes.py` | Muestras para comprobar los decodificadores |

## Pruebas con requisitos especiales

| Script | Requisito |
| --- | --- |
| `test-lan-link.sh`, `test-nat64-lab.sh`, `test-quic-migration.sh` | Linux o WSL con root, en espacios de red aislados |
| `test-multipath.sh` | Linux o WSL sin root. Corta la Wi‑Fi de un «móvil» con dos redes y comprueba que la conexión sigue por la otra. Con `QP_LAB_TRANSFER=both` o `one` mide una subida con dos redes o con una. La carpeta de pruebas necesita las bibliotecas nativas de Linux |
| `test-nat-lab.sh` | Linux o WSL sin root. Conecta dos nodos a través de NAT reales, con un filtro opcional que bloquea QUIC. `cut` y `knock` imitan un operador que corta la subida y un router que pierde el puerto |
| `test-nat-live.sh` | Linux con `pasta`, sin root. Conecta dos nodos de este equipo por dos conexiones a Internet reales, por ejemplo datos móviles y casa. Gasta datos |
| `test-restricted-net.sh` | Linux o WSL sin root. Simula redes que bloquean (portal cautivo, inspección TLS, proxies, DNS cifrado…) y comprueba que QuicNet dice la causa. La carpeta de pruebas necesita las bibliotecas nativas de Linux |
| `test-relay-net.sh` | Linux o WSL sin root, con el módulo `tcp_bbr` cargado. Mide el QUIC de QuicNet a través del relé con pérdidas. Con `QUICNET_RELAY` usa un relé publicado. La carpeta de pruebas necesita las bibliotecas nativas de Linux |
| `test-engine-desktop.sh` | Linux sin root, con sway y WebKitGTK. Guardián, núcleo y ventana reales en un escritorio invisible: cierres forzados, reinicio y actualización. Un cuarto de minuto |
| `test-engine-server.sh` | Linux sin root. Dos servidores QuicNet reales en redes aisladas: conexión, permisos, administración, corte de red, cierre forzado y parada limpia. Medio minuto |
| `test-relay-hosting.sh` | Docker, en Linux o Git Bash. Prueba en contenedores desechables el certificado, el puerto, la instalación, la actualización y Compose del relé |
| `test-tor-only-net.sh` | Linux o WSL sin root. Cuenta los paquetes que QuicNet envía fuera del equipo en modo solo Tor |
| `test-vpn-linux.sh`, `test-vpn-distros.sh`, `test-vpn-distro.sh`, `vpn-distro.Dockerfile` | Linux con TUN; las de distribuciones, Docker |
| `test-cdn-discovery.ps1`, `test-prepared-publisher.ps1`, `test-release-finish.ps1`, `test-clean-project.ps1`, `check-candidate.test.mjs`, `commit-topics.test.mjs` | Prueban los propios scripts con carpetas temporales |
