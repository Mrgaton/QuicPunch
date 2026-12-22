# QuicNet · Plan 2 de 2 · Interfaz y flujos de uso

14 de diciembre de 2026 · [Plan 1 de estabilidad, permisos y medios](plan-tecnico-medios-2026-12-14.md) · [Mapa de desarrollo](../architecture/development-map.md)

**Objetivo común.** Elegir a la persona correcta, saber qué va a ocurrir y poder deshacerlo. Al configurar, dar espacio a las decisiones. Al ejecutar, darlo al progreso y a la acción de detener. Al terminar, darlo al resultado. Los detalles internos quedan disponibles cuando ayudan a resolver un problema.

## Estado de la implementación

Consulta la [revisión del 19 de diciembre](estado-medios-interfaz-2026-12-19.md) para ver los cambios, las pruebas y qué falta validar. Las casillas conservan el orden del plan original.

Los apartados siguientes conservan las observaciones iniciales y los criterios de aceptación. Los cambios están en el árbol de trabajo y se pueden revisar por recorrido.

- **U01 a U05.** Buscar un contacto, editar su conexión y compartir una carpeta o unidad. Se puede empezar por la ubicación o por el destinatario.
- **U06 a U09.** Ejecutar la fase simultánea, consultar el detalle del historial y volver a la lista. En el chat se conserva el indicador de conexión y se puede consultar quién ha reaccionado.
- **U10 a U13.** Elegir qué dispositivo proporciona cámara o micrófono, ajustar voz y reproducción y comprobar qué está silenciando los avisos.
- **U14 a U17.** Revisar perfil, inicio, comentarios, conexión y actualizaciones. Ver juntos se ha retirado de la navegación y se mantienen los enlaces existentes.

La revisión con dispositivos reales debe incluir teclado y tacto, avisos del sistema y la legibilidad al cambiar entre la llamada y los ajustes.

## Diagnóstico y orden de implementación

El problema que más se repite es la pérdida de contexto. «Nombre» no dice que ordena. «Usar» no identifica al emisor. Una acción en gris obliga a buscar qué falta. La prueba simultánea sí tiene datos, pero el resultado los relega a dos notas. Conservaría la identidad visual de QuicNet, las métricas de subida y bajada y la navegación existente donde ya funciona. Los cambios de estructura más importantes son el flujo de compartir, la prueba de red y la ficha de contacto.

La revisión corresponde al árbol local sobre `d36e40e`, con las modificaciones de velocidad y ajustes presentes. Las propuestas de diseño y objetivos de rendimiento son criterios para validar con usuarios. Las observaciones de código, las medidas de Chromium y los síntomas comunicados se distinguen en cada apartado.

| Entrega | Cambios independientes | Qué desbloquea |
| --- | --- | --- |
| 1 · Control | [ ] U01 P1 · [ ] U11 P0 junto con T01 · [ ] U17 P2 | Interacciones previsibles, salida de errores y navegación más corta |
| 2 · Identidad | [ ] U02 P1 · [ ] U03 P1 · [ ] U04 P1 · [ ] U10 P1 | Selección compartida, altas, gestión y dispositivos sin ambigüedad |
| 3 · Tareas | [ ] U05 P1 · [ ] U06 P1 · [ ] U07 P1 | Compartir una carpeta o unidad, medir y revisar una prueba |
| 4 · Conversación | [ ] U08 P1 · [ ] U09 P2 · [ ] U12 P1 · [ ] U13 P1 | Chat estable, controles de medios y avisos comprensibles |
| 5 · Ajustes | [ ] U14 P2 · [ ] U15 P2 · [ ] U16 P1 | Preferencias breves, ayuda contextual y errores accionables |

Ejecutar cada identificador por separado. U17, U08 y U16 pueden adelantarse sin esperar a los componentes compartidos. Las referencias T corresponden al plan técnico. Los bloqueos de audio tienen precedencia sobre los cambios estéticos.

## U01 · Reglas comunes de interacción

**Evidencia.** Se repiten secciones con introducción, segunda explicación, controles y botón aislado. Hay reglas locales de selección de texto en [components.css](../../QuicNet.Shared/wwwroot/components.css) y [voice-room.css](../../QuicNet.Shared/wwwroot/voice-room.css). El alcance de la selección molesta varía por pantalla.

1. Adoptar tres disposiciones. Preferencia inmediata en una fila con nombre y control. Formulario con acción alineada al último campo y estado junto a ella. Tarea en curso con contenido principal y acción de detener visible. Eliminar títulos que repiten la pestaña y explicaciones del mecanismo interno. Conservar consecuencias, privacidad y avisos previos a acciones irreversibles.
2. Una acción deshabilitada debe indicar en el mismo grupo qué falta y cómo resolverlo. Conservar el contenido si falla. Usar estados visibles de progreso, éxito y error, icono y texto además del color. Anunciar cambios relevantes mediante regiones de estado, sin leer cada actualización de velocidad.
3. Aplicar `user-select: none` solo a navegación, etiquetas de botones, iconos, encabezados de interfaz y miniaturas ornamentales. Evitar arrastre accidental de avatares. Mantener selección de mensajes, campos, nombres útiles, rutas, códigos, errores y datos. Un avatar interactivo abre vista ampliada con zoom, cerrar y copiar si la plataforma lo permite. Si falla el portapapeles, ofrecer guardar o abrir la imagen.
4. Mantener foco visible, teclado y gesto de volver. Objetivo táctil de 44 px en acciones principales. Con movimiento reducido, sustituir animación por estado estático legible. No bloquear zoom ni selección con manejadores globales.

**Cierre.** Recorrer Inicio, chat y Ajustes con Tab, toque y texto al 200 %. Al arrastrar por una barra no queda seleccionada toda la interfaz. Siguen funcionando copiar un error, editar texto, ampliar una foto y volver al control original. Comprobar ambos temas.

## U02 · Un buscador de contactos para todas las tareas

**Evidencia.** [Disco](../../QuicNet.Shared/wwwroot/virtual-disk.js) reconstruye listas de nombres. [Velocidad](../../QuicNet.Shared/wwwroot/speedtest.js) genera opciones de confianza con latencia. [Dispositivos virtuales](../../QuicNet.Shared/wwwroot/virtual-devices.js) ordena nombres y puede dejar seleccionado el primero. [Inicio](../../QuicNet.Shared/wwwroot/experience.js) ya combina contactos y ofrece búsqueda. Extraer de ahí la representación común sin duplicar la política de permisos.

1. Separar datos y presentación. Combinar alias y foto guardados con presencia actual. Distinguir «Conectado», «Disponible», «Conectando» y «Sin conexión» según el estado real. Identificar con las claves del modelo, nunca por nombre. Una fila muestra avatar o iniciales, nombre, estado en texto y un segundo dato breve para homónimos, como dispositivo o red.
2. Campo «Buscar contacto» con lista anclada en escritorio y selector a pantalla completa en móvil. Mostrar conectados primero y después disponibles y desconectados, con orden alfabético estable en cada grupo. Filtrar por nombre, alias y dispositivo, ignorando mayúsculas y acentos. Mantener consulta y fila activa al actualizar presencia. Evitar saltos de orden mientras se navega.
3. Usar el [patrón de cuadro combinado de W3C](https://www.w3.org/WAI/ARIA/apg/patterns/combobox/). Flechas recorren, Intro elige, Escape cancela, Tab continúa. Anunciar número de coincidencias, marcar la opción activa y diferenciar «Sin contactos», «Sin coincidencias» y «Nadie disponible». Abrir «Añadir contacto» solo donde proceda.
4. Migrar un consumidor por cambio. Mantener el contrato de cada uno y comprobar elegibilidad otra vez al confirmar. No sustituir automáticamente al elegido si se desconecta.

| Contexto | Elegibilidad y valor que debe conservar |
| --- | --- |
| Compartir o enviar | Contactos autorizados. Para conceder acceso usar `certHash`. Mantener la posibilidad de conceder a un contacto guardado sin conexión cuando se admita |
| Compartido conmigo | Identificador del dispositivo y estado actual. No confundirlo con el destinatario de un permiso |
| Velocidad | Pares de confianza elegibles por la API, conectados primero y latencia secundaria. El código filtra por confianza y la API intenta abrir una sesión. Comprobar conectividad por separado |
| Dispositivos virtuales | Identificador del contacto de confianza, explícito o heredado de su ficha. Ningún primer elemento implícito |
| Excepciones de notificación | Contacto guardado y su regla efectiva. Mostrar si hereda el ajuste general |

**Cierre.** Con 0, 1, 100 y 1.000 contactos ficticios, encontrar «Álex» escribiendo «alex», distinguir dos homónimos y elegir solo con teclado o toque. Objetivo de respuesta inferior a 100 ms en el percentil 95 en el equipo de referencia. Medir antes de introducir listas virtualizadas. Si se retira la confianza, bloquear la acción y mantener el resto del formulario.

## U03 · Inicio y alta de contacto

**Verificado.** En la captura a 390 px se lee «Estado: todos» junto a «Nombre». [openContactInvitation](../../QuicNet.Shared/wwwroot/experience.js) abre un diálogo modal y asigna foco inicialmente. El fallo intermitente después de interactuar lo comunicó el usuario.

1. Mostrar etiquetas persistentes «Filtrar por estado» y «Ordenar por» sobre sus controles. En móvil resumir la selección al plegar, por ejemplo «Conectados · Orden por nombre». Mantener búsqueda, filtros y orden al volver de una ficha.
2. Separar «Añadir contacto» de «Compartir mi código». Para recibir, abrir una sola superficie con campo visible «Código o enlace», acción de pegar, resultado de validación y «Revisar contacto». En la revisión mostrar nombre, dispositivo, red y decisión de confianza. Mantener las comprobaciones de identidad, duplicados y códigos caducados. Dejar la entrada manual avanzada como acción secundaria.
3. En el paso de recepción, poner el cursor en el campo y devolverlo tras pegar, limpiar o fallar. Si se pulsa una tecla imprimible, Retroceso o Supr desde una zona neutra del diálogo, dirigir la edición al campo conservando selección y deshacer. Dejar que los botones atiendan Espacio e Intro. Respetar composición, atajos, lectores de pantalla y otros campos. Sin captura global de teclas, sin robar el foco al tabular. Al cerrar, volver al origen.
4. En la lista de Inicio, permitir empezar una búsqueda al teclear desde una zona neutra. Suspenderlo con menús, diálogo o editor abiertos. Nunca borrar una ficha por pulsar Supr al buscar.

**Cierre.** Abrir, escribir, pulsar el margen, borrar, pegar, corregir, recibir una actualización de estado y continuar sin perder caracteres. Probar portapapeles denegado, teclado móvil, Escape y navegación atrás. La pantalla de compartir código no intercepta escritura.

## U04 · Ficha rápida y gestión avanzada

**Verificado.** [experience.js](../../QuicNet.Shared/wwwroot/experience.js) ofrece ajustes rápidos. [dashboard.js](../../QuicNet.Shared/wwwroot/dashboard.js) ya contiene `openSavedPeerEditor`, con red, direcciones, puertos, dirección onion y bloqueo de destinos. [Ajustes](../../QuicNet.Shared/wwwroot/views/settings.html) distribuye información entre varias listas.

1. Mantener en la ficha Mensaje, Llamar y Ajustes. En Ajustes agrupar conexión automática, búsqueda continua cuando aplique y Administrador con consecuencias claras. Añadir «Editar conexión…» que abra el editor existente sobre el contacto exacto. Si falta guardarlo, ofrecer ese paso de forma explícita.
2. Convertir la gestión avanzada en directorio buscable y detalle seleccionado. En móvil, lista y ficha consecutivas con retorno a la misma posición. Separar «Guardados», «Por revisar» y «Descubiertos». Mover sesiones y métricas a Diagnóstico con enlace desde la ficha. Agrupar edición en «Identidad», «Conexión» y «Permisos».
3. Distinguir destino guardado y dirección observada, con resumen del cambio antes de guardar. Validar formato, rangos y red. Mantener huella y tipo de red inmutables al editar. Preservar el control de permisos y la confirmación al otorgar administración. Explicar la dirección del permiso según T03. Nunca escribir directamente en la base de datos.
4. Cargar detalles pesados solo al abrirlos. Conservar borrador ante actualizaciones de presencia. Si la ficha cambió durante la edición, permitir revisar antes de sobrescribir. Separar acciones destructivas y exigir confirmación específica para cambios masivos.

**Cierre.** Editar un destino desde Inicio y verlo reflejado tras reiniciar. Cancelar deja intactos los datos. Probar homónimos, contacto no guardado, dato inválido, WAN y Tor. Al volver se conserva la selección. Los cambios rápidos y avanzados muestran el mismo perfil.

## U05 · Compartir una carpeta o un disco USB

**Verificado.** `diskGrant` exige ruta y destinatario para la concesión local. Hay ayuda para el destinatario, pero está separada de la acción. [VirtualDiskService](../../QuicNet.Shared/VirtualDisk/VirtualDiskService.cs) contempla raíces y unidades extraíbles y exige identificar el volumen en Windows. El usuario pudo reconocer que faltaba el contacto. La imposibilidad de compartir cualquier raíz no está demostrada.

**Flujo propuesto.** «Compartir archivo, carpeta o unidad» abre una sola vista de preparación. Permitir elegir origen y destinatario en cualquier orden. En escritorio, explorador a la izquierda y resumen editable a la derecha. En móvil, campos consecutivos con resumen y acción final visibles al terminar.

| Área | Ejemplo de contenido y acción |
| --- | --- |
| Qué compartir | «Este equipo › VIAJES (E:) › Fotos». Acciones distintas para entrar en una carpeta y elegirla. En la raíz, «Compartir toda la unidad E:» |
| Con quién | «Elegir contacto» mediante U02. Al llegar desde una ficha, mostrar la persona ya elegida y «Cambiar» |
| Permisos | «Solo lectura» inicial para una carpeta nueva. Escritura, borrado si procede, solo depósito y caducidad con las restricciones existentes |
| Revisión | «Ana podrá leer Fotos hasta mañana». Para una unidad completa indicar expresamente que incluye sus subcarpetas |
| Confirmar | Si falta algo, ofrecer «Elegir contacto» o «Elegir ubicación» y llevar allí. Solo «Compartir» crea el permiso |

1. Separar explorar, seleccionar y conceder. Elegir una carpeta no concede nada, cambiar de destinatario no borra la ruta y cambiar de carpeta no pierde el contacto. No mezclar el envío puntual o la bandeja de recepción con los permisos permanentes.
2. Mostrar unidades disponibles con etiqueta y letra. Diferenciar «No hay permiso», «Se ha desconectado la unidad» y «No se puede identificar de forma segura». Revalidar [el volumen](../../QuicNet.Shared/VirtualDisk/WindowsDiskVolume.cs) al confirmar y al acceder. Respetar el selector y los permisos del sistema en Android.
3. Tras conceder, mostrar a quién, qué, hasta cuándo y «Revocar». Evitar que una actualización repita la concesión. Mantener agrupación por carpeta o contacto en Mis accesos.

**Cierre.** Compartir primero eligiendo carpeta y después persona, y a la inversa. Probar carpeta normal, raíz USB, retirada antes de confirmar, otro USB con la misma letra, permiso caducado y revocación. Ningún dispositivo sustituto hereda acceso. Con teclado se identifica el requisito pendiente sin buscar otra sección.

## U06 · Dar protagonismo a la prueba de velocidad

**Verificado.** [speedtest.js](../../QuicNet.Shared/wwwroot/speedtest.js) ya procesa `Both` y la marca como tercer paso. En el resultado observado aparecen 228,1 y 91 Mbps en grande, con 170 y 73 Mbps simultáneos en letra secundaria. El formulario permanece a la izquierda. La corrección principal pertenece a la presentación de los datos.

1. **Preparar.** Contacto U02, prueba completa por defecto, duración y botón Iniciar. Mostrar el coste temporal y advertencia de tráfico en una línea. Reservar más opciones para elegir solo una dirección o simultánea. Evitar métricas vacías que parezcan ceros.
2. **Medir.** Plegar el formulario a una línea con persona, modo y duración. Dar al gráfico el ancho útil. Mantener «Cancelar» accesible. Mostrar conexión y latencia inicial antes de numerar las fases de transferencia. «1 de 3 · Bajada», «2 de 3 · Subida» y «3 de 3 · Simultánea». Si solo se pide una, mostrar una.
3. **Simultánea.** Cambiar el título y activar dos lecturas grandes con flechas y etiquetas, series diferenciadas y reloj común. Mantener progreso monótono al alternar paquetes. Conservar referencias individuales sin mezclarlas con los valores en vivo. Dar prioridad visual a la tercera fase incluso sin animación.
4. **Resultado.** Mostrar «Por separado» y «A la vez» con columnas de bajada y subida. En móvil conservar la comparación en dos filas. «Repetir» usa la misma configuración y «Cambiar prueba» la vuelve a abrir. Una interrupción conserva resultados válidos e identifica los pendientes. Mantener historial debajo.

| Resultado de ejemplo | ↓ Bajada | ↑ Subida |
| --- | ---: | ---: |
| Por separado | 228,1 Mbps | 91,0 Mbps |
| A la vez | 170,0 Mbps | 73,0 Mbps |

**Cierre.** Recorrer completa y los tres modos individuales. Comprobar pausa de eventos, recarga, cancelación, pérdida de contacto y resultado parcial. El modo simultáneo solo no duplica cifras como si fueran medidas aisladas. Probar a 320, 390, 768 y 1440 px. Conservar el foco al cambiar de Iniciar a Cancelar y de ahí a Repetir.

## U07 · Consultar el historial sin expandir filas

**Medición.** En Chromium con una prueba completa simulada de tres fases y datos de calidad, abrir `.speed-history-details` dentro de la última celda cambió la altura del mismo `tr` de 56,5 a 1.402,7 px a 1440 × 900. A 390 × 900 pasó de 358,5 a 1.752,3 px. El detalle modifica también la posición de las demás filas.

1. Conservar una fila compacta con hora, contacto, velocidades, estado y «Ver detalle». En móvil agrupar contacto y hora en la primera línea, métricas y estado debajo. El objetivo es comparar varias pruebas sin recorrer registros técnicos.
2. Abrir un panel lateral superpuesto en escritorio y una vista completa en móvil, dentro de la aplicación. Mantiene el lugar de lectura, evita otra ventana y funciona con el botón Atrás. Enlazar el detalle por `testId` mientras exista en el historial de sesión. Reutilizar la comparación de U06 y el mismo componente para resultados recientes e históricos.
3. Jerarquía del detalle por resultado, comparación, latencia y tabla corta por fase. Bajo «Diagnóstico» dejar pérdida, variación, bytes, tiempos y error copiable. Usar el resultado histórico aunque el contacto ya no esté conectado. Si se elimina la prueba, avisar y volver a la lista.
4. Al abrir, enfocar el título. Al cerrar con Escape, Atrás o botón, restaurar fila, desplazamiento y foco. Evitar que los eventos de otra prueba sustituyan el detalle. Actualizar [la prueba que hoy exige expansión en línea](../../QuicPunchTests/Tests/SpeedTestBrowserTests.mjs) conservando las comprobaciones de datos.

**Cierre.** La altura de la fila de origen cambia como máximo 1 px por redondeo al abrir y cerrar. Probar 50 resultados, contacto largo, fase incompleta, historial limpiado y zoom del 200 %. En móvil no hay desplazamiento horizontal de página.

## U08 · Mantener estable la conversación mientras conecta

**Verificado.** [renderChat](../../QuicNet.Shared/wwwroot/chat.js) vacía la lista con `QP.clear(list)`. En Chromium, emitir `status_updated` con el mismo estado desconectó el primer nodo de contacto y lo sustituyó por otro. Esto puede reiniciar la animación. Aún hay que observar un intento real prolongado para confirmar si también se reinicia la conexión.

1. Registrar por separado el identificador de intento y la identidad del nodo. Comparar cambios de estado, reintentos de transporte y renderizados provocados por escritura, mensajes o presencia.
2. Mantener una fila por identificador estable y actualizar solo los valores que cambiaron. Conservar avatar, indicador, foco, menú y selección. Reordenar solo cuando haya actividad que cambie el orden. Reutilizar el indicador mientras el estado siga siendo «Conectando».
3. Distinguir conexión en curso, reintento, fallo y «Volver a intentar». Anunciar una transición una vez. Con movimiento reducido, mostrar texto e icono quieto.

**Cierre.** Emitir 30 actualizaciones idénticas durante una conexión lenta y comprobar igualdad del nodo y continuidad de la animación. Probar dos conversaciones conectando a la vez. Ni se mezclan identidades ni se pierde el borrador o la posición de lectura.

## U09 · Reacciones y archivos legibles

**Evidencia.** [chat-social.js](../../QuicNet.Shared/wwwroot/chat-social.js) ya agrupa reacciones y distingue las propias. El problema comunicado es de uso y presentación. Mantener envío de texto y emojis, estados de entrega y compatibilidad del historial.

- **Reacciones.** Fila breve bajo el mensaje con emoji y recuento. Marcar la propia con contorno y estado accesible. Al pulsar, añadir o quitar. Mostrar quién reaccionó al abrir el detalle. Ofrecer un conjunto frecuente y «Más» desde la acción de reaccionar. Teclado, toque y menú explícito deben funcionar sin depender de pasar el ratón.
- **Archivos.** Una pieza integrada en la burbuja, con tipo o miniatura, nombre con extensión visible, tamaño y una acción según el estado. Mientras se transfiere, progreso, cantidad y cancelar. Al terminar, descargar o abrir según disponibilidad. En fallo, motivo y reintentar sin duplicar envío. Reservar espacio desde el inicio para impedir saltos.
- **Cierre.** Probar un archivo con nombre muy largo, varios adjuntos, descarga interrumpida, envío pendiente sin conexión, reacciones simultáneas y vuelta al chat. Verificar que se puede copiar el nombre y que una reacción accidental se revierte. No abrir automáticamente contenido recibido.

## U10 · Del móvil al PC con un destino explícito

**Verificado.** En [index.html](../../QuicNet.Shared/wwwroot/index.html) el acceso desde Ajustes promete usar otro dispositivo sin llamar. El diálogo posterior sí elige contacto. Falta anticipar ese paso y evitar el primer nombre implícito.

1. En Ajustes → Voz y vídeo ofrecer «Usar cámara o micrófono de otro dispositivo…» y «Elegir dispositivo». Desde una ficha o llamada abrir con esa identidad ya fijada a la vista. Permitir cambiarla de forma explícita antes de solicitar.
2. Mostrar un resumen real, por ejemplo «Móvil de Ana → Este PC». Seleccionar cámara, micrófono o ambos. Detectar requisitos por recurso y ofrecer instalación en esa fila. Si falta un controlador, conservar utilizable el otro recurso. Mostrar el alcance temporal de T04 solo al elegir micrófono.
3. Etiquetar la acción según la elección, por ejemplo «Solicitar micrófono a Ana». Mostrar «Conectando», «Esperando permiso» o «Preparando» según estados confirmados. Un mensaje neutro es preferible a afirmar que el otro dispositivo está esperando una decisión si se desconoce.
4. Una vez activo, mostrar vista previa, nivel, qué seleccionarán las demás aplicaciones y «Detener». En el móvil, indicador continuo con destinatario y parada local, también para administrador. Mantener acceso a la parada al navegar fuera de Llamadas.

**Cierre.** Probar sin llamada, desde la ficha, sin contactos, con dos nombres iguales, instalador cancelado, rechazo y permisos del sistema. Nunca se envía una petición al primer contacto por omisión. Al detener se ve el resultado de la restauración de T04.

## U11 · Llamadas y ajustes de audio

**Verificado.** [voice.js](../../QuicNet.Shared/wwwroot/voice.js) distingue silencio recibido y enviado. «Silenciar mi voz para ella» exige interpretar la dirección y presupone género. El ajuste de tono saliente ocupa una sección. La prueba de bloqueo está en T01.

| Alcance | Control propuesto | Estado o acción inversa |
| --- | --- | --- |
| Lo que oigo de Ana | «Silenciar a Ana» junto a «Volumen de Ana» | «Volver a oír a Ana» |
| Lo que envío a Ana | «Dejar de enviar mi voz a Ana» | «Enviar mi voz a Ana» |
| Toda la llamada | «Silenciar mi micrófono» | «Activar mi micrófono» |
| Audio saliente de espera | «Tono al llamar» en Sonidos | «Silenciado por No molestar» cuando proceda |

1. Agrupar el menú por «Lo que recibo» y «Lo que comparto». Mantener diferenciadas «Pedir pantalla», «Solicitar control remoto» y «Usar cámara o micrófono». Conservar confirmaciones, permisos y volumen individual. Expresar también el alcance en el nombre accesible.
2. Hacer accesible Voz y vídeo tanto en Ajustes generales como durante la llamada. En **Micrófono** poner selector, nivel y prueba de retorno. En **Altavoces**, selector y sonido de prueba. Inspiración funcional en [la prueba de micrófono de Discord](https://support.discord.com/hc/en-us/articles/360020641332-Mic-Testing). Mostrar la salida efectiva, permitir detener la prueba y evitar enviar la muestra a terceros.
3. Implementar los estados y recuperación de T01 por fila. Si el dispositivo desaparece, explicar cuál quedó activo. Evitar cualquier bloqueo de toda la ventana. Integrar los perfiles de T06 en una línea «Calidad de voz». Mover los valores exactos a Avanzado sin perder preferencias.
4. Mantener el tono saliente como preferencia compacta en Sonidos, con un acceso a ella desde la llamada. No molestar debe indicar por qué no suena sin desactivar la elección guardada.

**Cierre.** En llamada de tres, silenciar a una persona, dejar de enviarle voz y comprobar con las otras dos el efecto de cada acción. Confirmar que el silencio global prevalece al reactivar un destinatario. Reproducir el error de salida de T01 y colgar desde la misma ventana.

## U12 · Elegir una experiencia de vídeo

**Verificado.** Existen perfiles locales, controles de motor y opciones del emisor. T07–T09 delimitan qué se puede prometer en cada plataforma.

1. En «Al compartir» elegir primero fuente y destinatarios. Mostrar «Automático · recomendado» y un resumen del resultado previsto. Ofrecer «Conversación», «Texto y escritorio» y «Vídeo» solo con parámetros probados. Mover códec manual y diagnósticos de aceleración al nivel avanzado. Ocultar la elección habitual de motor.
2. En «Al ver una pantalla», proponer «Interacción» con respuesta rápida, «Equilibrada» como opción general y «Fluidez» para suavizar pequeñas interrupciones. Tras validar T09, añadir «Película · puede ir varios segundos por detrás» y «Volver al directo». Mostrar precarga y espera solo cuando ocurren.
3. Desde el visor, distinguir «Cómo lo veo» de «Ajustar lo que envía Ana». Mostrar esta última acción según permisos. Señalar si cambiar el envío afecta al resto del grupo. Una recomendación se explica en una línea, por ejemplo «Compatible con las tres personas». Si faltan datos, decir «Comprobando compatibilidad».

**Cierre.** Un usuario puede compartir sin saber qué es un códec, cambiar cómo recibe y volver a su ajuste habitual. Un usuario avanzado puede comprobar el motor efectivo y corregir una incompatibilidad. Probar receptor antiguo, grupo mixto y cambio de fuente.

## U13 · Notificaciones con un resultado explicable

**Verificado.** [settings.html](../../QuicNet.Shared/wwwroot/views/settings.html) y [app-settings.js](../../QuicNet.Shared/wwwroot/app-settings.js) combinan permisos, reglas, canales, silencios y pruebas. T05 distingue la entrega del sonido.

1. Abrir con el estado efectivo, por ejemplo «Avisos activos», «En silencio hasta las 18:00» o «Windows tiene los avisos desactivados». Colocar la acción correctiva al lado. Si el guardado automático falla, revertir el control y mostrar motivo y reintento.
2. Ordenar por decisión. Primero Activar avisos y No molestar. Después Dónde aparecen, contenido visible y si deben aparecer con la aplicación enfocada. En Sonidos reunir volumen, tono, «Escuchar sonido», tono al llamar y «Probar notificación». Separar calendario silencioso de excepciones.
3. Plegar «Por tipo de aviso» y «Excepciones por contacto» con resumen del número de cambios. Mostrar «Usar ajuste general», el resultado efectivo y «Restablecer». Reutilizar U02. En móvil, sustituir la matriz ancha por filas de resumen con edición individual.
4. Al probar, mostrar el resultado por canal junto al botón. Ejemplo «Aviso mostrado sin sonido. El volumen está a cero». Si el sistema no confirma la entrega, usar «Enviado al sistema». Evitar un diálogo de aceptación para una prueba normal.

**Cierre.** Una persona debe poder silenciar hasta mañana, averiguar por qué una prueba no sonó, escuchar un tono y modificar una excepción sin buscar en otras categorías. Verificar las combinaciones de T05, persistencia y acceso con teclado.

## U14 · Perfil, inicio y comentarios

| Pantalla actual | Cambio concreto | Criterio de aceptación |
| --- | --- | --- |
| Perfil explica AVIF, píxeles y kilobytes | Mostrar perfil WAN o Tor activo, vista previa, «Cambiar foto o vídeo» y «Quitar». Al editar, encuadre, zoom, cancelar y guardar. Explicar límites solo ante un archivo que no se pueda usar | Probar foto, vídeo, error de conversión y cancelación. Conservar el avatar previo si falla. Mantener límites internos y separación de perfiles |
| «Siempre disponible» termina con «Salir de QuicNet» | Dejar las preferencias de inicio y segundo plano en filas. Asociar la limitación de desarrollo solo a inicio automático. Mover «Salir de QuicNet» al menú de aplicación, accesible con teclado incluso si se mantiene la ejecución en segundo plano. Mantener Batería junto al ajuste de Android | Cerrar ventana, continuar en segundo plano y salir por completo son distinguibles. No modificar autoinicio, accesos ni asociaciones de la instalación normal desde desarrollo |
| Comentarios deja «Enviar comentario» separado del mensaje | Colocar contador y envío en el pie del editor. Mostrar confirmación o error junto al texto. Resumir qué información acompaña al mensaje, mantener enlace de privacidad y la condición de Tor | Conservar borrador al fallar, impedir doble envío y limpiar solo tras confirmación. Verificar con API simulada, sin mandar comentarios reales |

Aplicar una fila por cambio. Mantener [procesamiento de avatar](../../QuicNet.Shared/wwwroot/avatar-media.js) y la lógica de preferencias existente. La ayuda técnica se ofrece al resolver errores, sin ocupar la vista inicial.

## U15 · Método de conexión a Tor

**Verificado.** [La configuración](../../QuicNet.Shared/wwwroot/views/settings.html) ofrece cuatro nombres con una explicación común. [TorRuntimeManager](../../QuicPunch/Tor/TorRuntimeManager.cs) implementa el orden automático indicado abajo.

Conservar un selector compacto. Actualizar una sola línea debajo según el valor provisional y asociarla al control para lectores de pantalla. «Comparar métodos» despliega las cuatro frases a petición. Dejar visible la diferencia entre selección pendiente y método en uso. Aplicar solo al guardar y conservar la selección anterior ante fallo.

| Opción | Ayuda breve propuesta |
| --- | --- |
| Automático · recomendado | Prueba Directa, Snowflake y después obfs4 hasta encontrar conexión. |
| Directa | Conecta a Tor sin puente si tu red lo permite. |
| Snowflake | Conecta a través de intermediarios voluntarios cuando falla la conexión directa. |
| obfs4 | Usa un puente que disimula el tráfico de Tor si tu red lo bloquea. |

Para «Más información», enlazar la [guía del Proyecto Tor sobre puentes y transportes](https://support.torproject.org/tor-browser/circumvention/unblocking-tor/).

**Cierre.** En móvil y con teclado se puede comparar y cancelar sin cambiar la ruta activa. Una conexión fallida permite volver a Automático. Aplicar el mismo criterio de ayuda contextual al método de apertura de puertos sin mezclar ambos ajustes.

## U16 · Actualizaciones centradas en la acción

**Verificado.** [updates.js](../../QuicNet.Shared/wwwroot/updates.js) escribe el error en el mismo texto de estado y reproduce la explicación de los 15 minutos. [updates-help.html](../../QuicNet.Shared/wwwroot/updates-help.html) incluye instrucciones de publicación para desarrollo.

1. En la vista principal mostrar versión, canal, actualización automática, estado y una acción adecuada. Ejemplos «Estás al día», «Descargando · 42 %», «Lista para instalar» o «Se instalará al terminar la llamada» solo si eso describe fielmente la espera. Si también requiere inactividad, preferir «Lista para instalar cuando dejes de usar QuicNet».
2. Retirar instrucciones de publicación del recurso entregado al usuario. Conservar el contenido de mantenimiento útil en [documentación de despliegue](../deployment/auto-updates.md). Reducir la ayuda pública a instalación, reinicio, permisos y recuperación. Revisar enlaces directos y pruebas que esperen el texto antiguo.
3. Definir un estado de error persistente con icono, color de peligro, título, explicación corta y acción. Ejemplo «No se pudo comprobar la actualización. Reintentar». Diferenciar fallo de red, permiso, descarga y verificación. Ante fallo de integridad, impedir instalación y ofrecer volver a descargar si procede. Proporcionar detalle copiable y evitar que el siguiente refresco borre un fallo pendiente.
4. Mantener canales, validaciones de identidad, firmas, hashes, compatibilidad AOT y espera real por actividad o llamadas. Evitar exponer al usuario el funcionamiento del publicador.

**Cierre.** Forzar cada fallo en una simulación, identificarlo sin depender del color, recuperarse y ver la versión disponible si sigue siendo válida. Confirmar que la ayuda distribuida no contiene pasos de publicación. Ninguna prueba debe publicar o instalar una versión real.

## U17 · Retirar Ver juntos de la interfaz

**Alcance elegido.** Ocultar la función y dedicar el esfuerzo de reproducción a llamadas. Conservar el protocolo y los datos para poder revertir la decisión por separado.

1. Centralizar la visibilidad en la navegación de [index.html](../../QuicNet.Shared/wwwroot/index.html), [app.js](../../QuicNet.Shared/wwwroot/app.js) y [dashboard.js](../../QuicNet.Shared/wwwroot/dashboard.js). Revisar Inicio, barra lateral, Más, acciones por contacto, permisos, avisos y accesos rápidos. Evitar huecos y la carga del marco oculto.
2. Para enlaces antiguos a la página integrada, mostrar una salida clara a Llamadas sin iniciarla. Revisar el acceso directo a la vista independiente y las invitaciones entrantes. Evitar acciones que conduzcan a una pantalla oculta o que acepten automáticamente una invitación por haber retirado el botón. No cambiar permisos almacenados.
3. Mantener separadas las pruebas de navegación general y las de compatibilidad interna de QuicWatch. Probar escritorio y móvil con capacidad disponible y ausente, recarga de ruta antigua y navegación atrás.

**Cierre.** No aparece «Ver juntos» ni «QuicWatch» en los recorridos normales. Chat, llamadas, red privada, velocidad y disco siguen accesibles. Restaurar visibilidad no exige migrar datos.

## Comprobaciones y seguimiento

**Ejecutado antes de redactar los planes.** Pasaron 5 de 5 suites de Chromium contra respuestas simuladas, con el árbol local de la revisión.

```powershell
node scripts/test-web.mjs --browser --filter=SpeedTest --filter=VirtualDisk --filter=VirtualDevices --filter=ContactHome --filter=ConnectionModes
```

Además se revisaron las capturas de contactos, disco y velocidad, y el texto renderizado de perfil, actualizaciones, contactos avanzados y notificaciones. El detector de diseño sobre la pantalla inicial de velocidad señaló una palabra aislada en la última línea de `#speedTestEstimate`. Es un aviso tipográfico secundario. Las mediciones de U07, U08 y T01 se hicieron por separado en la [vista de prueba aislada](../../scripts/preview-webui.mjs) con la [infraestructura de Chromium](../../QuicPunchTests/Fixtures/BrowserFixture.mjs). No se verificaron gestos en un móvil físico, tecnologías de asistencia reales ni el host de escritorio con sus controladores.

**Por qué pasan las pruebas pese a estos problemas.** La suite de velocidad comprueba que el detalle se expanda y muestre los datos. No limita la altura de la fila. Comprobar que un selector tenga opciones tampoco mide cuánto tarda alguien en encontrar a la persona correcta. Las siguientes pruebas deben conservar la cobertura funcional y añadir las condiciones de uso de cada tarea.

| Cambios | Suites de partida para la implementación | Comprobación adicional |
| --- | --- | --- |
| U01–U04 | ContactHome, ContactReview, ContactSignals, ConnectionModes, ProfileAvatar y SavedPeerEditor en web | Foco, zoom, nombres repetidos y actualización de presencia |
| U05 | VirtualDisk y C# `virtual-disk` | USB real, reconexión y volumen distinto |
| U06–U07 | SpeedTest en navegador y web | Medir altura, posición y foco antes y después. Fases individuales y simultáneas |
| U08–U09 | ChatOverview, ChatIsolation, ChatOutbox, ChatSocial, ChatUsability y ChatFileTransfer en web | Identidad del nodo, reacciones pendientes y transferencia interrumpida |
| U10–U12 | VirtualDevices, VoiceRoom, ScreenViewer y VoiceBitrate en web | Aplicar también la matriz del plan técnico |
| U13–U16 | AppBehavior, NotificationDefaults, SettingsNavigation, ProfileAvatar, ConnectionSettings y Updates | Fallos de guardado y permisos. Sin envíos reales ni instalaciones |
| U17 | WorkspaceLayout, WatchState y WatchRoom | Rutas antiguas, navegación móvil y compatibilidad interna |

Usar `node scripts/test-web.mjs --browser --filter=Nombre` para navegador o `--web` para JavaScript. Elegir los filtros de la entrega y agrupar en una sola llamada las suites C# que correspondan. Los nombres de la tabla son filtros, no resultados adicionales.

### Validación con personas antes de cerrar cada entrega

Proponer una ronda breve con cinco participantes, incluyendo alguien que no conozca QuicNet y alguien que use muchos contactos. Observar sin explicar los controles. Registrar finalización, tiempo, errores, ayuda solicitada y si identifican el resultado. Objetivo inicial de cuatro de cinco sin ayuda en cada tarea y cero destinatarios equivocados, permisos accidentales o pérdidas de sonido.

1. Encontrar a Alex entre dos personas con el mismo nombre, ordenar la lista y editar la dirección de la persona correcta.
2. Compartir una carpeta empezando por la ubicación y una unidad empezando por la persona. Revocar ambas.
3. Identificar cuándo se miden las dos direcciones a la vez, comparar sus valores y consultar una prueba anterior sin perder el lugar.
4. Usar el móvil como micrófono, explicar quién comparte, volver al micrófono anterior y distinguir los dos silencios en una llamada.
5. Descubrir por qué no suena una prueba, recuperar el aviso y reconocer un error de actualización.

**Registro por tarea.** Anotar identificador, escenario inicial, cambio, versión, pruebas ejecutadas, evidencia antes y después, limitaciones y forma de volver atrás. Marcarla como terminada cuando se cumpla su criterio de cierre. Un cambio visual no da por resuelto un fallo del motor.
