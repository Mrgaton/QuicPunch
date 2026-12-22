# Validación local de identidad v2 y movilidad QUIC · 17 de diciembre de 2026

La validación se ha realizado después de implementar las dos fases. Esta nota complementa el [estado de identidad](estado-fase-1-identidad-2026-12-16.md) y el [estado de movilidad](estado-fase-2-movilidad-2026-12-17.md). La revisión sigue pendiente de validación externa antes de distribuirla.

## Resultados reproducibles

Desde la raíz, con .NET 11 y las bibliotecas nativas v2 correspondientes, la selección conjunta de suites es la siguiente.

```powershell
./scripts/test.ps1 -Configuration Debug -Tests pqc,sha3,security,antireplay,token-readiness,discovery-announcements,discovery-presence,lan-discovery,nostr-trust,nostr-mailbox,tor-privacy,peer-acl,peer-registry,updates,aot-json,quic-optimizations,quic-telemetry,quic-datagrams,quic-bbr,wan-mobility,nat-pin-coordinator,port-openers,birthday-punch,lan-ports,connection-recovery,session-recovery,automatic-transport,multiplexer,voice-mobility,screenshare,resumable-files,peer-state,vpn-policy,webui-status,contact-reconnect
node scripts/test-web.mjs --web --browser --filter=CertificateIdentity
node scripts/test-web.mjs --browser --filter=DiagnosticEvents
node scripts/test-web.mjs --web --browser --filter=NetworkTelemetry
```

La primera ejecución conjunta dio 33 de 35 suites C# correctas. Los fallos afectaban a los datos heredados de descubrimiento y al cierre de sesiones recuperables. Las correcciones se comprobaron por grupos. La última ejecución en Release pasó `pqc`, `security`, `peer-acl`, `nostr-trust`, `nostr-mailbox`, `discovery-announcements` y `session-recovery`. Las suites `pqc` y `security` también pasaron de nuevo en Debug. Los resultados más recientes de las 35 suites fueron satisfactorios. Las cinco comprobaciones web y de navegador pasaron.

| Entorno | Evidencia y límites |
| --- | --- |
| Windows x64 | Constructor nativo verificado y compilación local Native AOT de QuicNet. Se comprobó la igualdad de las dos DLL y el manifiesto de procedencia con los originales. Quedan avisos de plataforma y de serialización JSON con recorte y AOT, entre ellos IL2026 e IL3050. Falta ejecutar la aplicación AOT en un perfil aislado. |
| Linux x64 en WSL2 | Compilación y verificación nativas. Intercambio de 32 KiB de ida y vuelta con Windows, alternando cliente y servidor. La prueba cruza las bibliotecas nativas en la misma máquina. La autorización de aplicación se comprobó por separado en bucle local. |
| Android ARM64 | Bibliotecas nativas verificadas y APK Debug de AndroidProbe compilado con ocho avisos. El APK contiene los mismos tres binarios nativos y el mismo manifiesto que los verificados. Sin dispositivo conectado para ejecutar la prueba. |

## Correcciones comprobadas

- Los grupos v2 usan 48 bytes o se derivan del nombre original. Se corrigieron los escenarios de descubrimiento que todavía usaban resúmenes de 20 bytes. Sigue cubierta la denegación del valor heredado.
- [Identidad v2](../../QuicPunchTests/Tests/IdentityV2Tests.cs) verifica la vinculación a rol, intento y exportador, la separación de credenciales, la renovación de un dispositivo conocido, el rechazo de un dispositivo distinto y el bloqueo de datos antes de obtener autorización. Una revocación válida corta el canal activo. Una firma manipulada carece de efecto.
- La recuperación comprueba contraseña, ámbito, coincidencia de la copia tras una interrupción, continuidad de la identidad y conservación de la lista firmada. Una revisión nueva solo puede ampliar o mantener el conjunto revocado. La lista vigente debe permitir el dispositivo restaurado.
- El puente inicia el cierre de la conexión antes de abortar sus flujos. Así se evita que el otro extremo confunda una pérdida de transporte con el cierre voluntario de una sesión recuperable. La desconexión deja sin autorización el canal de datagramas.
- El parche de BBR contabiliza los acuses implícitos durante el establecimiento. La validación de cambio de ruta usa la recomposición autenticada QNX2.

## Antes de distribuir

Faltan el ancla pública de publicación ML-DSA-65 aprobada por vía independiente, la revisión de seguridad y la validación de la migración con perfiles reales de prueba. Se mantiene la firma RSA del canal anterior. No se modificaron las claves de publicación ni se subieron paquetes.

Quedan pendientes la matriz cruzada con Android físico, cambios reales entre Wi-Fi y red móvil, NAT y pérdida controlada con MTU de 1200 bytes, la pérdida del último acuse del relevo, las mediciones de CPU, memoria y percentiles frente a la versión anterior y la revisión de custodia de claves. La recuperación de una copia sin acceso a información reciente desconoce las revocaciones posteriores. El alta de varios dispositivos independientes sigue fuera del alcance de la copia de recuperación.
