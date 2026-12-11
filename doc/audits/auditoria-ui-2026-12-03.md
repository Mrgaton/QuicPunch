# Auditoría UI de QuicNet · 3 de diciembre de 2026

**Modo AUDIT · QuicNet 1.2.9, compilación 40 · árbol de trabajo sobre `8ebfde1`.** La prioridad es que la navegación inferior de móvil deje visible el control que recibe el foco. También se confirmó un desajuste entre el texto visible y el nombre accesible en la barra lateral, un hueco al expandir una invitación en escritorio y saltos de diseño durante el arranque. El ciclo deja cuatro hallazgos de producto confirmados y uno reproducible en la prueba de chat, pendiente de verificar con el servicio real. El código de la aplicación y las suites existentes se conservaron durante este ciclo.

## Alcance e inventario

La aplicación usa HTML, CSS y JavaScript sin un framework de componentes, con vistas integradas en una SPA que sirve el WebUI de QuicNet. La navegación, los diálogos, los formularios y los estados de botones comparten estilos. La paleta oscura cambia según el modo de conexión. QuicWatch tiene su propia interfaz y aparece también dentro de la SPA.

| Superficie | Cobertura del ciclo |
| --- | --- |
| Inicio y contactos | Inicio, filtros y búsqueda, identidad, invitaciones, conexión y permisos de contactos. Las suites ejercitaron contactos de confianza, pendientes y administración, con identidades de prueba. |
| Mensajes | Conversación activa, estado vacío, retención, envío en cola, recibos, búsqueda, adjuntos, menú, teclado y gestos de móvil. La comprobación de retención cruzada falló en el conjunto original. |
| Llamadas y Ver juntos | Llamadas en reposo y activas simuladas, cámara, pantalla, dispositivos, sonido, finalización, sala QuicWatch, roles y rechazo de permisos. |
| Herramientas | Red privada y zonas, velocidad y resultados, disco virtual, selectores de archivo y errores. Los datos de operaciones fueron simulados. |
| Ajustes | Perfil, Notificaciones, Inicio y segundo plano, Actualizaciones, Privacidad, Enviar comentarios, Conexión y Tor, Contactos y permisos, Diagnóstico de red. Incluye horario silencioso, excepciones, alternancia de red simulada, código WAN y router. El envío de comentarios se inspeccionó hasta el formulario. |
| Primer arranque y documentos | Asistente de inicio, aviso de privacidad y ayuda de actualizaciones. La página de descarga se cubrió con su suite local e incluyó estados de error y respuesta parcial. |

### Matriz de navegador y entornos

- **Chromium 159.0.8154.6.** Veinte pantallas o paneles en 320, 375, 390, 679, 680, 681, 768, 1024, 1200, 1201, 1440 y 1920 px. Se guardaron 40 capturas y árboles accesibles a 390 y 1440 px. Las suites cubrieron orientación apaisada y diálogos. Las pruebas adicionales incluyeron Tab, toque simulado y ampliación visual 2×. La fila de método de Tor mostró un contorno de foco visible con contraste forzado y movimiento reducido simultáneos.
- **Firefox 159.0 y WebKit 27.2 de Playwright.** Doce rutas a 320, 390 y 1440 px por motor. Las rutas respondieron HTTP 200, mostraron el contenido principal y mantuvieron el reflujo horizontal. Esta pasada comprueba renderizado de entrada.
- **Servidor C# real sin nodo.** `dotnet build QuicPunchTests -c Test` terminó correctamente. Inicio, Conexión y Notificaciones devolvieron HTTP 200 y renderizaron. La fixture sin nodo devolvió 404 en APIs de perfil, preferencias y voz. La evidencia funcional de esas áreas proviene del preview interactivo y sus estados inyectados. 
- Las 240 combinaciones de Chromium y las 72 comprobaciones de Firefox y WebKit mantuvieron `scrollWidth ≤ innerWidth`. La revisión visual se realizó en las dos anchuras capturadas. Cero excepciones de página y respuestas HTTP de error del origen en los 20 estados iniciales del preview interactivo. Las suites funcionales sí inyectaron fallos para verificar recuperación.

## Evaluación

| Dimensión | Puntos | Evidencia |
| --- | ---: | --- |
| Accesibilidad | 2/4 | Foco oculto en tres paneles móviles y texto visible ausente del nombre accesible de un control compartido. |
| Rendimiento | 2/4 | Arranque local rápido en la muestra, con cinco rutas por encima de 0,10 de CLS. El shell de Inicio solicitó 34 scripts. |
| Tema | 3/4 | La suite de tema confirmó la paleta oscura desde el primer render y su estabilidad con preferencias del SO. Los tokens conviven con variantes locales. |
| Responsive | 3/4 | Reflujo correcto en la matriz. Persisten el solapamiento del foco y un hueco de expansión en escritorio. |
| Integridad de implementación | 3/4 | La navegación, las tarjetas y las acciones reutilizan la gramática visual del producto. Dos problemas de comportamiento se comparten entre vistas. |
| **Total** | **13/20** | **Aceptable.** Es una valoración del ciclo, independiente de cualquier certificación. |

**Integridad visual.** Aprobada en la muestra por coherencia de los patrones de navegación, iconos, formularios y estados. Impeccable produjo 25 alertas de fuente. Las dos alertas de imagen corresponden a vistas previas sin contenido inicial. El aviso sobre jerarquía plana no concuerda con la diferencia visible de peso y tamaño en Privacidad y QuicWatch. El detector no resolvió dos rutas de estilos de QuicWatch en el escaneo de archivos. Los avisos de sombras, tipografía y bordes por sí solos no prueban un defecto de usuario. Los hallazgos de abajo se basan en observaciones del navegador.

Se usaron [WCAG 2.2](https://www.w3.org/TR/WCAG22/), los patrones de nombres accesibles y las heurísticas de visibilidad de estado, consistencia y recuperación. La evaluación heurística procede de la inspección de la interfaz. [Heurísticas de Nielsen](https://www.nngroup.com/articles/ten-usability-heuristics/)

## Hallazgos priorizados

### UI-001 · P1 · La barra móvil oculta el foco de teclado

**CONFIRMADO · Pendiente.** Accesibilidad y responsive. En Chromium a 390 × 844, abrir Ajustes y avanzar con Tab hasta «Avisos dentro de QuicNet» en Notificaciones. El interruptor enfocado ocupa y=788–808 y la barra comienza en y=766. El hit test del centro devuelve la navegación inferior. Se observó el mismo patrón en otros tres interruptores de avisos, en el «Método de apertura» de Puertos del router y en dos botones de Contactos. El foco avanza a controles que la persona no puede ver. [Captura con el interruptor enfocado](evidencia-ui-2026-12-03/foco-notificaciones.png) · [WCAG 2.4.11](https://www.w3.org/WAI/WCAG22/Understanding/focus-not-obscured-minimum)

La barra fija ocupa el espacio al que desplaza el navegador el elemento enfocado. Aplicar el margen de desplazamiento al contenedor que realmente se mueve y derivarlo de la altura de la barra y el área segura. Criterio de aceptación. Tab y Mayús+Tab mantienen visibles los controles y su indicador a 320, 390 y 680 px al recorrer Conexión, Notificaciones y Contactos. Verificar con hit test y teclado.

### UI-002 · P1 · Presencia tiene un nombre accesible distinto del texto visible

**CONFIRMADO · Pendiente.** Accesibilidad y sistema de diseño. A 1440 × 900 en Chromium, expandir la barra lateral y examinar su botón de presencia. Se ven «Mi portátil · Vista de prueba» y «Disponible». El árbol accesible expone «Configurar estado: Disponible», así que la frase visible del dispositivo no localiza el botón mediante navegación por voz. El `aria-label` lo asigna el renderizador de presencia y reemplaza el nombre del contenido. [Marcado](../../QuicNet.Shared/wwwroot/index.html#L162) · [Actualización del nombre](../../QuicNet.Shared/wwwroot/presence.js#L37) · [WCAG 2.5.3](https://www.w3.org/WAI/WCAG22/Understanding/label-in-name.html)

Vincular al nombre accesible el texto significativo visible en modo expandido y conservar una etiqueta de acción descriptiva en modo compacto. Criterio de aceptación. El árbol incluye el nombre visible del dispositivo y el estado cuando están a la vista. En modo compacto sigue anunciando la acción. Revisar también los avisos de axe en QuicWatch y el botón «Guardar todos en libreta» en su estado habilitado. Los avisos de insignias con iniciales decorativas quedan como candidatos, pues el nombre visible del contacto sí aparecía en el nombre accesible examinado.

### UI-003 · P2 · Expandir un código en WAN vuelve a abrir un hueco dentro de Tor

**CONFIRMADO · Pendiente.** Diseño visual y consistencia. En Chromium a 1440 × 900, ir a Conexión y Tor con Solo WAN, dejar Tor cerrado y abrir «Ver código» de WAN. Ambas tarjetas pasan de 401,77 a 464,45 px. El enlace de privacidad de Tor baja 62,69 px aunque sus controles no cambian. El `subgrid` de escritorio transmite a las dos tarjetas el crecimiento del código de una sola. El caso del selector de método estaba corregido en el árbol auditado. Al abrirlo se conservaron las dos alturas y las coordenadas de las invitaciones. [Captura con el código WAN desplegado](evidencia-ui-2026-12-03/conexion-codigo-wan.png) · [Filas compartidas](../../QuicNet.Shared/wwwroot/settings-navigation.css#L134)

Dar al contenido desplegado una zona que pueda crecer con independencia de las filas alineadas. Criterio de aceptación. Comparar ambos estados y ambos sentidos. La expansión de un código deja estable la posición de las acciones de la otra conexión y no crea un tramo vertical vacío a su lado. Mantener el alineado de las tarjetas en reposo y comprobar teclado y 320 px.

### UI-004 · P2 · Cinco pantallas se desplazan durante el primer render

**CONFIRMADO · Pendiente.** Rendimiento y estabilidad. Abrir la ruta directamente en un contexto Chromium limpio a 1440 × 900 y observar el primer segundo después de recibir el estado. Tres muestras por pantalla. CLS mediano de 0,219 en Contactos, 0,167 en Disco virtual, 0,137 en Notificaciones, 0,111 en Mensajes y 0,109 en Llamadas, frente a 0,009 en Inicio. Las entradas incluyen el contenedor SPA y componentes que aparecen después del primer dibujo. El mecanismo exacto de cada vista sigue por aislar. El desplazamiento puede hacer que una persona pierda la posición de lectura al abrir la pantalla. [Entradas y orígenes del desplazamiento](evidencia-ui-2026-12-03/laboratorio.json) · [Referencia de CLS](https://web.dev/articles/cls)

Medir el primer dibujo de la ruta y el momento en que llegan los datos. Mantener el alto de los bloques que cambian entre carga y contenido. Criterio de aceptación. Repetir con el mismo protocolo y obtener CLS ≤ 0,10 en cada ruta, sin degradar LCP ni recortar el contenido en móvil. Completar la evaluación con datos de campo cuando existan.

### UI-005 · P2 · La retención del chat pierde la confirmación visible en la fixture

**CONFIRMADO en el entorno de pruebas · Pendiente de verificar con servidor de chat real.** Funcionalidad y visibilidad del estado. Ejecutar `node scripts/test-web.mjs --browser --filter=ChatUsability`. El caso pide 1 hora en Ana, cambia a otro contacto antes de completar la petición y vuelve a Ana. La suite original agotó el tiempo de espera en la línea 69 en dos ejecuciones. En una de tres repeticiones del diagnóstico, la fixture registró 3600 y la interfaz volvió a «Sin borrado automático local». El diagnóstico registró un estado de retención vacío; el renderizador sustituye el estado en memoria con la siguiente actualización. La fixture guarda el POST simulado fuera del estado general. Aún hay que comprobar si el servidor real puede entregar esa secuencia. [Prueba original](../../QuicPunchTests/Tests/ChatUsabilityBrowserTests.mjs#L60) · [Evidencia diagnóstica](evidencia-ui-2026-12-03/chat-retencion.jsonl) · [Actualización del estado](../../QuicNet.Shared/wwwroot/chat.js#L1328)

Verificar primero con estado coherente del servicio y repetir después con una actualización anterior que llegue fuera de orden. Criterio de aceptación. La preferencia confirmada permanece visible al cambiar de contacto y volver, y se verifica su valor tras recargar. Si falla con el servicio, corregir la sincronización antes de ajustar la fixture.

## Resultados, comparaciones y riesgos residuales

- **21/21 suites JavaScript y 58/59 suites Chromium.** La excepción fue `ChatUsabilityBrowserTests`. Pasaron `ConnectionSettings`, `NotificationDefaults`, `Responsive`, `DarkInterface`, `Onboarding`, las suites de invitación, permisos, cámara, pantalla compartida simulada y accesibilidad de herramientas.
- **Laboratorio local.** LCP observado entre 84 y 304 ms en 18 muestras a 1440 × 900. Cero tiempo de tareas largas registrado en esas ventanas. El shell solicitó 34–35 scripts y transfirió aproximadamente 1,17–1,20 MB de recursos HTTP locales. Son datos de arranque local con fixtures, útiles como referencia de laboratorio. INP de campo y percentil 75 quedan sin medir.
- **Comparación de estados.** Con el método de Tor abierto y cerrado, altura de ambas tarjetas de 401,77 px. Las suites de responsive confirmaron que los bloques de Notificaciones son de ancho completo y se suceden verticalmente. Abrir el código WAN identifica el hueco residual descrito en UI-003. Este ciclo no tuvo una fase de corrección, por lo que la comparación es entre estados de la misma versión.
- **Alcance pendiente.** WebView2 y Android en dispositivos reales, WebKitGTK en Linux, foco con IME o teclado virtual, lectores de pantalla y control por voz reales, mediciones de campo, interacción manual exhaustiva y todos los estados de error por ruta. Los permisos, notificaciones del sistema, vídeo y conexiones en esta auditoría usan el alcance de sus fixtures. La compatibilidad visual de las rutas visitadas en Firefox y WebKit no cubre todos sus flujos.

## Reproducción y siguiente ciclo

Desde la raíz, con las dependencias del repositorio instaladas:

```powershell
npm run test:web
node scripts/test-web.mjs --browser
npx playwright install firefox webkit
npm install --prefix .artifacts/ui-audit-2026-12-03 --no-audit --no-fund --no-save axe-core@4.14.1
dotnet build QuicPunchTests -c Test
node doc/audits/ui-audit-2026-12-03.mjs
node doc/audits/ui-audit-interactions-2026-12-03.mjs
node doc/audits/ui-audit-performance-2026-12-03.mjs
```

Las capturas completas, los árboles accesibles, la matriz y los registros detallados se regeneran en `.artifacts/ui-audit-2026-12-03/`. La carpeta [evidencia persistente](evidencia-ui-2026-12-03/) conserva los casos principales aun cuando se limpie `.artifacts/`.

El próximo objetivo en modo AUDIT es ampliar UI-001 a las demás vistas que usan la misma barra inferior, con teclado real en Android y WebView2 cuando estén disponibles. Si el siguiente ciclo se autoriza en modo IMPROVE, la primera intervención es el ajuste de foco compartido (UI-001), seguido de la etiqueta de presencia (UI-002). La regresión de retención exige primero verificar el recorrido del servicio real. Volver a ejecutar la auditoría y revisar el acabado visual tras las correcciones autorizadas.

## Seguimiento de UI-001 · Auditoría ampliada y corrección

**Verificado en navegador.** Se recorrieron 16 pantallas y paneles que usan la barra inferior, con Tab y Mayús+Tab a 320, 390 y 680 px. En Chromium se detectaron 84 pasos en los que la barra cubría el punto de interacción del control enfocado, repartidos entre 12 pantallas o paneles. Además de los tres paneles originales, se reprodujo en Inicio, Red privada y Disco virtual, entre otros. Tras la corrección, el recorrido registró cero casos en Chromium (1776 pasos), Firefox (2017) y WebKit (1182). El conteo incluye recorridos en ambas direcciones. [Matriz de resultados](evidencia-ui-2026-12-03/foco-movil-matriz.json)

El área de desplazamiento de la página reserva la altura de la barra y el área segura, con espacio para el contorno de foco. Los gráficos SVG tienen su propio margen de desplazamiento porque Firefox aún tapaba parte de dos gráficos a 320 px con el cambio general. El margen desaparece en el chat cuando se oculta la barra en una ventana corta. [Captura después de la corrección](evidencia-ui-2026-12-03/foco-notificaciones-corregido.png)

Pasaron las 21 suites JavaScript y las 5 suites Chromium seleccionadas. La regresión de teclado se incorporó a [PhoneLayoutBrowserTests](../../QuicPunchTests/Tests/PhoneLayoutBrowserTests.mjs) con comprobaciones del contorno y del control alcanzado por el puntero. La prueba representa un teclado físico mediante eventos del navegador. Quedan pendientes WebView2 y un dispositivo Android con teclado real.

## Cierre de los hallazgos

**UI-001 · Verificado.** La barrera de foco siguió sin reproducirse en los recorridos de Chromium, Firefox y WebKit tras los demás cambios. En Windows, un host de prueba con WebView2 158.0.4370.45 verificó 24 pasos con Tab y Mayús+Tab en Notificaciones, Conexión, Contactos y Diagnóstico a 320, 390 y 680 px. El control, su contorno y su área interactiva quedaron por encima de la barra en todos los casos. No había un dispositivo Android conectado para comprobar el teclado físico. [Mediciones del host WebView2](evidencia-ui-2026-12-03/webview2-foco.json)

**UI-002 · Verificado.** El botón de presencia incluye el dispositivo y el estado visibles junto con la acción «Configurar estado» en el árbol accesible. Se verificaron los modos compacto y expandido, «Guardar todos en libreta» habilitado, «Copiar invitación» y la etiqueta que incluye el valor de IP en Red privada. El control de identidad conserva el nombre visible del contacto. En un diagnóstico aislado, las alertas restantes de axe desaparecieron al retirar el contenido decorativo de los avatares, que ya está excluido del árbol accesible. [Árbol de accesibilidad y diagnóstico](evidencia-ui-2026-12-03/nombres-accesibles-corregidos.txt)

**UI-003 · Verificado.** Los códigos de WAN y Tor abren el mismo diálogo con un título específico para cada conexión. El fallo del portapapeles abre el código y lo selecciona para copiarlo manualmente. Escape cierra el diálogo y devuelve el foco. En la captura a 1440 px, ambas tarjetas midieron 395,77 px y sus acciones conservaron su posición en los cuatro estados comprobados. Se probó también a 320 px y en anchuras intermedias. [Captura del código WAN](evidencia-ui-2026-12-03/conexion-codigo-wan-corregido.png) · [Mediciones por estado](evidencia-ui-2026-12-03/geometria-conexion-corregida.json)

**UI-004 · Verificado en laboratorio.** Una entrada directa abre su propia vista desde el primer dibujo. Contactos presenta un estado de carga y Disco virtual espera la agenda antes de sugerir acciones de lista vacía. La mediana de CLS mejoró en las cinco rutas y la mediana de LCP bajó en todas ellas. Son tres cargas por ruta bajo el protocolo local de la auditoría. [Muestras posteriores](evidencia-ui-2026-12-03/laboratorio-corregido.json)

| Ruta | CLS antes | CLS después | LCP mediano antes | LCP mediano después |
| --- | ---: | ---: | ---: | ---: |
| Contactos | 0,219 | 0,001 | 136 ms | 84 ms |
| Disco virtual | 0,167 | 0,005 | 128 ms | 80 ms |
| Notificaciones | 0,137 | 0,084 | 140 ms | 84 ms |
| Mensajes | 0,111 | 0,059 | 180 ms | 160 ms |
| Llamadas | 0,109 | 0,057 | 124 ms | 80 ms |

**UI-005 · Verificado.** El servicio publica una revisión coherente de la retención al guardar y al entregar el estado. Mensajes conserva los guardados confirmados mientras recibe una revisión anterior. La prueba de navegador fuerza la llegada de la confirmación antes que el estado en directo, intercala un estado antiguo, cambia de conversación y comprueba la preferencia tras recargar. La prueba C# verifica que el servicio real devuelve el valor guardado con la misma revisión en su siguiente instantánea. [Prueba del recorrido](../../QuicPunchTests/Tests/ChatUsabilityBrowserTests.mjs) · [Comprobación del servicio](../../QuicPunchTests/Tests/WebUiSecurityTests.cs)

**Validación final.** 21/21 suites JavaScript, 59/59 de Chromium y las suites C# `webui-security` y `aot-json`. El servidor WebUI compilado produjo 42 capturas de Ajustes a 390 y 1440 px sin errores ni desbordamientos. La compatibilidad con tecnologías de asistencia reales y las métricas de campo quedan fuera de esta verificación de cierre.
