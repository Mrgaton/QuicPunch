# Cryptography & Security Architecture

> Qué protege cada capa hoy y dónde está implementado. Las claves ECDSA/ECDH P-256, la sesión AES-GCM por UDP y su ventana anti-repetición se retiraron en diciembre de 2026.

---

### Cryptographic Primitives Matrix

| Component | Cryptographic Primitive | Implementation |
| :--- | :--- | :--- |
| **Node identity** | ML-DSA-65: autoridad raíz que delega en un dispositivo | [`PqIdentity`](../../QuicPunch/Helpers/PqIdentity.cs), credenciales DER emitidas con OpenSSL |
| **Identity pin** | 32 bytes calculados al validar la delegación | `PqIdentity.Validate`; el pin, no la credencial, identifica al contacto |
| **Control messages** | Firma ML-DSA-65 (3309 bytes) | Hello, Ack, Handshake, QuicReady y Disconnect. QuicReady tiene además una forma compacta con HMAC-SHA3-256 y la clave de las comprobaciones UDP del intento |
| **Fragmented control records** | Retorno demostrado con token HMAC-SHA256 sin estado | [`ControlExchange`](../../QuicPunch/Security/ControlExchange.cs) |
| **Connectivity probes** | Secreto ML-KEM-768 por intento y HMAC-SHA3-256 | [`ConnectivityProbe`](../../QuicPunch/Security/ConnectivityProbe.cs) |
| **Application transport** | TLS 1.3 de MsQuic (`X25519MLKEM768` primero) sobre QUIC o sobre Tor | Certificado TLS delegado, distinto de la clave de firma; ambos extremos se autentican en el canal |
| **Offline mail** | CMS con ML-KEM y firma del dispositivo | `PqIdentity.Mail`, buzón Nostr |
| **Decentralized signaling** | BIP-340 Schnorr sobre secp256k1 | NBitcoin.Secp256k1 |
| **Password authentication** | PBKDF2-SHA3-512 (600 000 rondas) | Contraseña opcional de la red |
| **Access control** | Admisión de confianza explícita | `IPeerAccessController`, `PeerStore` |

No hay claves de aplicación antes de TLS: `PeerInfo.InitSession` solo fija los nonces de control de la sesión.

---

## Identity files

| Archivo | Contenido |
| :--- | :--- |
| `{wan,tor}_identity.bin.v2` y `.seal` | Identidad post-cuántica cifrada y su clave local. Es lo que hay que conservar. |
| `{wan,tor}_identity.bin` | Semilla de 32 bytes y nombre visible. La semilla solo sirve para derivar la clave Nostr antes de crear la identidad v2. |

Los perfiles anteriores guardan en `identity.bin` (o en `peerCert.pfx` y `ecdhKey.key`) un certificado y una clave ECDH P-256. [`CertManager`](../../QuicPunch/Helpers/CertManager.cs) los lee, sin reescribirlos, únicamente para conservar el nombre y la clave Nostr. Una versión anterior de QuicNet no sabe leer un perfil creado con el formato nuevo.

---

## Zero-Trust Admission & Peer Access Control

QuicPunch implements strict zero-trust access control via [`IPeerAccessController`](../../QuicPunch/Security/PeerAccessController.cs) and [`ExpectedPeerCertSet`](../../QuicPunch/Security/PeerAccessController.cs).

### Core Responsibilities
1. **Separation of Signaling & Admission**: Any node can announce itself on Nostr or ping via UDP, but no application session (Chat, Virtual LAN, Voice, QuicWatch) will activate unless authorized.
2. **In-Memory Expected Certificates**: `ExpectedPeerCertSet` stores SHA3-256 certificate hashes of explicitly invited peers (e.g. via pairing tokens or invite links).
3. **Persistent Peer Store Integration**: `IsTrusted(certHash)` validates against both active `ExpectedPeerCerts` and persistent disk entries in [`PeerStore`](../../QuicPunch/Helpers/PeerStore.cs).
4. **Automatic Authenticated Transport**: `PeerTransportOptions` prepares QUIC for discovered peers without granting trust. Certificate pinning and authenticated control routing remain mandatory. It bounds concurrent attempts and peer count, retries with backoff, and parks idle transports with a control notification to both endpoints.
5. **Application Boundary Guard**:
   ```csharp
   peerAccessController.EnsureAllowedForApplication(peer);
   ```
   Throws `InvalidOperationException` if an untrusted peer attempts to open application protocol streams. Trusted chat is automatic; other applications require their own permission or local approval. See [peer transport](../core/peer-transport.md).

---

