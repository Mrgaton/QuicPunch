# Plan de implementación de las mejoras de UX de QuicNet

Punto de partida: [informe beta de QuicNet 1.1.22](INFORME.md). La implementación se propone en `terror`, en cinco cambios revisables. Los dos primeros resuelven la pérdida de texto y devuelven control al usuario sobre una instalación automática. Después se aborda el recorrido para añadir contactos, la navegación móvil y los ajustes de presentación.

| Orden | Entrega | Incidencias |
| --- | --- | --- |
| 1 | Borradores locales de Mensajes | UX-01 |
| 2 | Preferencia y fase de verificación del actualizador | UX-03, UX-08 |
| 3 | Invitaciones y alta de contactos desde cualquier pantalla | UX-04, UX-05, UX-06, UX-07 |
| 4 | Estado personal y Herramientas en móvil | UX-02, UX-11 |
| 5 | Estado vacío de Mensajes y máscara de subred | UX-09, UX-10 |

## 1. Conservar el borrador de cada conversación

**Diseño.** Guardar el texto sin enviar en los datos locales del perfil que usa QuicNet. Cada clave debe identificar de forma estable la conversación y su ámbito de identidad, incluida la separación WAN/Tor. Los borradores deben sobrevivir a recargas, reinicios y cambios de puerto local. Quedan fuera del historial de mensajes, las sincronizaciones y las copias que se compartan con contactos.

**Implementación.** En `chat.js`, conservar el mapa en memoria para la edición inmediata y reutilizar el módulo de chat y el almacenamiento local del servidor para leer y escribir el texto. Comprobar qué identidad persistente usa el historial y aplicar sus mismas reglas de aislamiento y protección de datos. Guardar con una espera breve al escribir y vaciar los cambios pendientes al cambiar de conversación o salir de la vista. Diseñar el envío final del borrador durante el cierre de la ventana como operación de mejor esfuerzo y probarlo en el WebView real. El compositor no debe reemplazar texto recién escrito con una lectura tardía. Cada escritura debe llevar la clave de la conversación que la originó y una revisión que impida que una respuesta tardía restaure un texto ya eliminado.

**Ciclo de vida.** Cerrar una conversación conserva el borrador. Borrar el campo lo elimina. Enviar o dejar el mensaje en cola elimina solo la revisión aceptada por el servidor. Un fallo de envío conserva el texto. Si falla el guardado local, mantener el texto visible y comunicar el fallo sin interrumpir la escritura. Limitar el tamaño a lo que admita el compositor y reutilizar la limpieza de datos del perfil.

**Aceptación.** Probar dos contactos y dos ámbitos de identidad, recarga, reinicio de la app, cambio de conversación durante un guardado lento, escritura nueva mientras se envía el texto anterior, envío fallido y mensaje aceptado en la cola. Comprobar que el borrador no aparece bajo otro contacto ni vuelve después de enviarlo.

## 2. Controlar la instalación y distinguir la verificación

**Diseño.** Durante la descarga y la verificación, el usuario puede desactivar la actualización automática. La descarga en curso termina y el paquete queda disponible para instalarlo manualmente. Mostrar tras confirmar el cambio «La descarga continuará. Podrás instalar la actualización cuando quieras». Cuando el instalador ya se haya iniciado, mostrar el estado de instalación y explicar que la preferencia se aplica a las futuras actualizaciones.

**Implementación.** En `updates.js`, dar al interruptor reglas propias de habilitación. Debe poder usarse en descarga y verificación, con bloqueo temporal mientras espera confirmación del servidor o está desconectado. Diferenciar una preferencia guardada de una petición pendiente. En `AutoUpdateService.cs`, coordinar la confirmación de la preferencia y el inicio del instalador para que una desactivación ya confirmada impida el traspaso automático. Mantener la comprobación de llamada e inactividad justo antes de entregar el paquete al instalador. Reutilizar el comando y la persistencia de preferencia existentes.

Añadir al estado una fase opcional y explícita para descompresión y verificación. Mantener el estado base que usan los controles para saber que siguen ocupados. Usar esta fase para mostrar «Verificando actualización…» en Ajustes y en los avisos globales. Una instantánea anterior sin el campo nuevo sigue mostrando el progreso normal. No deducir la fase a partir del porcentaje ni del texto traducido.

**Aceptación.** Simular la desactivación durante la descarga y justo antes del inicio del instalador. Verificar que el paquete queda listo y que el instalador automático no se invoca tras confirmar la desactivación. Cubrir además desconexión, rechazo de la preferencia, eventos fuera de orden, reactivación, descarga al 100 % seguida de una verificación lenta y aplicación manual desde el paquete listo. Ejecutar `--test-updates` y `UpdatesBrowserTests` y comprobar el traspaso en Windows y Android.

## 3. Compartir un solo flujo de invitaciones entre Inicio, Mensajes y Llamadas

**Diseño.** «Mi código» abre solo la vista de compartir. «Conectar por código» y «Añadir contacto con invitación» abren solo la vista de usar un código, sin navegar a Inicio. Cada vista muestra su título y acción principal desde el comienzo. En móvil, mantener cabecera y botón de cierre visibles y desplazar únicamente el contenido que lo necesite.

**Implementación.** Mover el diálogo existente fuera de la vista de Inicio, a la estructura común de la app. Centralizar su apertura y cierre en `experience.js` y reutilizar las acciones de copia, pegado, validación y revisión de identidad. Cambiar los disparadores de `chat.js` y `voice.js` para pasar modo y elemento de origen. Al abrir desde un selector, cerrar ese selector y guardar su estado. Si el usuario cancela, restaurar el selector y el foco en la acción que abrió la invitación. Si el contacto se añade, volver al selector con la lista actualizada y el nuevo contacto visible si ya cumple sus criterios. Mantener el paso de confianza cuando siga pendiente. El flujo nunca inicia una llamada ni abre una conversación por sí solo.

**Estados vacíos.** Cuando el perfil carece de contactos aptos, Mensajes y Llamadas muestran «Añadir contacto con invitación» como acción principal y la enfocan al abrir el selector. Mostrar el buscador cuando haya candidatos. Si una búsqueda produce cero coincidencias, conservar el campo y ofrecer limpiar el filtro. Si la lista aún carga, mostrar ese estado hasta conocer el resultado.

**Aceptación.** Entrar desde los tres orígenes, cerrar con botón y Escape, y comprobar pantalla, selector y foco. Probar campos vacíos, códigos inválidos, pegado denegado y alta correcta con revisión pendiente. Repetir a 320 × 568 y 390 × 844, con altura reducida y teclado real en Android. El título y los campos deben aparecer sin restos de la otra vista y el botón de búsqueda debe poder alcanzarse con toque y teclado.

## 4. Hacer accesible «Tu estado» y depurar Herramientas en móvil

**Diseño.** Añadir «Tu estado» al menú Herramientas, con el estado actual visible en la misma fila. Mantener en el menú Red privada y Prueba de velocidad, que carecen de acceso en la barra inferior. Disco virtual y Ajustes se abren desde la barra inferior. Si el usuario ya está en Red privada o Velocidad, el menú señala «Pantalla actual» y evita recargarla.

**Implementación.** Reutilizar el diálogo, el guardado y los eventos de `presence.js`. Actualizar el texto de estado tanto en escritorio como en la acción móvil. Al abrir «Tu estado» desde Herramientas, cerrar el menú antes de abrir el diálogo. Al salir de «Tu estado», restaurar el foco en el botón de Herramientas. Mantener sincronizada la indicación de pantalla actual con la navegación de la app, incluido Atrás.

**Aceptación.** Comprobar a 681, 680, 390 y 320 px que existe un acceso visible a «Tu estado». Cambiar «No molestar» y el tiempo de inactividad, cerrar, volver a abrir y verificar ambos valores y sus etiquetas accesibles. Confirmar que las herramientas conservan rutas visibles y que el destino activo no produce una navegación redundante.

## 5. Afinar Mensajes y Red privada

- **UX-09.** En escritorio, mantener «Nueva conversación» en la lista y dejar «Añadir un contacto» como acción contextual en el panel vacío cuando aún no haya contactos. Usar «No hay conversaciones que coincidan con tu búsqueda» para el filtro de conversaciones. El selector de personas conserva «contactos». Verificar con perfil vacío, con contactos sin conversaciones visibles y con un filtro que no coincide.
- **UX-10.** Mantener la máscara como una unidad legible. Hacer que las tarjetas de IP y máscara pasen a una columna cuando el espacio disponible no permita mostrar los valores completos. Probar `255.255.255.0`, una IP IPv4 larga, 320 px, zoom al 200 % y texto ampliado. Comprobar que la máscara queda en una sola línea sin recortes ni desplazamiento horizontal.

## Validación antes de promover la versión

1. Añadir regresiones a las suites existentes de Mensajes, Llamadas, Inicio, accesibilidad, diseño móvil, VPN y actualizaciones donde corresponda. Verificar guardado persistente y la carrera del actualizador también a nivel de servicio.
2. Comparar las pantallas afectadas con las capturas del informe. Repetir a 1366, 390 y 320 px, con teclado y con lector de pantalla en los diálogos modificados.
3. Compilar una candidata de `terror`. Probar en un perfil Windows limpio y en un Android físico, incluida la actualización sobre una instalación existente. Registrar los resultados por plataforma y el commit probado antes de promover cambios a la rama principal.

## Resultado de la implementación

Las cinco entregas se implementaron en el árbol de trabajo de `terror`. Se compiló localmente la candidata **1.1.23 beta (Build 25)** para Windows x64 Native AOT y Android ARM64. Pasaron las 21 suites web, las 55 suites de navegador y las suites de actualizaciones, historial de contactos y servidor web. Se verificaron la firma del manifiesto local, la identidad de la APK y los hashes de los paquetes originales y descomprimidos.

Windows Sandbox confirmó el arranque con un perfil limpio, la API nativa de borradores y la sustitución del ejecutable 1.1.22 mediante su auxiliar de actualización. El proceso conservó la copia `.previous`, el nombre del perfil y el borrador. La prueba usó la red deshabilitada y WebView2 local al entorno desechable. La versión anterior necesitó su dependencia de Visual C++ para iniciar. La candidata enlaza el runtime estáticamente en el puente `qp_transport.dll` y arrancó antes de preparar esa dependencia para la versión anterior. [Configuración del runtime WebView2](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/webview2-idl?view=webview2-1.0.4258.31)

Quedan pendientes la prueba de instalación y actualización sobre un Android físico, el teclado real de Android y el recorrido manual con lector de pantalla. La candidata permanece local.
