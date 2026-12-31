# Traspaso: el flujo «MsQuic PQC and reliability» falla en GitHub

Repositorio: https://github.com/Mrgaton/QuicPunch · rama `master` · commit de partida `8d23981` (31-12-2026).
Flujo: `.github/workflows/native-msquic-pqc.yml`. La validación web (`webui.yml`) está en verde y no entra aquí.

## Resumen

| # | Dónde | Qué pasa | Estado |
|---|---|---|---|
| 1 | Linux | `--test-pqc-handshake` termina con `Segmentation fault` (139), solo algunas veces | Causa desconocida. **Es lo importante** |
| 2 | Linux y Windows | Una regla que busca texto en el código rechaza dos líneas | Causa conocida, falta decidir |
| 3 | Android | `sdkmanager: command not found` | Causa conocida, arreglo corto |
| 4 | Linux y Windows | Suites que fallaban en el paso siguiente, ahora tapadas por 1 y 2 | Sin comprobar con el código actual |

Cada paso que falla detiene los siguientes, así que al arreglar uno puede aparecer otro.

## 1. El proceso revienta en Linux

### Hechos comprobados

- Revienta unos 0,45-0,55 s después de arrancar y no escribe nada. Cuando va bien, la prueba tarda 7-9 s. Por tanto, cae al principio: al cargar las bibliotecas nativas o en las primeras operaciones de identidad o conexión.
- Es intermitente. Misma imagen de GitHub (`ubuntu-24.04`, 20261129.29.1) y mismo SDK (11.0.101) en todas:

| Commit | Fecha | Resultado |
|---|---|---|
| `6218554`, `b24ddfc`, `d36e40e` | 11 y 13 dic | Bien (3 de 3) |
| `899513c`, `f067e7d`, `96ff01b` | 23 y 26 dic | Revienta |
| `bf85ab4` | 26 dic | Bien |
| `aae14bd`, `579506b`, `98d53c1`, `4b1b4d8` | 31 dic | Revienta |
| `8d23981` | 31 dic | Bien |

- Los commits del 31 de diciembre `98d53c1`, `4b1b4d8` y `8d23981` solo cambian sonidos, interfaz y pruebas. Que `8d23981` pase **no** significa que esté arreglado.
- Entre el último grupo bueno y el primer fallo está `07e59b7` (22 dic). Sube OpenSSL de **3.5.9 a 4.1.1**, añade parches de MsQuic y mete la identidad ML-DSA en `qp_transport`.
- En Windows la misma prueba pasa (6,8 s).
- **No lo he podido reproducir** en WSL2 con Ubuntu 24.04, .NET 11.0.0 y un Intel sin AVX-512: 40 ejecuciones completas bien, y otras 120 sin caer en los primeros 3 s, con 1, 2 y 4 núcleos, `MALLOC_PERTURB_=165`, `LD_BIND_NOW=1`, `DOTNET_TieredCompilation=0` y `OPENSSL_ia32cap=:0`. Usé bibliotecas `.so` ya compiladas, no las que compila GitHub.
- `libqp_transport.so` exporta 2417 símbolos de OpenSSL (`EVP_*`, `OPENSSL_*`…). `libmsquic.so` no exporta ninguno.

### Hipótesis, sin demostrar

1. **Depende del procesador.** GitHub reparte los trabajos entre máquinas distintas. OpenSSL y Opus eligen código según la CPU, y lo probado en WSL no pasa por el código AVX-512. Encaja con que cambie de una ejecución a otra sin tocar el código.
2. **Mezcla de versiones de OpenSSL.** En el proceso conviven la 4.1.1 estática de `libmsquic`, otra copia en `libqp_transport` y la del sistema (3.0.x), que carga .NET. Con 2417 símbolos exportados, una llamada podría acabar en la copia equivocada.
3. **Carrera al inicializar** las bibliotecas.

### Reproducir

Hace falta el SDK de .NET 11.0.100 o posterior de la serie 11.0, PowerShell (`pwsh`) y Node 24. Si puedes elegir, usa una máquina **con AVX-512** (`lscpu | grep avx512`).

```bash
sudo apt-get install build-essential clang cmake git gdb iproute2 nftables liblttng-ust-dev libnuma-dev liburing-dev nasm perl
git clone https://github.com/Mrgaton/QuicPunch && cd QuicPunch
dotnet run --project QuicPunch.NativeBuilder -c Release -- --rid linux-x64
dotnet build QuicPunchTests/QuicPunchTests.csproj -c Release

T=QuicPunchTests/bin/Release/net11.0/QuicPunchTests.dll
for i in $(seq 40); do dotnet $T --test-pqc-handshake >/tmp/pqc-$i.txt 2>&1; echo $?; done | sort | uniq -c
```

`139` es el fallo. Para ver dónde cae:

```bash
# .NET usa SIGSEGV por dentro. Si gdb para en código de .NET, escribe "continue".
gdb -ex run -ex 'thread apply all bt' --args dotnet $T --test-pqc-handshake

# O guarda un volcado al reventar
DOTNET_DbgEnableMiniDump=1 DOTNET_DbgMiniDumpType=4 DOTNET_DbgMiniDumpName=/tmp/pqc-%p.dmp dotnet $T --test-pqc-handshake
```

### Orden propuesto

1. **Conseguir la pila.** Si no falla en tu máquina, añade al flujo un paso temporal con `lscpu`, las variables `DOTNET_Dbg*` y la subida del volcado y de los dos `.so`. Repite el trabajo varias veces y compara las CPU que fallan con las que no.
2. **Hipótesis 1:** en una máquina que falle, repite con `OPENSSL_ia32cap=':~0xC0230000'`, que oculta AVX-512 a OpenSSL. Si deja de fallar, es ese código. No afecta a Opus ni a .NET.
3. **Hipótesis 2:** mira a qué copia va cada símbolo con `LD_DEBUG=bindings`. Prueba a ocultar los de OpenSSL en `QuicPunch.AndroidProbe/native/CMakeLists.txt`: hoy solo oculta los de Opus (`-Wl,--exclude-libs,libopus.a`) y con `ALL` ocultaría también los de `libcrypto.a`. Es razonable aunque no sea la causa, pero comprueba que las funciones `qp_*` se siguen exportando, también en Android.
4. **Si nada encaja**, compila con OpenSSL 3.5.9 en una rama local, solo para confirmar si el cambio de versión es el origen. Habrá que adaptar los parches.

### Archivos

- `QuicPunchTests/Tests/PqcHandshakeTests.cs`: ejecuta `IdentityV2Tests` y después `NativeBridgeTests`.
- `QuicPunch/Helpers/MsQuicNativeLoader.cs`: carga las bibliotecas al iniciar el ensamblado.
- `QuicPunch/Helpers/PqIdentity.cs`: llamadas a `qp_transport`.
- `QuicPunch.AndroidProbe/native/qp_transport.c`, `qp_identity.h` y `CMakeLists.txt`: el puente. Está en esa carpeta, pero lo usan todas las plataformas.
- `QuicPunch.NativeBuilder/`: compilación, parches y `native-build.lock.json`.
- `doc/core/post-quantum-msquic.md`: explicación general.

### Se da por arreglado cuando

- Se conoce la causa y hay una pila que la muestra.
- 40 ejecuciones seguidas sin `139` en la máquina donde fallaba.
- El trabajo de Linux pasa ese paso 5 veces seguidas en GitHub.

No vale repetir la prueba hasta que pase, ni quitarla, ni aceptar una conexión sin `X25519MLKEM768`. La versión de Linux que se publica usa estas mismas bibliotecas, así que podría afectar a usuarios reales; no está comprobado.

## 2. «Check direct DNS and default HTTP clients»

No es un fallo de red. El paso busca con `git grep` usos directos de DNS y HTTP, para que las conexiones públicas pasen por `SecureNetwork`. Encuentra dos, ambos de `bede3ed` (25 dic), en `QuicPunch/Security/SecureNetwork.Access.cs`:

- Línea 154: `Dns.GetHostAddressesAsync(NeutralHost, …)`. Resuelve `www.gstatic.com`.
- Línea 191: `Dns.GetHostAddressesAsync(proxy.IdnHost, …)`. Resuelve el proxy del sistema.

Los comentarios del código dicen que es a propósito: el diagnóstico compara el DNS del sistema con el cifrado, y el nombre de un proxy interno solo lo conoce el DNS de esa red.

Si se confirma, permite **solo esos dos casos**, sin excluir el archivo entero: la regla protege la privacidad y debe seguir detectando usos nuevos. Falla igual en los dos sistemas; en Linux solo se ve cuando la prueba 1 pasa.

## 3. Android: `sdkmanager`

Falla en todas las ejecuciones completas revisadas desde el 11 de diciembre, en `arm64-v8a` y `x86_64`. La imagen de GitHub incluye las herramientas de línea de comandos de Android, pero no están en el `PATH`. Su ruta habitual es:

```bash
"$ANDROID_HOME/cmdline-tools/latest/bin/sdkmanager" "ndk;$ANDROID_NDK_VERSION" 'platforms;android-37.0' "build-tools;$ANDROID_BUILD_TOOLS_VERSION"
```

No está probado. Los pasos posteriores (bibliotecas, multimedia, Tor y APK) no se han ejecutado en ninguna de esas ejecuciones, así que pueden aparecer más fallos. En el PC de desarrollo, con Windows, el APK Debug sí compila.

## 4. Lo que puede aparecer después

Fallos vistos en «Verify managed reliability and security» antes de que 1 y 2 lo taparan. El código ha cambiado mucho desde entonces:

- **Linux, 11 y 13 dic:** `session-recovery` (tiempo agotado) y `webui-security` en las tres ejecuciones; `handshake-cancellation` en una.
- **Windows, 23 dic:** `critical-reliability`, con `RouteUnreachableException: No return on the selected QUIC path`, en las dos.

El 31 de diciembre, `webui-security` pasó en Windows. Las demás no se han vuelto a probar en este análisis. Los cinco escenarios de red local (`scripts/test-lan-link.sh`, necesitan `sudo`) tampoco se han ejecutado en GitHub en estas ejecuciones.

```bash
pwsh ./scripts/test.ps1 -Configuration Release -NoBuild -Tests session-recovery,webui-security,handshake-cancellation,critical-reliability
```

## Normas del repositorio

- Lee `AGENTS.md`. Solo hay dos ramas, `master` y `legacy`; no subas ramas nuevas sin acordarlo.
- No subas los `.so` compilados: git los ignora a propósito.
- No generes ni sustituyas claves de firma.
- Si cambias documentación o scripts, ejecuta `node scripts/check-development-guide.mjs`.

## Ejecuciones de referencia

- Revienta: https://github.com/Mrgaton/QuicPunch/actions/runs/53008196094
- Pasa la prueba y se para en la regla de DNS: https://github.com/Mrgaton/QuicPunch/actions/runs/53011201008
