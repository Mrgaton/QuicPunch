# Informe beta de QuicNet 1.1.22

**Build 24, rama `terror`, commit `d7abdf2`. Revisión del 19 de noviembre de 2026.**

Se reprodujeron **11 incidencias de experiencia de usuario**. Las tres primeras son las que priorizaría. Afectan al texto que ya ha escrito el usuario, al acceso a su estado en móvil y al control sobre un posible reinicio automático.

| ID | Prioridad | Incidencia |
| --- | --- | --- |
| UX-01 | Media | Recargar una conversación borra el borrador |
| UX-02 | Media | El acceso a «Tu estado» desaparece en móvil |
| UX-03 | Media | La descarga bloquea el interruptor de actualización automática |
| UX-04 | Media | Cancelar una invitación iniciada en Mensajes deja al usuario en Inicio |
| UX-05 | Media | El selector de llamadas sin contactos no ofrece un paso directo para añadirlos |
| UX-06 | Baja | «Nueva conversación» enfoca un buscador inútil cuando aún no hay contactos |
| UX-07 | Baja | El diálogo de invitación abre a mitad del contenido en pantallas estrechas |
| UX-08 | Baja | El aviso global indica «100 % descargado» durante toda la verificación |
| UX-09 | Baja | Mensajes duplica su acción principal y mezcla «contactos» con «conversaciones» |
| UX-10 | Baja | La máscara de subred parte el último octeto en una segunda línea |
| UX-11 | Baja | Herramientas duplica accesos visibles y puede ofrecer la pantalla actual |

## Incidencias reproducidas

### UX-01 · Se pierde el borrador al recargar

**Pasos.** En Mensajes, abre una conversación, escribe una frase sin enviarla, cambia de conversación y vuelve. El texto sigue ahí. Recarga la página de la conversación y comprueba el campo de mensaje.

**Resultado.** El campo queda vacío tras recargar. El usuario pierde el trabajo si refresca para recuperar la interfaz o sale y vuelve a abrir la página. **Propuesta.** Guardar el borrador localmente por conversación, restaurarlo al volver a abrirla y retirarlo cuando se envíe o se descarte. [Antes de recargar](capturas/hallazgo-borrador-antes.png) · [Después de recargar](capturas/hallazgo-borrador-despues.png)

### UX-02 · El acceso a «Tu estado» desaparece en móvil

**Pasos.** En escritorio, abre «Configurar estado» desde la barra lateral. Reduce el área de contenido a 681 px y después a 680 px. En móvil, revisa también Herramientas.

**Resultado.** El único botón que abre «Tu estado» está disponible a 681 px y desaparece a 680 px. La vista móvil pierde el acceso directo al estado actual y al tiempo de inactividad. «No molestar» sigue disponible en Ajustes → Notificaciones. **Propuesta.** Añadir un acceso al mismo diálogo en la cabecera móvil o en Herramientas y mostrar el estado actual en ese acceso. [Escritorio](capturas/estado-escritorio.png) · [Móvil](capturas/hallazgo-estado-movil.png)

### UX-03 · La descarga bloquea el interruptor automático

**Pasos.** Con la actualización automática activada, abre Ajustes → Actualizaciones mientras el actualizador está en «Descargando». En esta revisión se reprodujo enviando ese estado por el WebSocket de la prueba, sin instalar paquetes.

**Resultado.** El interruptor aparece marcado e inhabilitado. Tampoco aparece una acción de aplazamiento mientras se descarga. En Windows, el usuario pierde la oportunidad de precaver un reinicio si la instalación se inicia al acabar. El servicio comprueba de nuevo la preferencia antes de aplicar automáticamente. **Propuesta.** Permitir desactivar la aplicación automática mientras se está descargando y explicar si la descarga seguirá en segundo plano. [Captura](capturas/hallazgo-auto-bloqueada.png)

### UX-04 · Cerrar una invitación interrumpe el flujo de Mensajes

**Pasos.** Con el perfil sin contactos, abre Mensajes → Nueva conversación → Añadir contacto con invitación y pulsa Escape o Cerrar.

**Resultado.** La aplicación queda en Inicio, con el foco en «Conectar por código». Hay que volver a Mensajes para retomar el flujo original. **Propuesta.** Abrir el diálogo sin cambiar de pantalla o conservar la pantalla de origen y restaurar el foco al cerrarlo. [Destino al cerrar](capturas/hallazgo-cierre-invitacion.png)

### UX-05 · Desde una primera llamada falta la acción para añadir un contacto

**Pasos.** Con el perfil sin contactos de confianza, entra en Llamadas y pulsa «Llamar a alguien».

**Resultado.** El selector muestra un buscador vacío y el texto «Añade contactos de confianza desde Inicio». Para actuar hay que cerrar el selector y navegar manualmente. **Propuesta.** Mostrar «Añadir un contacto» como acción del estado vacío y volver al selector después de añadirlo. [Captura](capturas/390-selector-llamada.png)

### UX-06 · El buscador recibe el foco aunque todavía no haya contactos

**Pasos.** Con el perfil sin contactos, abre Mensajes → Nueva conversación, también a 390 px de ancho.

**Resultado.** El foco cae en «Buscar entre tus contactos», aunque la lista está vacía. La acción que sí permite avanzar queda después del buscador. La apertura del teclado del sistema queda pendiente de comprobar en Android. **Propuesta.** En el estado vacío, enfocar «Añadir contacto con invitación» y mostrar el buscador cuando haya candidatos. [Captura](capturas/hallazgo-selector-sin-contactos.png)

### UX-07 · El diálogo de invitación empieza a mitad del contenido en móvil

**Pasos.** Con un área de 320 × 568 px, entra en Inicio y pulsa «Conectar por código».

**Resultado.** El foco coloca el formulario recibido a la vista, pero el diálogo arranca desplazado y se ve una línea suelta de la sección de compartir por encima de la cabecera. El campo estrecho corta también su pista de texto. El botón «Buscar contacto» quedó accesible incluso en la prueba de altura reducida. **Propuesta.** Abrir directamente la sección de usar invitación para esta acción, mantener la cabecera fuera del área de desplazamiento y acortar la pista. [Captura a 320 × 568](capturas/hallazgo-invitacion-movil.png) · [Altura reducida](capturas/320-invitacion-poca-altura.png)

### UX-08 · El aviso global pierde la fase de verificación

**Pasos.** Durante una actualización, deja que la descarga llegue al 100 % y compara el aviso de la barra lateral con Ajustes → Actualizaciones. Se reprodujo enviando el estado de descompresión y verificación que emite el servicio.

**Resultado.** El aviso global sigue diciendo «Descargando actualización» y «100 % descargado». Ajustes sí explica que se está descomprimiendo y verificando. Si esta fase tarda, el aviso global parece detenido. **Propuesta.** Mostrar «Verificando actualización…» en ambos sitios cuando termina la transferencia. [Captura](capturas/hallazgo-verificacion.png)

### UX-09 · El estado vacío y la búsqueda de Mensajes usan acciones y términos distintos

**Pasos.** Abre Mensajes en escritorio con un perfil vacío. Después, usa el perfil con conversaciones de ejemplo y busca un nombre que no exista.

**Resultado.** El estado vacío muestra dos botones «Nueva conversación» con la misma acción. El campo «Buscar conversaciones» y el contador «Conversaciones» cambian a «No hay contactos que coincidan con tu búsqueda» al obtener cero resultados. El contador de Inicio, por su parte, sí distingue el total de los resultados. **Propuesta.** Dejar una acción principal en el estado vacío de escritorio y usar «conversaciones» en el resultado de esa búsqueda. [Estado vacío](capturas/hallazgo-chat-vacio-escritorio.png) · [Búsqueda](capturas/hallazgo-busqueda-chat.png)

### UX-10 · Red privada corta la máscara de subred

**Pasos.** Abre Red privada a 320 × 568 px con una máscara `255.255.255.0`.

**Resultado.** Se dibuja `255.255.255.` en una línea y `0` en la siguiente. Leer o transcribir el dato resulta más difícil. A 390 px se muestra entero. **Propuesta.** Evitar el salto dentro de la máscara y apilar las tarjetas de IP y máscara si el valor completo no cabe. [Captura](capturas/320-vpn.png)

### UX-11 · Herramientas repite destinos de la barra inferior

**Pasos.** En móvil, abre Herramientas desde Inicio y compara con la barra inferior. Desde Red privada, abre Herramientas otra vez.

**Resultado.** El menú repite Disco virtual y Ajustes, ya visibles en la barra inferior. También incluye Red privada cuando esa es la pantalla actual. Red privada y Prueba de velocidad quedan mezcladas con accesos duplicados en la única vía móvil visible para llegar a esas herramientas. **Propuesta.** Reservar el menú para los destinos que quedan fuera de la barra inferior y distinguir claramente el destino actual. [Menú abierto desde Red privada](capturas/hallazgo-menu-movil.png)

## Cobertura y límites

- **Windows.** Ejecuté el EXE publicado y confirmado como 1.1.22 Native AOT. Pasó la prueba funcional aislada de arranque, recursos web, API, audio, vídeo nativo, SQLite y un intercambio QUIC. Había una instancia de desarrollo abierta en el perfil de Windows, así que hice la exploración interactiva y las capturas con la interfaz del mismo commit en un servidor de prueba local, usando identidades ficticias. Las capturas reflejan esa interfaz en Chromium.
- **Pantallas y acciones.** Ocho áreas recorridas a 1366 × 768, 390 × 844 y 320 × 568, con una comprobación adicional de altura reducida. Probé filtros, formularios, retorno con Escape, foco, cambio de conversación, recarga, navegación de Ajustes con teclado, guardado del nombre y creación de una sala simulada. El barrido inicial de las ocho pantallas no mostró desbordamiento horizontal del documento ni excepciones JavaScript sin capturar.
- **Regresión.** Pasaron diez suites de navegador: `AccessibleTools`, `ChatOutbox`, `ChatUsability`, `ContactHome`, `PhoneLayout`, `Responsive`, `SettingsNavigation`, `Updates`, `Vpn` y `WatchRoom`. El script auxiliar de capturas de Ajustes se detuvo en un selector obsoleto de Conexión. Las capturas del informe se tomaron en recorridos independientes.
- **Pendiente de validar en dispositivos.** Arranque interactivo del EXE en un perfil Windows limpio, instalación y actualización sobre una APK existente, teclado Android, notificaciones con pantalla apagada, micrófono y cámara físicos, llamada y vídeo sincronizado entre dispositivos y red privada con permisos reales. Los resultados móviles de este informe corresponden a la interfaz compartida en Chromium con área móvil simulada.

### Capturas de referencia

[Inicio de escritorio](capturas/1366-inicio.png) · [Ajustes de escritorio](capturas/1366-settings.png) · [Mensajes a 320 px](capturas/320-chat-contactos.png) · [Llamadas a 320 px](capturas/320-llamadas.png) · [Actualizaciones a 320 px](capturas/320-actualizaciones.png) · [Sala de vídeo de prueba](capturas/watch-sala-prueba.png) · [Aviso de permisos de VPN simulado](capturas/390-red-sin-permisos-fixture.png)
