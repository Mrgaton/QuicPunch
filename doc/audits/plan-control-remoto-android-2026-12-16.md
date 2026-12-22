# Control remoto en Android

Plan de implementación · QuicNet · 16 de diciembre de 2026

**El escritorio ocupa todo el visor desde que se pulsa «Controlar».** Una barra flotante se recoge en dos controles, un acceso al menú y un botón para detener. Ampliar, recorrer el escritorio y escribir son operaciones directas. El permiso sigue siendo explícito y revocable.

## 1. Qué muestran las tres capturas

Medidas aproximadas sobre imágenes de 1400 × 636 píxeles. Son proporciones del encuadre, no medidas en dp ni del área que ocupa el teclado del sistema.

### 1 · Todas las pantallas

La cabecera llega hasta y ≈ 386, un 61 % de la altura. Quedan 250 px, parte de ellos negros. Los dos monitores tienen alturas distintas. Quitar la cabecera recupera superficie, pero un escritorio tan panorámico seguirá viéndose pequeño al ajustarlo entero. Conservar «Todas las pantallas», ofrecer un monitor individual en Ajustes y recordar la selección durante la sesión. No estirar ni recortar el escritorio automáticamente.

### 2 · Permiso concedido dentro de la llamada

El vídeo se ve entre y ≈ 331 y 508, apenas un 28 % del alto. Hay dos botones para detener y el aviso tapa parte de la llamada. Integrar «Control autorizado» junto al nombre de la persona en su tarjeta, con «Controlar» y un único «Detener». Mantener los controles de llamada en esta vista. Entrar al visor solo con una acción explícita sobre la persona correcta.

### 3 · Una pantalla con el teclado seleccionado

Se repite la franja de 386 px aunque solo se vea un monitor. El campo enfocado y los puntos suspensivos ocupan filas propias. El teclado Android no aparece en la captura, así que hay que comprobar por separado si se abrió y cuánto espacio deja. Sustituir ese campo visible por entrada directa y juntar las opciones dispersas en un menú.

## 2. Referencias y decisiones

| Referencia oficial | Comportamiento documentado | Aplicación en QuicNet |
|---|---|---|
| [Microsoft Windows App para Android](https://learn.microsoft.com/en-us/windows-app/input-keyboard-mouse-touch-pen) | Alterna toque directo y puntero. Admite pulsación larga para el botón derecho y un icono para abrir el teclado. | Modelo principal. Mantener el mismo gesto derecho en ambos modos. Reservar dos dedos para navegar localmente. |
| [RealVNC Viewer móvil](https://help.realvnc.com/hc/en-us/articles/360018541231-Using-RealVNC-Viewer-for-Mobile-to-control-a-remote-device) | Barra plegable y fijable, fila desplazable de teclas especiales, pinza y desplazamiento con dos dedos en modo táctil. | Tomar el diseño de barra y la fila adicional. Probar un repliegue más rápido que sus 20 segundos por la poca altura disponible. |
| [AnyDesk para Android](https://support.anydesk.com/docs/anydesk-for-android) | Menú de sesión con monitores, sonido, tipos de entrada y teclado especial. | Agrupar opciones poco frecuentes. Dejar el cambio de modo a un toque con la barra abierta. |
| [TeamViewer para Android](https://www.teamviewer.com/en/global/support/knowledge-base/teamviewer-classic/mobile/android/touch-interactions-vs-mouse-interactions-on-android/) | Distingue interacción táctil y de ratón y enseña los gestos al conectar. | Mostrar una pista breve al estrenar cada modo y permitir consultarla desde Ajustes. Evitar un diálogo que interrumpa cada conexión. |

La propuesta combina el manejo de Windows App y la barra de RealVNC. Las medidas, umbrales y asignaciones siguientes son valores de partida para validar en dispositivo. Las referencias proceden de documentación de producto, sin prueba comparativa en teléfonos físicos.

## 3. Interfaz propuesta

- **Recogida** · En un borde seguro, una pestaña con el icono del modo activo y, al lado, «Detener» con símbolo de parada. Ambas acciones permanecen accesibles incluso al escribir. Arrastrar la pestaña cambia de borde sin generar entrada remota. Recordar la posición por orientación durante la sesión.
- **Abierta** · Una sola fila con plegar, teclado, modo, ajustes y detener. Sin cabecera de ancho completo. Mostrar nombre y «60 FPS · 3,76 Mb/s · H.265» como leyenda breve al entrar y al desplegar. Ocultarla antes de romper la fila. Si faltan datos, omitirlos. Eliminar el botón de información y el menú «…» redundante. Avisar de una desconexión aunque la barra esté plegada.
- **Comportamiento** · Replegar tras 4 s sin interacción con la barra, salvo foco, lector de pantalla, menú abierto o barra fijada. Tocar el escritorio nunca despliega controles en modo de control. Si se abre un panel, consumir el toque exterior que lo cierra. Ninguna superficie transparente fuera de la barra debe bloquear el vídeo.
- **Ajustes** · Panel lateral en horizontal y hoja inferior en vertical. Agrupar Pantallas (Todas, Pantalla 1, 2…), Ajustar a pantalla, Sonido de la transmisión (reutilizar volumen y silencio), precisión del puntero, ayuda, fijar barra y opciones existentes de calidad, portapapeles y teclado físico según permisos. Ocultar el selector con un solo destino equivalente. Mantener las acciones de participantes en la llamada. Incluir «Solo ver» para pausar la entrada sin abandonar el visor.
- **Aspecto** · Probar fondo verde petróleo `rgba(12, 49, 51, .76)`, iconos blancos opacos y parada en fondo granate sólido. Aplicar transparencia solo al fondo. Aumentar opacidad si falla el contraste y ofrecer fondo sólido. Evitar depender del desenfoque sobre vídeo nativo. Comprobar texto normal ≥ 4,5:1 e interacción ≥ 48 × 48 dp según [Android Accessibility](https://developer.android.com/guide/topics/ui/accessibility/apps). Verificar escala real del WebView, zonas seguras, texto ampliado y fondos claros, oscuros y cambiantes.
- **Salida** · Atrás cierra primero teclado o panel, luego vuelve a la llamada pausando la entrada y mostrando el permiso vigente. «Detener» finaliza el control inmediatamente sin colgar. Mantener en el equipo que comparte su aviso, revocación y atajo de emergencia cuando esté disponible.

**Presupuesto visual.** En pantalla completa sin teclado ni panel, cero filas reservadas. Con la barra recogida, al menos el 95 % del área útil debe quedar libre de controles en los móviles de prueba. Medir la unión de las áreas que tapan o interceptan toques, descontando solo las zonas del sistema. Medir aparte las bandas por relación de aspecto. Desplegar la barra no cambia escala ni posición del vídeo.

## 4. Contrato de gestos

| Acción | Directo, predeterminado | Trackpad |
|---|---|---|
| Toque breve | Clic en el punto tocado al levantar | Clic en el cursor, aunque el dedo esté lejos |
| Dos toques breves | Dos clics en el destino | Dos clics en el cursor |
| Mantener quieto unos 500 ms | Un clic derecho bajo el dedo | Un clic derecho en el cursor |
| Deslizar un dedo | Arrastrar desde el origen al superar el umbral | Mover el cursor sin pulsar. Levantar y retomar desde cualquier sitio |
| Tocar y arrastrar en el segundo contacto sucesivo | Primer clic y arrastre desde el segundo toque | Primer clic y arrastre con botón izquierdo desde el cursor |
| Pinza y movimiento conjunto de dos dedos | Zoom alrededor del punto medio y desplazamiento de la vista | Igual, sin mover el cursor remoto |
| Mantener dos dedos quietos 350 ms y deslizar verticalmente | Rueda en el punto medio inicial | Rueda en el cursor |

**Cómo evitar clics accidentales.** Al primer contacto táctil guardar origen, hora e identificador sin enviar `down`. Probar tolerancia de 8 dp y una ventana inicial de 90 ms para reunir dos dedos antes de iniciar un arrastre. Un toque breve se resuelve al levantar sin esperar el doble toque. Tras el clic derecho consumir el resto del contacto. Anular temporizadores al moverse, cancelar o cambiar de sesión. El ratón físico mantiene su respuesta inmediata.

Con dos dedos antes de confirmar el arrastre, cancelar el candidato a clic. Si se mueven primero, gana la navegación hasta que ambos se levanten. Si se mantienen quietos, señalar «Rueda» y bloquear el zoom durante ese gesto. Ofrecer controles de rueda en Ajustes como alternativa accesible. Si ya empezó un arrastre remoto, liberar el botón una vez e ignorar el resto de esa secuencia. No se puede deshacer un arrastre ya transmitido. Probar dedos que llegan a destiempo y ajustar la ventana con usuarios.

**Puntero preciso.** Guardar la posición en coordenadas normalizadas del escritorio completo. Empezar en el centro del monitor visible si no hay una posición conocida. Integrar desplazamientos relativos teniendo en cuenta escala, sensibilidad y recorte. Limitar al monitor elegido y acompañar el cursor al acercarse a los bordes ampliados. Al ampliar manualmente, conservar su posición remota. Si queda fuera de vista, indicar la dirección y permitir recentrar antes de hacer clic. Comprobar si la captura ya incluye el puntero. Usar un halo temporal en ese caso y una flecha local en caso contrario. Sin telemetría del anfitrión, el indicador representa el último destino local y puede diferir si la otra persona mueve el ratón.

## 5. Escritura directa

1. Un toque en el teclado enfoca sincrónicamente un editor mínimo dentro del visor, accesible y fuera del flujo visual. Evitar `display:none` y el salto de página al enfocar. Mantener el foco al usar la fila especial y al posicionar el cursor remoto. Ocultar el control si el equipo no admite teclado.
2. Enviar el texto tan pronto como el teclado lo confirme, sin caja visible ni botón Enviar. [Android no garantiza eventos de tecla para teclados virtuales](https://developer.android.com/reference/android/view/KeyEvent). Conservar la composición de tildes, ñ, emoji y dictado. Procesar una sola vez la confirmación aunque lleguen `compositionend` e `input`. Tratar Retroceso y Enter por separado, sin duplicarlos. Desactivar autocorrección y mayúsculas automáticas cuando sea posible.
3. «Teclas» abre una fila horizontal desplazable encima del teclado con Esc, Tab, Ctrl, Alt, Mayús, Win, flechas, Supr, Inicio, Fin, RePág, AvPág y F1–F12. Un modificador queda resaltado hasta la siguiente tecla o hasta cancelarlo. Para Ctrl+C ofrecer letras físicas seleccionables en la fila al activar Ctrl, Alt o Win. Enviar pulsaciones y liberaciones en orden inverso al soltar. No deducir códigos físicos de texto compuesto. Conservar el modo de teclado físico y su salida de emergencia.
4. Ajustar el área visible al teclado real con `visualViewport` o las dimensiones entregadas por el WebView, sin descontar su altura dos veces. Mantener visible el último punto de interacción cuando sea posible. Restaurar encuadre al cerrar. Si el fabricante abre un editor a pantalla completa, evaluar un puente Android solo tras reproducirlo.
5. Al pausar, revocar o perder foco, cancelar composición y modificadores. Impedir que eventos tardíos lleguen a una nueva sesión. Conservar el consentimiento independiente del portapapeles y no registrar texto ni pulsaciones.

## 6. Orden de implementación

| Entrega | Cambios y dependencias | Condición para avanzar |
|---|---|---|
| P0 · Medición | Reproducir los tres estados con contenido sintético en las pruebas de navegador. Registrar dimensiones del visor, cabecera, controles y vídeo antes de cambiar CSS. | Se distingue vídeo tapado de bandas negras y se reproduce la parada duplicada. |
| P0 · Barra y permiso | En [voice.js](../../QuicNet.Shared/wwwroot/voice.js), [remote-input.js](../../QuicNet.Shared/wwwroot/remote-input.js) y [voice-room.css](../../QuicNet.Shared/wwwroot/voice-room.css), separar la tarjeta de llamada del visor táctil. La cabecera absoluta admite varias filas y el campo exige el 100 % del ancho. Sustituir ese conjunto por la barra. Unificar aviso y parada según sesión y visor, también en pantalla completa simulada. | Una parada visible por sesión controlada. Sin desbordamiento ni pérdida de funciones. |
| P0 · Gestos | Unificar la decisión táctil de ambos JS. Hoy `canUseViewerGestures` excluye el control activo y `pointerdown` envía la pulsación inmediatamente. Reutilizar zoom y límites del visor. Retirar «Vista y zoom» y «Clic derecho» al pasar los casos equivalentes. | Pinza y desplazamiento generan cero entradas remotas desde reposo. Pulsación larga sin clic izquierdo. |
| P0 · Teclado | Adaptar `commitText`, captura física y foco. Sustituir el campo visible y «Teclado completo» en móvil. Comprobar teclado y Atrás en [MainActivity.cs](../../QuicPunch.AndroidProbe/MainActivity.cs) antes de requerir cambios nativos. | Se escribe desde Android con un toque y sin duplicados. |
| P1 · Trackpad y monitores | Compartir [frameGeometry](../../QuicNet.Shared/wwwroot/native-video.js) entre vídeo, indicador y entrada. Reutilizar eventos absolutos y agrupación de movimientos. Validar superposición del menú sobre el vídeo nativo, incluidos los estados que ocultan la superficie al abrir un diálogo. | Selección precisa en las cuatro esquinas de cada monitor, incluso con zoom. |
| P1 · Validación final | Revisar [el receptor y los permisos](../../QuicNet.Shared/Protocols/VoiceCallHandler.RemoteInput.cs), accesibilidad, ratón, teclado físico y visor de solo lectura. | Todas las pruebas siguientes pasan antes de publicar ambos modos. |

No se prevén cambios de protocolo. Mantener los límites de cola, renovación, comprobación de sesión y cierre al ocultar la app. Liberar botones y teclas al cambiar de modo o monitor, rotar, cancelar o perder captura. Al revocarse el permiso, descartar pendientes y verificar que el receptor libera su estado incluso si se corta la red. Si desaparece un monitor, pausar, volver a la vista general y exigir reanudación explícita.

## 7. Pruebas y aceptación

- **Entrada** · Ampliar `RemoteInputBrowserTests.mjs` para comprobar secuencias exactas de eventos, dos dedos escalonados, cancelación, cambio de sesión, pérdida de foco, clic derecho, doble clic, rueda y Ctrl+C. Sustituir selectores de botones retirados por gestos reales. Comprobar que tocar la barra nunca envía entrada.
- **Visor** · En `ScreenViewerBrowserTests.mjs`, comprobar centro de pinza estable, límites, bandas negras sin clic directo, cambio de monitor, vídeo nativo y alternativa web. Validar el centro del segundo monitor de dos iguales en x ≈ 0,75 del escritorio.
- **Llamada y diseño** · En `VoiceRoomBrowserTests.mjs` y `PhoneLayoutBrowserTests.mjs`, cubrir permiso pendiente, autorizado, activo, pausado y revocado. Probar 1400 × 636 como referencia visual y 700 × 318, 360 × 800 y 800 × 360 en píxeles CSS. Verificar el presupuesto del 95 %, texto grande, modo vertical y horizontal, TalkBack y parada con el teclado abierto.
- **Dispositivo físico** · Probar Gboard y teclado Samsung, con un PC Windows y un equipo Linux compatible. Escribir «¡Mañana, café!», corregir, pulsar Enter y probar atajos. Validar emoji según capacidades del receptor. Abrir un menú contextual, arrastrar una ventana, ampliar, recorrer, desplazar un documento y pulsar un objetivo pequeño en el segundo monitor. Repetir con latencia y con el anfitrión moviendo el ratón. Revocar durante un arrastre y durante una combinación de teclas.
- **Evidencia** · Guardar comparativas con datos ficticios de los tres encuadres, más teclado abierto y trackpad ampliado. Medir superficie libre, entradas inesperadas y tiempo hasta completar las tareas. Comparar ambos modos sobre los mismos objetivos. No publicar capturas privadas.

Comandos previstos desde la raíz al implementar cada bloque

```powershell
node scripts/test-web.mjs --browser --filter=RemoteInputBrowserTests
node scripts/test-web.mjs --browser --filter=ScreenViewerBrowserTests
node scripts/test-web.mjs --browser --filter=VoiceRoomBrowserTests
node scripts/test-web.mjs --browser --filter=PhoneLayoutBrowserTests
./scripts/test.ps1 -Tests screenshare
```

El plan cubre la experiencia del móvil que recibe permiso. La interfaz del anfitrión, la llamada ordinaria y los controles de escritorio conservan sus garantías actuales.
