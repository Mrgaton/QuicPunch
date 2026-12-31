# Varias conexiones a internet a la vez

Una conexión entre dos equipos puede usar a la vez la Wi‑Fi, el cable y los datos móviles de cada uno. Si una red se corta, incluso sin aviso, la misma conexión sigue por otra: no se abre otra conexión ni se cierran las llamadas, los archivos o las sesiones abiertas.

MsQuic no tiene QUIC Multipath: la propuesta ([microsoft/msquic#4724](https://github.com/microsoft/msquic/pull/4724)) sigue abierta, es experimental y no está en ninguna versión ni en `main`. QuicPunch lo resuelve por debajo de QUIC, en [`MultipathLink`](../../QuicPunch/Multipath/MultipathLink.cs).

## Cómo funciona

- MsQuic habla solo en loopback con `MultipathLink`, que tiene los sockets de red y lleva los paquetes, ya cifrados por QUIC, por el camino elegido. QUIC no ve ningún cambio de dirección.
- Los paquetes de QUIC viajan sin añadidos, salvo mientras se reparte un tráfico grande entre dos redes.
- Cada extremo anuncia en los sondeos del *hole punching* si lo admite y si gana algo con ello (`PathSupport`): un móvil siempre, un ordenador cuando tiene dos salidas o más. Se usa cuando los dos lo admiten y al menos uno gana. Dos ordenadores con una sola salida conectan como antes, y una versión anterior no nota el anuncio.
- Con la conexión autenticada, cada equipo abre un socket por cada red, averigua su dirección pública y la envía al otro. Se prueban todas las parejas posibles.
- Los mensajes de control van cifrados con una clave de ese intento. Una dirección solo recibe tráfico después de responder a su propio desafío, así que repetir o falsificar un paquete no desvía la conexión.

## Qué camino se usa

Hay un camino principal y los demás quedan comprobados y listos. Lo que se hace con ellos depende del tráfico.

| Situación | Qué hace |
| --- | --- |
| Todo funciona | Prefiere una red que no sea de datos móviles y, a igualdad, la de respuesta más rápida y regular |
| Tráfico ligero: voz, control remoto, mensajes | Lo envía también por la reserva. QUIC se queda con la copia que llega primero, así que un corte no se nota |
| Tráfico grande: un archivo | Llena el camino principal y lo que no cabe sale por otra red |
| El camino calla más de lo normal (60 ms o más, según la latencia) | Le pregunta directamente |
| Sigue callado el doble de ese tiempo | Reenvía por la reserva lo que quedó sin respuesta y lo duplica todo; cambia si pasan otros 150 ms o más |
| El sistema rechaza el envío | Cambia en ese mismo paquete |
| Una red falla tres veces seguidas | La deja, aunque la otra sea más lenta o de datos móviles, y no vuelve hasta que está en calma |
| Vuelve la red preferida | Regresa a ella tras unos segundos estable, sin interrupción |

El que escucha decide el camino preferido y el que conecta lo sigue, para que los dos usen el mismo.

## Tráfico ligero por dos redes

Con menos de 250 KB por segundo se copia todo; por encima, solo los paquetes pequeños. Si la reserva son datos móviles el límite baja a 50 KB por segundo y sentido, y no se copia nada con la conexión en reposo ni las confirmaciones de un archivo. `PeerTransportOptions.MirrorLightTraffic = false` lo desactiva.

## Suma de velocidad

Está en [`MultipathLink.Aggregation.cs`](../../QuicPunch/Multipath/MultipathLink.Aggregation.cs) y se aplica a partir de 250 KB por segundo.

- Cada paquete lleva 12 bytes más, cifrados, con su número. El receptor los entrega en orden: QUIC tomaría por perdido un paquete adelantado y reduciría la velocidad. El tamaño de los paquetes ya cuenta con esos bytes.
- El receptor informa cada 10 ms de lo que llega por cada camino. Con eso se estima cuánto admite cada uno. Lo que no cabe en ninguno espera en el enlace, no en la cola del router.
- La segunda red no se usa si su retardo supera el triple del de la principal más 30 ms, ni si aporta menos del 8 %. En una llamada se exige una diferencia de 20 ms como mucho, porque cada paquete espera al camino más lento.
- Si una de las dos calla, lo que llevaba se reenvía por la otra.
- **Los datos móviles no se usan para sumar** salvo que su dueño active Ajustes → Conexión → «Sumar los datos móviles en archivos grandes» (`PeerTransportOptions.AggregateMobileData`). Desactivado, siguen conectados y comprobados como reserva, y un archivo solo va por ellos si no queda otra red. El cambio se aplica también a las conexiones abiertas (`SetAggregateMobileData`). Si los dos equipos tienen datos móviles, cada uno decide sobre los suyos. `AggregateNetworks = false` desactiva la suma por completo.

Con varias redes en los dos extremos se comprueban todas las combinaciones, por ejemplo cuatro si cada uno tiene Wi‑Fi y datos móviles. Al sumar se eligen primero las que no comparten red con la principal, y se descartan las que usan dos redes ya ocupadas.

Medido en Linux con interfaces reales y velocidad limitada, una subida de 30 segundos:

| Red principal | Segunda red | Solo la principal | Las dos |
| --- | --- | --- | --- |
| 20 Mb/s, 30 ms | 10 Mb/s, 50 ms | 18 Mb/s | 27 Mb/s |
| 10 Mb/s, 30 ms | 40 Mb/s, 50 ms | 9 Mb/s | 45 Mb/s |
| 50 Mb/s, 20 ms | 20 Mb/s, 80 ms | 46 Mb/s | 62 Mb/s |
| 50 Mb/s, 20 ms | 2 Mb/s, 50 ms | 44 Mb/s | 46 Mb/s, sin usar la segunda |

### De dónde salen las ideas

- La copia por todas las redes es el sistema de [engarde](https://github.com/porech/engarde) para WireGuard y el modo redundante de [Speedify](https://support.speedify.com/article/242-redundant-mode). Aquí se limita al tráfico ligero porque multiplica los datos.
- El reenvío de lo que quedó sin respuesta es de [XLINK](https://conferences.sigcomm.org/sigcomm/2021/files/papers/3452296.3472893.pdf), que también midió que repartir sin más puede ir más lento que una sola red.
- La necesidad de reordenar y su precio, la latencia del enlace peor, son los que documenta [MLVPN](https://mlvpn.readthedocs.io/en/latest/what_is_mlvpn.html).

## Redes de cada equipo

`QuicPunch.NetworkUplinks` devuelve las redes disponibles.

- **Windows y Linux** leen sus interfaces con salida a internet. Se descartan las virtuales. Si la salida principal es una VPN no se usa ninguna red adicional, para no enviar tráfico fuera de ella.
- **Android** ([`AndroidUplinks`](../../QuicNet.AndroidApp/AndroidUplinks.cs)) apaga los datos móviles mientras hay Wi‑Fi, salvo que una aplicación los pida. QuicNet los pide solo mientras alguna conexión usa varios caminos (`UplinksNeeded`) y los suelta al terminar. Necesita el permiso `CHANGE_NETWORK_STATE`. Con una VPN activa no se usan redes adicionales.
- En modo solo Tor no se abre ningún socket directo.

`PeerTransportOptions.EnableMultipath = false` lo desactiva.

## Coste y límites

- Mantener la reserva cuesta un mensaje de 331 bytes en cada sentido cada 15 a 30 segundos.
- Cada paquete pasa una vez más por el sistema y los paquetes son de 1220 bytes. En loopback se midieron 1,6 Gb/s, frente a 3,8 Gb/s sin el enlace. Solo se nota en redes de más de 1 Gb/s.
- Si la operadora y el router no permiten llegar por datos móviles (CGNAT simétrico, sin IPv6 ni puerto abierto), ese camino no se verifica y no hay reserva.
- La conexión inicial necesita al menos un camino que funcione. Los demás se añaden después.

## Comprobación

`--test-multipath` corta redes sobre loopback con los dos papeles y entre dos nodos completos. `bash scripts/test-multipath.sh <QuicPunchTests.dll>` lo repite en Linux o WSL con interfaces reales: Wi‑Fi que deja de entregar paquetes, Wi‑Fi que vuelve e interfaz que desaparece. Con un corte sin aviso, una llamada no lo nota y un archivo se detiene unos 140 ms. `QP_LAB_TRANSFER=both` (o `one`) mide en ese mismo script una subida con dos redes o con una; `QP_LAB_LINKS` fija su velocidad y su retardo. `--test-multipath --throughput` compara el rendimiento. Los registros empiezan por `[PATHS]`.
