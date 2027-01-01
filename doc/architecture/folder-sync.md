# Carpetas sincronizadas: diseño

Estado: **propuesta, sin implementar**. Fecha: 2027-01-01.

Mantiene iguales varias carpetas en distintos equipos sobre una conexión de QuicPunch, sin servidor central. No es compatible con el protocolo de Syncthing.

## 1. Garantías

Son el contrato. Cada una tiene que comprobarse con pruebas (§14); una versión que incumpla una no se publica.

| | Garantía |
| --- | --- |
| G1 | **Nada se pierde.** Ningún contenido que el usuario haya escrito se sobrescribe ni se borra sin quedar en la carpeta, como copia de conflicto o en la papelera durante su retención. |
| G2 | **Convergencia.** Dos réplicas que han recibido los mismos cambios, en cualquier orden y con repeticiones, calculan el mismo árbol. |
| G3 | **Ante la duda, no se borra.** Un error de lectura, un disco sin montar, un escaneo a medias o un archivo que este sistema no puede crear nunca cuentan como borrado. |
| G4 | **Un corte en cualquier instante** deja cada archivo entero, en su versión anterior o en la nueva, y el trabajo se reanuda. |
| G5 | **El otro equipo no es de fiar para las rutas.** Nada recibido escribe fuera de la carpeta. |
| G6 | **Todo lo pendiente dice por qué.** No hay estados de «sincronizando» sin explicación. |

Lo que no se promete: mezclar el interior de los archivos, mantener coherente un conjunto de archivos que un programa modifica a la vez (bases de datos abiertas, repositorios git) ni proteger de un administrador local o de un disco que miente al confirmar una escritura.

Fuera de alcance: propietarios, ACL, atributos extendidos, flujos alternativos de NTFS, enlaces duros como tales, dispositivos y sockets.

## 2. Arquitectura

```
 disco ──► Detector ──► Índice (SQLite) ◄──► Protocolo ◄──► otros equipos
   ▲                        │
   │                        ▼
   └──── Aplicador ◄── Vista = f(estado replicado)
```

- **Núcleo** (`QuicPunch.Sync`, proyecto nuevo): estado replicado, fusión y cálculo de la vista. Sin disco, red, reloj ni azar propios: todo se le pasa. Es lo que permite probarlo a fondo.
- **Adaptadores** (`QuicNet.Shared/Sync`): sistema de archivos por plataforma, SQLite, transporte, permisos y API de la interfaz.
- Compatible con Native AOT: sin reflexión, JSON generado y protocolo binario.

## 3. Modelo de datos

### Identidades

- **Carpeta**: GUID que se comparte al invitar.
- **Réplica**: GUID aleatorio por carpeta y equipo. Se genera de nuevo si el índice se pierde, se restaura de una copia o se copia el perfil (§9). No es el certificado: ese autentica, este numera cambios.
- **Nodo**: GUID de cada archivo, carpeta o enlace. **No depende de la ruta**, así que renombrar o mover no es borrar y crear.

### Estado replicado

Cada nodo tiene dos registros independientes:

- `ubicación = (padre, nombre)`
- `contenido = (tipo, hash, tamaño, ejecutable, fecha) | borrado`

Cada registro es **multivalor**. Cada valor lleva su **punto** (réplica y contador), su **contexto causal** (los puntos que había visto quien lo escribió) y un reloj lógico híbrido. Fusionar es unir los valores y quitar aquellos cuyo punto está en el contexto de otro. Es conmutativo, asociativo e idempotente, que es lo que da G2.

**Un cambio local solo supera lo que estaba materializado**: su contexto es el de la versión anotada en `disk`, más esa versión. Si no fuera así, editar el archivo ganador de un conflicto haría desaparecer al perdedor, contra G1. Por eso no bastan vectores de versiones simples: el contexto admite huecos (vectores con puntos sueltos, *dotted version vectors*).

El reloj de los equipos **nunca decide qué es más nuevo**; lo decide la causalidad. El reloj híbrido solo desempata valores concurrentes, y el que pierde se conserva.

### La vista

Ninguna réplica «resuelve» conflictos creando cambios nuevos, porque dos réplicas podrían resolverlos de forma distinta. La **vista** (el árbol que debe haber en disco) es una función pura del estado replicado, y los conflictos son parte de ella (§7). La lista de miembros y sus papeles los fija quien crea la carpeta y también se replica.

### Índice local

SQLite en el perfil, **nunca dentro de la carpeta sincronizada**. Tablas:

| Tabla | Contenido |
| --- | --- |
| `node`, `value` | Estado replicado |
| `disk` | **Lo que de verdad se ha materializado aquí**: ruta, identidad del sistema de archivos, tamaño, fecha en ns, ctime, hash y versión aplicada |
| `chunk` | Trozos de cada contenido |
| `feed` | Secuencia local de nodos cambiados, para enviar solo novedades |
| `peer` | Por réplica: lo que confirmó, último punto y etiqueta recibidos, y última vez |
| `intent` | Operaciones de disco en curso, para recuperarse de un corte |
| `blocked` | Nodo y motivo por el que no se materializa |

**Regla central:** un cambio local se detecta comparando el disco con `disk`, jamás con la vista. Un archivo que todavía no ha llegado, está ignorado o no se puede crear aquí no figura en `disk` y por tanto no puede «desaparecer» (G3).

## 4. Detección de cambios

El escaneo es la autoridad; los avisos del sistema solo dicen dónde mirar antes.

- **Avisos**: `FileSystemWatcher`. Se pierden por desbordamiento, límites de inotify, unidades de red o suspensión. Cualquier error, desbordamiento o reanudación marca el subárbol como dudoso y lo reescanea.
- **Escaneo completo**: al arrancar, tras suspender y cada cierto tiempo. **Verificación profunda**: rehash lento y continuo para detectar cambios que conservan tamaño y fecha, y corrupción.
- **Huella**: tamaño, fecha en ns, ctime (Unix), identidad (dispositivo e inodo, o FileId de NTFS) y bit ejecutable. Si difiere, se calcula el hash.
- **Fecha demasiado reciente**: si la fecha está a menos de la resolución del sistema de archivos respecto al momento del escaneo, la huella no vale y se rehará el hash después (el problema *racy git*).
- **Archivo escribiéndose**: se espera a que se calme; se toma la huella antes y después de leer y, si cambia o está bloqueado, queda pendiente con su motivo. Un archivo que cambia sin parar se muestra así, no se envía a medias.
- **Guardado por sustitución** (temporal y renombrado encima): misma ruta con otro inodo es una **modificación del mismo nodo**.

### Borrados

Una ausencia solo es borrado si se cumplen todas:

1. La raíz tiene su marca `.qsync/folder` con el GUID correcto, en el volumen esperado.
2. El directorio padre se pudo listar entero y sin errores.
3. Una segunda comprobación tras un margen sigue sin encontrarlo.
4. No supera los frenos de §8.

Un directorio ilegible, o uno que ha cambiado de volumen (un montaje interior que ya no está), congela todo su subárbol.

### Renombrados y movimientos

Dentro de un mismo lote, una ruta que desaparece y otra que aparece se emparejan si coincide la identidad del sistema de archivos **y** el hash (o, para un archivo también editado, la identidad y la fecha de creación). Sin identidad fiable, solo si el hash y el tamaño coinciden, el archivo no está vacío y la pareja es única. En un directorio se exige además que coincida la mayoría de su contenido.

Si no hay certeza, se trata como borrado y creación. Es más lento de explicar, pero no pierde nada: los trozos ya existen y no se vuelven a descargar.

## 5. Contenido y transferencia

- Identidad del contenido: **SHA-256** (incluido en .NET y acelerado por hardware).
- Archivos de más de 1 MiB se parten por contenido (**FastCDC**, 256 KiB a 4 MiB, media 1 MiB), así insertar bytes al principio no obliga a reenviarlo todo.
- Antes de pedir un trozo se busca en los archivos locales, y se verifica al leerlo.
- Compresión Zstandard por trozo cuando compensa.
- Se puede pedir trozos a varios equipos; cada uno se verifica y el archivo completo también.

## 6. Protocolo

Un `IProtocolHandler` nuevo, con `SupportsSessionRecovery` y sesión única por par.

| Mensaje | Función |
| --- | --- |
| `Hello` | Versión, capacidades, carpetas en común, réplica y último punto recibido |
| `Delta` | Lotes de nodos desde un punto de `feed`, confirmados tras guardarlos |
| `Want` / `Chunk` | Pedir y enviar trozos por flujos separados, con prioridad baja frente a llamadas y chat |
| `Ack` | Hasta dónde se ha guardado, para poder purgar borrados |
| `Status` | Espacio, pausa y bloqueos, para explicar al otro por qué algo no avanza |

- Todo reanudable: cortar la conexión no repite lo confirmado.
- Límites explícitos de tamaño de mensaje, nodos por lote, profundidad, longitud de nombre y vectores. Lo que los exceda cierra la sesión.
- El receptor valida cada campo: nombres de un solo componente, sin `.`, `..`, separadores ni nulos.
- Los miembros reenvían cambios de otros: no hace falta que todos estén conectados entre sí.

## 7. Conflictos

| Caso | Vista resultante |
| --- | --- |
| Dos ediciones concurrentes | La más reciente según el reloj híbrido (empate: réplica) conserva el nombre; la otra aparece como `nombre (conflicto, EQUIPO, fecha).ext` |
| Mismo contenido por ambos lados | No hay conflicto |
| Edición contra borrado | **Gana la edición** |
| Renombrado contra edición | Se aplican los dos: son registros distintos |
| Renombrado contra borrado | Sobrevive con el nombre nuevo. **Un borrado solo elimina lo que había visto**, en los dos registros |
| Dos renombrados del mismo nodo | Un solo nodo, con el nombre ganador; se anota el otro |
| Dos nodos con el mismo nombre y contenido | Se muestra uno; el otro queda como alias |
| Lo mismo con contenido distinto | El más antiguo conserva el nombre; el otro aparece como copia de conflicto |
| Dos directorios con el mismo nombre | Se unen sus contenidos |
| Archivo y directorio con el mismo nombre | El directorio conserva el nombre |
| Borrar un directorio mientras otro añade algo dentro | El directorio sigue, solo con lo que no se había visto |
| Mover A dentro de B y B dentro de A | El movimiento que pierde el desempate lleva su nodo a la raíz de la carpeta, y se avisa |

Renombrar, mover o borrar una entrada unida (alias o directorios fusionados) se aplica a **todos** sus nodos; si no, reaparecería el otro. Los nombres de conflicto salen solo de datos replicados, para que todos calculen el mismo, y se numeran si ya existen.

Una copia de conflicto es derivada mientras nadie la toque. Si el usuario la edita, renombra o borra, la réplica lo convierte en cambios reales: resuelve el registro original y, si hace falta, crea un nodo cuyo GUID se calcula a partir del original y de la versión perdedora, de modo que dos equipos que hagan lo mismo obtienen el mismo nodo.

La primera sincronización de dos carpetas que ya tienen contenido sale de estas reglas: lo igual se une, lo distinto se duplica y **nada se borra**.

## 8. Aplicar cambios sin destruir nada

Es la parte más peligrosa. Comprobar y después sustituir deja un hueco en el que el usuario puede guardar, así que **primero se sustituye sin destruir y después se comprueba lo retirado**.

1. Reservar espacio y descargar en `.qsync/staging`, en el mismo volumen. Verificar y `fsync`.
2. Anotar la intención en `intent`.
3. Intercambiar:
   - Linux: `renameat2(RENAME_EXCHANGE)`; si el sistema de archivos no lo admite, mover el actual a la papelera y colocar el nuevo sin sobrescribir (`RENAME_NOREPLACE`).
   - Windows: `ReplaceFile` conservando la copia.
4. Calcular el hash de **lo retirado**. Si no es lo esperado, alguien lo cambió: se restaura como copia de conflicto.
5. `fsync` del directorio, actualizar `disk` y cerrar la intención. Al arrancar, toda intención abierta se retoma **incluida la verificación del paso 4**.

Borrar es mover a la papelera y repetir el paso 4. Antes de purgar se vuelve a comprobar el hash, porque un programa con el archivo abierto puede seguir escribiendo en él; si cambió, se recupera.

Renombrar usa siempre «sin sobrescribir». Los ciclos de nombres (A↔B) y los cambios solo de mayúsculas pasan por un nombre temporal anotado en `intent`.

Los directorios intermedios se abren sin seguir enlaces (`openat2` con `RESOLVE_NO_SYMLINKS | RESOLVE_BENEATH`; en Windows, rechazando puntos de reanálisis en cada nivel). Así, sustituir una carpeta por un enlace durante la operación no saca la escritura fuera (G5).

### Frenos

- **Borrado masivo**: si un lote borra o sustituye más de un umbral (en número o proporción), se detiene y pide confirmación, tanto al enviar como al recibir.
- **Raíz o marca ausentes**, o volumen distinto: la carpeta se para. No se recrea sola.
- **Espacio**: se respeta siempre un mínimo libre, contando descargas, papelera e índice. Se avisa antes de llegar.
- **Papelera**: 30 días y tamaño máximo configurables. Si no cabe, se para y se pregunta; no se purga antes de tiempo.

## 9. Borrados persistentes y equipos ausentes

- Un borrado se guarda hasta que lo confirman **todos los miembros no caducados**.
- Un miembro ausente más de 90 días puede darse por caducado. Al volver hace un **reingreso**: recibe el estado actual, no propaga ningún borrado y lo que tenga de más o distinto entra como nodos nuevos o copias de conflicto. Puede resucitar archivos borrados, y la interfaz lo dice; es preferible a perderlos.
- **Índice restaurado o duplicado**: cada entrada de `feed` lleva una etiqueta aleatoria y los demás guardan la última que recibieron. Antes de intercambiar cambios se comprueba que sigue en ese punto. Si no está o es otra, la historia se ha bifurcado: se reingresa con una réplica nueva.

## 10. Diferencias entre sistemas

El nombre se transmite exactamente como se creó. Para detectar choques se compara una clave normalizada (NFC y sin distinguir mayúsculas). Lo que un equipo no puede representar queda en `blocked`, **sin renombrarlo a escondidas**, y sigue sincronizándose entre los demás.

| Problema | Tratamiento |
| --- | --- |
| `a.txt` y `A.txt` en un destino que no distingue | Se crea el ganador; el otro queda bloqueado y se ofrece renombrarlo |
| Nombres NFC y NFD distintos solo en la forma | Igual que el anterior |
| `CON`, `NUL`, `:`, `?`, punto o espacio final en Windows | Bloqueado, con el motivo |
| Rutas largas | Windows usa el prefijo `\\?\`; lo que aun así no quepa queda bloqueado |
| Nombre que no es UTF-8 en Linux | No se sincroniza y se avisa |
| Enlaces simbólicos | Se copian como enlaces, sin seguirlos; solo relativos y dentro de la carpeta. Windows sin permiso: bloqueado |
| Bit ejecutable | Windows lo conserva sin cambiarlo. **Un equipo nunca «modifica» un atributo que no sabe representar** |
| Fechas con distinta precisión (FAT, Android) | Se compara con la precisión del destino; solo la fecha no es un cambio de contenido |
| Archivo de más de 4 GiB en FAT32 | Bloqueado |

## 11. Exclusiones

- Siempre excluidos: `.qsync/`, los temporales propios y el perfil de QuicNet.
- Reglas con la sintaxis de `.gitignore` en `.qsyncignore`, que se sincroniza; además, reglas locales. Opción, activada por defecto, de respetar los `.gitignore`.
- **`.git/` excluido por defecto**: sincronizar un repositorio en dos sentidos puede corromperlo. Para eso está git.
- Ignorar algo ya sincronizado deja de seguirlo aquí; **no lo borra en ningún sitio**. Un directorio borrado a distancia que aún contiene ignorados se conserva.
- Al crear la carpeta se analiza y se avisa de lo grande o arriesgado (cachés, `node_modules`, bases de datos, la carpeta personal entera) antes de empezar.

## 12. Permisos y miembros

- Permiso nuevo `sync` en el catálogo, denegado o «preguntar» por defecto. Además, cada carpeta se ofrece y acepta por separado, eligiendo la ruta.
- Papel por miembro: **completo**, **solo envía** o **solo recibe**. Quien recibe no acepta nada, propio ni reenviado, de un miembro sin permiso de escritura. Los cambios no van firmados por su autor: de un miembro completo se fía también lo que reenvía. Un miembro que por su papel no aplica o no envía cambios queda distinto a propósito (G2 no le afecta) y la interfaz muestra la diferencia.
- Un miembro completo comprometido puede borrar o cifrar todo. Los frenos y la papelera limitan el daño, pero esto no sustituye a una copia de seguridad.
- Con Tor, las mismas restricciones que el resto de QuicNet.

## 13. Plataformas

- **Linux**: avisar si el límite de inotify no basta y seguir por escaneo. La unidad actual del [servidor](../deployment/server.md) usa `ProtectHome=yes`, así que **no puede ver carpetas personales**: hace falta un servicio de usuario o un permiso explícito por ruta.
- **Windows**: rutas largas, bloqueos de otros programas y antivirus (reintentos con motivo visible).
- **Android**: con acceso directo a archivos, participante completo, ligado al servicio en primer plano y con ajustes de batería y red medida. Con el selector del sistema (SAF) no hay sustitución atómica ni identidades fiables, así que G4 no se puede cumplir: ahí solo se permite **enviar**.

## 14. Cómo se demuestra que funciona

1. **Simulador determinista**: varias réplicas con disco, red y reloj falsos; operaciones al azar, mensajes duplicados o reordenados y cortes en cada paso de §8. Tras cada ejecución se comprueban G1 a G4. Todo fallo se reproduce con su semilla y queda como prueba fija.
2. **Propiedades de la fusión**: conmutativa, asociativa, idempotente, y la vista no depende del orden.
3. **Modelo formal (TLA+)** de borrados, reingreso y movimientos concurrentes, antes de programar el núcleo.
4. **Sistema de archivos real** en Linux (ext4, btrfs), Windows (NTFS) y Android, con un proceso que escribe a la vez que se sincroniza.
5. **Cortes reales**: matar el proceso y apagar máquinas virtuales en cada fase.
6. **Peer hostil**: fuzzing del protocolo y de los nombres.
7. **Escala**: un millón de archivos; memoria, tamaño del índice y del WAL acotados, con checkpoints forzados.

## 15. Orden de construcción

El alcance es el diseño completo; esto es el orden, y cada paso exige que el anterior pase sus pruebas.

| Paso | Entrega | Para avanzar |
| --- | --- | --- |
| 1 | Modelo TLA+, núcleo y simulador | G2 y las reglas de §7 sin contraejemplos |
| 2 | Detector e índice | El índice coincide con el disco tras pruebas de estrés, sin borrados falsos |
| 3 | Aplicador, papelera y frenos | Cortes y escrituras concurrentes sin pérdidas |
| 4 | Protocolo, contenido y permisos | Reanudación y peer hostil |
| 5 | Interfaz y órdenes, Linux y Windows | Cada pendiente muestra su motivo |
| 6 | Android | Pruebas en dispositivo |

Hasta que se publique, se prueba con copias de carpetas, nunca con la única copia de algo.
