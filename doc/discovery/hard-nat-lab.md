# NAT difícil en los dos lados: laboratorio y resultados

[`QuicPunch.NatLab`](../../QuicPunch.NatLab) abre caminos entre dos NAT difíciles sin tocar la red del equipo: dos identidades de Cloudflare WARP, que cambian de puerto con cada destino, y una conexión de datos móviles, que cambia de IP. **QuicNet ya usa la [apertura en dos pasos](../core/connection-and-holepunch.md#opening-a-path-in-two-steps); lo demás sigue siendo un laboratorio.** Medido el 1 de enero de 2027 desde una sola red fija, un solo operador móvil y dos IP de WARP compartidas por las dos identidades.

## La idea

Dos NAT de este tipo se encuentran cuando el puerto que A estrena hacia `B:q` es `p` y el que B estrena hacia `A:p` es `q`. Con `m` y `n` asignaciones nuevas y `Na`, `Nb` puertos posibles, las parejas esperadas son

> `m · n / (Na · Nb)`

Ninguna forma de ordenar los envíos mejora ese número. Lo que sí se puede cambiar:

1. **Reducir `N`.** Un NAT rara vez reparte entre los 64 512 puertos: se aprende con STUN dónde caen y se busca solo ahí.
2. **Saturar en vez de sortear.** Cada lado dirige todos sus sockets a *un* puerto del otro. Como el NAT no repite puerto hacia un mismo destino, tras `N` asignaciones están todos ocupados y el acierto deja de depender de la suerte (el cumpleaños se queda en el 63 % con el mismo gasto).
3. **No gastar de más.** El recurso escaso son las asignaciones *nuevas*. Quien abre segundo atraviesa con su primer paquete.

## Cómo es el NAT de WARP

| Medida | Resultado |
| --- | --- |
| Filtrado | Exacto por IP y puerto |
| Modo **bloque** (cerca de la mitad de las sesiones) | Una IP y 512 puertos seguidos, alineados a 512 |
| Modo **disperso** (el resto) | Dos IP y más de 100 bloques de 512: cambian IP y puerto con cada destino |
| Dentro de un bloque | Al azar, sin repetir hacia el mismo destino |
| Flujos nuevos | A 250/s entran casi todos; a 1000/s, unos 85/s. Insistir más rápido empeora |
| Ráfaga tras una pausa | 200 de 200 en 120 ms |
| Asignación sin respuesta | Sigue viva a los 22 s |
| Avisos ICMP por TTL agotado | Ninguno: no se puede averiguar así el puerto propio |

**El modo disperso sigue un reloj.** El bloque preferido depende del instante dentro de un ciclo de unos 4,096 s. Aprendidos dos ciclos, de media entre el 25 % y el 35 % de una ráfaga cae en el bloque previsto, frente al 1 % al azar. Dentro del bloque el puerto sigue siendo impredecible.

## Resultados reales

Los dos lados detrás de WARP. Las sesiones son nuevas en cada intento (cada dos en el cumpleaños clásico), a 250 flujos por segundo y lado o, por fase, en ráfagas de 200.

| Caso | Método | Conecta | Tiempo |
| --- | --- | --- | --- |
| Bloque y bloque | Cumpleaños clásico en todo el espacio | 0 de 6 | 6 s de límite |
| Bloque y bloque | **Saturar el bloque** | **13 de 13** | mediana 1,2 s, peor 2,1 s (techo teórico, 2,05 s más el viaje) |
| Disperso y disperso | **Ráfagas por fase** | **6 de 12** | de 2,4 a 13,7 s; límite de 29 s, más 8 s de aprendizaje |

Con los mismos flujos repartidos al azar, el caso disperso se abriría en torno al 1 % de las veces (calculado, no medido).

El camino de bloque y bloque dio un RTT de unos 30 ms y ninguna pérdida a 3,2 Mbit/s por sentido, y aguantó 90 s sin perder paquetes. El túnel va dentro de TCP, que oculta pérdidas: estas cifras no describen una red móvil.

Preparar la sesión aparte: abrir, aprender y volver a abrir hasta que toca un bloque costó de 1,1 a 15,5 s. Volver a abrir es propio de WARP; en una red móvil equivaldría a reconectar los datos.

## Datos móviles

Un teléfono compartiendo datos por USB. Es un caso real de «solo cambia la IP»:

| Medida | Resultado |
| --- | --- |
| Puerto público | El mismo que el local (347 de 349) |
| IP de salida | Una de 8, decidida **solo por la IP de destino**: abrir más sockets no la cambia |
| Cómo se elige | Función lineal (XOR de bits) de la IP de destino. Con 56 respuestas de STUN se aprende, y acierta cerca del 99 % de los destinos nuevos |
| Filtrado | Estricto: nada entra sin haber salido antes hacia esa IP y ese puerto |

Por eso la IP que enseña STUN casi nunca vale para el otro lado: apuntando a ella conectó 0 de 8. Calculando la salida hacia la IP del otro, 8 de 8; enviando a las 8 salidas a la vez, también 8 de 8.

### Abrir no basta: dos fallos que dejan el camino mudo

**1. El operador corta la subida si la respuesta llega demasiado pronto.** Si el móvil ha enviado un solo paquete cuando le contestan, los siguientes dejan de salir de la red del operador; la bajada sigue. Ese par de puertos no se recupera insistiendo, ni 25 s después. Ocurrió hacia casa y hacia cerca de un tercio de los servidores de STUN; desde la línea fija, con ninguno. **Depende del grupo de IP que toque:** tras reconectar los datos, con otras 8 IP de salida, un solo paquete hacia casa sobrevivió 4 de 4 veces. Caminos vivos hacia casa, de 12, según los paquetes enviados juntos y lo que tarda la respuesta:

| Paquetes juntos | 0 ms | 25 ms | 50 ms | 100 ms | 200 ms | 400 ms |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | 0 | 0 | 0 | 0 | 0 | 0 |
| 2 | 2 | 8 | 3 | 3 | 4 | 3 |
| 4 | 7 | 9 | 9 | 5 | 10 | 11 |
| **8** | 9 | **12** | **12** | **12** | **12** | 10 |
| 16 | 9 | 12 | 12 | 12 | 11 | 12 |
| 32 | 7 | 12 | 12 | 12 | 12 | 12 |

El remedio es **abrir con 8 paquetes juntos y que el otro lado espere 50 ms antes de contestar**.

**2. Llamar antes de que el otro haya abierto estropea su puerto.** Si el paquete del móvil llega al router de casa antes de que casa envíe el suyo, no conecta aunque los dos sigan insistiendo: 1 de 30 con casa 40 u 80 ms más tarde, frente a 29 de 30 a la vez o antes. Encaja con un router que reserva ese puerto para la visita y da otro a casa, aunque no se ha comprobado dentro del router. El remedio es que la primera salva lleve **TTL 5 o 6**: abre el NAT del operador y caduca antes de llegar a casa. Con ella, 30 de 30 con casa 80 ms más tarde.

### Resultados

«Vivo» quiere decir que el camino sigue llevando datos en los dos sentidos después de abrirse.

| Caso | Método | Abren | Vivos | Tiempo (mediana) |
| --- | --- | --- | --- | --- |
| Móvil y casa | Un paquete y respuesta inmediata | 14 de 14 | **0 de 14** | 41–50 ms |
| Móvil y casa | Salva de 8 | 14 de 14 | 10 de 14 | 40–42 ms |
| Móvil y casa | **Salva de 8 y espera de 50 ms** | 14 de 14 | **14 de 14** | 92 ms |
| Móvil y casa, sin coordinar el inicio (±60 ms) | Ritmo de la app, imitado | 18 de 24 | **0 de 24** | — |
| Igual | Salva de 8 y espera | 17 de 24 | 17 de 24 | — |
| Móvil y WARP en bloque | IP calculada y sondeo del bloque | 8 de 8 | 8 de 8 | 133 ms |
| Móvil y WARP disperso | IP calculada y sondeo de todos los puertos | 5 de 5 | 5 de 5 | 0,93 s |
| Móvil y móvil, mismo operador | Malla de las 8 salidas | 15 de 16 | 14 de 16 | — |

- El **ritmo de la app** es el de `SendLoopAsync` (tres sondas cada 25 ms y luego cada 125 ms, con respuesta inmediata), imitado en una prueba aparte y apuntando ya a la IP correcta. La app de verdad sale mejor parada que la imitación: solo elige un camino cuando vuelve algo enviado después de oír al otro, así que descarta los muertos y pasa a buscar puertos.
- **Hacia WARP la salva no hace falta**, y en modo disperso duplica el tiempo porque gasta ocho paquetes por puerto. Conviene solo cuando se conoce el puerto del otro. En tandas anteriores con WARP en bloque murieron algunos caminos (entre 0 y 2 por tanda), así que hay que comprobar que el camino sigue vivo antes de darlo por bueno.
- **Móvil con móvil** se probó con dos sockets del mismo teléfono, que salen y vuelven a entrar por las IP públicas. Solo funcionan las parejas de salidas que se eligen mutuamente, y la regla predijo exactamente las dos que aparecieron. Dos teléfonos distintos pueden caer en otro reparto: falta probarlo.
- Con **dos operadores distintos** de 8 salidas cada uno, existe una pareja válida cerca del 68 % de las veces (calculado, suponiendo una regla del mismo tipo). Si no existe, solo cambiar de IP —reconectar los datos— da otra oportunidad.

### La app completa, antes y después

Dos nodos con el código de QuicNet, QUIC incluido, uno por los datos móviles y otro por la línea de casa (`scripts/test-nat-live.sh`). Tiempo desde que han empezado los dos hasta tener el camino:

| Inicio | Versión | Conectan | Con búsqueda de puertos | Tiempos (s) |
| --- | --- | --- | --- | --- |
| Casa 130 ms después | Antes | 6 de 6 | 4 | 0,8 · 1,7 · 6,2 · 6,6 · 6,8 · 7,0 |
| Casa 130 ms después | **Ahora** | 6 de 6 | **0** | 0,5 · 0,5 · 0,6 · 0,6 · 1,5 · 2,8 |
| Casa 80 ms después | Antes / ahora | 3 de 3 / 4 de 4 | 0 / 0 | mediana 0,8 / 0,7 |
| A la vez | Antes / ahora | 4 de 4 / 4 de 4 | 0 / 0 | 0,6–1,1 / 0,6–0,9 |

Esas pruebas se hicieron con el grupo de IP que no corta la subida. El corte se comprobó con NAT de Linux reales que lo imitan (`scripts/test-nat-lab.sh … cut`): antes no conectaba en 15 s y ahora conecta en 0,3–1,4 s. Basta con que esté actualizado el lado del móvil. Una tanda anterior, con el enlace móvil a 1,5 s de retardo y un 20 % de pérdidas, falló cerca de la mitad de las veces con las dos versiones y no cuenta.

Un solo operador, zona y día: la regla y los dos cortes pueden ser distintos en otra red.

## Otros tipos de NAT, simulados

`natlab simulate`, 2000 repeticiones por fila. Salvo la IP dinámica, medida arriba en un operador, **falta comprobarlos en redes reales**.

| Caso | Método | Conecta | Paquetes (mediana) |
| --- | --- | --- | --- |
| Solo cambia la IP en los dos, 4 IP | Un socket hacia una sola IP | 6,5 % | 2 |
| Igual | **Malla:** cada socket a todas las IP, 4 sockets | 99,7 % | 6 |
| Igual, si la IP depende solo del destino | Malla, 8 sockets | 78 % | 6 |
| Puerto fijo contra puerto variable, bloque de 512 | 256 sockets y sondeo de todo el espacio | 98,7 % | 403 |
| Igual | **Sondeo solo del bloque** | 100 % | 38 |
| Puerto variable en los dos, bloque de 2048 | Saturar / cumpleaños en el bloque | 95 % / 62 % | 2812 / 2475 |
| Puerto variable en los dos, bloque de 4096 | Saturar / cumpleaños en el bloque | 22 % / 22 % | — |
| IP y puerto variables, 2 IP con 512 puertos | Saturar | 100 % | 1428 |
| Sin saber el bloque | Cumpleaños | 0,1 % | — |

- **Solo IP dinámica** es barato: el puerto se conoce, y basta con que las dos IP elegidas coincidan. Con un socket hay un punto fijo cerca del 70 % de las veces. Cada socket más solo lo vuelve a intentar si el operador tiene en cuenta el socket; el medido no lo hace.
- **Puerto de verdad aleatorio en los dos lados** sigue sin solución práctica: harían falta unas 64 000 asignaciones por lado, más de cuatro minutos a 250/s. Ahí corresponde IPv6, un relé o Tor.

## Lo que no está resuelto

- Entre dos sesiones dispersas aparecen cerca de la cuarta parte de las parejas previstas, y varias se oyen en un solo sentido. La predicción hacia Internet sí se cumple, también hacia un servidor de Cloudflare. La causa no está identificada; puede ser el reparto interno entre sus servidores.
- El ciclo de 4,096 s es de WARP y puede cambiar sin aviso. Lo que se puede llevar a otras redes es el método: medir si hay bloque o reloj, y usarlo solo si aparece.
- No se sabe qué equipo del operador corta la subida ni por qué solo hacia algunos destinos. Los paquetes dejan de verse a partir del tercer o cuarto salto.
- No se ha medido ningún operador que cambie también el puerto, ni dos teléfonos entre sí.

## Cómo repetirlo

```bash
dotnet run --project QuicPunch.NatLab -c Release -- register
```

Crea dos identidades anónimas y acepta por el usuario las [condiciones de Cloudflare](https://www.cloudflare.com/application/terms/). Contienen claves privadas: quedan en `QuicNet/warp/lab-a.json` y `lab-b.json`, en la carpeta de datos local y con lectura solo para el usuario. Sin argumentos se listan las demás órdenes; las principales son `connect`, `phase`, `clock` y `simulate`, y para datos móviles `exit-rule`, `mobile-home` y `mobile-warp`, con el nombre de la interfaz. `a@wlan0` lleva el túnel de WARP por esa interfaz, para no gastar datos móviles.

Al comparar métodos, cada intento debe contar solo sus propios flujos. Las asignaciones de los anteriores siguen abiertas y ayudan al siguiente: sin separarlas, las primeras pruebas parecían tres veces más rápidas. Con datos móviles pasa lo contrario: un par de puertos cortado sigue cortado en la ejecución siguiente, así que los puertos se eligen al azar.

Las pruebas de la tabla de paquetes, del orden de inicio, del ritmo de la app y de móvil con móvil se hicieron con programas desechables; `mobile-home` repite lo principal.

## Para llevarlo a QuicNet

Por orden de beneficio:

1. **Hecho:** abrir con salva, TTL corto y espera antes de contestar, en [`QuicPunchConnection.Opening.cs`](../../QuicPunch/QuicPunchConnection.Opening.cs).
2. **Salva también en la búsqueda de puertos.** Sus sockets abren con un paquete cada uno, así que en un operador que corta la subida no sirven. Ocho por socket serían unos 2000 paquetes por turno: hay que medir antes si compensa.
3. **Enviar a todas las IP de salida** del otro lado, o solo a la calculada si se ha aprendido la regla. Con 8 IP la malla cuesta 8 paquetes y no necesita aprender nada.
4. Anunciar en la oferta de ruta, de forma compatible con versiones anteriores, las IP de salida y el bloque aprendidos **en el socket de datos**.
5. En [`SearchPortsAsync`](../../QuicPunch/QuicPunchConnection.Birthday.cs), elegir según los dos anuncios: malla, sondeo del bloque o saturación. Sin bloque conocido, lo de ahora.
6. Mantener abiertos los sockets entre turnos. Hoy se cierran cada 4,5 s y se pierden las parejas acumuladas.
7. Limitar las asignaciones nuevas a unas 250 por segundo.
