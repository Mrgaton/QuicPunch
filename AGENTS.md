# Archivos temporales y claves

- `.artifacts/` es desechable: el script `scripts/clean-project.ps1` elimina su contenido completo. Solo guardar archivos temporales, cachés y resultados que puedan regenerarse. En Windows es un enlace a `%TEMP%\QuicPunch` (`scripts/use-local-artifacts.ps1`) para no sincronizarlo: no lo sustituyas por una carpeta.
- Nunca guardar claves privadas, keystores, credenciales, datos únicos ni la única copia de un archivo importante en `.artifacts/`, ni en otras carpetas de compilación o caché.
- Guardar la clave privada de publicación fuera del repositorio y del CDN. La ubicación predeterminada se obtiene con `Get-DefaultReleaseSigningKeyPath` en `scripts/ReleaseSecrets.psm1`: `%LOCALAPPDATA%/QuicNet/signing/release-private.pem` en Windows y la carpeta de datos local del usuario en Linux.
- Una clave de publicación perdida no se reemplaza generando otra: recuperar la identidad original y mantener una copia de seguridad privada. No mostrar el contenido de claves en registros ni respuestas.
- Usar las carpetas estándar `bin/` y `obj/` para compilar y probar. Las compilaciones de publicación separadas usan `bin/updates/`. No crear carpetas `.codex-*` por proyecto para cada prueba o tarea; las antiguas solo contienen resultados de compilación y el script de limpieza las retira cuando reconoce ese contenido. Conservar `.codex/` si contiene configuración o instrucciones.

## Desarrollo y pruebas

- Para localizar el código y las suites relacionadas, consulta el [mapa de flujos y pruebas](doc/architecture/development-map.md) cuando haga falta y busca primero en los proyectos activos con `rg`. Con `git grep` añade `--untracked`: suele haber código nuevo sin confirmar. Lee solo la documentación y los archivos pertinentes al cambio.
- Divide las clases grandes en parciales por tema, `Clase.Tema.cs`, con un comentario inicial que diga qué contiene. Añade los scripts nuevos a `scripts/README.md` y retira los de un solo uso al terminar.
- Elige las comprobaciones según el alcance y el riesgo. Empieza por las suites que cubren el comportamiento afectado; amplía a consumidores, plataformas o integración cuando cambien contratos, código compartido o exista una incertidumbre concreta. Una edición exclusivamente documental puede requerir solo revisar el diff y los enlaces.
- Desde la raíz: C# `./scripts/test.ps1 -Tests <suite>`; JavaScript `node scripts/test-web.mjs --web --filter=<nombre>`; navegador `node scripts/test-web.mjs --browser --filter=<nombre>`. Usa `--list` con `--web` o `--browser` para encontrar nombres. `npm run test:web` ejecuta todas las suites web y `./scripts/test.ps1 -Tests all` las de C# que no necesitan laboratorio, permisos elevados ni Tor. Los ejecutores ya reparten el trabajo en paralelo y repiten a solas lo que falla.
- Agrupa las suites C# necesarias en una sola llamada para compilar una vez. Usa `-NoBuild` o `--no-build` solo si los binarios existentes corresponden al código y configuración actuales. No repitas comprobaciones que ya pasaron salvo que haya cambios posteriores, un fallo o dudas nuevas; revisa primero el log indicado por el runner.
- Comunica qué comprobaciones se ejecutaron y cualquier fallo, omisión o limitación relevante. Respeta las pruebas solicitadas expresamente; si se pide no ejecutarlas, indícalo en el resultado.

## Limpieza

- Solo hay dos ramas: `master`, donde se trabaja, y `legacy`, el código anterior que se conserva tal cual. No crees ramas de archivo: lo que se retira se borra y queda en la historia de git. Los commits van firmados y con la identidad del usuario. Para repartir muchos cambios en commits por tema usa `node scripts/commit-topics.mjs` (`digest`, `apply <plan> --verify`, `baseline`): no leas el diff entero ni escribas otra herramienta. La aplicación no geolocaliza direcciones IP: no recuperes el catálogo local ni los sondeos por pings.
- Al retirar o mover un archivo, actualiza la documentación que lo cita y ejecuta `node scripts/check-development-guide.mjs`.
- `precached/` guarda mediciones privadas de la red local. No las publiques ni las borres sin permiso del usuario.

## Cambios de comportamiento

- Conserva los cambios existentes del usuario. Sigue los patrones cercanos y limita las modificaciones a la tarea; si cambian contratos de API, JSON o protocolo, revisa sus consumidores y compatibilidad.
- En cambios de red, identidad, permisos, actualización o datos persistentes, conserva las garantías existentes y comprueba el comportamiento afectado, incluidos los errores pertinentes. No sustituyas ni regeneres identidades de firma para resolver fallos de publicación.
- Las compilaciones de desarrollo no deben crear ni modificar accesos del escritorio o menú Inicio, inicio automático ni asociaciones de protocolo de la instalación normal; mantén esa protección al cambiar el arranque o los scripts.

## Publicación beta rápida

- Si se solicita publicar una beta rápida para Android, Linux y Windows sin pruebas, ejecuta desde la raíz `pwsh -NoProfile -File ./scripts/release-beta.ps1`, en segundo plano y sin opciones: detecta el SDK de Windows y el de WSL, el CDN y las identidades, comprueba los requisitos en segundos, calcula la siguiente versión, compila y publica los tres paquetes. No hace falta inspeccionar el flujo antes, salvo que falle o se pidan cambios. `-CheckOnly` hace solo las comprobaciones.
- Si piden la beta solo para Android y Windows, añade `-SkipLinux`. Los clientes Linux del canal no la verán y su actualizador mostrará un error hasta la siguiente versión con las tres plataformas: dilo en el resultado.
- El avance está en `.artifacts/release-status.json` (estado, fase, segundos, archivo que se está subiendo y error). Consúltalo cuando pregunten por el progreso, en lugar de la salida completa. Compilar tarda varios minutos y la subida depende de la red; no lances otra publicación mientras el estado sea `running`. Al terminar ya ha comprobado el CDN público (firmas, tamaños publicados y página) y `summary`, en ese JSON, da los tamaños, los archivos escritos sin confirmar y cuántos quedan: informa con eso, sin descargar ni comparar nada a mano. Si falla con los paquetes ya preparados, `release-beta.ps1 -Resume` mira si el canal ya los anuncia, sube solo lo que falte y comprueba, sin recompilar.
- El CDN solo guarda los binarios comprimidos en `.zst`, nunca también sin comprimir. No lo cambies: quien necesite el original lo descomprime y lo comprueba contra el manifiesto firmado.
- La publicación crea paquetes, no sustituye la aplicación que ya está abierta ni cambia su inicio automático. Para diagnosticar un aviso AOT, comprueba el ejecutable del proceso y el inicio de sesión: las compilaciones `bin/Debug` usan JIT y no se actualizan como la distribución Native AOT. No atribuyas el aviso al CDN sin comprobar la identidad del proceso y del paquete firmado. La beta debe incluir Android, Windows y Linux y preservar las verificaciones de identidad AOT, firma y hashes incluso con `-SkipTests`.
