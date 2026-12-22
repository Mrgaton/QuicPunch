# MsQuic y OpenSSL en QuicNet

Auditoría de capacidades y prioridades · 16 de diciembre de 2026

**Primera inversión de producto recomendada**. Mantener una descarga y una llamada al cambiar de red. Combinar migración de la conexión viva y recuperación de la operación tras un corte. En paralelo, cerrar la brecha entre el intercambio de claves híbrido que ya funciona y la autenticación clásica que sigue identificando al contacto.

## 1. Qué he verificado

- El [archivo de versiones](../../QuicPunch.NativeBuilder/native-build.lock.json) fija [MsQuic d9c91241](https://github.com/microsoft/msquic/tree/d9c912419f6e80f2ace5e8aa64ac2fd7fd831e9d) (árbol de desarrollo 2.7.0) y [OpenSSL 3.5.9](https://github.com/openssl/openssl/tree/45e844fa2a14ec92d146bd8f5778ac130b6625fb). Hay parches de grupos TLS, ACK Frequency y consulta de callback. Es una combinación propia. Microsoft distingue las [ramas publicadas y sus periodos de soporte](https://github.com/microsoft/msquic/blob/main/docs/Release.md).
- Las siete bibliotecas cotejadas con sus manifiestos locales coinciden por SHA-256 en Windows x64, Linux x64 y Android ARM64. Comparando también las fuentes normalizadas como hace [NativeBuildProvenance](../../QuicPunch.NativeBuilder/NativeBuildProvenance.cs), Linux registra otra versión de `qp_transport.c` (67B0BF4A… frente a 9F9C8FD4… en el árbol, Windows y Android). Eso impide garantizar paridad. No demuestra un fallo en ejecución. Reconstruir en Linux y validar antes de publicar. No editar el manifiesto manualmente.
- En Windows pasaron `pqc`, `sha3` y `antireplay` con el runner del proyecto en Debug. [NativeBridgeTests](../../QuicPunchTests/Tests/NativeBridgeTests.cs) verifica grupo 4588 en ambos extremos, certificados, BBR, ECN configurado, prioridades, programación, datagramas en ambos sentidos y rechazo de 0-RTT. Es un ensayo en bucle local. No mide móviles, rendimiento WAN, cambios de operador ni autenticación ML-DSA.
- La herramienta OpenSSL del árbol compilado de Windows informa 3.5.9. Sus listados incluyen SHA3-384, los tres grupos híbridos y las firmas TLS mldsa44, mldsa65 y mldsa87. El inventario de algoritmos de la herramienta no prueba un handshake con esas credenciales en las tres plataformas.
- El [puente principal](../../QuicPunch.AndroidProbe/native/qp_transport.c) posee los handles de MsQuic. [MsQuicBridgeTransport](../../QuicPunch/Tor/MsQuicBridgeTransport.cs) lo usa también en escritorio. El nombre del directorio puede confundir. La [sonda de Android](../../QuicPunch.AndroidProbe/native/qp_probe.c) tiene otra finalidad y usa SHA-256 del certificado completo.

## 2. Tier list de implementación

S indica trabajo para el siguiente ciclo, A aporta valor alto tras preparar la base, B requiere un prototipo y métricas, C queda condicionado a un caso real y D se descarta para esta arquitectura. El coste es relativo al código actual.

| Tier | Iniciativa | Coste | Por qué y cómo decidir |
|---|---|---|---|
| S | Actualizar OpenSSL 3.5.9 a 3.5.10 y alinear compilaciones | Bajo–medio | [Parche de seguridad del 1 de diciembre](https://www.openssl-library.org/news/openssl-3.5-notes/), severidad máxima baja. Mantener la [rama LTS hasta abril de 2030](https://www.openssl-library.org/roadmap/index.html). Verificar qué cambios afectan a la ruta TLS de MsQuic. Un arreglo del transporte QUIC propio de OpenSSL no implica que QuicNet use ese transporte. |
| S | Recuperación de archivos y sesiones | Medio–alto | Aprovechar offsets y prefijos ya verificados en chat. Después, diseñar reanudación de subidas al disco virtual. Es la mejora que sigue funcionando cuando falla toda la red. |
| S | Migración activa del cliente WAN | Medio–alto | Conservar streams cuando el cliente cambia de interfaz y el servidor sigue accesible. Añadir observación local, validación de progreso y recuperación alternativa. Probar ambos roles. |
| S | Política híbrida verificable por contacto | Medio | Mostrar grupo negociado, firma de identidad y cifrado por separado. Permitir exigir híbrido a contactos verificados. Rechazar grupo ausente o clásico en modo estricto antes de abrir sesiones. |
| S | Medir y corregir opciones que aparentan aplicarse | Bajo | Hay argumentos ignorados por el ajuste en vivo y una salida de versión incompleta. Separar configuración solicitada, aceptada y negociada. |
| A | Segunda conexión autenticada antes de retirar la primera | Alto | Permite continuidad cuando la ruta nueva necesita otro destino, puerto, NAT o rol. Requiere coordinación del multiplexor, permisos y deduplicación. |
| A | Autenticación adicional ML-DSA-65 vinculada al canal | Alto | Permite conservar los contactos existentes y añadir prueba poscuántica. Exige inscripción verificable, protección de claves y revisión criptográfica. |
| A | Reducir copias y esperas del puente | Medio | Hay trabajo concreto por envío y recepción. Empezar por las asignaciones gestionadas. Medir CPU y presión de memoria con voz y vídeo simultáneos. |
| A | Telemetría de ruta y colas por uso | Medio | Aprovechar estadísticas disponibles para distinguir saturación, pérdidas de sondas, colas locales y cambios de ruta. Priorizar audio y control sin bloquear archivos. |
| A | Certificados portables en DER | Medio | Evitar depender de un puntero X509 creado por otra compilación estática de libcrypto. Conservar exactamente el pin actual. Medir coste por conexión. |
| B | Tickets TLS 1-RTT sin datos tempranos | Alto | Podrían reducir bytes y CPU con certificados grandes. Un handshake completo TLS 1.3 también puede ser 1-RTT. No recupera streams y complica la autenticación mutua. |
| B | Identidad X.509 ML-DSA nativa | Alto | Viable como laboratorio. Tiene dependencias en Hello, formatos, almacenamiento, renovación, autenticación TLS y compatibilidad con pares anteriores. |
| B | Multipath QUIC y agregación | Muy alto | [RFC 10069](https://www.rfc-editor.org/rfc/rfc10069.html) publicado en noviembre. El código fijado carece de la API y las tramas necesarias. Esperar soporte mantenido o aislar una prueba en otra pila. |
| B | SHA3-384 para formatos nuevos | Medio | Útil si se quiere una huella larga con identificador de algoritmo. Reemplazar la huella actual aporta menos que mejorar la autenticación. |
| B | Ventanas diferenciadas, BBR frente a CUBIC, AES frente a ChaCha20 | Medio | Decidir por plataforma, latencia, pérdidas y energía. Los mecanismos principales ya existen. Evitar cambiar todos los valores simultáneamente. |
| C | Eventos de red por paquete, retardo unidireccional, reinicio fiable, buffers propios | Medio–alto | Funciones preview. Adoptar solo ante un cuello medido y con alternativa estable. Una medición de un solo sentido necesita interpretar el reloj y el método. |
| C | SHA-1 del pool heredado, proveedor FIPS, SLH-DSA, grupos más grandes | Variable | Prioridad según uso real, requisitos externos o claves de larga duración. No confundir disponibilidad del algoritmo con certificación del producto. |
| D | 0-RTT para acciones, QUIC alternativo en paralelo, cifrado casero o desactivado | Alto | Riesgo de repetición, duplicación de la pila y pérdida de garantías. Evitar también el registro de secretos TLS y el reemplazo automático de identidades. |

## 3. La continuidad que interesa al usuario

| Mecanismo | Qué permanece | Qué puede fallar |
|---|---|---|
| Cambio de dirección por NAT | La misma conexión QUIC si se valida el nuevo camino | Un cambio simultáneo de ambos extremos puede dejarlos sin un destino alcanzable. |
| Migración del cliente | Conexión, streams y estado TLS | No garantiza cero pausas. El nuevo camino tiene otra MTU y otras condiciones de congestión. |
| Dos conexiones solapadas | La sesión lógica si la aplicación la traspasa | Son dos conexiones con distintos streams, claves y confirmaciones. |
| Ticket TLS | Parte del estado criptográfico para una conexión nueva | No reanuda un archivo, una llamada ni los permisos. |
| Punto de control de aplicación | El progreso confirmado incluso tras reinicio | Hay que verificar contenido, destinatario y autorización vigente. |
| Multipath | Una conexión sobre varias rutas coordinadas | Requiere soporte de ambos peers. El reparto de carga, los costes móviles y la latencia siguen siendo decisiones del producto. |

**Lo que ya existe.** El puente activa `MigrationEnabled` y procesa `PEER_ADDRESS_CHANGED`. [QuicPunchConnection](../../QuicPunch/QuicPunchConnection.cs) actualiza el endpoint QUIC, distinto del de señalización. [AndroidConnectionService](../../QuicPunch.AndroidProbe/AndroidConnectionService.cs) observa la red y [SessionRecovery](../../QuicPunch/QuicPunch.SessionRecovery.cs) actualiza descubrimiento y NAT, despierta reintentos y sondea transportes WAN. Chat, voz y LAN virtual admiten recuperación de sesión. La [ventana predeterminada](../../QuicPunch/PeerTransportOptions.cs) es un minuto. `ResumePeerConnection` levanta una pausa manual.

**Lo que falta.** En el puente el ajuste de dirección local se usa al conectar. La [implementación fijada de SetParam](https://github.com/microsoft/msquic/blob/d9c912419f6e80f2ace5e8aa64ac2fd7fd831e9d/src/core/connection.c#L6476-L6578) permite cambiarla en un cliente iniciado tras confirmar el handshake. Rechaza el servidor y sustituye el binding previo. No equivale a mantener las dos rutas. Respetar [RFC 9000, sección 9](https://www.rfc-editor.org/rfc/rfc9000.html#section-9), la configuración del par y las políticas de red.

1. Registrar generación de red, rol, cambio de dirección, último progreso útil y motivo de recuperación. No contar como éxito que MsQuic haya aceptado el envío. El ping actual del ajustador es un datagrama de aplicación.
2. Si el destino sigue siendo alcanzable, intentar migración compatible y esperar confirmación de progreso. Si cambia la familia IP, la ruta es incompatible o el móvil es servidor, preparar la alternativa. En Android comprobar que la interfaz seleccionada enruta realmente el socket. Mantener separada la política de Tor y evitar pasar a conexión directa sin autorización.
3. Si es viable solapar, crear un único candidato por peer y generación. Conservar el transporte anterior mientras funcione. Verificar identidad y política del candidato, acordar el último punto confirmado por aplicación y cambiar de propietario una vez. Drenar el anterior. Cancelar ambos intentos ante desconexión manual o revocación. Resolver intentos simultáneos con el mecanismo de coordinación de [PeerTransport](../../QuicPunch/QuicPunch.PeerTransport.cs).
4. **Archivos**. [ChatFileDownload](../../QuicNet.Shared/Protocols/ChatFileDownload.cs) ya guarda un prefijo durable. Automatizar la reanudación solo de transferencias activas permitidas. No reanudar las pausadas. Para ficheros grandes medir el tiempo de releer el prefijo y estudiar hashes por bloques. En [disco virtual](../protocols/virtual-disk.md) conservar versiones, precondiciones y renombrado atómico, con caducidad y cuota de temporales.
5. **Tiempo real**. Voz descarta audio caducado. Vídeo solicita un fotograma clave. VPN conserva políticas y pausa manual. Control remoto libera teclas y botones, descarta acciones antiguas y comprueba autorización antes de aceptar entrada. No reproducir clics pendientes.

## 4. SHA-1, SHA3-384 y autenticación poscuántica

| Capa | Evidencia actual | Decisión |
|---|---|---|
| Identidad X.509 | [CertManager](../../QuicPunch/Helpers/CertManager.cs) genera ECDSA P-256 con SHA-256 y una extensión ECDH | La autofirma, la prueba de posesión TLS y el pin son operaciones distintas. Cambiar solo el hash de la autofirma no cambia la familia de claves. |
| Pin del peer | SHA3-256 de los bytes de clave pública en .NET y del BIT STRING en C. El puente exige 32 bytes. | Mantenerlo para compatibilidad. `CurveHash` aplica SHA3-256 al SPKI completo y no es intercambiable. |
| Protocolo previo a QUIC | [HelloHandler](../../QuicPunch/PacketHandler/HelloHandler.cs) comprueba ECDSA con [SHA3-256](../../QuicPunch/Helpers/Sha3.cs), usa firmas de 64 bytes y deriva el GUID con xxHash128 del pin. [PeerInfo](../../QuicPunch/Structures/PeerInfo.cs) deriva claves con ECDH estático y efímero y HKDF-SHA256. | El GUID identifica un registro. La identidad debe verificarse con el pin y la prueba criptográfica. Inventariar qué contenido cruza este canal clásico antes de afirmar protección poscuántica de extremo a extremo. |
| Pool de descubrimiento | [QuicPunchBuilder](../../QuicPunch/QuicPunchBuilder.cs) y [QuicPunch](../../QuicPunch/QuicPunch.cs) usan SHA-1 para normalizar ciertos identificadores a 20 bytes. El pool afecta a la sal de contraseña y a claves de sesión. | Los puntos de entrada revisados de escritorio y Android no pasan ese parámetro al construir el nodo. Si hay consumidores, versionar el descubrimiento y la derivación de claves juntos. |
| Verificación externa | Los lectores de transparencia de certificados reconocen el identificador de SHA-1. | Revisar la política de algoritmos admitidos y rechazar obsoletos cuando proceda. No reinterpretar como SHA3 firmas o formatos de terceros. |
| TLS sobre QUIC | [Parche local](../../QuicPunch.NativeBuilder/msquic-openssl-pqc.patch) ofrece X25519MLKEM768 y luego X25519. El backend contempla AES-256-GCM/SHA384, ChaCha20-Poly1305/SHA256 y AES-128-GCM/SHA256. | [RFC 10024](https://www.rfc-editor.org/rfc/rfc10024.html) define los grupos híbridos. SHA384 de TLS es SHA-2. SHA3-384 no es una suite intercambiable en [TLS 1.3](https://www.rfc-editor.org/rfc/rfc8446.html) ni en [QUIC-TLS](https://www.rfc-editor.org/rfc/rfc9001.html). |

### Si se decide introducir SHA3-384

Usar [EVP_MD de OpenSSL](https://docs.openssl.org/3.5/man7/EVP_MD-SHA3/) o `SHA3_384` cuando el proveedor .NET lo admita. Definir un formato v2 con propósito, algoritmo, longitud y una representación inequívoca de la clave, por ejemplo DER del SPKI. La salida completa mide 48 bytes. Definir vectores idénticos en C y C#. Mantener la asociación verificada de pin v1 con v2 sin recalcular el GUID ni fusionar contactos por nombre. Si falta la clave original, exigir verificación explícita. Los 20 bytes del pool no admiten una sustitución directa. Truncar a 20 bytes limita la resistencia genérica a colisiones a unos 80 bits. Para el pool nuevo bastaría SHA3-256 si no se exige 384.

### Qué posibilita OpenSSL y qué sigue pendiente

[.NET documenta CertificateRequest con MLDsa](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.x509certificates.certificaterequest.-ctor) y el contrato local de .NET 11 contiene ese constructor. La [disponibilidad real depende del proveedor y del sistema](https://learn.microsoft.com/dotnet/standard/security/cross-platform-cryptography). Enlazar OpenSSL con MsQuic no altera automáticamente el proveedor de .NET. El puente actual aún recibe un PFX exportado por .NET. Una ruta nativa puede encargarse de esta parte, con responsabilidad explícita sobre almacenamiento, permisos, copias de seguridad y borrado en memoria.

- [FIPS 204](https://csrc.nist.gov/pubs/fips/204/final) define ML-DSA y [RFC 9881](https://www.rfc-editor.org/info/rfc9881/) los identificadores X.509. La especificación de [ML-DSA para TLS](https://datatracker.ietf.org/doc/draft-ietf-tls-mldsa/) consultada sigue en borrador. OpenSSL 3.5 ofrece [firmas ML-DSA](https://docs.openssl.org/3.5/man7/EVP_SIGNATURE-ML-DSA/). Evitar inventar una variante prehash con SHA3-384.
- ML-DSA-65 usa 1.952 bytes de clave pública y 3.309 de firma según las [constantes de la revisión fijada](https://github.com/openssl/openssl/blob/45e844fa2a14ec92d146bd8f5778ac130b6625fb/include/crypto/ml_dsa.h). Solo esos campos ya suman 5.261 bytes. No encajan en el formato de firma actual ni en un único datagrama ordinario. La cota de certificado de Hello es 16 KiB, la de clave efímera 1.024 bytes. Evitar ampliar ambos límites a ciegas.
- **Piloto recomendado**. Conservar el contacto v1. Inscribir una segunda clave ML-DSA-65 con confirmación verificable antes de necesitarla. Dentro de un stream fiable y limitado, exigir las dos pruebas en una sesión nueva ligada al canal, roles, identidades, versión y capacidades. Usar un diseño revisado y [vinculación TLS](https://datatracker.ietf.org/doc/rfc9266/). El exportador del pin es preview y [necesita que aún exista el contexto TLS](https://github.com/microsoft/msquic/blob/d9c912419f6e80f2ace5e8aa64ac2fd7fd831e9d/src/core/connection.c#L7904-L7926). Probarlo en ambos roles antes de depender de él. Si falla en modo estricto, bloquear la sesión.
- La inscripción basada únicamente en la antigua firma hereda su confianza. Una clave nueva recibida por primera vez tras comprometerse la identidad clásica no resuelve esa suplantación. Definir revocación, renovación y recuperación. Mantener las claves de publicación separadas e intactas.
- En una segunda fase probar X.509 ML-DSA de extremo a extremo con carga PKCS#12, autenticación mutua y conversión DER. Medir tamaño y tiempo del handshake con pérdida, MTU pequeña y pares antiguos. Adaptar los consumidores de `GetECDsaPublicKey`, pruebas de posesión y firmas de Hello, ACK, desconexión y tokens antes de sustituir la identidad clásica.

## 5. Qué queda de la API nativa

La [cabecera fijada](https://github.com/microsoft/msquic/blob/d9c912419f6e80f2ace5e8aa64ac2fd7fd831e9d/src/inc/msquic.h) declara 32 entradas ordinarias y 7 preview de la tabla v2 en espacio de usuario. El puente llama 25 ordinarias y ninguna de esas 7 preview. Usa también opciones preview mediante parámetros y ajustes. Conté aparte la apertura y el cierre de la biblioteca.

**Ya utilizado**. SetCallbackHandler, SetParam, GetParam, RegistrationOpen/Close/Shutdown, ConfigurationOpen/Close/LoadCredential, ListenerOpen/Close/Start/Stop, ConnectionOpen/Close/Shutdown/Start/SetConfiguration, StreamOpen/Close/Start/Shutdown/Send/ReceiveSetEnabled y DatagramSend. Hay 22 campos configurados explícitamente entre los 46 de QUIC_SETTINGS y 18 eventos referenciados de 34. Una opción sin configurar puede tener un valor predeterminado útil.

| Entrada sin llamada directa | Prioridad | Aplicación |
|---|---|---|
| StreamReceiveComplete | A | [Recepción diferida](https://github.com/microsoft/msquic/blob/main/docs/Streams.md) si se demuestra que copiar paquetes domina el coste. Retener buffers hasta consumirlos, completar cada recepción pendiente una sola vez y limitar memoria. |
| ConnectionExportKeyingMaterial (preview) | A | Validar la viabilidad de la vinculación al canal para el piloto de identidad. No exponer secretos a la interfaz. |
| ConnectionSendResumptionTicket y ConnectionResumptionTicketValidationComplete | B | La primera emite tickets. La segunda solo es necesaria al aplazar la validación. Integrar eventos RESUMED y RESUMPTION_TICKET_RECEIVED y política del servidor. |
| StreamProvideReceiveBuffers (preview) | B | Segundo experimento para transferencias sostenidas tras medir la alternativa estable. |
| ConnectionCertificateValidationComplete | C | Para validación aplazada. Evitar esperas de red o de interfaz en el callback. El pin síncrono actual es pequeño. |
| ConnectionOpenInPartition | C | Afinidad de CPU solo si un perfil muestra desequilibrio entre procesadores. |
| RegistrationClose2 (preview) | C | Revisar si aparecen bloqueos de cierre de registros. Mantener el cierre actual mientras funcione. |
| SetContext y GetContext | C | Ya se proporciona contexto a los callbacks. Son utilidades sin beneficio directo demostrado. |
| ConnectionPoolCreate (preview) | D | No proporciona continuidad de streams ni equivale a multipath. El proyecto ya agrupa sesiones por peer. |
| ExecutionCreate, ExecutionDelete y ExecutionPoll (preview) | D | Trasladar la ejecución al bucle de la aplicación aumenta la complejidad de concurrencia y consumo en móvil. |

### Hallazgos concretos del puente

1. [MsQuicTuner](../../QuicPunch/Helpers/MsQuicTuner.cs) acepta parámetros de migración, pacing, datagramas, GREASE, HyStart, ECN y otros en `TryApplyOptimalTuning` que esa sobrecarga nativa no aplica. La ruta previa al arranque sí configura varios. Para una petición incompatible, devolver un motivo o indicar «requiere reconexión». El cambio de BBR a CUBIC en caliente solo verifica coincidencia. `TryGetLibraryVersion` deja `gitHash` vacío. Leerlo cuando esté disponible y mostrar la procedencia verificada por separado.
2. El envío gestionado crea un array por tramo de hasta 64 KiB y el puente lo vuelve a copiar. Probar primero pasar el segmento durante la llamada y dejar la copia que el puente necesita hasta SEND_COMPLETE. En recepción hay reserva y copia por buffer, y otra copia al lector. Estudiar agrupación, reutilización acotada y señales de escritura en lugar de esperas de 5 ms. No confundir SEND_COMPLETE con confirmación durable del receptor.
3. Separar las notificaciones de dirección de la cola de datagramas de aplicación. Actualmente se consulta el endpoint en cada vuelta de PumpAsync y se despacha por la misma cola. Medir llamadas nativas por segundo, descartes por cola, retardo de audio y memoria. El cambio de dirección no debería depender de que haya tráfico multimedia.
4. MsQuic y el puente enlazan OpenSSL por separado. [USE_PORTABLE_CERTIFICATES](https://github.com/microsoft/msquic/blob/main/docs/api/QUIC_CREDENTIAL_CONFIG.md) permite recibir el certificado en DER. Evaluar el parseo local, con límites y prueba de igualdad exacta del pin frente a la ruta anterior. No introducir validación CA genérica como sustituto del pin entre contactos.
5. [La configuración de reanudación](https://github.com/microsoft/msquic/blob/main/docs/api/QUIC_SETTINGS.md) requiere decisiones de ambos extremos. Hoy los métodos de tickets devuelven false, el puente rechaza 0-RTT y CONNECTED exige que se haya validado el certificado para ese handle. Un handshake PSK puede omitir el certificado. No relajar esa condición sin una prueba equivalente. Considerar tickets solo en memoria, de vida breve, ligados al peer, identidad local, política y versión, invalidables al revocar confianza. Verificar intercambio híbrido fresco, rotación de claves del servidor y regreso a handshake completo. Aplicar las precauciones de [TLS 1.3 sobre repetición](https://www.rfc-editor.org/rfc/rfc8446.html#section-8).

### OpenSSL por familias

El catálogo auxiliar cuenta 5.918 nombres de libcrypto y 607 de libssl en los listados de ABI [libcrypto.num](https://github.com/openssl/openssl/blob/45e844fa2a14ec92d146bd8f5778ac130b6625fb/util/libcrypto.num) y [libssl.num](https://github.com/openssl/openssl/blob/45e844fa2a14ec92d146bd8f5778ac130b6625fb/util/libssl.num). Incluye funciones condicionales y obsoletas. No son las exportaciones efectivas de una DLL enlazada estáticamente. El conteo busca llamadas literales y no resuelve macros, punteros, dependencias internas ni proveedores cargados. No cuenta como pendientes las funciones que ya utiliza TLS internamente.

| Familia | Recomendación |
|---|---|
| X509, ASN1, EVP digest | El puente referencia directamente X509_get0_pubkey_bitstr, ASN1_STRING_get0_data, ASN1_STRING_length, EVP_Digest, EVP_sha3_256, d2i_X509, i2d_X509 y X509_free. Probar equivalencia de representaciones antes de cambiar. |
| EVP_PKEY, EVP_SIGNATURE, EVP_KEM | Verificar capacidades del proveedor por plataforma y validar ML-DSA. Mantener el KEM de TLS gestionado por el backend. No añadir una segunda negociación casera. |
| SSL, SSL_CTX, SSL_SESSION | MsQuic gobierna TLS. Usar sus parámetros públicos y adaptar el backend con parches pequeños solo si faltan capacidades. Verificar grupo, versión, firma y cifrado efectivos. |
| PKCS12, OSSL_DECODER, OSSL_ENCODER, OSSL_STORE | Evaluar una interfaz nativa mínima para claves PQ. No exigir exportación de claves privadas no exportables. Probar restauración y distinguir proveedor no disponible de identidad dañada. |
| EVP_KDF, EVP_MAC, RAND, CRYPTO, ERR | Conservar primitivas estándar, usar aleatoriedad del proveedor, limpiar buffers y errores por operación. Evitar duplicar funciones gestionadas correctas. |
| BIO, CMS, OCSP, CMP, motores antiguos y API QUIC de OpenSSL | Sin mejora clara para el contacto fijado por clave. Mantener los usos de certificados web separados. Evitar mantener dos transportes QUIC. |

## 6. Orden de entrega y pruebas de aceptación

1. **Base reproducible**. Reconstruir los tres destinos, revisar los tres parches frente a la rama mantenida y comprobar si sigue siendo necesario el parche privado de consulta de callback. Probar pin incorrecto, credencial ausente, cambio de algoritmo y negociación clásica permitida o rechazada. Desplegar primero observabilidad.
2. **Banco de movilidad**. Cruzar Windows, Linux y Android, alternando cliente y servidor. Probar Wi-Fi a datos y vuelta, NAT con puerto nuevo, IPv6 y NAT64, pérdida breve y superior a un minuto, cambios simultáneos, desconexión manual y revocación durante el cambio. Comparar conexión viva, reconexión simple y solapamiento. Verificar que se respeta la selección de red y el coste de datos móviles.
3. **Medir por tarea**. Con una descarga grande y una llamada simultánea registrar p50/p95 de milisegundos sin audio, tiempo hasta el siguiente byte confirmado, bytes repetidos, CPU, memoria máxima y batería. Exigir mismo hash final, cero escrituras duplicadas, cero acciones remotas antiguas y cero recuperaciones tras revocación. Comparar BBR/CUBIC con idéntica ruta, RTT y pérdida. No asignar mejoras porcentuales sin medición.
4. **Piloto de identidad aislado**. Ensayar pares nuevos y antiguos, restauración de perfil, cambio de clave, pérdida de proveedor, certificados grandes, revocación, degradación y repetición. Verificar qué capa soporta cada garantía. Someter la vinculación y el formato de migración a revisión antes de habilitarlos por defecto.

Ejecución realizada desde la raíz en Windows

```powershell
./scripts/test.ps1 -Configuration Debug -Tests pqc,sha3,antireplay
```

Para ampliar cobertura tras implementar, agrupar las suites relevantes de movilidad WAN, voz, transporte automático, telemetría QUIC y datagramas. Las pruebas locales no sustituyen el banco de movilidad. La auditoría no cambia certificados, código de transporte ni política de publicación.
