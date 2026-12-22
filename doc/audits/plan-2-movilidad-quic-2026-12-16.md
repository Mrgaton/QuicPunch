# Plan 2 de 2 · Movilidad QUIC, sustitución de conexiones y eficiencia

QuicNet · 16 de diciembre de 2026 · Diseño para implementar

[Estado de implementación](estado-fase-2-movilidad-2026-12-17.md) · [Plan 1 de identidad y bibliotecas](plan-1-identidad-poscuantica-2026-12-16.md) · [Auditoría de partida](msquic-openssl-2026-12-16.md)

**Resultado exigido**. Al cambiar de Wi-Fi a datos, conservar la conexión y sus streams si la ruta lo permite. Si todavía funcionan las dos redes y el cambio en vivo es incierto, preparar una conexión autenticada adicional antes de retirar la anterior. Si ambas rutas se pierden, recuperar solo sesiones permitidas. Medir cuál de los tres mecanismos intervino y cuánto duró la interrupción.

**Dependencias**. Los ajustes, señales, métricas y buffers se pueden desarrollar por separado. La promoción de una conexión requiere el contexto autenticado del plan 1, con identidad de dispositivo, rol, ámbito y generación. Sin ese contrato, bloquear la activación del nuevo mecanismo. Mantener el comportamiento vigente de archivos. Quedan fuera las nuevas formas de reanudar transferencias, multipath y la selección adaptativa de cifrado y congestión.

**Pruebas solo al final**. Programar todos los cambios y sus casos antes de ejecutar nada de validación. Reservar compilaciones de comprobación, suites, benchmarks, simuladores, dispositivos y validación de CI para la última etapa. Si se hacen los dos planes juntos, no probar al terminar el primero. Agrupar ambas matrices al final de este. Si se hace este plan por separado, ejecutar aquí una sola ronda final. No desplegar cambios pendientes de validación.

## 1. Qué puede sobrevivir a cada cambio

[QUIC, sección 9 de RFC 9000](https://www.rfc-editor.org/rfc/rfc9000.html#section-9) permite migrar una conexión tras confirmar el handshake. En [el código fijado de MsQuic](https://github.com/microsoft/msquic/blob/d9c912419f6e80f2ace5e8aa64ac2fd7fd831e9d/src/core/connection.c#L6476-L6558) **el cliente inicia el cambio de dirección local**. El servidor recibe tráfico de la dirección nueva y participa en la validación del camino. Cambiar al servidor de red suele exigir otra conexión.

| Escenario | Primera opción | Si falla |
|---|---|---|
| El NAT cambia el puerto externo del cliente, sin cambio de interfaz | Dejar que QUIC reconozca la conexión y valide el nuevo origen | Recuperar si cesa el progreso. Evitar reiniciar por una mera notificación STUN. |
| Móvil cliente pasa a 5G, PC con UDP accesible | Migración activa si la ruta antigua ya se perdió o la nueva es fiable | Con solapamiento y dudas, preferir una candidata antes de arriesgar la ruta buena. |
| PC estable tras NAT sin apertura explícita | El PC puede ser servidor si el tráfico del nuevo origen llega | Renovar la perforación coordinada y establecer candidata. El filtro puede admitir solo la IP o puerto anteriores. |
| Cambia el servidor, cambia la familia de direcciones sin ruta válida al mismo destino, o se prohíbe migrar | Crear otra conexión hacia un candidato alcanzable | Redescubrir y recuperar sesiones autorizadas. |
| Los dos cambian a la vez o quedan sin cobertura | Redescubrir, acordar roles de nuevo y reconectar con límites | Comunicar la interrupción y respetar los tiempos de recuperación existentes. |

UPnP, PCP y NAT-PMP pueden mejorar la entrada UDP. No es obligatorio abrir puertos en ambos lados. Un mapeo declarado tampoco garantiza llegada desde otro origen, especialmente con doble NAT, CGNAT o cortafuegos IPv6. [RFC 4787](https://www.rfc-editor.org/rfc/rfc4787.html) distingue la asignación del puerto y el filtrado de tráfico entrante. Mantener las preferencias de apertura actuales y liberar únicamente las concesiones creadas por la aplicación.

## 2. Corregir las opciones QUIC antes de usarlas

- Consolidar [MsQuicTuner](../../QuicPunch/Helpers/MsQuicTuner.cs), [puente gestionado](../../QuicPunch/Tor/MsQuicBridgeTransport.cs) y [puente nativo](../../QuicPunch.AndroidProbe/native/qp_transport.c) en una política tipada, inmutable por conexión, con tamaño, versión y máscara de campos presentes. Sustituir coordinadamente los 13 enteros posicionales. Evitar que EnsureOptimalConfiguration restablezca una política personalizada en cada conexión de escritorio. Aplicar los mismos valores explícitos en Android y en ambos roles.
- Mantener un catálogo por campo con unidad, límites, momento válido, API, lectura efectiva y combinaciones incompatibles según la cabecera fijada y [QUIC_SETTINGS](https://github.com/microsoft/msquic/blob/main/docs/api/QUIC_SETTINGS.md). Recoger `Aplicado`, `YaCoincide`, `RequiereReconexión`, `NoSoportado`, `Inválido`, `NoVerificable` o `ErrorNativo` por campo. Validar el conjunto antes de aplicar. Ante fallo parcial leer el estado real y reportar qué cambió. El adaptador booleano heredado solo devuelve éxito si se satisface todo lo pedido.
- Incluir MTU mínima y máxima, tiempo y sondas perdidas, ventanas de flujo, ventana inicial, keepalive, pacing, datagramas, migración, send buffering, GREASE, HyStart, ECN, BBR/CUBIC, prioridad, DSCP y planificación. Diferenciar preferencia local, valor aplicado y capacidad negociada. Configurar de inicio lo que no se pueda cambiar en vivo. Tratar HyStart según el algoritmo compatible. No presentar una comparación de BBR como cambio efectivo. Prohibir 0-RTT incluso por la API genérica.
- Para System.Net.Quic sin soporte equivalente, devolver capacidad ausente explícita. Distinguir versión de biblioteca, hash de Git si el proveedor lo expone y manifiesto del binario cargado. No deducir MTU activa o migración disponible de que se haya cargado la DLL.

## 3. Elegir el servidor por ruta y fijarlo una vez

[AmIServer](../../QuicPunch/QuicPunchConnection.cs) decide hoy por ID, después por huella y finalmente devuelve verdadero. Cambiar solo ese método haría posible que el listener, QUIC_READY y el multiplexor discreparan. Definir un acuerdo inmutable por intento, independiente de quién pidió conectar, quién gana el desempate de intentos simultáneos y quién controla una sesión lógica.

1. Formar una instantánea por interfaz, familia, puerto UDP real de la conexión, generación de red y candidato. Reutilizar [NatPinCoordinator](../../QuicPunch/Discovery/NatPinCoordinator.cs), [PortMappingCoordinator](../../QuicPunch/Discovery/PortMapping/PortMappingCoordinator.cs) y observaciones de retorno. Distinguir el puerto de descubrimiento del listener. Invalidar la evidencia al cambiar de red, socket o concesión. Una respuesta STUN nunca demuestra por sí sola que un tercero pueda entrar.
2. Intercambiar una oferta acotada con versión del algoritmo, identificador del intento, familia, candidato, clase de evidencia, vigencia y estabilidad cuantizada. Con un canal activo, negociar a través de él. En la primera conexión, tratar las ofertas como provisionales, confirmar el resumen de las dos y vincularlo a las pruebas TLS del plan 1. No compartir el historial de IP, SSID, operador ni identificadores locales.
3. Excluir rutas prohibidas por política, incompatibles o caducadas. Elegir el mayor valor por orden de columnas de la tabla siguiente. Usar idénticas ofertas congeladas y codificación canónica en ambos lados. Los tiempos locales sirven para descartar una oferta caducada y reiniciar, nunca para desempatar de formas distintas.
4. Si hay empate, ordenar las huellas autenticadas de los dispositivos por bytes. Si son iguales o hay discrepancia, rechazar el intento. Acordar un único resumen con ambos roles, par de candidatos y generación antes de iniciar el listener. Si falla la dirección elegida, admitir como máximo un intento inverso acordado con ID nuevo antes de pasar a recuperación. No invertir roles sobre una conexión viva.

| Prioridad | Criterio del candidato a servidor | Ejemplo de decisión |
|---|---|---|
| 1 | Entrada probada desde origen nuevo o independiente, después retorno comprobado con el par, después entrada desconocida | Gana la evidencia de llegada al socket concreto. Una prueba realizada solo desde el origen antiguo tiene menos valor. |
| 2 | Acceso directo comprobado o concesión válida para ese puerto, después apertura por perforación | Un router que declara éxito sin tráfico de retorno no vence a una ruta comprobada. |
| 3 | Estabilidad de IP y puerto por muestras recientes, penalizando cambios y baja confianza | Usar AggregatedHits, MostUsedPort, número de muestras y cambios entre intervalos. Datos insuficientes quedan como desconocidos. |
| 4 | Menos cambios de interfaz y mayor continuidad esperada | Entre un PC estable y un móvil itinerante con alcance similar, el PC escucha y el móvil inicia. |
| 5 | Desempate determinista por huella | Mantiene la simetría cuando las dos rutas son equivalentes. |

Pasar el rol resuelto a [HandshakeHandler](../../QuicPunch/PacketHandler/HandshakeHandler.cs), [QuicPunch.cs](../../QuicPunch/QuicPunch.cs), QuicPunchConnection y [QuicPeerMultiplexer](../../QuicPunch/Multiplexer/QuicPeerMultiplexer.cs). Auditar los usos de CompareTo en PeerInfo, la paridad de SessionShortId y la apertura del stream de control. Preservar el orden criptográfico acordado y el arbitraje de conexiones simultáneas. En Tor mantener sus reglas aisladas, sin puntuarlo con telemetría WAN.

## 4. Migrar sin destruir la ruta que aún funciona

1. Ampliar [AndroidConnectionService](../../QuicPunch.AndroidProbe/AndroidConnectionService.cs) y los observadores de escritorio para distinguir red disponible, preferida, degradada y perdida. Agrupar eventos repetidos por generación. Respetar VPN, permisos LAN, redes medidas, uso de datos móviles y segundo plano. Evitar cambiar la red de todo el proceso. Si el backend no permite asociar el socket a la interfaz elegida, marcar la ruta como no verificable y evitar anunciar continuidad.
2. Dividir [NotifyNetworkChangedAsync](../../QuicPunch/QuicPunch.SessionRecovery.cs) en preparación de la nueva ruta e invalidación selectiva de la antigua. Hoy borra el mapeo, cancela negociaciones y envía un ping. Mantener la generación operativa mientras siga siendo válida. Refrescar STUN, concesiones y descubrimiento de la nueva generación en paralelo y descartar callbacks obsoletos. No bloquear la llamada esperando al router.
3. Añadir una operación nativa de cambio de dirección local con handle, generación y dirección IPv4/IPv6 válida. Restringirla a cliente WAN con handshake confirmado, migración permitida, identificadores de conexión utilizables y destino compatible. Distinguir CONNECTED de confirmación del handshake. Si el backend no expone la confirmación, tratar INVALID_STATE como no disponible o reintento acotado. Respetar la prohibición de migración del otro extremo.
4. Aplicar QUIC_PARAM_CONN_LOCAL_ADDRESS bajo control de ciclo de vida. Este código sustituye el binding activo y usa InterfaceIndex cero. No asumir selección de interfaz, conservación del binding antiguo ni reversión automática. Comprobar la dirección efectiva y la ruta usada. Si el origen anterior aún es esencial y hay dudas, preparar la conexión paralela del apartado 5 antes de tocarlo.
5. Separar LOCAL_ADDRESS_CHANGED y PEER_ADDRESS_CHANGED de la cola de datagramas. Emitir notificación propia con generación y obtener direcciones al cambiar, evitando consultar en cada vuelta de PumpAsync. Mantener la señal aunque no haya audio. Dejar la validación de ruta a MsQuic. Exigir tráfico de ida y vuelta posterior al cambio, con desafío nuevo por control fiable y progreso efectivo, antes de declarar éxito. Un evento, un envío local o SetParam correcto son insuficientes.
6. Acotar la espera con RTT observado y presupuesto restante de recuperación. Si no hay progreso, escalar a sustitución o recuperación. Evitar reintentos ilimitados y oscilaciones por fluctuaciones de calidad. En la misma conexión se conservan streams, control de flujo y autorización todavía vigente.

## 5. Conexión de sustitución simultánea

El objetivo de *make before break* es aprovechar el tiempo en que dos redes siguen disponibles. Mantener como máximo una conexión activa y una candidata por par de dispositivos y ámbito, con presupuesto global, plazo de preparación y etapa de drenaje acotados. Una vez iniciado el drenaje, posponer otra candidata o cerrar la anterior mediante una decisión explícita.

| Estado | Acciones y regla de transición |
|---|---|
| Activa | La conexión A posee la generación g. El coordinador decide entre cambio en vivo y preparación de B. |
| Preparando | Reservar B bajo el mismo bloqueo de intentos de [PeerTransport](../../QuicPunch/QuicPunch.PeerTransport.cs), con ID de sustitución, generación g+1 y transportes separados. Permitir esta excepción al intento único sin exponer B como activa. |
| Autenticada | Completar el plan 1 desde cero en B. Verificar mismo par de dispositivos y ámbito, prueba de continuidad sobre el canal de control, permisos renovados y respuesta efectiva por B. Permitir solo control de preparación. |
| Relevo | Un coordinador determinista por huella propone el cambio. Ambas partes congelan nuevas operaciones en A, acuerdan sesión, generación y últimos números aceptados. Confirmar por B con mensajes idempotentes de preparación, aceptación, compromiso y acuse. |
| Drenando | Publicar B mediante intercambio condicionado a que A y g sigan vigentes. Solo B admite operaciones nuevas tras confirmar el compromiso. A conserva únicamente las operaciones explícitamente asignadas a su drenaje. |
| Cerrada o en recuperación | Liberar A al terminar o vencer su plazo. Si B se pierde antes de comprometer, conservar A mientras sea válida. Tras un compromiso incierto, consultar estado y reconciliar antes de reanudar. Prohibir volver a g por un timeout unilateral. |

- Añadir a las reservas y mensajes de control la identidad autenticada de dispositivo, ID de sesión lógica, generación e ID de operación. Deduplicar por operación lógica incluso al cambiar de generación. Asignar un propietario de escritura por sesión. La paridad de los identificadores físicos puede variar al invertir roles. Conservar el GUID lógico y reasignar los identificadores cortos en el nuevo multiplexor.
- Tratar preparaciones cruzadas, acuses perdidos y cierres tardíos como estados normales. Elegir un solo coordinador, invalidar la candidata perdedora y hacer que el cierre de A no retire B del registro. Si no se puede determinar si una acción irreversible se ejecutó, indicar resultado incierto y no reproducirla.
- La pausa manual, revocación, retirada de permiso, salida de llamada o cambio de ámbito prevalecen sobre cualquier intento. Cancelar ambas generaciones, invalidar las intenciones y revisar autorización justo antes de publicar. Conservar el mecanismo de [SessionRecovery](../../QuicPunch/QuicPunch.SessionRecovery.cs) y la ventana configurable de [PeerTransportOptions](../../QuicPunch/PeerTransportOptions.cs), actualmente un minuto. No prolongarla con cada reintento.

| Consumidor | Qué hacer durante el relevo |
|---|---|
| Chat | Recuperar solo sesiones admitidas por el handler. Conservar ID de mensaje, orden y deduplicación. Coordinar con la bandeja de salida. |
| Voz, vídeo y pantalla | Conservar la llamada si la autorización continúa. Descartar medios antiguos, resincronizar audio, solicitar un fotograma clave y medir silencio. El control remoto se suspende al perder su autorización, se liberan teclas y botones y jamás se reproducen entradas antiguas. |
| LAN virtual y otros protocolos | Consultar SupportsSessionRecovery, capacidad de iniciar y política de entrada. Bloquear tráfico de generaciones anteriores. No asumir que recuperar la conexión autoriza el servicio. |
| Archivos y disco virtual | La migración en vivo conserva el stream. En una sustitución, dejar terminar por A si sigue disponible y la política lo permite. Si cae, usar solo las capacidades de recuperación que ya tenga el consumidor y mostrar el estado real. No copiar streams físicos a B ni reiniciar escrituras automáticamente. |

## 6. Copias de memoria, presión de colas y cierre

1. **Envío**. Retirar el ToArray por tramo de hasta 64 KiB en el puente gestionado. Pasar una vista fijada únicamente durante la llamada síncrona. Conservar la copia nativa que garantiza la validez hasta SEND_COMPLETE. Devolver el bloque exactamente una vez por error inmediato o finalización, incluida cancelación. SEND_COMPLETE libera el buffer y no acredita entrega durable.
2. **Espera de escritura**. Sustituir esperas de 5 ms por una señal de capacidad con umbrales superior e inferior. Releer el predicado al registrar la espera para evitar perder notificaciones. Despertar en envío completado, cancelación, error o cierre. No ejecutar continuaciones gestionadas ni esperar a la red dentro del callback.
3. **Recepción**. Reemplazar malloc por buffer por bloques reutilizables acotados. El límite actual de pausa de 4 MiB por stream puede multiplicarse por todas las sesiones y por dos conexiones. Añadir presupuestos por stream, conexión, par y proceso. Reservar capacidad para voz y control. Si falla una reserva parcial, nunca entregar un prefijo y volver a procesarlo como paquete completo. Diferenciar fin normal, aborto y error.
4. **Presión de retorno**. Coordinar StreamReceiveSetEnabled con el lector para que una pausa tardía no deje bloqueado un stream vacío. No descartar datos fiables. En datagramas caducados, contabilizar descarte por causa. Liberar y limpiar bloques sensibles antes de reutilizarlos entre contactos. Integrar cancelación, FIN y cierre de ambos transportes con contadores de referencias y sin dobles liberaciones.
5. **Optimización condicionada**. Posponer la retención de buffers prestados hasta que la medición final indique coste significativo. Para una entrega posterior, [recepción asíncrona de MsQuic](https://github.com/microsoft/msquic/blob/main/docs/Streams.md) con estado pendiente, memoria válida hasta StreamReceiveComplete y exactamente una finalización por recepción. Evaluar StreamProvideReceiveBuffers solo si sigue siendo necesario. Mantener la ruta segura y acotada como base.

## 7. Telemetría que permite decidir

Instrumentar el puente, el coordinador y la proyección local de estado. Añadir los contratos JSON AOT, diagnósticos y pruebas del consumidor web. Evitar una entrada de log por paquete. Usar reloj monotónico, contadores y un historial circular limitado, con identificador aleatorio efímero por intento. Excluir IP completas, identificadores persistentes, tokens, nombres de red, claves, tickets y exportadores. Sin envío externo por defecto.

- **Elección**. Rol, evidencia y desempate, familia, red medida, apertura disponible, generación, razón del rechazo y qué ajuste fue solicitado, aplicado y negociado.
- **Continuidad**. Instantes de última entrega útil por A, nueva red, inicio de intento, autenticación, primera respuesta por ruta nueva, compromiso, primera entrega útil y cierre. Clasificar cambio NAT, migración viva, sustitución, recuperación y fallo. Separar ausencia de tráfico de ausencia de conectividad.
- **Coste**. RTT, pérdida disponible, caudal útil, p50/p95 de silencio y de interrupción, bytes solapados y repetidos, duración de doble conexión, CPU, memoria nativa máxima, reservas y copias por MiB, esperas, descartes por cola, consumo móvil y batería. Diferenciar dato desconocido de valor cero.
- **Interfaz**. Mostrar «Cambiando de red», «Reconectando» o la causa real de interrupción cuando corresponda. En diagnóstico avanzado distinguir intercambio híbrido, firma de identidad, vinculación y última transición. No afirmar continuidad hasta que haya progreso.

## 8. Decisiones aplazadas

| Función | Decisión y condición para retomarla |
|---|---|
| Tickets TLS 1-RTT | **Desactivados en esta entrega**. Un ticket reutiliza un secreto de una sesión anterior en una conexión nueva. Puede reducir certificados y trabajo criptográfico, pero el handshake completo TLS 1.3 habitual ya es de un viaje de ida y vuelta. El modo PSK puede omitir certificados y no satisface la prueba de certificado mutuo fresco del plan 1. No implementar un atajo para q->validated. Solo reconsiderar con perfil de autenticación equivalente revisado, intercambio híbrido fresco, caché volátil breve por identidad y ámbito, revocación, retorno a handshake completo y beneficio medido. Mantener 0-RTT prohibido. [TLS 1.3](https://www.rfc-editor.org/rfc/rfc8446.html#section-2.2) y [QUIC TLS](https://www.rfc-editor.org/rfc/rfc9001.html). |
| Multipath QUIC | [RFC 10069](https://www.rfc-editor.org/rfc/rfc10069.html) admite varias rutas en una sola conexión. La revisión de MsQuic del proyecto carece de la integración necesaria. Retomar con soporte interoperable, dos caminos realmente utilizables, política de consumo y mediciones de conmutación. Mantener otra ruta viva puede reducir la pausa, sin garantizar que sea instantánea. |
| Selección adaptativa | BBR y CUBIC son algoritmos de congestión dentro de QUIC. Mantener la selección actual y comparar posteriormente en rutas equivalentes. Evaluar AES-GCM frente a ChaCha20-Poly1305 por CPU y batería en otra entrega. |
| Reanudación automática adicional | Dejar para un plan separado los checkpoints nuevos, la reanudación automática de transferencias y las subidas al disco virtual. Especial atención a integridad y confirmación de escrituras. |

## 9. Validación final única

Usar este bloque si se implementa el plan 2 solo. Si se hacen ambos, añadir a esta misma invocación los nombres del plan 1 sin duplicarlos y ejecutar también su cobertura web. Ampliar las suites existentes con los casos aquí descritos. Usar el runner del proyecto desde la raíz.

```powershell
./scripts/test.ps1 -Configuration Debug -Tests quic-optimizations,quic-telemetry,quic-datagrams,quic-bbr,wan-mobility,nat-pin-coordinator,port-openers,birthday-punch,lan-ports,connection-recovery,session-recovery,automatic-transport,contact-reconnect,multiplexer,voice-mobility,screenshare,resumable-files,peer-state,peer-acl,tor-privacy,vpn-policy,webui-status,aot-json
node scripts/test-web.mjs --browser --filter=DiagnosticEvents
```

| Cobertura | Criterio de aceptación |
|---|---|
| Política nativa y compatibilidad | Casos válidos, inválidos, no soportados, de aplicación parcial y de reconexión por campo. Ningún ajuste ignorado con éxito aparente. |
| Elección y conectividad | Simular eventos y ofertas en distinto orden, empates, mapeo engañoso, puerto variable, concesión vencida y cambio doble. Ambos extremos acuerdan roles complementarios y un único propietario. |
| Dispositivos reales | Windows, Linux y Android en ambos roles. Wi-Fi → 5G → Wi-Fi, sin aperturas, con PCP/NAT-PMP/UPnP, doble NAT, IPv4, IPv6, NAT64, VPN, red medida, pérdida brusca y solapamiento. Verificar que la interfaz efectiva cambia y que se mantiene el mismo handle y streams solo al migrar en vivo. |
| Relevo y permisos | Perder cada mensaje de control, duplicarlo y reordenarlo. Cerrar A y B en cada estado, revocar, pausar, colgar y superar la ventana. Cero dobles propietarios de escritura, acciones antiguas, duplicados o reaperturas tras denegación. |
| Memoria y rendimiento | Ejercitar presión de memoria, lector lento, cierre con envíos pendientes, FIN, aborto, agotamiento del pool y llamadas simultáneas. Ausencia de fugas, bloqueos y doble liberación. Mismo hash final de las transferencias completadas. |
| Comparación final | Ejecutar la base anterior aislada y la nueva con las mismas trazas y dispositivos, al menos 30 transiciones por escenario prioritario, con llamada y transferencia concurrentes. Publicar p50/p95, fallos y consumo. Exigir menos asignaciones por MiB y mejora de pausa frente a reconexión simple en escenarios con solapamiento, sin regresión relevante de audio, caudal o memoria. Si la evidencia es insuficiente, dejar el mecanismo afectado desactivado. |

Registrar por separado las pruebas reales no disponibles. Una simulación local no acredita el cambio entre Wi-Fi y un operador móvil. Activar por etapas primero la observación, después la migración y finalmente la sustitución. Permitir desactivar cada optimización sin reducir la política criptográfica del plan 1.
