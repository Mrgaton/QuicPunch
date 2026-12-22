# Propuesta: UDP solo para abrir el camino, el resto por QUIC

**Estado: diseño, sin implementar.** No describe el comportamiento actual salvo donde lo dice.

## La idea y el miedo

Hoy casi todo el control (saludos, petición de conexión, lista de compañeros, desconexión) viaja en datagramas UDP propios, y QUIC solo entra al final, para los datos. La razón para hacerlo así fue no exponer QUIC, que es mucho código (MsQuic y TLS), a cualquiera que envíe un paquete.

La propuesta conserva esa barrera: **nadie llega a QUIC sin haber llamado antes a la puerta con un paquete que se comprueba barato**. Lo que cambia es que, pasada la puerta, la conversación la llevan TLS y QUIC en lugar de un protocolo propio.

## Qué hay hoy

| Pieza | Qué resuelve a mano | Ya lo hace QUIC |
| --- | --- | --- |
| `Interrogation`, `Hello` firmados (con certificado: varios KB) | Identidad y presencia | Autenticación mutua de TLS |
| [`ControlExchange`](../../QuicPunch/Security/ControlExchange.cs) | Fragmentos, reensamblado, prueba de retorno, límites por origen | Fragmentación, validación de dirección, límite de amplificación |
| `Handshake` (pedir, aceptar, rechazar) con reintentos | Fiabilidad y repeticiones | Flujos fiables |
| `QuicReady`, `Disconnect`, `Ack` (lista de compañeros) | Avisos sueltos firmados | Flujos y cierre de conexión |

Dos datos que condicionan el diseño:

- La barrera actual es más fina de lo que parece. El túnel principal se acepta sin confianza previa (las aplicaciones quedan bloqueadas), así que cualquier identidad que complete un saludo firmado ya puede conseguir un escucha MsQuic, dentro de las plazas limitadas.
- Ya existe un secreto por contacto, el de «reunión» ([`PqIdentity.Reunion`](../../QuicPunch/Helpers/PqIdentity.Reunion.cs)): 32 bytes que se entregan dentro del canal cifrado, caducan a los 7 días y hoy solo sirven de filtro previo.

## Diseño

```text
1. Llamada   UDP, un datagrama, puerto de control     ¿puedo contestar a esto?
2. Respuesta UDP, un datagrama, no mayor que la llamada
3. Perforar  UDP, paquetes con MAC en el puerto de datos (como hoy)
4. QUIC      escucha solo para este intento, con la identidad esperada fijada
   flujo 0   autenticación → petición → aceptar o rechazar
   después   aplicaciones, solo si el flujo 0 terminó bien
```

### La llamada

Un datagrama de 1232 bytes como máximo, para que no se fragmente ni haga falta reensamblar. Lleva la huella de quien llama, su oferta de ruta, el puerto de datos, un número de un solo uso y un MAC o cifrado autenticado. No lleva nombre, certificado ni lista de direcciones: la dirección de origen ya se ve en el paquete.

Hay tres llaves, de más fuerte a más abierta:

| Llave | Cuándo | Coste de rechazar un paquete falso | Tamaño |
| --- | --- | --- | --- |
| Secreto de reunión | Contacto ya conocido | Un HMAC | unos 150 bytes |
| Secreto de la invitación (nuevo: 16 bytes en el token) | Primera vez con un código | Un HMAC | unos 150 bytes |
| Cifrado ML-KEM-768 a la clave pública anunciada | Descubrimiento, solo si el usuario permite ser descubierto (la clave habría que anunciarla) | Una desencapsulación | 1088 bytes más unos 120 |

Sin una llave válida no se contesta nada. Hoy, en cambio, cualquiera que sepa la dirección y firme un saludo recibe respuesta.

La llamada **no autentica a quien llama**, y no debe intentarlo: solo compra un intento de perforación y un escucha que únicamente admitirá el certificado anunciado. La identidad la demuestra TLS, como hoy en la conexión de datos.

Con la tercera variante caben muy pocos bytes: las rutas adicionales van en la respuesta o se aprenden al perforar. Si al implementarlo no cabe, se usan dos datagramas fijos, nunca un reensamblado genérico.

### Repeticiones y relojes

La respuesta incluye un reto y el que llama lo devuelve en el primer paquete de perforación. El receptor guarda los números ya vistos durante un minuto. Así la llamada no depende de que los relojes coincidan, que hoy es una causa de fallo.

### El flujo 0

Ya es el lugar donde [`PeerAuthentication`](../../QuicPunch/Security/PeerAuthentication.cs) autentica antes de admitir nada. Se amplía con mensajes de tamaño máximo fijo: petición, respuesta, cambio de ruta, lista de compañeros (se conserva la función) y despedida. Rechazar es cerrar la conexión con un código.

Se usa una sola conexión QUIC. La alternativa, un ALPN aparte para el control que no tenga forma de abrir aplicaciones, separa mejor pero duplica perforación y establecimiento. Se elegiría si la revisión del punto anterior no convence.

## Los miedos, uno a uno

| Riesgo | Respuesta |
| --- | --- |
| Un desconocido ataca MsQuic o TLS | No hay escucha hasta que la llamada pasa. Con las dos primeras llaves es más estricto que hoy. Con descubrimiento abierto es parecido a hoy, porque cualquiera puede fabricar esa llamada, así que mantiene las plazas limitadas y un tope de intentos por origen. |
| Una conexión a medias abre aplicaciones | Los flujos de aplicación se rechazan hasta que el flujo 0 autoriza. Hace falta una prueba por cada forma de saltárselo (flujo adelantado, datagrama adelantado, cierre a medias). |
| Uso como amplificador | La respuesta nunca es mayor que la llamada, y sin llave no hay respuesta. |
| Mensajes repetidos | Números de un solo uso y reto de vuelta. |
| Secreto de reunión filtrado o perdido | No da acceso: solo permite molestar con intentos. Perderlo obliga a usar otra llave. |
| La llamada a clave pública no tiene secreto hacia delante | Quien robe la clave del receptor puede leer llamadas antiguas (quién y desde dónde). Hoy eso viaja sin cifrar. |
| Volver al protocolo antiguo a la fuerza | Un contacto que ya habló el nuevo queda marcado y no se le acepta el antiguo. |

## Lo que se queda en UDP

STUN, el anuncio de red local (necesita multidifusión; pasa a ser pequeño y sin certificado), la llamada, su respuesta y la perforación. Tor no cambia: ya lleva el control por su propio canal.

## Lo que hay que medir antes de decidir

- **Tiempo de conexión.** Llamada, perforación y TLS con certificados poscuánticos. El primer vuelo del servidor puede superar tres veces lo recibido, y entonces QUIC añade una ida y vuelta hasta validar la dirección.
- **Redes con pérdidas y NAT simétrico.** Comparar con las suites actuales antes y después.
- **Puerto.** El escucha usa el puerto de datos recién perforado, como hoy. Atender la llamada en ese mismo puerto ahorraría una perforación, pero MsQuic es dueño del socket y no deja filtrar antes; queda descartado de entrada.

## Orden de trabajo

Cada fase convive con el protocolo actual y se activa solo si los dos anuncian que la entienden.

1. Llamada con secreto de reunión, solo para contactos conocidos. No cambia el primer contacto.
2. Petición, desconexión, cambio de ruta y lista de compañeros por el flujo 0 en esas conexiones.
3. Secreto en la invitación.
4. Llamada con ML-KEM para descubrimiento.
5. Tras unas versiones, retirar el control UDP antiguo y `ControlExchange`.

La fase 1 sola ya permite comprobar el diseño con poco riesgo: si no convence, se quita sin haber tocado el primer contacto.

## Decisiones pendientes

- ¿Una conexión con estados o dos ALPN?
- ¿Se puede seguir apareciendo a desconocidos sin que ellos lleguen a QUIC hasta que los aceptes? Sería más estricto que hoy, a cambio de no poder verificar su certificado antes de decidir.
- ¿Cuánto debe durar el secreto de reunión? Con 7 días, dos equipos que no coinciden en una semana vuelven a la llave de invitación o de descubrimiento.
