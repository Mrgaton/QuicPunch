# Auditoría técnica y plan de implementación de QuicNet

**24 de noviembre de 2026 · QuicNet 1.2.5, compilación 36**

La prioridad es corregir el arranque de Android cuando el servidor local cambia de puerto y renovar las dependencias nativas con procedencia comprobable. La conexión entre dos nodos pasó en los cinco escenarios LAN probados. El handshake híbrido, los streams y los datagramas pasaron en Windows y Linux. Las llamadas, la cámara y la pantalla compartida quedan fuera del alcance por estar en desarrollo.

El punto de partida fue `terror` en `8ebfde1`, un commit local por delante de `origin/terror` en `d7abdf2`. Se comprobó el extremo remoto con `git ls-remote`. El árbol incluía 366 entradas modificadas o sin seguimiento al inicio y recibió cambios durante la auditoría. Los resultados describen las revisiones ejecutadas. Para Linux se usó una copia aislada del código local. La entrega incorpora este informe y no aplica el plan al producto.

## Resultados de verificación

| Área | Resultado y alcance |
| --- | --- |
| Windows x64 | Compilación `Test` y `--release-smoke-test` correctos. Verificados 259 contratos JSON, SQLite, identidad, interfaz embebida, actualizador, BBR y handshake híbrido con streams y datagramas bidireccionales. Los binarios de pruebas eran JIT. El smoke no equivale a probar un instalador Native AOT publicado. |
| Suites C# | 45 suites no centradas en llamadas o medios pasaron en Windows. Cubren recuperación, multiplexor, NAT/STUN, permisos de pares, Tor en modo privado, chat persistente, VPN, QuicWatch, actualizaciones y contratos WebUI. `quic-optimizations` y `quic-telemetry` también pasaron con `QUICNET_XDP=0`. |
| Linux x64 en WSL | Recompilación de MsQuic y el puente con el pin actual, seguida de compilación .NET 11. Pasaron `pqc`, `quic-optimizations`, `ipv6` y `wan-mobility`. |
| Dos nodos LAN | IPv4 privada, APIPA, IPv6 link-local, IPv6 con 20 minutos de desfase y IPv6 por código unicast con UDP de descubrimiento bloqueado. Los diez resultados por lado del laboratorio completaron el intercambio autenticado en 266–351 ms. El enlace era virtual y sin puerta de enlace. |
| Android | Compilaciones ARM64 y x86_64 correctas. El APK ARM64 pasó `zipalign -c -P 16 4` y los ocho binarios `.so` ARM64 inspeccionados tenían segmentos `LOAD` alineados a 16 KiB. En API 35 se reprodujo el fallo de arranque A01. El emulador aislado API 37 no completó el arranque del usuario de Android y quedó pendiente la prueba del permiso. |
| Web y Chromium | 17/17 suites rápidas del alcance pasaron. Hubo una pasada general con todos los fallos en recorridos excluidos. En una pasada posterior, 11 suites transversales fallaron por la misma excepción de un script global en edición. Contactos, ambos diálogos de invitación desde Contactos, búsqueda sin resultados, acceso a Puertos del router y apertura de chat sí se ejercitaron en la versión actual. |
| Dependencias administradas | `npm audit` y la consulta de vulnerabilidades NuGet de QuicPunch y del escritorio no devolvieron alertas para las dependencias resueltas. OpenSSL, MsQuic y Tor se distribuyen como componentes nativos y requieren su propia comprobación. |

Queda pendiente medir éxito y recuperación entre redes físicas independientes, Android ARM64 con el permiso LAN real, CGNAT y NAT64 reales, pérdida en ráfagas y el datapath XDP sobre una NIC física. El caso WAN público explícito requiere dos identidades efímeras y un extremo remoto controlado. La prueba de cascada externa de Tor se omitió en el entorno. Las comprobaciones de privacidad de Tor fueron locales.

## Dependencias nativas y mantenimiento

| Componente | Base comprobada | Referencia y decisión propuesta |
| --- | --- | --- |
| MsQuic | `80a065112426bce68c1da42d026478d3e40fd45e`, del 9 de septiembre. El DLL Windows informa `2.7.0.0-private`. | La API de GitHub marca `v2.6.4` como estable, publicada el 10 de noviembre. Desde el ancestro común, el tag tiene 34 commits propios y el pin 39. Evaluar la rama estable y preservar las correcciones locales que tengan una prueba asociada. [Release v2.6.4](https://github.com/microsoft/msquic/releases/tag/v2.6.4) · [Comparación del historial](https://api.github.com/repos/microsoft/msquic/compare/80a065112426bce68c1da42d026478d3e40fd45e...v2.6.4) |
| OpenSSL | Submódulo `5b09bb7d1159a31a7ae0a8f654262dc8858b95c8`, identificado como `3.5.9-dev`. La reconstrucción de Linux contiene esa versión. | El tag `openssl-3.5.9` está 117 commits por delante. Preferir `3.5.9` LTS firmado como candidato inicial. `4.1.0` es la serie estable más reciente y requiere una validación de API y compilación aparte. El submódulo original de MsQuic `v2.6.4` se identifica como `3.5.8-dev`. [Descargas y ciclo de soporte](https://openssl-library.org/source/) · [Comparación con el tag LTS](https://api.github.com/repos/openssl/openssl/compare/5b09bb7d1159a31a7ae0a8f654262dc8858b95c8...openssl-3.5.9) |
| Tor | Escritorio y script Android fijan `0.4.9.11`. | Tor Project anunció `0.4.9.17` con correcciones de seguridad. Seleccionar distribuciones verificadas por plataforma y revisar qué correcciones aplican al uso como cliente y servicio onion. [Anuncio de Tor Project](https://forum.torproject.org/t/security-release-0-4-9-17/22454) |
| NDK | El script Android asume `r27c`. | Evaluar `r30` LTS una vez aseguradas la procedencia y la paridad de las bibliotecas. Mantener el nivel mínimo API 29 y comprobar alineación y carga en dispositivos de 16 KiB. [Descargas oficiales del NDK](https://developer.android.com/ndk/downloads) |
| FFmpeg para QuicWatch y medios compartidos | El script fija `n8.1.3` fuera del caso Linux que usa bibliotecas de la distribución. | `8.1.3` sigue siendo el último parche de su rama. `9.1` cambia las versiones mayores de las bibliotecas. Evaluarlo como migración independiente con pruebas de decodificación y empaquetado de QuicWatch. [Versiones de FFmpeg](https://ffmpeg.org/download.html) |
| Herramientas y paquetes | SDK .NET `11.0.100`, Playwright `1.64.1` y `SQLite` transitivo `3.53.4`. | .NET coincide con la versión estable comprobada. El registro anunció Playwright `1.65.1` y NuGet `SQLite 3.54.1`. Actualizar con Chromium fijado y revisar compatibilidad del paquete transitivo antes de forzar una referencia directa. [Descarga .NET 11](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) |

Los cuatro parches de QuicNet pasan `git apply --check` sobre el código limpio de MsQuic `v2.6.4`. El backend upstream de ese tag contiene el identificador TLS del grupo híbrido, pero configura grupos clásicos en el punto modificado por el parche local. La aplicación limpia de los parches acredita compatibilidad textual. La compilación conjunta con OpenSSL LTS y la negociación real siguen siendo criterios de aceptación. [Parche PQC](../../QuicPunch.NativeBuilder/msquic-openssl-pqc.patch) · [Configuración TLS de MsQuic v2.6.4](https://github.com/microsoft/msquic/blob/v2.6.4/src/platform/tls_openssl.c)

## Rendimiento medido

Se ejecutó una muestra por configuración en Windows con el puente nativo y el grupo TLS `X25519MLKEM768`. El proxy local añadió 40 ms por dirección y descartó uno de cada 500 paquetes. `Both` mide ambos sentidos durante la misma fase. La opción «Completa» de la interfaz usa fases adicionales.

| Configuración | Subida, Mb/s | Bajada, Mb/s | RTT inicial / con carga, ms |
| --- | ---: | ---: | ---: |
| BBR preparado con multiplexor | 429,55 | 448,63 | 91,86 / 98,65 |
| CUBIC preparado con multiplexor | 11,53 | 11,95 | 91,79 / 92,10 |
| CUBIC sin multiplexor | 10,38 | 10,22 | 94,10 / 91,74 |

La comparación entre las dos primeras filas justifica incluir BBR como configuración de referencia. El proxy tiene colas sin límite y una pérdida periódica. Esta muestra mide esa topología local, con más latencia bajo carga en la fila BBR. Para decidir cambios de configuración hacen falta repeticiones con capacidad conocida, pérdida aleatoria y en ráfagas, contadores de CPU y latencias p95/p99 de tráfico concurrente. [Benchmark QUIC](../../QuicPunchTests/Tests/QuicPerformanceTests.cs)

| Contactos guardados + descubiertos | JSON generado | Asignación por serialización | Latencia p95 |
| --- | ---: | ---: | ---: |
| 0 + 0 | 5.621 B | 123.794 B | 61,1 ms |
| 50 + 50 | 150.804 B | 446.743 B | 38,6 ms |
| 500 + 500 | 1.458.135 B | 3.343.574 B | 49,0 ms |

El coste de memoria y tamaño crece con la agenda sintética. La dispersión de los tiempos en la muestra aconseja repetir el benchmark en frío y en caliente. El volumen es suficiente para priorizar un contrato más pequeño y comprobar su efecto en WebView. [Benchmark de estado](../../QuicPunchTests/Tests/WebUiStatusTests.cs)

## Hallazgos y criterios de aceptación

### A01 · P1 · Android puede abrir con WebView vacía

**Reproducido en dos arranques fríos del APK de auditoría x86_64 en API 35.** La aplicación registró que el servidor escuchaba en `127.0.0.1:5073`. Una petición local recibió HTTP en ese puerto y el `5072` rechazó la conexión. WebView quedó vacía y, al entregar otra intención a la actividad, mostró `ERR_CONNECTION_REFUSED` apuntando a `5072`. El servicio publica una URL fija, aunque `WebUiServer.Start()` puede elegir otro puerto. La actividad y el cliente de WebView usan la URL fija y el primer intento se programa con 400 ms de espera. El motivo inicial por el que el puerto quedó indisponible no se estableció. [Servicio Android](../../QuicPunch.AndroidProbe/AndroidConnectionService.cs#L15) · [Actividad](../../QuicPunch.AndroidProbe/MainActivity.cs#L401) · [Servidor WebUI](../../QuicNet.Shared/WebUi/WebUiServer.cs#L269)

Publicar la URL efectiva cuando el listener esté listo. Consumirla para carga, navegación, enlaces de notificaciones y validación del origen por WebView. Mostrar error y reintento si el servicio falla. Probar puerto ocupado, arranque lento, reinicio del servicio y retorno desde notificación. La primera pantalla y el permiso LAN deben funcionar con el puerto de respaldo en API 35 y 37.

### A02 · P1 · MsQuic y OpenSSL quedan fuera de una combinación estable verificable

**Confirmado por hashes y comparación upstream.** El pin actual no contiene el tag estable de MsQuic. OpenSSL tiene una revisión previa a su parche final y el builder valida solo mayor y menor. Las notas de ambos proyectos incluyen correcciones de fiabilidad y seguridad. La exposición concreta depende del código nativo y de la ruta usada, por ejemplo OpenSSL actúa como proveedor TLS en este transporte. [Lock nativo](../../QuicPunch.NativeBuilder/native-build.lock.json) · [Validación de OpenSSL](../../QuicPunch.NativeBuilder/Program.cs#L244) · [Notas de OpenSSL 3.5](https://www.openssl-library.org/news/openssl-3.5-notes/) · [Release MsQuic v2.6.4](https://github.com/microsoft/msquic/releases/tag/v2.6.4)

Probar MsQuic `v2.6.4` y OpenSSL `3.5.9` LTS con commits explícitos. Revisar cada parche y registrar su prueba. Comparar contra un candidato que conserve el linaje actual si en la rama estable falta una corrección necesaria. Exigir negociación híbrida, fallback clásico controlado para compatibilidad, rechazo de identidad incorrecta, recuperación con pérdida, datagramas bidireccionales, MTU, telemetría y compatibilidad con una versión anterior de QuicNet antes de sustituir binarios.

### A03 · P1 · Tor empaquetado se queda en 0.4.9.11

**Confirmado en ambos puntos de fijación.** Unificar fuente de versión y hashes. Verificar el origen de los binarios de Windows, Linux y Android y elevarlos a una revisión soportada. Probar arranque en frío y en caliente, publicación onion, reconexión y aislamiento de Solo Tor. Conservar la identidad onion existente durante la actualización. [Runtime Tor](../../QuicPunch/Tor/TorRuntimeManager.cs#L27) · [Preparación Tor Android](../../QuicPunch.AndroidProbe/prepare-tor-android.ps1#L5) · [Tor 0.4.9.17](https://forum.torproject.org/t/security-release-0-4-9-17/22454)

### A04 · P1 · El APK acepta bibliotecas nativas por presencia, sin verificar su procedencia

**Confirmado por lectura.** Android acepta `MSQUIC_SOURCE` externo y comprueba cadenas de parches. Las verificaciones de empaquetado se centran en la existencia de los `.so`. En escritorio hay hashes en un sello incremental y comprobación de enlace estático. El workflow nativo cubre dos RID de escritorio. La compilación exitosa del APK no acredita que la biblioteca Android coincida con el pin de escritorio. [Script Android](../../QuicPunch.AndroidProbe/build-native-android.sh#L30) · [Empaquetado APK](../../QuicPunch.AndroidProbe/QuicPunch.AndroidProbe.csproj#L23) · [Workflow nativo](../../.github/workflows/native-msquic-pqc.yml)

Hacer que el mismo manifiesto gobierne producción y QA. Incluir commits de MsQuic y OpenSSL, parches, ABI del puente, toolchain y hashes de los binarios. Verificar el manifiesto antes de empaquetar y publicarlo con los resultados CI. Probar que un binario de origen incorrecto o sin manifiesto detiene el empaquetado. Incorporar Android ARM64 y x86_64 a la matriz y comprobar el APK final en emulador y dispositivo físico.

### A05 · P1 · El mapeo del router puede retrasar intentos WAN independientes

**Confirmado por lectura, pendiente de medir en topología con router.** El inicio del túnel espera a STUN y a `MapTunnelAsync`. Si el mapeo del puerto de control funciona, `MapTunnelAsync` espera un semáforo global y mantiene el turno mientras el router responde. Un intento de mapeo tiene un presupuesto de 4 s, más una espera de cola que depende de los intentos anteriores. El caso LAN autenticado evita este camino. [Recolección de candidatos](../../QuicPunch/QuicPunch.cs#L2314) · [Mapeo de túnel](../../QuicPunch/QuicPunch.PortMappings.cs#L114) · [Renovación](../../QuicPunch/Discovery/PortMapping/ManagedPortMapping.cs#L46)

Reutilizar el proveedor por interfaz, gateway y generación. Dejar disponibles los candidatos válidos en cuanto llegan y limitar cuánto pueden esperar por el router. Serializar operaciones sobre la misma concesión y aislar intentos de túneles distintos. Mantener la expiración real de la última concesión y rechazar resultados de una red obsoleta. Probar dos conexiones simultáneas con router lento, cambio de red durante la concesión, cambio de método y cierre de socket. Un mapeo lento de un contacto no debe retrasar los candidatos ya válidos de otro. [Plan LAN/WAN previo](../architecture/plan-conectividad-lan-wan.md)

### A06 · P2 · La cola de chat serializa peticiones locales detrás de envíos remotos

**Confirmado por lectura, pendiente de cuantificar en integración.** `_outboxGate` protege alta y borrado y permanece retenido durante el vaciado global. El worker espera envíos de hasta 10 s cada uno dentro del semáforo. Un contacto con la sesión abierta que responde lentamente puede retrasar guardar o cancelar mensajes de otro contacto. [API de la cola de chat](../../QuicNet.Shared/WebUi/Modules/ChatApiModule.Outbox.cs#L48) · [Worker de envío](../../QuicNet.Shared/WebUi/Modules/ChatApiModule.Outbox.cs#L113)

Mantener la transición de estado y la escritura en una sección breve. Serializar entrega por conversación, limitar la concurrencia y conservar idempotencia por identificador. Probar envío lento a un contacto mientras se encola y cancela otro. Verificar también caída entre transmisión y confirmación, reinicio y cancelación concurrente sin reaparición ni duplicado del mensaje.

### A07 · P2 · El estado WebUI sirve instantáneas grandes y comparte el ciclo de envío entre ventanas

**Medido para el tamaño y las asignaciones.** La proyección ya omite campos costosos por defecto y evita recalcular una instantánea por cada cliente cuando comparten ciclo. Aun así, para 500 + 500 contactos el JSON llega a 1,46 MB. El bucle espera a todos los clientes con un plazo individual de 5 s. Por código, un cliente lento puede retrasar el siguiente lote para todos durante ese plazo. [Proyección de estado](../../QuicNet.Shared/WebUi/Modules/StatusApiModule.cs#L53) · [Envío por cliente](../../QuicNet.Shared/WebUi/WebUiWebSocketHub.cs#L63) · [Bucle de sincronización](../../QuicNet.Shared/WebUi/WebUiWebSocketHub.cs#L224)

Mantener un estado común pequeño, solicitar detalles en su vista y propagar cambios por revisión cuando aporten una mejora medida. Aislar el envío por cliente con reemplazo de instantáneas obsoletas. Mantener compatibilidad con HTTP `/api/status`, `status.get` y los consumidores de `status_updated` durante la migración. Medir tamaño, GC, CPU y latencia en WebView con 0, 50 y 500 contactos, dos ventanas y un lector pausado. Verificar que la ventana activa sigue recibiendo al quedar otra lenta.

### A08 · P2 · Contactos y Ajustes necesitan distinguir mejor las acciones y el diagnóstico

**Observado en Chromium a 320, 390 y 1440 px.** La agrupación por estado y las acciones «Mi código» y «Conectar por código» se entienden. Los botones funcionan con tacto simulado y Escape devuelve el foco. En escritorio la primera fila ocupa 1.287 px y las acciones quedan en el extremo opuesto a la identidad. En móvil, la barra inferior consume 78 px, y en Ajustes el estado útil del router queda más abajo. El acceso de cabecera a «Ambos» aparece únicamente cuando ambos modos ya están activos. El control «Puertos del router» sí desplaza la vista y enfoca su título. [Contactos](../../QuicNet.Shared/wwwroot/views/dashboard.html#L1) · [Control de cabecera](../../QuicNet.Shared/wwwroot/index.html#L77) · [Estilos de cabecera](../../QuicNet.Shared/wwwroot/workspace.css#L101) · [Panel del router](../../QuicNet.Shared/wwwroot/views/settings.html#L237)

Acercar las acciones a cada identidad sin reducir los objetivos táctiles. Hacer visible el acceso a opciones de conexión desde los modos individuales y resumir cerca del selector si la conexión directa está encontrando pares, esperando permiso o funcionando sin mapeo. Mantener la identidad visual oscura y el énfasis por color. Revisar a 320 px, texto ampliado, teclado y lector de pantalla. En navegaciones a 320, 390 y 1440 px no se observó desplazamiento horizontal en las vistas inspeccionadas. La revisión visual fue selectiva y no constituye una auditoría WCAG completa.

### A09 · P2 · Inicio carga el código de vistas ajenas y comparte sus fallos de sintaxis

**Medido en Chromium.** La portada solicitó 37 scripts y 794.180 bytes de JavaScript decodificado con el perfil de prueba. Varias suites funcionales de pantallas distintas quedaron afectadas por una misma excepción global durante cambios en paralelo. El acoplamiento viene del punto de entrada compartido que carga casi todos los módulos. [Entrada WebUI](../../QuicNet.Shared/wwwroot/index.html#L13)

Medir arranque y actividad principal en perfil limpio y WebView. Cargar por ruta los módulos que se puedan inicializar de forma independiente, reutilizando el ciclo de vida de navegación. Comprobar el orden de inicialización, enlaces profundos y vuelta atrás. Añadir una comprobación temprana de sintaxis de los scripts publicados a CI y una prueba simple de render por entrada funcional. Medir recursos y tiempo de interacción antes y después. Los cambios de la funcionalidad excluida quedan a cargo de su propio desarrollo.

### A10 · P2 · La telemetría necesita diferenciar configuración solicitada y comportamiento efectivo

**Confirmado por lectura y verificación local.** El puente habilita BBR, pacing, ECN, migración y datagramas, configura ventanas de 16 MiB/4 MiB y un mínimo de MTU de 1248 en el perfil comprobado. El smoke y el benchmark leen el algoritmo y el grupo TLS negociados. `xdpRequested` representa la solicitud. La comprobación de PMTU global en `MsQuicTuner` indica disponibilidad del puente. La telemetría por conexión permite leer la MTU observada. [Configuración nativa](../../QuicPunch.AndroidProbe/native/qp_transport.c#L444) · [Tuner](../../QuicPunch/Helpers/MsQuicTuner.cs#L19) · [Diagnóstico de XDP](../core/quic-telemetry-and-tuning.md)

Mostrar ajustes aplicados y efectos observables por separado. Correlacionar una conexión física con RTT bajo carga, MTU, ECN, pérdidas, retransmisiones y descartes. Verificar XDP por trazas de datapath y mantener el fallback UDP medible. Mantener BBR como referencia y comparar con CUBIC ante límites de capacidad, congestión y movilidad. Evaluar `StreamMultiReceive` tras perfilar copias y ownership del buffer. Considerar ACK Frequency con regresiones Windows/Android. QTIP requiere XDP y un caso de despliegue propio. El 0-RTT queda fuera de operaciones con efectos hasta definir semántica de repetición. No hay evidencia que justifique subir en bloque MTU, ventanas o límites de streams. [Parámetros de MsQuic](https://microsoft.github.io/msquic/msquicdocs/docs/Settings.html) · [QTIP](https://github.com/microsoft/msquic/blob/main/docs/QTIP.md)

### A11 · P2 · Falta una línea base comparable de WAN y movilidad real

**Brecha de cobertura.** Las pruebas de WAN simulado y LAN aislada dieron resultados positivos. Falta medir el tiempo hasta primer contacto y primer byte en redes independientes, con IPv6 nativo, doble NAT, CGNAT, NAT64/464XLAT y UDP bloqueado. También faltan transiciones físicas Wi-Fi ↔ datos, suspensión y router reiniciado. Una malla de laboratorio puede modelar parte de esa matriz y el cierre requiere una prueba de los casos más dependientes de hardware. [Pruebas de movilidad](../../QuicPunchTests/Tests/WanMobilityTests.cs) · [Laboratorio LAN](../../scripts/test-lan-link.sh) · [Plan de conectividad](../architecture/plan-conectividad-lan-wan.md)

Automatizar éxitos, fallos y causa por etapa desde el código de invitación hasta el protocolo de aplicación. Publicar p50/p95 por escenario y plataforma, proporción de rutas directas, recuperación y uso de Tor cuando se haya habilitado y el contacto tenga esa identidad verificada. Incluir una transferencia de integridad conocida y carga de chat simultánea en ambos sentidos. Mantener una prueba de privacidad para Solo Tor. Usar la primera tanda estable para acordar presupuestos de latencia y rendimiento.

### A12 · P3 · Verificación reproducible por revisión y plataforma

**Confirmado durante la auditoría.** Hubo una compilación C# inicialmente interrumpida por un símbolo en edición y que pasó al repetir. También cambió el resultado de Chromium entre ejecuciones mientras se editaba el árbol. El `Debug` de escritorio estaba en uso y la compilación `Test` permitió probar con un binario independiente. Los workflows inspeccionados cubren combinaciones parciales. [CI de WebUI](../../.github/workflows/webui.yml) · [CI nativo](../../.github/workflows/native-msquic-pqc.yml)

Ejecutar los controles de entrega desde una revisión inmutable. Registrar revisión, versión de SDK/Chromium, RID y manifiesto nativo. Añadir las etapas Android, empaquetado y pruebas de puerto ocupado y el laboratorio LAN, repartidas por coste. Actualizar la guía de tuning que aún mezcla el puente actual con una descripción de reflexión de .NET. Revisar Playwright y SQLite como mantenimiento con su suite habitual. [Guía de tuning](../core/quic-telemetry-and-tuning.md) · [Mapa de pruebas](../architecture/development-map.md)

## Orden de implementación

| Entrega | Trabajo | Validación de salida |
| --- | --- | --- |
| 1. Arranque Android | A01 | Onboarding y Ajustes visibles, puerto de respaldo funcional, cierre y reinicio comprobados. Concesión, rechazo y reanudación del permiso LAN en API 37. [Permisos LAN de Android](https://developer.android.com/privacy-and-security/local-network-permission) |
| 2. Pila nativa | A02–A04 y base de A12 | Construcciones reproducibles y manifiesto verificable para Windows, Linux y Android. Pruebas híbridas, interop y de compatibilidad con versión anterior. Ensayo de actualización de Tor conservando identidad. |
| 3. Conexión y entrega | A05, A06 y A11 | Router con latencia y dos peers en paralelo, escenarios WAN repetibles, cancelación y chat concurrente verificados. Matriz física en redes propias y configuración Solo Tor comprobada. |
| 4. Coste y diagnóstico | A07, A09 y A10 | Dos ventanas y una lectora lenta. Medidas de payload y GC con una agenda grande. Prueba repetida BBR/CUBIC y métricas de XDP, ECN y MTU en rutas que las soporten. |
| 5. Pulido y cierre | A08 y resto de A12 | Recorridos de contactos, invitación, chat, diagnóstico, VPN y prueba de velocidad con teclado y móvil. CI y smoke de paquetes tras compilar desde una revisión fija. |

Los cambios de transporte y protocolos deben pasar primero pruebas por pares mixtos y un lanzamiento de prueba antes de promover la compilación estable. El último binario que pasó la matriz ofrece la referencia para revertir. El manifiesto de diagnóstico debe poder consultarse sin incluir datos de contactos ni secretos de publicación.

## Seguimiento de implementación

| Hallazgo | Cambios y comprobaciones | Validación pendiente |
| --- | --- | --- |
| A01 | Android abre el WebView con el origen real del servidor. Dos arranques en API 35 alcanzaron el onboarding con el puerto alternativo 5073. La regresión HTTP reserva el puerto preferido antes de iniciar. | Permiso de red local en API 37. Reempaquetar el APK con el último estado del código y verificarlo en el emulador. |
| A02 | MsQuic fijado a `01b104d2` de la rama de desarrollo, 79 revisiones delante de la base anterior. OpenSSL fijado a `3.5.9`. Superaron compilación nativa Windows, Linux y las dos ABI Android. Pasaron handshake híbrido, datagramas y lectura nativa de BBR. | Rutas físicas con ECN y XDP. |
| A03 | Tor Expert Bundle 16.0.1 en escritorio y Guardian 0.4.9.17 en Android. Se verificaron los hashes de distribución. La instalación administrada exige su manifiesto y comprueba el hash del ejecutable. | Arranque real en frío, transferencia onion entre dos nodos y conservación de identidad al actualizar el runtime. |
| A04 | Manifiestos con hashes de entradas y bibliotecas. En Android se comprueban antes de compilar. La publicación de escritorio incluye el manifiesto en el ejecutable y en `build-info.json`. Pasaron los smoke tests Native AOT de Windows y Linux con los hashes embebidos. | Los APK generados para ambas ABI pasaron la comprobación de alineación a 16 KiB y sus tres bibliotecas coinciden con el manifiesto. Falta repetirlo en el APK del último estado del código. |
| A05 | El presupuesto de descubrimiento WAN se comparte entre STUN y router. Cada túnel gestiona su mapeo de forma independiente. La expiración retira la publicación y una generación antigua queda invalidada al cambiar de red o modo. Pasaron `port-openers` y `wan-mobility` en Linux con la revisión más reciente. | Dos intentos simultáneos con router físico lento o reiniciado. |
| A06 | La cola libera el bloqueo durante la conexión y entrega al peer. La regresión encola y cancela desde otro contacto mientras una entrega está detenida, y comprueba que un mensaje eliminado no reaparece. Pasaron las suites HTTP y Chromium de cola y acuses. | Verificación de campo entre dos dispositivos usando transporte real con cortes. |
| A07 | La WebUI usa una instantánea compacta y deltas por campo. Cada WebSocket completa sus envíos de forma independiente. En la regresión de Linux, un cliente siguió recibiendo cambios con otra ventana sin leer y 500 peers activos más 500 descubiertos. | Registrar el tamaño de ambos formatos, el coste y la respuesta en Android. |
| A08 | Contactos limita el ancho de la agenda y acerca las acciones. Ajustes resume descubrimiento, permiso y router. Verificados recorridos de teclado y anchuras de 320, 390 y 1440 px. | Lector de pantalla nativo y texto ampliado en dispositivos físicos. |
| A09 | Router, prueba de velocidad y discos virtuales cargan el JavaScript al abrir sus vistas. La comprobación de sintaxis se ejecuta antes de las suites de Chromium. | Medir interacción y arranque en WebView Android tras reempaquetar. |
| A10 | Diagnóstico de QUIC distingue la solicitud XDP, el ajuste ECN y su capacidad observada, y muestra datos nativos de pacing, pérdidas y MTU. La ABI conserva la respuesta anterior para consumidores con un búfer de 21 valores. | Capturar trazas de datapath real y comparar perfiles BBR y CUBIC con carga y movilidad. |
| A11 | Pasaron los cinco escenarios LAN aislados y las combinaciones de binarios anterior y nuevo por IPv4 e IPv6. El benchmark admite RTT y pérdida configurables y emite p95 bajo carga y CPU del proceso. | Ejecutar la matriz WAN física con doble NAT, CGNAT, NAT64/464XLAT, UDP restringido, suspensión y Wi-Fi a datos. |
| A12 | CI tiene pruebas LAN aisladas, verificación de nativos Android y sintaxis WebUI. Playwright 1.65.1 con Chromium fijado superó las 13 suites seleccionadas y las 21 suites web. SQLite 3.54.1 superó las comprobaciones de escritorio seleccionadas. | CI de APK completo y repetición de los controles de entrega desde una revisión inmutable. |

Los smoke tests de escritorio se hicieron antes de las últimas correcciones del estado en directo y del manifiesto de Tor. Esas correcciones sí pasaron la tanda C# posterior en WSL. El almacenamiento de Windows agotó el espacio durante el último empaquetado Android y WSL dejó de iniciar durante los ensayos restantes. El alcance de llamadas se mantiene excluido.

### Verificación del APK y comparativa de transporte

El verificador del APK comprueba los hashes de las bibliotecas QUIC, el manifiesto de la compilación, la arquitectura de los ELF, la alineación de sus segmentos `LOAD` y la alineación del contenedor ZIP. Pasó con las 20 bibliotecas del APK ARM64 disponible. El APK x86_64 anterior conserva hashes coherentes con su propio manifiesto y sus 18 ELF pasan la comprobación de alineación, pero la comprobación de publicación lo rechaza porque el manifiesto difiere del build actual. CI tiene el paso de empaquetado para ambas ABI. El workflow está pendiente de su primera ejecución con estos cambios. [Verificador](../../scripts/verify-android-apk.ps1) · [CI nativo](../../.github/workflows/native-msquic-pqc.yml)

Comparación en Windows con el multiplexor real y un proxy UDP de loopback, una ejecución por perfil y algoritmo. La CPU incluye ambos peers y el proxy.

| RTT configurado | Pérdida periódica | Algoritmo | Subida / bajada en Mb/s | p95 bajo carga en ms | Sondas recibidas | CPU en s |
| --- | --- | --- | --- | --- | --- | --- |
| 80 ms | 0 % | BBR | 547,93 / 568,96 | 108,68 | 46 | 25,30 |
| 80 ms | 0 % | CUBIC | 21,65 / 22,60 | 93,63 | 8 | 2,13 |
| 80 ms | 0,2 % | BBR | 479,83 / 486,07 | 108,44 | 48 | 21,59 |
| 80 ms | 0,2 % | CUBIC | 9,91 / 10,12 | 94,90 | 16 | 1,59 |
| 160 ms | 1 % | BBR | 221,09 / 209,82 | 190,24 | 18 | 9,36 |
| 160 ms | 1 % | CUBIC | Plazo del resumen agotado | — | — | — |

Los cinco ensayos que terminaron registraron cero desbordamientos de la cola del proxy. El reintento de CUBIC a 160 ms se detuvo al generar el certificado por falta de espacio en Windows. El servicio XDP de Windows figuraba en ejecución. Queda por repetir la prueba de CUBIC y por medir XDP con una traza del datapath y un enlace físico.

### Resultados tras restablecer el almacenamiento

- MsQuic quedó fijado a `d9c91241`, un commit posterior que actualiza la dependencia de pruebas GoogleTest. Pasaron los smoke tests Native AOT de Windows y Linux, los cinco escenarios LAN aislados y los enlaces mixtos IPv4 e IPv6 con la compilación anterior. La última repetición de Native AOT de Linux se interrumpió a petición del usuario. [Revisión de MsQuic](https://github.com/microsoft/msquic/commit/d9c912419f6e80f2ace5e8aa64ac2fd7fd831e9d)
- La transferencia Tor de 100 KiB pasó en Windows y Linux con hash SHA-256 y un datagrama verificados. En Windows, reiniciar el peer conservó su dirección onion y su identidad fijada.
- Con dos ventanas y 500 contactos más 500 peers descubiertos, la instantánea HTTP ocupó 1.458.566 bytes y la instantánea compacta del WebSocket, 921.344 bytes. El cambio de registro ocupó 199 bytes. La ventana activa recibió ambos mensajes en 274 ms mientras la otra permanecía sin leer.
- Los APK ARM64 y x86_64 con el pin nuevo pasaron las comprobaciones del manifiesto, del Tor empaquetado y de la alineación a 16 KiB. El APK x86_64 posterior a la corrección del cierre de la prueba de velocidad también pasó. En Android API 35, el onboarding fue visible y la autoprueba nativa confirmó TLS híbrido, streams y datagramas. La última recompilación ARM64 y la prueba del permiso LAN de API 37 se interrumpieron a petición del usuario.
- La prueba de velocidad permite que se vacíen los datos pendientes antes del resumen. La reproducción del plazo agotado terminó tras ese ajuste. BBR sigue siendo la configuración predeterminada.

Las pruebas adicionales quedaron detenidas a petición del usuario. La matriz WAN y XDP en redes físicas y la primera ejecución de CI quedan pendientes. Las llamadas permanecieron fuera del alcance.
