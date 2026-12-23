# Investigación: streaming en directo y pantalla compartida

22 de diciembre de 2026. Solo backend: de la captura a la reproducción. No se ha cambiado código ni se han hecho mediciones.

Cómo leer las afirmaciones sobre el proyecto:

- **Leído**: se ve directamente en el código.
- **Deducido**: consecuencia del código que no se ha reproducido.
- **Hipótesis**: plausible y sin comprobar.

La parte teórica es conocimiento general de la materia. Los [enlaces del final](#fuentes) son lo que se ha consultado para esta investigación.

## Resumen

La base es buena. Con NVENC en Windows la imagen no sale de la GPU, las colas están acotadas, cada fotograma viaja en su propio stream QUIC cancelable y hay métricas por etapa.

Lo que hoy produce cortes y bajadas bruscas, por orden de importancia:

1. **Una pérdida que no se recupera a tiempo rompe la cadena.** El receptor descarta todo hasta un fotograma clave nuevo. No hay ningún mecanismo intermedio.
2. **El margen para recuperar es muy corto** y depende del búfer: 20 ms en «Menor latencia», 80 ms en «Equilibrada».
3. **Hay un fotograma clave cada segundo** con un búfer de bitrate de 50 ms. Es una ráfaga periódica y, probablemente, un parpadeo de nitidez.
4. **El bitrate solo se adapta en la ruta NVENC nativa**, solo mira pérdidas y tarda al menos 4 s en reaccionar.
5. **El modo «Película» no protege como promete.** El emisor abandona un fotograma a los 750 ms aunque el receptor tenga 5 s de margen.
6. **El audio de la pantalla va en PCM sin comprimir, mono y sin marcas de tiempo**, así que no se puede sincronizar bien con la imagen. *Corregido el 22 de diciembre: ahora se envía siempre en Opus con bitrate propio (ver [protocolo](../protocols/ffmpeg-screen-sharing.md#shared-audio)). Siguen pendientes el estéreo y la sincronización con la imagen.*

---

## 1. Cómo funciona, de principio a fin

```mermaid
flowchart LR
  A[Captura] --> B[Color y escalado] --> C[Codificación] --> D[Empaquetado] --> E[Red]
  E --> F[Reensamblado] --> G[Búfer de jitter] --> H[Decodificación] --> I[Presentación]
```

### 1.1 Captura

El sistema entrega la imagen compuesta del escritorio, normalmente como textura BGRA en la GPU.

| Plataforma | API moderna | API antigua |
| --- | --- | --- |
| Windows | DXGI Desktop Duplication (monitor), Windows.Graphics.Capture (ventana o monitor) | GDI (lenta, falla con ventanas aceleradas) |
| Linux | PipeWire con el portal de Wayland | X11 `x11grab` |
| Android | MediaProjection sobre una superficie | No aplica |

Lo ideal es que la captura avise solo cuando algo cambia. Una pantalla quieta no necesita 60 imágenes por segundo.

### 1.2 Color y escalado

Sin comprimir, 1080p60 son unos 4 Gbit/s en BGRA y 1,5 Gbit/s en NV12. A 12 Mbit/s todavía hay que comprimir NV12 unas 125 veces.

- **RGB → YUV.** Separa brillo (Y) y color (U, V). La matriz (BT.601 o BT.709) y el rango (limitado o completo) tienen que coincidir en emisor y receptor. Si no, los colores cambian.
- **Submuestreo 4:2:0.** El color se guarda a la mitad de resolución en cada eje. Es casi invisible en vídeo real y se nota en texto de colores y líneas finas. 4:4:4 lo evita a cambio de más bits y menos compatibilidad.
- **Escalado.** Debe hacerse en GPU. Bajar la textura a RAM, escalarla en CPU y subirla otra vez cuesta milisegundos y ancho de memoria.

### 1.3 Codificación

El codificador divide la imagen en bloques (macrobloques de 16×16 en H.264, hasta 64×64 en HEVC y 128×128 en AV1). Para cada bloque:

1. **Predice** a partir de un fotograma anterior (vector de movimiento) o de los píxeles vecinos.
2. Calcula la **diferencia** entre la predicción y el original.
3. La **transforma** a frecuencias y la **cuantiza**. Aquí se pierde calidad. El parámetro QP decide cuánto.
4. Comprime el resultado sin pérdidas (**codificación de entropía**).

Tipos de fotograma:

| Tipo | Depende de | Tamaño orientativo | Uso en directo |
| --- | --- | --- | --- |
| I / IDR (clave) | Nada | Grande, varias veces un P | Inicio, entrada de un espectador, recuperación |
| P | Anteriores | Pequeño | Casi todo el flujo |
| B | Anteriores y posteriores | Más pequeño | Se evita porque obliga a esperar fotogramas futuros |

La secuencia entre dos claves es el GOP. Como cada P depende del anterior, **perder uno estropea todos los siguientes hasta la próxima referencia sana**. Este hecho gobierna todo el diseño.

**Control de bitrate:**

| Modo | Qué fija | Cuándo |
| --- | --- | --- |
| CBR | Bitrate constante | Directo con red limitada |
| VBR con techo | Media y máximo | Directo con margen |
| CRF / CQ | Calidad constante | Red sobrada o grabación |

El **VBV** es el búfer que limita cuánto puede desviarse un fotograma de la media. Un VBV pequeño da poca latencia y fotogramas regulares, pero obliga a comprimir mucho los fotogramas clave. Por eso NVIDIA recomienda para baja latencia un VBV de un fotograma **junto con GOP infinito** ([guía NVENC](https://docs.nvidia.com/video-technologies/video-codec-sdk/13.0/nvenc-video-encoder-api-prog-guide/index.html)).

**Complejidad (preset).** Más lento significa probar más formas de predecir cada bloque: mejor calidad al mismo bitrate, más CPU o GPU y más retardo. NVENC va de `p1` a `p7`; x264 de `ultrafast` a `placebo`; SVT-AV1 de 13 a 0.

**Códecs** (ahorro orientativo, depende mucho del contenido; por hardware y en tiempo real la distancia es menor):

| Códec | Bits frente a H.264 | Codificar por hardware | Decodificar | Nota |
| --- | --- | --- | --- | --- |
| H.264 | referencia | Casi todo | Todo | El recurso seguro |
| HEVC | 30–40 % menos | GPU desde 2016 aprox. | Muy extendido | Patentes |
| VP9 | parecido a HEVC | Poco | Extendido | Casi siempre por CPU al emitir |
| AV1 | 40–50 % menos | GPU recientes (RTX 40, Arc, RX 7000) | GPU recientes o dav1d | Tiene herramientas para contenido de pantalla |

### 1.4 El flujo codificado

H.264 y HEVC producen **unidades NAL**: parámetros (SPS, PPS y en HEVC también VPS) y trozos de imagen. AV1 produce **OBUs**. Sin los parámetros el decodificador no puede empezar, así que se repiten con cada fotograma clave o se envían aparte.

El conjunto de datos de un fotograma se llama **unidad de acceso**.

### 1.5 Empaquetado y red

Una unidad de acceso no cabe en un paquete. La carga útil segura por paquete ronda los 1200 bytes.

A 12 Mbit/s y 60 FPS, un fotograma medio son 25 KB, unos **21 paquetes**. Con un 1 % de pérdida aleatoria, la probabilidad de que un fotograma pierda al menos uno es `1 − 0,99^21 ≈ 19 %`. Para un fotograma clave de 75 KB (63 paquetes) sube al 47 %. Sin recuperación, un 1 % de pérdida es inservible.

| Familia | Cómo empaqueta | Latencia habitual | Ante pérdidas |
| --- | --- | --- | --- |
| HLS / DASH | Trozos MP4 sobre HTTP | 2–30 s | TCP lo recupera todo; cambia de calidad entre trozos |
| RTMP | FLV sobre TCP | 1–5 s | Retransmite y acumula retraso |
| SRT | MPEG-TS sobre UDP | 0,2–2 s | Retransmite dentro de una ventana fijada |
| WebRTC | RTP (fragmentos FU-A en H.264) | < 0,5 s | NACK, FEC, PLI, control de congestión |
| QUIC / [MoQ](https://datatracker.ietf.org/doc/draft-ietf-moq-transport/22/) | Streams por grupo o subgrupo, o datagramas | < 0,5 s a varios s | Retransmite; cancela por plazo y prioriza |

En QUIC cada paquete lleva cabecera, cifrado (16 bytes de autenticación) y tramas. Las tramas `STREAM` se retransmiten; las `DATAGRAM` no, aunque ambas respetan el control de congestión ([RFC 9221](https://www.rfc-editor.org/rfc/rfc9221.html)).

### 1.6 Las cuatro defensas contra la pérdida

No hay una sola solución. Se combinan según el retardo que se tolere.

| Defensa | Cómo | Coste | Cuándo sirve |
| --- | --- | --- | --- |
| **Retransmisión** | Se reenvía lo perdido | Tiempo: hace falta búfer ≥ RTT | Búfer holgado |
| **FEC** (Reed-Solomon, fountain) | Se envían paquetes de reparación por adelantado | Ancho de banda, un 5–30 % | Poco búfer y pérdidas aisladas |
| **Resiliencia del códec** | Ver abajo | Algo de calidad | Siempre |
| **Adaptación** | Bajar bitrate antes de saturar | Calidad, de forma gradual | Siempre |

Herramientas de resiliencia del códec:

- **SVC temporal.** Los fotogramas se ordenan en capas. Perder uno de la capa superior no rompe nada: solo baja un instante los FPS.
- **LTR e invalidación de referencias.** El receptor avisa de qué perdió y el codificador predice desde una referencia antigua que sí llegó. Recupera con un P en vez de un IDR.
- **Intra refresh.** En lugar de un IDR, se refresca una franja en cada fotograma. Sin picos.

Ninguna combinación garantiza cero cortes. Con un búfer de B segundos se sobrevive a interrupciones menores que B, **siempre que el bitrate medio quepa en la red**. Si no cabe, el búfer solo retrasa el corte.

### 1.7 Control de congestión y adaptación

Si se envía más de lo que la red admite, primero crece una cola (sube el retardo) y después hay pérdidas. Un buen control mira el **retardo** además de las pérdidas, porque avisa antes. [Google Congestion Control](https://datatracker.ietf.org/doc/html/draft-ietf-rmcat-gcc-02) combina un estimador por retardo y otro por pérdidas con informes frecuentes del receptor.

Hay dos controles distintos y ambos hacen falta:

- **El del transporte** (BBR o CUBIC) decide cuándo sale cada byte.
- **El de la aplicación** (ABR) decide cuántos bytes produce el codificador. Si no sigue al primero, la diferencia se acumula en la cola.

Al reducir hay que elegir qué sacrificar: en texto, los FPS antes que la resolución; en movimiento, la resolución antes que los FPS.

### 1.8 Recepción: búfer de jitter, decodificación y presentación

La red entrega los fotogramas a intervalos irregulares. El **búfer de jitter** los retiene y los suelta según su marca de tiempo (PTS). Uno bueno:

- Ordena los fotogramas **antes** de decodificar y espera a cada uno hasta su hora de presentación.
- Se ajusta solo: crece rápido cuando hay irregularidad y se encoge despacio.
- Corrige la deriva entre los relojes de ambos equipos.
- Acelera o frena muy poco para recuperar retraso, sin saltos.

La decodificación por hardware deja el fotograma en la GPU. La presentación ideal se alinea con el refresco del monitor.

### 1.9 Audio

El audio se captura en PCM (48 kHz, 16 bits), se corta en tramas de 10 o 20 ms y se comprime con **Opus**: de 96 a 128 kbit/s en estéreo bastan para casi todo. Opus puede llevar redundancia de la trama anterior (FEC interno) y disimular una pérdida (PLC).

Para la sincronía, audio e imagen necesitan **el mismo reloj de origen**. Lo habitual es que mande el audio y el vídeo se ajuste a él, porque el oído detecta antes un corte que el ojo.

---

## 2. Lo que hace hoy el proyecto

```mermaid
flowchart LR
  A[ddagrab] --> B[D3D11 a NV12] --> C[NVENC] --> Q[Cola de 3] --> S[1 stream QUIC por fotograma]
  S --> R[Espera al anterior] --> J[Cola y búfer fijo] --> D[FFmpeg / D3D11VA] --> P[Swap chain]
```

### 2.1 Rutas de captura y codificación (leído)

| Caso | Ruta | Coste |
| --- | --- | --- |
| Uno o varios monitores, NVENC H.264/HEVC | [`windows_screen_encoder.cpp`](../../native/media/windows_screen_encoder.cpp): textura en GPU de principio a fin | El bueno |
| Un monitor, AV1 NVENC sin reescalar | Proceso `ffmpeg` con textura D3D11 | Aceptable |
| Monitores con AMF o CPU; AV1 NVENC con reescalado o varios monitores | Proceso `ffmpeg` que baja la textura a RAM y escala en CPU | Alto |
| Ventana | `gdigrab` (GDI) | Alto y poco fiable |
| Linux | `x11grab`, o PipeWire → Y4M por tubería → `ffmpeg` | CPU |
| Android | MediaProjection → MediaCodec | Bueno |

La lista de codificadores está en [`FfmpegScreenEncoder.cs`](../../QuicNet.Shared/Video/FfmpegScreenEncoder.cs): NVENC, AMF, MediaCodec y CPU. **No hay Intel Quick Sync, VAAPI ni Media Foundation**: un equipo Intel codifica por CPU.

Valores que envía la interfaz por defecto: CBR, 12 Mbit/s (4 u 8 en automático), clave cada 1000 ms, VBV de 50 ms, preset equilibrado (`p3`), 4:2:0 de 8 bits y sin B-frames.

### 2.2 Envío y protocolo (leído)

Cola de salida de [`RealtimeScreenFrameQueue`](../../QuicNet.Shared/Video/RealtimeScreenFrameQueue.cs): 3 fotogramas a 60 FPS, caduca a los 150 ms y, si desborda, descarta todo y pide un clave.

Cada fotograma va en un stream unidireccional ([`VoiceCallHandler.Media.cs`](../../QuicNet.Shared/Protocols/VoiceCallHandler.Media.cs)):

```text
[cabecera del multiplexor]
[tipo:1][secuencia:4][longitud:4][época:4]
[flags:1][longitud JSON:2][JSON: códec, configuración, PTS, generación, ancho, alto]
[unidad de acceso]
```

- **Plazo de vida:** `250 ms + búfer anunciado` (búfer máximo anunciado 500 ms). Al vencer se cancela el stream y se fuerza un clave.
- **En vuelo:** con 80 ms de búfer, 20 fotogramas o 16 MiB.
- **QUIC:** BBR, reparto de streams en *round robin*, vídeo con prioridad normal y audio crítica ([`QuicPolicy.cs`](../../QuicPunch/Helpers/QuicPolicy.cs)).
- **Tor:** no es QUIC nativo; todo va por un stream fiable.

La idea de un stream por unidad con plazo es la misma que usa Media over QUIC.

### 2.3 Adaptación (leído)

[`ScreenBandwidthController`](../../QuicNet.Shared/Video/ScreenBandwidthController.cs):

- Cuenta como pérdida los fotogramas caducados, fallidos o descartados por capacidad.
- Con un 8 % o más en dos intervalos de 2 s, baja el bitrate un 25 %. El suelo es un tercio de lo pedido (4 Mbit/s si pides 12). Después baja FPS, hasta 15.
- No mira el RTT, la estimación de BBR ni el informe de recepción que ya envía el receptor. Nunca cambia la resolución.
- **Solo actúa en la ruta NVENC nativa.** Con las demás, el bitrate es fijo.

Con varios espectadores hay un solo codificador: manda el peor enlace, y la pérdida de uno fuerza un fotograma clave a todos.

### 2.4 Recepción (leído)

1. Un stream espera a su predecesor `max(20 ms, búfer)`. Si no llega, se declara un hueco y se descarta todo hasta un clave.
2. [`NativeVideoRuntime`](../../QuicNet.Shared/Video/NativeVideoRuntime.cs) encola y presenta según PTS con un **búfer fijo**, anclado en la llegada del primer fotograma. Se vuelve a anclar tras un parón.
3. Si la cola desborda (16 unidades en equilibrado, 4 en menor latencia), se vacía y se espera un clave.
4. [`nettt_media.cpp`](../../native/media/nettt_media.cpp) decodifica con D3D11VA, MediaCodec o CPU con 2 hilos por *slices*, y presenta con un swap chain de un fotograma.

Perfiles de recepción: Menor latencia (0 ms, 4), Equilibrada (80 ms, 16), Mayor fluidez (350 ms, 64) y Película (5 s, 96).

### 2.5 Audio de la pantalla (leído)

*Estado cuando se hizo esta investigación; después se pasó a Opus.* PCM 48 kHz, **mono**, 16 bits, en bloques de 20 ms: **768 kbit/s**, sin marca de tiempo ni Opus. Se reproduce en la WebView con su propio búfer, separado del vídeo nativo. Solo el modo Película intenta aproximar los dos retardos.

---

## 3. Comparación y diagnóstico

| Aspecto | Referencia | Hoy | Distancia |
| --- | --- | --- | --- |
| Captura y codificación en GPU | Todas las GPU | Solo NVENC H.264/HEVC en monitor | Media |
| Fotogramas clave | Bajo demanda | Cada 1 s | Grande |
| Resiliencia del códec | SVC, LTR o intra refresh | Ninguna | Grande |
| FEC | Adaptativo en baja latencia | No hay | Media |
| Retransmisión | Hasta la hora de presentación | La de QUIC, con plazos cortos | Media |
| ABR | Retardo, pérdida e informes, en todas las rutas | Pérdidas, solo NVENC | Grande |
| Búfer de jitter | Único y adaptativo | Dos esperas, fijo | Media |
| Sincronía A/V | Reloj común | Relojes separados | Grande |
| Audio de pantalla | Opus estéreo | PCM mono | Grande |
| Métricas | Extremo a extremo | Por etapa | Media |

### 3.1 Por qué una pérdida se convierte en un corte

Para que QUIC recupere un paquete, la retransmisión tiene que llegar antes de que el receptor se canse de esperar. Como estimación, hace falta que el RTT sea menor que la espera más un intervalo de fotograma, menos el retardo de los acuses:

| Perfil | Espera al anterior | RTT máximo aproximado para recuperar |
| --- | --- | --- |
| Menor latencia | 20 ms | 10–35 ms |
| Equilibrada | 80 ms | 70–95 ms |
| Mayor fluidez | 350 ms | ~340 ms |

*Deducido; hay que medirlo.* Por encima de ese RTT, casi cada paquete perdido acaba en: imagen congelada → petición de clave → un IDR grande en una red que ya iba mal → más pérdidas.

### 3.2 Hallazgos concretos

| # | Hallazgo | Certeza | Efecto |
| --- | --- | --- | --- |
| H1 | Clave cada 1 s junto a VBV de 50 ms (75 KB a 12 Mbit/s) | Leído; el efecto visual, deducido | Ráfagas y texto que se emborrona cada segundo. En pantallas quietas se gasta red de más |
| H2 | El plazo del emisor no pasa de 750 ms, pero en Película el receptor espera al anterior hasta 5 s. Cuando se cancela un stream nadie despierta a los que esperan, y el receptor admite 56 fotogramas de vídeo a la vez | Deducido | Un fotograma de más de 750 ms puede parar la entrega varios segundos y agotar el búfer. Reproducirlo con una prueba antes de corregir |
| H3 | El ajuste de búfer «solo para este vídeo» no se anuncia al emisor, y los plazos de transporte del receptor usan el ajuste global ([`VoiceApiModule.Media.cs`](../../QuicNet.Shared/WebUi/Modules/VoiceApiModule.Media.cs)) | Leído | Subir el búfer de un vídeo no da más tiempo de recuperación |
| H4 | *Round robin* entre los streams de fotogramas | Leído; el efecto, deducido | Con congestión avanzan todos a la vez y llegan tarde todos. Conviene enviar primero el más antiguo |
| H5 | Sin adaptación fuera de NVENC nativo | Leído | Con AMD, CPU, AV1, ventanas, Linux o Android la red se satura sin respuesta |
| H6 | La ruta `ffmpeg` no indica matriz de color; el receptor supone BT.709 desde 720p y la conversión por defecto suele ser BT.601 | Probable | Colores algo desviados. Se confirma con barras de color |
| H7 | El receptor espera con temporizadores normales de Windows (resolución de ~15,6 ms si nadie la sube) | Probable | Cadencia irregular a 60 FPS |
| H8 | Decodificación por CPU con hilos por *slices*; NVENC suele generar un solo *slice*. dav1d queda limitado a 2 hilos | Probable | La alternativa por software puede no llegar en 1440p o 4K |
| H9 | En Android, FFmpeg no configura la repetición del último fotograma ni permite cambiar el bitrate en marcha ([`mediacodecenc.c`](https://raw.githubusercontent.com/FFmpeg/FFmpeg/n8.0/libavcodec/mediacodecenc.c), revisado en n8.0) | Falta de la opción, comprobada en esa versión; consecuencia, hipótesis | Con la pantalla quieta, un clave pedido puede no salir. El ABR exigirá llamar a `MediaCodec` por otra vía |
| H10 | La secuencia de espera y descarte puede fallar también con un IDR grande seguido de un P pequeño que llega antes | Hipótesis | Cortes sin pérdida real en «Menor latencia» |

---

## 4. La forma teóricamente mejor para este proyecto

### 4.1 Principios

1. **No llenar la cola.** El codificador sigue a la capacidad medida, con margen (70–85 %).
2. **Claves solo cuando hagan falta:** al entrar alguien o si no queda referencia sana.
3. **Que una pérdida no detenga la imagen:** capas temporales primero, referencias antiguas después, IDR al final.
4. **Recuperar según el tiempo disponible:** retransmisión si el búfer supera el RTT; FEC si no.
5. **Un solo búfer en el receptor**, con la hora de presentación como único plazo.
6. **Un solo reloj** para imagen y sonido de la pantalla.
7. **El receptor pide, el emisor decide** dentro de los límites de su preset.

### 4.2 Tres modos de transporte

| Modo | Transporte | Para qué |
| --- | --- | --- |
| **Directo** | Un stream por fotograma, plazo = hora de presentación, prioridad al más antiguo | El caso normal. Evolución de lo actual |
| **Sin cortes** | Un stream fiable y ordenado, sin cancelar; búfer de segundos | Películas y redes malas donde el retardo no importa |
| **Ultrabajo** (futuro) | Datagramas con FEC y peticiones de reparación | Control remoto en redes con pérdidas |

«Sin cortes» es el más barato de construir y el que mejor cumple el objetivo de no perder nada: QUIC ya retransmite, y con segundos de búfer el bloqueo en cabeza de línea no se ve. Si el retraso crece sin parar, lo corrige el ABR y, como último recurso, se salta al directo.

El modo Ultrabajo solo merece la pena si las mediciones muestran que los streams no llegan. El proyecto ya tiene fragmentación de datagramas en [`CategorizedDatagramProtocol`](../../QuicPunch/Datagrams/CategorizedDatagramProtocol.cs), sin FEC.

### 4.3 Presets propuestos

Son puntos de partida para medir, no valores validados.

| Preset | Imagen | Bitrate (rango) | Códec y esfuerzo | Búfer | Si falta red |
| --- | --- | --- | --- | --- | --- |
| **Automático** | Según contenido y receptor | Según red | El mejor común con hardware | 60–300 ms adaptativo | Según contenido |
| **Control remoto** | Nativa, 60 | 6–30 Mbit/s | H.264/HEVC, rápido | 0–40 ms | Resolución, luego FPS |
| **Movimiento** | 1080p, 60 | 5–20 | HEVC o AV1, medio | 80–200 ms | Resolución |
| **Texto y presentación** | Nativa, 5–30 variable | 1–8 | AV1 o HEVC, lento; 4:4:4 opcional | 150–400 ms | FPS |
| **Red mala** | 720p o menos, 15–30 | 0,4–3 | AV1 o HEVC, lento | 0,5–2 s | Resolución y FPS |
| **Sin cortes** | 1080p, 30–60 | 2–12 con VBR | El más eficiente que aguante; B-frames permitidos | 5–30 s | Calidad |
| **LAN, máxima calidad** | Nativa, 60–144 | 30–100 | HEVC o AV1; 4:4:4 opcional | 20–80 ms | Calidad |

Parámetros que cada preset debe fijar y que el modo avanzado puede cambiar:

| Grupo | Parámetros |
| --- | --- |
| Imagen | resolución máxima, FPS máximo, croma, profundidad de bits |
| Codificación | códec, codificador, velocidad, control de bitrate, mínimo/objetivo/máximo, VBV, B-frames |
| Resiliencia | política de claves o intra refresh, capas temporales, LTR, porcentaje de FEC |
| Transporte | modo, plazo, preferencia al degradar |
| Recepción | búfer mínimo y máximo, decodificador |
| Audio | códec, canales, bitrate |

Conviene que sea **un único objeto en el backend**, validado allí. Hoy los límites y valores por defecto están repartidos entre `ScreenEncoderOptions`, `ScreenTransmissionSettings`, `NativePlaybackOptions` y JavaScript.

---

## 5. Plan de mejora

Cada fase se puede entregar sola. Los cambios de protocolo deben anunciarse como capacidades nuevas para no romper versiones anteriores.

### Fase 0 · Medir

- Marca de tiempo de captura en cada fotograma y medición de extremo a extremo.
- Contadores: congelaciones (número y duración), claves pedidos, pérdidas recuperadas.
- Banco con red degradada reproducible (RTT, jitter, pérdida, ancho de banda). `--benchmark-quic` ya admite RTT y pérdida, pero no cubre el vídeo completo.
- Trazas fijas: fibra, Wi-Fi saturado, móvil, 1 % y 5 % de pérdida, corte de 2 s.

Sin esto no se puede saber si un cambio mejora algo.

### Fase 1 · Correcciones de poco riesgo

| Cambio | Resuelve |
| --- | --- |
| Clave bajo demanda (GOP largo o infinito), o intra refresh, que FFmpeg NVENC ya ofrece | H1 |
| Avisar a quien espera cuando se cancela un fotograma; alinear plazos de emisor y receptor | H2 |
| Anunciar el búfer por transmisión | H3 |
| Prioridad por antigüedad en cada stream (evita cambiar el reparto de toda la conexión, compartida con VPN y archivos) | H4 |
| Matriz BT.709 explícita y señalizada | H6 |
| Temporizador de alta resolución en el receptor | H7 |
| Más hilos en la decodificación por CPU, midiendo el retardo | H8 |
| Audio de pantalla en Opus estéreo con marca de tiempo | 768 → ~128 kbit/s |

Cuidado con H1: con GOP largo, la recuperación depende de que la petición de clave funcione siempre, incluidos Android con pantalla quieta y los espectadores que entran tarde.

### Fase 2 · Adaptación real y modo «Sin cortes»

- ABR con RTT, estimación de BBR, cola de envío e informe del receptor. Reacción en menos de 1 s al bajar y lenta al subir.
- Escalera de resolución y FPS según el tipo de contenido.
- Extenderlo a todas las rutas, lo que pide codificar dentro del proceso y no con `ffmpeg` externo.
- Modo «Sin cortes» sobre un stream fiable.
- Búfer de jitter único y adaptativo con reloj compartido de audio y vídeo.

### Fase 3 · Resiliencia del códec

FFmpeg NVENC H.264 (n8.0) expone `intra-refresh`, pero **no** capas temporales, LTR ni invalidación de referencias ([fuente](https://raw.githubusercontent.com/FFmpeg/FFmpeg/n8.0/libavcodec/nvenc_h264.c)). El SDK de NVENC sí. Para usarlos, [`windows_screen_encoder.cpp`](../../native/media/windows_screen_encoder.cpp) tendría que llamar a NVENC directamente.

Orden propuesto: 2 capas temporales → invalidación o LTR con aviso del receptor → FEC si hace falta. Cada GPU debe anunciar qué admite.

### Fase 4 · Cobertura y calidad

- Ruta nativa en GPU para AV1, AMD e Intel (QSV), y VAAPI en Linux.
- Windows.Graphics.Capture para ventanas.
- Captura que solo codifica cuando hay cambios.
- 4:4:4 para texto, solo si ambos extremos lo admiten.

### Fase 5 · Opcional

- Datagramas con FEC.
- Varias calidades simultáneas (simulcast o SVC espacial) para grupos con redes muy distintas.
- `RESET_STREAM_AT`, para cancelar conservando la cabecera ([borrador en cola de publicación](https://datatracker.ietf.org/doc/draft-ietf-quic-reliable-stream-reset/)), cuando MsQuic lo permita en este proyecto.

### Decisiones pendientes

1. **¿Qué caso pesa más: control remoto, presentación o ver películas?** Decide si va antes la latencia o la ausencia de cortes.
2. **¿Se acepta sustituir el proceso `ffmpeg` por codificación dentro de la aplicación en Windows?** Es el requisito de las fases 2 y 3 fuera de NVENC.
3. **¿Cuántos espectadores simultáneos hay que soportar bien?**

## Fuentes

- [NVENC Video Encoder API Programming Guide 13.0](https://docs.nvidia.com/video-technologies/video-codec-sdk/13.0/nvenc-video-encoder-api-prog-guide/index.html) (leída en parte)
- FFmpeg n8.0: [`nvenc_h264.c`](https://raw.githubusercontent.com/FFmpeg/FFmpeg/n8.0/libavcodec/nvenc_h264.c), [`mediacodecenc.c`](https://raw.githubusercontent.com/FFmpeg/FFmpeg/n8.0/libavcodec/mediacodecenc.c) (el proyecto usa n8.1.3; conviene confirmarlo en esa versión)
- MsQuic: [Settings.md](https://raw.githubusercontent.com/microsoft/msquic/main/docs/Settings.md)
- [RFC 9221, datagramas QUIC](https://www.rfc-editor.org/rfc/rfc9221.html)
- [Media over QUIC Transport, borrador 22](https://datatracker.ietf.org/doc/draft-ietf-moq-transport/22/)
- [Google Congestion Control, borrador](https://datatracker.ietf.org/doc/html/draft-ietf-rmcat-gcc-02)
- [QUIC Reliable Stream Reset](https://datatracker.ietf.org/doc/draft-ietf-quic-reliable-stream-reset/)
