# Plan de mejora de Disco virtual

## Qué es

Disco virtual es la vista de archivos compartidos de QuicNet. Un propietario autoriza a un contacto para acceder a un archivo o carpeta de su dispositivo durante un plazo determinado. El contacto puede explorar lo autorizado y, si tiene permiso, enviar archivos. También se puede habilitar una bandeja de solo depósito cuyo contenido solo ve el propietario.

La vista se abre en `/virtual-disk.html` dentro de la interfaz de QuicNet. No es un servidor público de archivos. Las operaciones entre dispositivos viajan por una sesión autenticada del protocolo Disco virtual. En escritorio se puede montar una carpeta mediante un puente WebDAV local. Android utiliza el selector de documentos y el explorador integrado.

Texto propuesto para la introducción de la vista

> Comparte archivos y carpetas con tus contactos de QuicNet. Tú eliges quién puede acceder, durante cuánto tiempo y si puede enviar, modificar o borrar archivos. Los contactos solo ven los recursos que les has autorizado.

## Estado actual

| Área | Implementación |
| --- | --- |
| Vista | `QuicNet.Shared/wwwroot/views/virtual-disk.html`, `virtual-disk.js` y `virtual-disk.css`. Hay vistas de recursos propios y recibidos, navegación por carpetas, permisos, carga y descarga. |
| API local | `WebUi/Modules/VirtualDiskApiModule.cs` expone operaciones en `/api/virtual-disk/` y conecta la vista con el servicio local o la sesión remota. |
| Autoridad | `VirtualDisk/VirtualDiskService.cs` valida identidad, permisos, caducidad y rutas en el propietario. Conserva accesos en `virtual-disks.json`. |
| Transporte | `VirtualDisk/VirtualDiskHandler.cs` intercambia solicitudes y respuestas con el contacto autenticado. `VirtualDiskModels.cs` define el contrato JSON. |
| Montaje | `WebUi/Modules/VirtualDiskWebDav.cs` adapta operaciones para clientes locales. Windows y Linux tienen mecanismos de montaje distintos. |

La vista ya ofrece paginación, carga de archivos y carpetas, progreso, cancelación, edición y revocación de accesos. Las páginas de directorio se obtienen mediante desplazamientos sobre la enumeración del sistema de archivos. El servicio no ofrece búsqueda ni ordenación explícita. Una carga interrumpida debe reiniciarse. Los montajes WebDAV no ofrecen todas las operaciones de un sistema de archivos, como MOVE o COPY.

## Objetivo inicial

Facilitar encontrar archivos y entender qué se comparte, manteniendo el modelo de permisos existente. El primer alcance cubre el explorador integrado. La reanudación persistente y las operaciones nuevas de archivos quedan para una fase posterior, una vez comprobada su necesidad.

## Fases

### 1. Orientación y navegación

- Añadir una introducción breve y distinguir con claridad recursos propios, recibidos y bandejas de depósito.
- Mostrar la ubicación con una ruta navegable y un acceso a la carpeta superior. Conservar la selección y el foco al volver a la lista.
- Diferenciar carpeta vacía, contacto desconectado, acceso revocado y volumen ausente. Mantener las acciones compatibles con cada estado y los permisos vigentes.

**Aceptación**

- Se puede recorrer una carpeta con teclado y volver a su acceso de origen en escritorio y móvil.
- Los estados sin acceso no muestran acciones de escritura ni contenido previamente visible.
- La introducción explica permisos y duración antes de conceder acceso.

### 2. Búsqueda y paginación de carpetas

- Definir una consulta de listado con filtro por nombre, orden y paginación estable. Aplicarla en el propietario después de autorizar la carpeta. La primera versión busca solo en la carpeta actual.
- Ofrecer orden por nombre, tamaño y fecha sobre el conjunto completo de resultados de la carpeta.
- Evaluar un cursor con orden total y desempate por ruta. Definir qué ocurre si la carpeta cambia durante la consulta y cómo se solicita una actualización.
- Limitar tamaño de respuesta y coste de enumeración. Mostrar errores y permitir reintentar sin mezclar páginas de consultas distintas.
- Acordar cómo detectar soporte en contactos antiguos y mantener el listado actual como alternativa. Revisar también el proveedor de documentos de Android y las consultas WebDAV.

**Aceptación**

- Una búsqueda encuentra resultados de cualquier página de la carpeta autorizada y mantiene un orden determinista si su contenido no cambia.
- Un cambio de filtro o de carpeta invalida respuestas anteriores. Un contacto antiguo sigue pudiendo navegar.
- Las búsquedas de un contacto no revelan rutas de otros recursos ni contenido de bandejas de depósito.

### 3. Transferencias y recuperación

- Ampliar la cola existente con causas de error por archivo. Permitir reintentar solo los fallidos y explicar qué archivos ya terminaron.
- Revisar cancelación y pérdida de conexión durante escritura, verificación y publicación. Mantener la publicación atómica, la comprobación de integridad y los límites de espacio.
- Medir transferencias grandes antes de decidir si compensa reanudar. Si se implementa, definir identidad de transferencia, caducidad, validación de los bloques conservados y limpieza tras reinicio.

**Aceptación**

- Un fallo parcial no borra los archivos ya completados ni publica archivos incompletos.
- Reintentar respeta los permisos actuales y detecta conflictos con archivos existentes.
- La recuperación después de cerrar la aplicación se prueba si se incorpora reanudación persistente.

### 4. Ampliaciones sujetas a decisión

- Evaluar vistas previas de tipos concretos, con límites de tamaño y aislamiento del contenido no confiable. Evitar ejecutar contenido activo en el origen de la interfaz.
- Valorar renombrar y mover con permisos explícitos, comprobación de versión y reglas para conflictos. Revisar los clientes WebDAV antes de prometer compatibilidad con MOVE o COPY.
- Evaluar historial persistente o papelera según necesidades de recuperación, cuota y privacidad. La eliminación actual es permanente.

## Verificación

- Para cambios en el servicio o en el contrato, ejecutar `./scripts/test.ps1 -Tests virtual-disk,webui-security` y ampliar las pruebas de permisos, revocación, rutas, versiones, límites y compatibilidad según el cambio.
- Para la vista, localizar la suite con `node scripts/test-web.mjs --browser --list` y ejecutar `node scripts/test-web.mjs --browser --filter=VirtualDisk`.
- Añadir casos de carpetas grandes o modificadas durante la paginación, respuestas tardías, contactos antiguos, acceso de solo depósito y navegación con teclado cuando corresponda.
- Verificar en Android y escritorio los flujos que cambien su integración. Reservar pruebas entre dispositivos reales para cambios de transporte o recuperación.

## Límites y decisiones pendientes

El propietario sigue validando cada operación. No se deben ampliar permisos para facilitar la búsqueda ni confiar en las restricciones de la interfaz como control de acceso. Los montajes existentes y los clientes anteriores deben seguir funcionando durante una actualización gradual.

El orden propuesto prioriza orientación y búsqueda. Queda por decidir si el objetivo de producto principal es explorar carpetas remotas, enviar archivos puntuales o trabajar desde el explorador del sistema. Esa decisión puede cambiar la prioridad de las fases posteriores.

La página de descarga de versiones en `scripts/download-page/` es una superficie distinta. Si el objetivo es ampliarla, necesita un plan propio para el catálogo de versiones, la firma y la descarga de paquetes.
