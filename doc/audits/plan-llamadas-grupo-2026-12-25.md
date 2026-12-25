# Plan: llamadas en grupo sin servidor

Propuesta del 25 de diciembre de 2026. **Nada de esto está implementado.** Responde al punto C5 de la [auditoría general](auditoria-general-2026-12-25.md).

## Punto de partida

**Hoy no existe la llamada en grupo.** Existen varias llamadas de dos a la vez ([VoiceCallHandler.cs](../../QuicNet.Shared/Protocols/VoiceCallHandler.cs), `ActiveCalls`):

- Si Ana llama a Bea y a Carlos, Ana los oye a los dos, pero **Bea y Carlos no se oyen entre sí** ni saben que el otro está. Nada reenvía el audio ni presenta a los participantes.
- El vídeo se codifica una vez y se sube entero a cada persona. La peor conexión fija la calidad de todos ([ScreenBandwidthController.cs](../../QuicNet.Shared/Video/ScreenBandwidthController.cs)).

Lo primero es, por tanto, que el grupo exista. Ahorrar datos viene después.

## Restricciones

- No hay servidor intermediario.
- Los relés tienen muy poco ancho de banda: sirven para señalización, mensajes y fotos comprimidas. **El plan nunca envía por ellos voz ni vídeo.**
- Lo que limita es la subida de cada casa, no la bajada.

## Diseño

**La voz va siempre directa entre todos. El vídeo se envía según lo que mira cada persona. Cuando no basta, ayuda otro participante, que no puede ver ni alterar lo que reenvía.**

Se descarta que un participante mezcle el audio de todos: tendría que descifrarlo, añadiría retardo y, si se cae, se corta la llamada.

### 1. El grupo

- Una llamada tiene un identificador aleatorio y una lista de participantes firmada, con revisión y caducidad. Es la misma idea que las [zonas VPN](../../QuicNet/Vpn/VpnZoneProtocol.cs), que ya tienen lista firmada y acceso limitado a un protocolo (`GrantsScopedAccess`).
- Quien está en la lista puede conectar con los demás **solo para esa llamada y mientras dure**. No pasa a ser contacto ni obtiene permisos de chat, archivos o control remoto.
- Quien invita presenta a los nuevos: reparte identidad y direcciones por las conexiones autenticadas que ya existen. Cada pareja perfora su NAT como ahora.
- Cualquiera puede invitar, y solo quien creó la llamada puede expulsar. Si se va, el papel pasa al participante más antiguo y la llamada sigue.
- Dos personas sin camino directo se ven en la lista como «sin conexión directa», en lugar de no oírse sin explicación.

**Privacidad:** en una red directa, cada participante ve la IP de los demás, aunque no sean contactos. Hay que avisarlo antes de entrar. Con «Solo Tor» no se puede entrar en una llamada directa.

### 2. Voz

La base ya está: las pausas hacen que quien calla casi no gaste, y DRED recupera los cortes. Falta reducir las cabeceras, que a 100 paquetes por segundo cuestan unos 52 kb/s por persona. Con tres o más personas se propone:

- Paquetes de 20 ms en vez de 10. El receptor ya los admite. A cambio hay 10 ms más de retardo.
- Bajar la voz de 96 a 48–64 kb/s según la subida disponible.
- Un presupuesto de subida común: primero la voz, luego el sonido de la pantalla y por último el vídeo.

Subida **estimada** de quien habla, con resumen de voz en paquetes alternos:

| Personas | Ajustes de hoy (10 ms, 96 kb/s) | Perfil de grupo (20 ms, 48 kb/s) |
| ---: | ---: | ---: |
| 3 | 0,3 Mb/s | 0,2 Mb/s |
| 5 | 0,6 Mb/s | 0,4 Mb/s |
| 8 | 1,1 Mb/s | 0,6 Mb/s |

Hasta unas ocho personas no hace falta nada más para la voz.

### 3. Vídeo

- **Cada receptor pide lo que muestra:** nada si la ventana está oculta, pequeño en miniatura y grande para quien está ampliado. Hoy solo puede activar o desactivar el vídeo.
- **Dos calidades a la vez:** la normal y una pequeña (unos 360p, 300–400 kb/s). Una mala conexión pasa a la pequeña sin perjudicar a los demás. La pequeña solo se codifica si alguien la pide.
- **Un control de congestión por persona**, y bajar también la resolución, que quedó pendiente en B9.

Cinco personas con cámara y un orador a 720p (2,5 Mb/s), también **estimado**:

| Quién sube | Hoy | Con petición y dos calidades | Con reenvío |
| --- | ---: | ---: | ---: |
| El orador, si todos lo amplían | 10 Mb/s | 10 Mb/s, o menos calidad | 2,5–5 Mb/s |
| Cada uno de los demás | 10 Mb/s | 1,2–1,6 Mb/s | igual |

Las dos calidades arreglan a casi todos, pero no a quien todos miran a la vez, como al compartir pantalla. Para eso está el reenvío.

He descartado AV1 por capas como base: depende del codificador de cada gráfica y dos codificaciones funcionan con lo que ya hay.

### 4. Reenvío entre participantes

Sustituye al relé en dos casos:

1. **Dos personas sin camino directo.** Un tercero de la llamada conectado con ambas les pasa la voz y el vídeo pequeño.
2. **Un vídeo que miran muchos.** El emisor lo sube una o dos veces y quien tenga buena línea lo reparte. Un solo salto, para no acumular retardo.

- **Quién ayuda:** se elige por subida medida y margen libre, no por lo que declare. Nunca un móvil con datos o batería baja. Se puede desactivar, y se muestra cuando se está ayudando.
- **Si se va:** los receptores vuelven al emisor, que les da la calidad pequeña mientras se elige a otro.
- **Cifrado de extremo a extremo:** cada emisor cifra cada fotograma con una clave propia de la llamada (formato SFrame, RFC 9605). La clave se entrega a cada persona con X25519 + ML-KEM-768, atada a su identidad, y cambia cuando alguien entra o sale.
- **Firma además del cifrado:** quien reenvía también es receptor y conoce esa clave, así que podría falsificar un fotograma. Cada uno lleva una firma Ed25519 de una clave temporal, avalada por la identidad ML-DSA. Firmar cada fotograma con ML-DSA costaría unos 800 kb/s a 30 fps.

### 5. Relés

Solo llevan la invitación, la lista de participantes y el chat. Si alguien no llega a nadie, ni directo ni a través de otro participante, la app le dice por qué y le deja escribir. No se le ofrece una llamada que no va a funcionar.

## Fases

Cada una sirve por sí sola y se puede publicar.

| Fase | Qué se consigue | Tamaño | Riesgo |
| --- | --- | --- | --- |
| **G1. Grupo real** | Todos se oyen; invitar, salir y expulsar; interfaz de la llamada | Grande | Permisos: que el acceso no salga de la llamada |
| **G2. Voz de grupo** | Paquetes de 20 ms, bitrate según personas y presupuesto de subida | Pequeño | Menos margen ante pérdidas; hay que medirlo |
| **G3. Vídeo a petición** | Dos calidades, control por persona y bajar resolución | Mediano | Límite de codificadores simultáneos en gráficas y móviles |
| **G4. Reenvío** | Une a quien no tiene camino directo y reparte la pantalla | Grande | Claves, elección y cambio de ayudante |
| **G5. Relés** | Invitación y chat cuando no hay otra vía | Pequeño | Depende de que la app use ya el relé propio (C2) |

**Orden recomendado:** G1, G2, G3 y G4. G4 puede empezar por unir parejas sin camino directo, que es lo que más molesta.

## Pruebas

- **Red simulada** con 3, 5 y 8 nodos: subidas de 1, 5 y 20 Mb/s, pérdidas en ráfaga, y parejas sin camino directo.
- **Medir:** subida por persona, retardo, tramas inventadas, CPU al decodificar siete voces y tiempo hasta recuperar la imagen cuando cae quien reenvía.
- **Seguridad:** un expulsado no vuelve a entrar ni descifra lo posterior; un participante no obtiene otros permisos; quien reenvía no puede leer lo que no es para él, alterar ni repetir fotogramas.
- **Compatibilidad:** una versión anterior sigue en llamada de dos y se le indica que actualice para unirse al grupo.
- **Dispositivos reales:** al menos un móvil con datos. No se puede simular bien.

## Decisiones pendientes

1. **IP entre participantes que no son contactos.** Recomiendo avisar al entrar. La alternativa es enviarlo todo a través del contacto común, que oculta la IP pero gasta su subida y necesita G4.
2. **Límite de personas.** Recomiendo ocho, y revisarlo al medir.
3. **Ayudar a repartir vídeo.** Recomiendo que venga activado en ordenadores con conexión sin límite de datos, y desactivado en móviles.
