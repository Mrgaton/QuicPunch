# Movilidad QUIC · Implementación y criterios de activación

El [plan de movilidad](plan-2-movilidad-quic-2026-12-16.md) depende de la [identidad v2](estado-fase-1-identidad-2026-12-16.md). El cambio de ruta y la sustitución en paralelo son experimentales. Permanecen deshabilitados por defecto en PeerTransportOptions. Mantener ambas opciones apagadas si faltan mediciones de dispositivos o persisten fallos de seguridad o recuperación. No activar 0-RTT, tickets, multipath ni reanudaciones adicionales de escritura.

## Política y contrato

La política de arranque se fija antes de abrir el listener o iniciar el cliente. NativePolicy usa versión 2, tamaño y máscara 0xffff. El puente vuelve a leer los ajustes efectivos y rechaza una configuración inicial incoherente. El catálogo corresponde a la [cabecera fijada de MsQuic](https://github.com/microsoft/msquic/blob/d9c912419f6e80f2ace5e8aa64ac2fd7fd831e9d/src/inc/msquic.h).

| Campos | Unidad y límites | Aplicación |
|---|---|---|
| MTU mínima y máxima | bytes, 1248 a 65527 en orden creciente | Configuración inicial. Confirmar el límite efectivo del proveedor. |
| Temporizador y sondas DPLPMTUD | microsegundos positivos y 1 a 255 sondas | Ajuste de conexión con lectura posterior |
| Ventanas de conexión y stream | bytes positivos, stream potencia de dos desde 65536 | Ajuste con lectura posterior. La ventana anunciada a un extremo no se retrae. |
| Ventana inicial, keepalive | paquetes positivos y milisegundos, cero desactiva keepalive | Inicial para ventana, modificable para keepalive |
| Migración, recepción de datagramas, GREASE, buffers de envío, ECN, pacing | booleanos | Inicial por rol. La capacidad del par y la ruta se miden por separado. |
| BBR, CUBIC, HyStart | HyStart únicamente para CUBIC | Inicial |
| Planificación, DSCP, prioridad | FIFO o circular, 0 a 63, 0 a 65535 | Lectura en conexión o stream según corresponda |

## Decisiones de ruta

Las ofertas firmadas llevan puerto, familias, evidencia, estabilidad cuantizada, antigüedad de ruta, generación, huella de candidatos, permiso de migración, inversión y predecesora. La fecha y el ID del intento se toman del marco firmado. La elección da prioridad a retorno, concesión del socket, estabilidad, continuidad y huella de dispositivo. STUN solo aporta indicios de estabilidad. La primera negociación deja la entrada desconocida cuando no hay una prueba independiente. El acuerdo se incorpora al MAC de las sondas y al mensaje firmado del stream de autenticación. Tor mantiene la elección independiente por huellas.

La migración en vivo usa el cambio de dirección local de un cliente WAN conforme a la [sección 9 de RFC 9000](https://www.rfc-editor.org/rfc/rfc9000.html#section-9). Un parche al proveedor comprueba confirmación, permiso remoto y CID. Se exige el destino de la misma familia, dirección efectiva y respuesta correlacionada posterior. La selección por dirección de origen no garantiza la interfaz física frente a reglas de VPN. La sustitución en paralelo requiere autorización explícita en redes medidas y se omite la movilidad opcional con VPN detectada. El cambio de dirección del par tiene una señal independiente del flujo multimedia.

Desde el 21 de diciembre de 2026 el cliente solo migra si el servidor acordado tiene un puerto abierto en el router con dirección externa pública (IPv4, sin doble NAT ni CGNAT). En los demás casos pasa a la recuperación sin esperar. Antes de moverse, el puente cambia el CID como exige la sección 9.5. Las redes medidas ya no impiden migrar: la recuperación usaría esa misma red.

Con solapamiento la huella de dispositivo superior inicia B. La otra parte puede solicitarlo en el control de A. Cada nodo limita la reserva por contacto y el número total. B acredita identidad, dispositivo, generación, intento anterior y ámbito mediante una autenticación nueva. Antes de publicar B, A confirma actividad y congela nuevas operaciones. En el control fiable de B se comparan las sesiones y se intercambian preparación, aceptación, compromiso, acuse y dos confirmaciones. Un fallo previo libera la reserva y descongela A. Un compromiso incierto cierra los transportes afectados y conserva la recuperación autorizada. Queda por demostrar la reconciliación ante pérdida en el último acuse. La publicación condicionada protege frente a cierres tardíos.

La recuperación de chat y voz usa el identificador de sesión y el registro de permisos existente. Las sesiones sin recuperación drenan en A hasta el límite. No se repiten entradas ni escrituras pendientes. La recepción del flujo fiable acepta el prefijo que cabe hasta 4 MiB y, si queda parte pendiente, reanuda por debajo de 2 MiB. El techo por stream es 4 MiB por sentido. La reserva conjunta usa 32 MiB por conexión, 64 MiB por grupo de huellas y 256 MiB por proceso. Los contactos que comparten el primer octeto comparten presupuesto. Se reserva margen para control. Al agotar el límite duro se aborta el stream. La caché de recepción conserva hasta 2 MiB de bloques limpios de 16 KiB.

## Validación

### Cambio de dirección real, 21 de diciembre de 2026

| Caso | Resultado |
|---|---|
| Linux, desaparece la dirección antigua, servidor accesible | 2,7 a 3,6 ms, misma conexión, CID nuevo y 2 MiB intactos en un stream ya abierto |
| Linux, servidor tras un cortafuegos cerrado | Se abandona a los 755 a 780 ms |
| Windows, dos direcciones IPv6 del mismo adaptador | 2,5 ms con las mismas comprobaciones |

Son redes de laboratorio sin latencia. Falta medir el paso de Wi-Fi a red móvil en dispositivos, un router UPnP real y la reacción completa entre dos nodos. Por eso la migración sigue apagada por defecto.

La [validación conjunta](validacion-identidad-movilidad-2026-12-17.md) detalla las comprobaciones locales de las dos fases.

El diagnóstico local guarda 64 eventos sin extremos ni claves. Los percentiles miden duración de cambios completados. No miden silencio audible. La memoria refleja las reservas de carga útil del puente. Aún se necesita instrumentación externa para atribuir energía, tráfico móvil y CPU al dispositivo y ensayar las 30 transiciones por escenario. La matriz requiere Windows, Linux y Android con Wi-Fi y red móvil, cruces entre roles, NAT, pérdida y revocación durante el cambio. Las pruebas locales de ofertas, permisos, ABI, presión y representación web solo cubren una parte de esa matriz.
