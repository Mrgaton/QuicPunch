# Encargo · Diagnóstico de conexión, movilidad QUIC y división de las llamadas

21 de diciembre de 2026. Para la sesión o persona que continúe el trabajo. Las referencias de línea corresponden al árbol de ese día; localiza por nombre si han cambiado.

## Antes de empezar

1. Lee [AGENTS.md](../../AGENTS.md) y el [mapa de desarrollo](../architecture/development-map.md).
2. Mira `git status` y `git log`. Había mucho trabajo del usuario sin confirmar; no lo reviertas ni uses `stash push`, `checkout` o `reset` sobre él.
3. Confirma que nadie más edita la misma copia de trabajo.
4. Este documento separa lo **comprobado** de lo **deducido** o **sin verificar**. Comprueba lo segundo antes de basar un cambio en ello.

## Qué quiere el usuario y por qué

QuicNet empezó como una forma de conectar dos equipos sin abrir puertos. El usuario siente que todavía no está lo bastante bien implementado: cuando no conecta cuesta saber por qué, y el código de llamadas es el que más le cuesta modificar y corregir.

Pidió, en este orden:

1. Revisar y corregir los `catch` que puedan ocultar por qué no conecta.
2. Movilidad QUIC. Su idea es que solo debe actuar cuando uno de los dos tiene un puerto abierto gracias a UPnP. Debería estar implementada; si no lo está, implementarla ahora, revisando los requisitos e investigando la tecnología para aplicarla de forma eficiente y correcta.
3. Al final, partir los archivos gigantes, empezando por lo que sirve a las llamadas.

**Fuera de alcance:** el túnel para SSH. Quiere pensarlo a fondo antes; no lo diseñes ni lo implementes.

## Tarea 1 · Diagnóstico de fallos

**Hecho.** `QuicPunchLog.Recovered(context, ex, detail)` registra como información y agrupa repeticiones durante 30 segundos. Sustituye unos 66 `catch` mudos de `QuicPunch/`. La sesión que continuaba el trabajo estaba extendiendo el arreglo a `QuicNet` y `QuicNet.Shared` y había comunicado 70 de 70 suites C# y 21 de 21 web correctas.

**Criterios que mantener.**
- Un fallo de red esperable no usa `QuicPunchLog.Error`: ese método alimenta los informes automáticos.
- Los `catch` de limpieza y cierre pueden quedarse mudos.
- Algunos archivos de `QuicPunch/` se compilan enlazados en otros proyectos (`SecureNetwork.cs` en `QuicNet.ReleaseTools`). Compilar solo la librería no basta.

## Tarea 2 · Movilidad QUIC

### Lo que exige la tecnología

Comprobado en [RFC 9000](https://www.rfc-editor.org/rfc/rfc9000.html):
- Solo migra el cliente (§1.1, §9). El servidor no puede cambiar de dirección a mitad de conexión (§9.6).
- No se migra antes de confirmar el establecimiento, ni si el par envió `disable_active_migration` (§9, §18.2).
- No se reutiliza un identificador de conexión desde dos direcciones locales (§9.5).
- El par valida la nueva ruta con `PATH_CHALLENGE` y, al confirmarla, reinicia control de congestión y RTT salvo que solo cambie el puerto (§8.2, §9.3, §9.4).
- Un tráfico cada 30 segundos aproximadamente mantiene viva la traducción NAT (§10.1.2). El proyecto usa keepalive de 19 s.

Comprobado en la documentación de MsQuic ([Settings](https://github.com/microsoft/msquic/blob/main/docs/Settings.md)): `QUIC_PARAM_CONN_LOCAL_ADDRESS` es solo de cliente y se aplica antes de arrancar o tras confirmar el establecimiento; `MigrationEnabled` está activo por defecto en MsQuic.

Deducido (la RFC no lo trata): el servidor debe aceptar paquetes de una dirección que su NAT no ha visto. Sirve con dirección pública, redirección UPnP, PCP o NAT-PMP, o NAT de cono completo. **La intuición del usuario es correcta.**

**Sin verificar** (lectura por resumen de `src/core/connection.c` en el commit fijado `d9c912419f6e80f2ace5e8aa64ac2fd7fd831e9d`): al fijar la dirección local, MsQuic cambia de enlace al instante, sin probar antes la ruta; no reinicia RTT ni congestión en ese manejador; el identificador de destino no cambia ahí; si falla el enlace nuevo, podría quedar guardada la dirección nueva con el socket antiguo. Clona ese commit y compruébalo.

### Lo que ya existe

Está implementada en gran parte. No la reescribas.

| Pieza | Dónde |
| --- | --- |
| Reacción al cambio de red y diagnóstico | `QuicPunch/QuicPunch.Mobility.cs` (`ReactToRouteAsync`, `ReportPathAsync`) |
| Elección de cliente y servidor | `QuicPunch/QuicPunch.RouteAgreement.cs` (`OfferRoute`, `RouteAgreement.Resolve`) |
| Sustitución en paralelo de la conexión | `QuicPunch/QuicPunch.Handover.cs` |
| Comprobación de ruta y congelación de sesiones | `QuicPunch/Multiplexer/QuicPeerMultiplexer.Mobility.cs` |
| Llamada nativa | `MsQuicBridgeTransport.MoveClient` → `qp_migrate` en `QuicPunch.AndroidProbe/native/qp_transport.c` |
| Parche de guardas en MsQuic | `QuicPunch.NativeBuilder/msquic-migration-guard.patch` |
| Generación de red y recuperación | `NotifyNetworkChangedAsync` en `QuicPunch/QuicPunch.SessionRecovery.cs` |
| Criterios de activación | [estado de la fase 2](estado-fase-2-movilidad-2026-12-17.md) y [validación](validacion-identidad-movilidad-2026-12-17.md) |

### Huecos encontrados

| # | Hallazgo | Evidencia |
| --- | --- | --- |
| G1 | Nunca se activa. `EnableActiveMigration` y `EnableParallelReplacement` son `false` y ni escritorio ni Android los cambian. | `PeerTransportOptions.cs`; `AndroidConnectionService.cs` solo fija el latido |
| G2 | No se exige que el servidor sea alcanzable. `MigrationAllowed` solo refleja el permiso de ambos. `Lease` influye en quién es servidor, pero el cliente intenta migrar aunque nadie tenga puerto abierto y espera entre 750 y 4000 ms. | `RouteAgreement.Resolve`, `ReactToRouteAsync` |
| G3 | `Lease` no comprueba que la IP externa del router sea pública: con doble NAT o CGNAT cuenta como puerto abierto. El anuncio sí lo comprueba (`publicRouter`, hacia `QuicPunch.cs:698`). | `OfferRoute` |
| G4 | Con datos móviles no migra: `AllowMeteredMobility` es `false`. Es el caso principal (salir del wifi). | `CanUseCurrentPath` |
| G5 | Escritorio siempre declara «sin VPN y sin límite de datos»; solo Android detecta VPN. | `OnNetworkAddressChanged` |
| G6 | Ninguna prueba ejecuta una migración real: la única de `MoveClient` comprueba que rechaza loopback. | `NativeBridgeTests.cs` |

### Plan propuesto

1. Verificar en el código de MsQuic los puntos sin verificar.
2. En `Resolve`, derivar «servidor alcanzable» de la oferta del lado elegido como servidor y guardarlo en el acuerdo y en `AuthorizedPeer`. La oferta ya lleva `Lease`, así que en principio no hace falta cambiar el formato de red; compruébalo, incluido `Reverse`.
3. En `OfferRoute`, contar `Lease` solo si la IP externa concedida es pública. Reutiliza el criterio de `publicRouter`. No des por alcanzable IPv6 solo por ser global.
4. En `ReactToRouteAsync`, llamar a `MoveClient` solo con servidor alcanzable; si no, pasar directamente a la recuperación, sin la espera.
5. Mantener el caso actual: migrar solo cuando la dirección antigua ha desaparecido.
6. Activar la migración activa cuando pasen las pruebas. Dejar apagada la sustitución en paralelo, que es mucho más compleja y tiene pendiente la pérdida del último acuse.

No cambies sin preguntar el formato de las ofertas ni la elección de roles para favorecer al móvil.

### Decisiones que son del usuario

- **Activarla por defecto.** El documento de la fase 2 pide mantenerla apagada hasta medir en dispositivos reales. El usuario pide implementarla ya. Termina la implementación y pregúntale si la activa sin esas mediciones.
- **Datos móviles.** Deducido: bloquear la migración en redes medidas apenas ahorra nada, porque la recuperación reconecta por la misma red. Verifícalo y propón permitirlo para la migración activa, no para la sustitución en paralelo.

### Terminado cuando

- Hay pruebas del acuerdo de ruta: servidor con puerto público, sin puerto, con IP privada y con roles invertidos.
- Una prueba de laboratorio cambia de verdad la dirección del cliente con el servidor alcanzable y los flujos siguen abiertos. `MoveClient` rechaza loopback: usa espacios de red en Linux o WSL2, o dos adaptadores.
- Sin servidor alcanzable no se llama a `MoveClient` y la recuperación arranca sin la espera extra.
- Se informa del corte medido y de lo que no se ha probado en dispositivos reales.
- La aserción de `RouteAgreementTests` sobre los valores por defecto solo cambia si el usuario aprueba activarla.

## Tarea 3 · Dividir las llamadas

Es una refactorización: mismo comportamiento, en un cambio aparte de la movilidad.

### Mapa

`QuicNet.Shared/wwwroot/voice.js` tiene unas 3.900 líneas dentro de una sola función anónima, con unas 90 variables `let`/`const` compartidas.

| Zona | Líneas aproximadas |
| --- | --- |
| Diagnóstico de códecs y descodificadores | 39–199 |
| Preparación de la captura nativa | 620–1007 |
| Llamada entrante | 1048–1155 |
| Cableado de eventos | 1156–1474 |
| Dispositivos de audio | 1475–1616 |
| Pintado de la sala | 1770–2181 |
| Acciones de llamada | 2182–2485 |
| Ajustes y calidad de pantalla | 2486–3126 |
| Inicio y parada de captura | 3127–3296 |
| Visor de pantallas compartidas | 3297–3875 |

En C#: `VoiceApiModule.cs` (1.119 líneas; `HandleRequestAsync` empieza hacia la 398 y enruta todo) y `VoiceCallHandler` (ya parcial en seis archivos; el principal tiene 855, con `HandleAsync` de unas 300 líneas y bastante estado estático).

### Trampa de las pruebas

Varias pruebas de navegador sustituyen el `})();` final de `voice.js` para inyectar código **dentro** de la función y acceder a sus variables (`VoiceRoom`, `Camera`, `ChatUsability`, `CodecCompatibility`, `FfmpegInstallation`, `FfmpegTuning`, `RemoteInput`, `ScreenAudioPlayback`, `ScreenPicker`, `VoiceFullscreen`, `WebUiCritical`, entre otras). `QuicPunchTests/Fixtures/VoiceSource.mjs` concatena los scripts en el orden de `index.html`. Mover código rompe esos puentes.

### Cómo hacerlo

- Sigue el patrón que ya existe: `(globalThis.QuicNetMedia ??= {}).createScreenAudioPlayback = function({ dependencias }) { … return { api }; }`.
- Una zona por paso, de la más aislada a la más acoplada: visor de pantallas, ajustes y calidad, diagnóstico de códecs, captura nativa, dispositivos. Deja para el final el pintado y las acciones.
- No partas el archivo en trozos concatenados que sigan compartiendo todas las variables: reduce líneas sin reducir acoplamiento.
- Añade cada script a `index.html` y a `VoiceSource.mjs`. `wwwroot/**` se incrusta solo y Android usa los mismos archivos.
- Si un puente de prueba deja de alcanzar algo, adapta el puente a la API del módulo. No elimines ni debilites aserciones.
- En C#, divide `VoiceApiModule` en parciales por familia de rutas antes de tocar `VoiceCallHandler`.

### Terminado cuando

Pasan las mismas pruebas que antes de cada paso, cada módulo declara sus dependencias y `voice.js` queda como coordinador.

## Cómo comprobar

```powershell
./scripts/test.ps1 -Tests all
node scripts/test-web.mjs --web --browser
```

Para iterar: `--test-wan-mobility`, `--test-session-recovery`, `--test-connection-recovery`, `--test-multiplexer`, `--test-voice-mobility`, `--test-screenshare` (lista completa con `dotnet run --project QuicPunchTests -c Test -- --list`). Android necesita compilar aparte. Informa de qué ejecutaste, qué falló y qué quedó sin probar.

## Estado

Actualiza esta lista al avanzar.

- [x] 1. `catch` en `QuicNet` y `QuicNet.Shared`, verificados; sin confirmar en Git
- [x] 2. Comprobación del código de MsQuic: cambia el socket sin sondear la ruta ni renovar el CID; el puente lo renueva antes
- [x] 2. Servidor alcanzable (G2 y G3)
- [x] 2. Pruebas y laboratorio de migración (G6), con [medidas](estado-fase-2-movilidad-2026-12-17.md#validación)
- [ ] 2. Activarla por defecto (G1): lo decide el usuario
- [x] 2. Datos móviles (G4): ya no impiden migrar, pero sí la sustitución en paralelo
- [x] 2. VPN en escritorio (G5)
- [x] 3. División de las llamadas: nueve módulos `call-*.js` y cinco parciales de `VoiceApiModule`
- [ ] 3. Captura, ajustes de pantalla y pintado de la sala: siguen en `voice.js` porque escriben casi todo el estado compartido. `VoiceCallHandler` no se ha tocado
