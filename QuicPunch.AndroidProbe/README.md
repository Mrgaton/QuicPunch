# QuicPunch for Android

This Android ARM64 app serves the shared `QuicNet.Shared/wwwroot` interface from a loopback HTTP server inside Android WebView. Peer discovery, UDP hole punching, the shared session multiplexer, chat, speed test and voice use the same QuicPunch core as desktop. Android's physical QUIC tunnel uses `native/qp_transport.c` and `AndroidMsQuicTransport.cs`, which call MsQuic directly and pin the peer during TLS by the SHA3-256 of its public key, the same identity (`PeerInfo.CertHash`) desktop validates, so peers known only by hash can connect. Streams and RFC 9221 datagrams are both implemented. The separate `qp_probe` PING/PONG diagnostic remains available.

## Build

Requirements: .NET 11 and its Android workload, Android SDK API 37, Android NDK r27c, CMake and Ninja. The native build script resolves MsQuic, OpenSSL and the patches from the same source lock as desktop. The APK build verifies the bridge and library hashes and packages their provenance manifest.

Inside WSL/Linux:

```bash
export ANDROID_NDK_HOME=/opt/android/android-ndk-r27c
./QuicPunch.AndroidProbe/build-native-android.sh
```

On Windows, set `JAVA_HOME` to JDK 21 and point MSBuild to the Android SDK if necessary:

```powershell
./QuicPunch.AndroidProbe/prepare-tor-android.ps1
dotnet build QuicPunch.AndroidProbe/QuicPunch.AndroidProbe.csproj -c Debug -p:AndroidSdkDirectory="$env:LOCALAPPDATA/Android/Sdk" -p:JavaSdkDirectory="$env:JAVA_HOME"
dotnet build QuicPunch.AndroidProbe.Desktop/QuicPunch.AndroidProbe.Desktop.csproj
dotnet run --project QuicPunch.AndroidProbe.Desktop -- server 44555
```

Tor uses Guardian Project's [Tor Android](https://github.com/guardianproject/tor-android)
0.4.9.17 executable and Lyrebird from the [Tor Expert Bundle](https://archive.torproject.org/tor-package-archive/torbrowser/16.0.1/)
for Snowflake and obfs4. The preparation script verifies the pinned archives and
executables. Android extracts both executables into the native library directory.
Tor data, cookie authentication and the onion identity stay in private app storage.
QuicNet restores the saved connection method and discovery settings on startup.
Choose the method in **Ajustes → Conexión y Tor**.

Install `QuicPunch.AndroidProbe/bin/Debug/net11.0-android37.0/org.quicpunch.androidprobe-Signed.apk` on an ARM64 Android device. The build copies the complete ARM64 APK to this top-level path. Always rebuild before copying the APK to another device. Grant camera, microphone and notification permissions when prompted. The foreground connection service keeps the node and voice capture running when the activity goes into the background; the notification offers **Desconectar**. Closing the task or using that action stops the service. For the separate diagnostic, **Prueba QUIC** connects to the desktop probe server using its LAN IPv4, UDP port and printed SHA-256 certificate fingerprint.

For a manual WebRTC call, open **Llamada rápida** in the Android app and `/mobile.html` in the desktop app. One side creates an invitation and sends its text to the other side; the other side pastes it, creates a response and sends that back; the first side pastes the response and applies it. WebRTC currently uses local ICE candidates, so both devices should be on the same LAN. The WebRTC call is independent of the QuicPunch QUIC peer session.

### x86-64 emulator

Build a native x86-64 QA APK for a Google APIs x86-64 system image. The QA package uses `org.quicpunch.androidprobe.qa` and has no production updater. Build the x86-64 native libraries in WSL/Linux with the same toolchain environment as above.

```bash
./QuicPunch.AndroidProbe/build-native-android.sh x86_64
./scripts/build-native-media.sh android-x64
```

Then build and install from Windows.

```powershell
./QuicPunch.AndroidProbe/prepare-tor-android.ps1 -Abi x86_64
dotnet build QuicPunch.AndroidProbe/QuicPunch.AndroidProbe.csproj -c Debug -r android-x64 -p:AndroidPackageFormats=apk
adb install QuicPunch.AndroidProbe/bin/Debug/net11.0-android37.0/android-x64/org.quicpunch.androidprobe.qa-Signed.apk
```

On a fresh install, open **Inicio** without permission prompts. Open **Ajustes → Notificaciones → Permitir avisos** to exercise notification permission and **Llamadas → Ajustes → Audio → Probar micrófono** to exercise microphone permission. Cold-start the app again after granting and after denying the permissions.

### Android 17 local network permission

Install the SDK 37 APK on a disposable Android 17 device or emulator, complete setup in WAN mode, and open **Ajustes → Conexión y Tor**.

1. Select **Permitir acceso a la red local** and deny the system prompt. Check that the permission remains blocked. Under **Opciones de conexión directa**, LAN discovery should be inactive while the direct service stays active.
2. Request the permission again or open **Ajustes de Android → Permisos → Dispositivos cercanos** to grant it. Return to QuicNet and check that the discovery listener reports UDP 7227. Use a second trusted QuicNet node on the same non-isolated LAN and deliver a chat message in both directions.
3. Revoke the permission in Android settings and reopen QuicNet. Check that LAN discovery is inactive again and that WAN remains selected. Repeating grant and revoke must not require reinstalling or resetting the node identity.

Use the same flow on Android 16 as a compatibility check. The Android 17 permission prompt should be absent there.

## Verification status

Watch together now registers the shared control and media protocols on Android.
Hosting uses the system video picker and a bounded import into private disposable
cache; joining uses the same range transfer and playback synchronization as desktop.
See [the implementation and validation notes](https://github.com/Mrgaton/QuicPunch/blob/deprecated/2026-12/doc/webui-and-apps/watch-and-workspace-redesign.md)
for behavior, storage requirements, browser tests and physical-device limitations.

### Virtual disk and file exchange

**Disco virtual → Enviar y recibir** supports any file type and multiple files from Android's document picker. **Compartir archivos** creates a private, recipient-specific outbox with 24-hour read-only access. The owner can populate it; the recipient connects to that device and downloads the files. **Activar recepción** grants the selected contact 24-hour write access to a separate inbox, without deletion rights. Repeating this action renews the same grant. Uploads to a remote writable folder send files directly to that device.

**Compartir carpeta de Android** opens the system folder picker. It shares the actual document tree, including its subfolders, using persisted Storage Access Framework permissions; it does not guess a filesystem path or copy the selected tree into the app. Only trees explicitly authorized in Android are exposed to remote administrators. Revoking access in Android stops subsequent reads and writes. See Android's [Storage Access Framework documentation](https://developer.android.com/training/data-storage/shared/documents-files).

**Guardar en el móvil** opens Android's destination picker and streams the selected local or remote file there. Downloads verify SHA-256 and remove incomplete destinations on failure. Uploads have a per-file queue, chunked progress, cancellation, integrity checks, and arrival notifications. Desktop browsers can additionally drop files or upload a directory while retaining its relative paths. Empty directories are not included by browser directory uploads. Both devices must have the updated app, trust each other, and establish the disk connection.

SAF providers have no general atomic replace/lock primitive: this implementation rejects replacement of existing SAF documents and WebDAV locks on them. Use another filename or the app's reception inbox. Providers must support document creation, readback and rename for uploads into selected folders. Reads use private disposable snapshots for seekable, stable content; uploads use private staging and provider readback before publishing. These operations require temporary free space, and slow cloud providers may exceed the disk protocol's 60-second operation timeout. Expiration or revocation removes access, not the transferred files. Inbox/outbox data lives under the node's persistent app data, never a build/cache directory.

Validation: desktop host/protocol/HTTP tests include a document-provider fixture, permission revocation, traversal rejection, per-contact inbox isolation, read-only outboxes, empty files and native save cleanup. Browser tests cover batch uploads, cancellation, failures, Android picker/save routing and 390/1280px layouts. The ARM64 Debug APK builds with the installed .NET 11 RC1 Android workload. Real-device SAF provider behavior and a full phone↔desktop transfer still require device validation; browser fixtures do not exercise Android's native picker.

`System.Net.Quic` on the tested .NET 11 Android runtime loads MsQuic but fails during certificate validation because `libSystem.Security.Cryptography.Native.OpenSsl.so` is absent. The Android peer tunnel bypasses that runtime path. A Linux build of the same native bridge passed TLS, exact certificate pinning (including rejection of a different certificate), bidirectional streams, simultaneous inbound/outbound streams, datagrams, endpoint lookup and telemetry.

On 2026-09-30, the complete Android-to-desktop QuicPunch session was verified on a OnePlus CPH2769 (API 36): direct chat in both directions, a short bidirectional speed test and a voice session using QUIC datagrams. The user confirmed audible voice. TLS telemetry and the startup self-test confirmed `X25519MLKEM768` (group 4588), with `TLS_AES_256_GCM_SHA384`. Peer identity certificates were ECDSA P-256 at the time. Background operation was checked with the foreground service; prolonged Doze and WAN roaming remain unverified. See [the verification record](https://github.com/Mrgaton/QuicPunch/blob/deprecated/2026-12/doc/android/verification-2026-09-30.md).

Audio uses 20ms Opus frames. The shared incoming backlog is capped at three frames (60ms), and Windows capture/playback queues have also been reduced. On this phone the active Android playback buffer was reduced from approximately 120ms to 40ms, confirmed by `[ANDROID AUDIO]` in logcat. This is a buffer measurement, not an end-to-end voice latency measurement; the phone reports performance mode `None` despite the low-latency request.

The Debug app runs a native MsQuic loopback check on startup and writes `[ANDROID QUIC SELFTEST]` to logcat. On a device, confirm that this passes, then establish a peer session with the desktop and check for `[SUCCESS] QUIC connection established`. Verify chat, speed test and a voice call over that session. If UDP reports `AccessDenied`, inspect the phone's active VPN or per-app network restrictions; a previous test phone had a `vgate0` VPN interface.

On the tested OnePlus 9, Android WebView captured camera and microphone and generated a WebRTC offer with both audio and video after `MODIFY_AUDIO_SETTINGS` was added to the Android manifest. If either media source is unavailable, the page falls back to the one that works. A complete call with a second WebRTC participant has not yet been verified. The VPN is intentionally absent.
