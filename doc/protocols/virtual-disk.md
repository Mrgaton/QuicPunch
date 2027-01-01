# Disco virtual

QuicNet exposes a folder or volume through a dedicated authenticated peer session (protocol GUID `00000000-0000-0000-0000-000000000009`). The desktop and Android applications register the handler through their shared `WebUiServer`. The feature is available at `/virtual-disk.html`.

## Uso

- En **Comparto → Compartir carpeta**, abre la ubicación, elige el contacto, el permiso y la duración. El borrado se autoriza por separado. En Android se abre el selector del sistema. El acceso sigue apuntando a la carpeta original, incluidos los cambios futuros.
- En **Comparto → Por contacto**, selecciona una persona para configurar **Conectar sin confirmación**. Actívalo solo si quieres que esa persona inicie sesiones sin tu intervención. Los permisos de cada carpeta siguen vigentes.
- En **Compartido conmigo**, selecciona un contacto y pulsa **Conectar**. Puedes repetirlo con otros contactos. Las carpetas aparecen agrupadas por propietario. Selecciona una para ver sus archivos, descargarlos individualmente o subir archivos si tienes permiso. En Android, **Guardar en el móvil** abre el selector de destino y QuicNet comprueba la integridad antes de completar la descarga.
- En escritorio, **Montar unidad** permite trabajar desde el explorador. **Abrir unidad** abre únicamente la raíz de la unidad montada. Ejecuta programas solo si confías en su origen. El montaje nunca lanza programas automáticamente.
- **Montar al iniciar QuicNet** recuerda la carpeta recibida y vuelve a conectar cuando el contacto está disponible. Para usarlo sin intervención, el propietario debe permitir la conexión sin confirmación y mantener el acceso vigente. Desmarcar la casilla conserva la unidad actual. **Mis unidades → Desmontar y olvidar** elimina el montaje y la preferencia incluso si el contacto está desconectado.

## Authority and consent

- The owner selects a trusted recipient, a file, folder or volume, and an expiration. Folder access applies to current and future descendants. File grants expose a single file in read-only mode on desktop. Folder defaults are read-only, no deletion and 24 hours. **Hasta revocar** persists a grant indefinitely.
- The **Por carpeta** and **Por contacto** views show the same grants from the device and contact perspectives. The owner can change a grant's duration or folder permissions without changing its ID. Downgrading write access closes that grant's open remote uploads and releases its remote file locks.
- **Activar recepción** creates a per-contact inbox in **Solo depósito** mode. The sender can deliver new files through Disco virtual. Only the owner can list and read the contents through this grant. Senders can neither overwrite existing files nor upload a directory tree. An older inbox stays in its previous mode until the owner reactivates reception.
- On Windows, new grants to identifiable local volumes remember the volume GUID and follow it when the drive letter changes. The grant remains visible if the volume is disconnected. Existing path-based entries can be re-created to bind them to a volume.
- Only the local owner or a trusted contact whose locally saved profile is **Administrator** can explore the host filesystem. Assigning that profile authorizes exploration of all locations accessible to the QuicNet process, and sharing them without another prompt. It does not elevate the process above OS filesystem permissions.
- An administrator creating a share remotely can only grant it to its own authenticated certificate. A request cannot impersonate another recipient or declare itself an administrator.
- Friends cannot enumerate drives, inspect arbitrary absolute paths or grant shares. Session acceptance and the `virtual-disk` automatic session permission only permit connecting; they never grant exploration or access to an unshared folder.
- Every listing, read block, write block and commit checks host-side trust and the current share. Administrator-created grants also require the administrator role to remain active. Downgrading the role stops further use of those grants. Locally created explicit grants remain independent of that role.
- Revoking a share closes its open transfers. Expired grants and lost trust reject subsequent operations. Permission changes cannot recall bytes already delivered or remove copies cached by a client application.

ACLs live in the node's `virtual-disks.json`, addressed by authenticated certificate hashes. There is no separate WebDAV permission database. The local activity view retains the most recent 500 relevant operations in memory; it is not a durable forensic log.

## Filesystem and concurrency

Share paths are relative to a checked root. Traversal, alternate data streams, UNC/device paths, trailing-dot/space aliases, and reparse points (including junctions and symbolic links) are rejected. The service cannot create links or hard links. Internal upload filenames are hidden and inaccessible through share operations.

Multiple readers hold independent file handles. A reader retains the previous file when QuicNet atomically replaces it, so it does not combine bytes from different versions. On Windows, the read sharing mode prevents ordinary in-place writers from modifying a file while these reads are open.

Uploads go to unique sibling temporary files. Sequential blocks, declared length and a SHA-256 comparison between received bytes and staged bytes are checked before publication. Replacing a file requires its expected content hash; creating a file fails if the name has appeared in the meantime. Two competing writers cannot silently overwrite each other through QuicNet. Publication uses `File.Replace` for existing files and non-overwriting `File.Move` for new files. Filesystems that do not support the replacement fail the operation.

Exclusive file leases last 120 seconds and can be refreshed. They are enforced by canonical host paths across overlapping shares, the web UI and WebDAV. They are tied to the authenticated actor, share and a random token; knowing a filename cannot release another actor's lease. Writes after a lease expires must obtain a new lease or restart with a current version. File leases do not prevent independent local programs from renaming files, or make arbitrary OS programs participate in a distributed transaction.

Transfers use 128 KiB blocks, with at most 4 open transfers per identity and 32 per host. An upload is limited to 10 GiB; unfinished uploads reserve at most 20 GiB in total. Idle transfers expire after two minutes. At most 16 file leases per identity and 128 per host are allowed. Directory pages contain up to 200 entries.

`virtual-disk-uploads.json` journals only exact generated temporary filenames. Restart cleanup deletes abandoned uploads in validated non-link parents. Disconnect/failure recovery never publishes an incomplete upload; interrupted uploads currently restart instead of resuming. No recycle bin or historical file-version retention is implemented. Deletion is explicit, permanent, and directories must be empty.

The filesystem boundary assumes that local processes with access to the host's files and configuration are trusted. Path checks are not an OS sandbox against a malicious local process racing directory replacement. Content checks and leases coordinate QuicNet operations; they cannot provide a universal compare-and-swap transaction against unrelated local applications.

## Native mounting

The local UI creates an unpredictable 256-bit capability for one peer/share. The WebDAV adapter listens through the existing **127.0.0.1-only** UI listener and forwards all operations through the same host authority. Its private URL is a bearer capability: keep it on the receiving device. Cross-origin browser requests are rejected, and file bodies are always attachments, never active HTML in the UI origin. The network hop between peers remains inside the authenticated encrypted QuicPunch session.

On Windows, **Montar unidad** runs `net use * <local UNC> /persistent:no` without elevation or firewall/registry changes. The WebClient service must already be available. A failed automatic mount returns the private address for a local WebDAV client. Unmounting invalidates the capability and removes a mapping created by QuicNet. Stopping QuicNet invalidates all its capabilities. Android uses the built-in explorer; mounting into Android's system filesystem is not implemented.

On Linux, install [rclone](https://rclone.org/commands/rclone_mount/) in `/usr/bin` or `/usr/local/bin` and enable FUSE for the account running QuicNet. The mount point is `~/QuicNet/<peer id>-<share id>` (GUIDs without hyphens). The foreground process receives the private [WebDAV URL](https://rclone.org/webdav/#webdav-url) in its environment. Mounts are read-only, with disk caching disabled. Use the built-in explorer for writes to preserve version checks. Without FUSE or rclone, a manual mount request offers the private WebDAV URL.

GET supports a single [byte range](https://www.rfc-editor.org/rfc/rfc9110.html#section-14). Applications can use files without an explicit download, but the OS may read or cache the whole file. Android document providers still create a seekable local snapshot on the host.

For browser downloads, Android saves and ordinary WebDAV reads, `open-read` requests `streamHash: true`. A supporting host echoes that flag and opens the snapshot without scanning its contents. Each `read` appends only the returned bytes to an incremental XXH128 checksum. Offsets can be arbitrary. Issue reads sequentially on each transfer, since the checksum covers the concatenation in processing order, including repeated bytes. A positive `length` limits a block to at most 128 KiB. The `close` reply carries `xxh128` (32 uppercase hex digits, seed zero) and `length` (total bytes served). The receiver checks both before releasing the last block or completing the Android save. XXH128 is a non-cryptographic checksum. Peer authentication and transport integrity remain the responsibility of QUIC.

Old clients and explicit version lookups retain the original SHA-256 response. Old hosts can ignore both the flag and the requested length. The receiver trims surplus bytes and checks the legacy SHA-256 for whole downloads. An ordinary 4 KiB range between updated peers hashes only 4 KiB. An explicit `If-Range` condition still requires checking a full content version before resuming. For a full GET on a writable mount, the receiving bridge derives the SHA-256 write precondition locally as bytes arrive. It binds the opaque HTTP ETag after verification and retains up to 1024 such mappings. An evicted tag fails the write precondition. A range checksum never authorizes replacement or deletion of a file.

The local CSRF-protected POST routes under `/api/virtual-disk/` include `mounts` (connected peers and mount inventory without URLs), `automount` (peerId, shareId, enabled), `open-mount` and `unmount` (peerId, shareId). Legacy URL-based unmount remains supported. The profile stores up to 32 entries in `virtual-disk-mounts.json`, with the peer ID, certificate hash, share ID and display name. No bearer URL is saved. Automatic mounting requires an authorized remote resource and excludes deposit-only inboxes. Losing contact temporarily retains the preference. Lost trust or a confirmed missing grant removes it. A malformed preferences file disables automatic mounting without affecting the grant database.

Supported methods: OPTIONS, PROPFIND (finite depth), GET, HEAD, PUT, MKCOL, DELETE, file LOCK and UNLOCK. PUT to an existing file requires an expected ETag or a valid host-side lease, whose content version supplies that precondition. Permission revocation applies to mounted access too. The adapter does not advertise full WebDAV class 2 compliance: directory locks, MOVE/COPY and arbitrary PROPPATCH properties are not supported. Some editors using save-by-rename need these operations; use the built-in upload workflow in that case. Native metadata caching and filesystem I/O buffering remain controlled by the OS client.

## Servidor de disco sin interfaz

En un servidor Linux sin escritorio es más sencillo [instalar QuicNet como servicio](../deployment/server.md), que se configura con órdenes. Lo que sigue aprovecha un perfil creado con la aplicación.

Configura primero el perfil con la aplicación de escritorio. En **Disco virtual**, crea los accesos y activa **Comparto → Por contacto → Conectar sin confirmación** para cada contacto que necesite conectarse automáticamente. Los permisos de sesión y los de lectura y escritura se comprueban por separado.

Cierra QuicNet y ejecuta `QuicNet --disk-host` con el mismo usuario. El proceso carga la identidad, contactos y accesos guardados, y escucha el protocolo de disco virtual sin abrir el panel de administración HTTP. Para cambiar los accesos localmente, detén el servidor y abre la interfaz con el mismo perfil.

En Windows, el punto de entrada para el administrador de servicios es `QuicNet.exe --disk-host-service` y el nombre del servicio es `QuicNetDiskHost`. Configura su inicio automático con la cuenta del perfil preparado, que necesita el derecho de iniciar sesión como servicio y acceso a los recursos compartidos. En Linux, configura el supervisor para ejecutar `QuicNet --disk-host` con la cuenta que preparó el perfil y reiniciar el proceso al fallar.

Ejemplo de registro desde PowerShell con privilegios administrativos y el ejecutable ya instalado. [Documentación de New-Service](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.management/new-service)

```powershell
$diskHostExe = 'C:\ruta\a\QuicNet.exe'
$diskHostAccount = Get-Credential
New-Service -Name 'QuicNetDiskHost' -DisplayName 'QuicNet Disco virtual' `
    -BinaryPathName ('"{0}" --disk-host-service' -f $diskHostExe) `
    -Credential $diskHostAccount -StartupType Automatic
Start-Service -Name 'QuicNetDiskHost'
```

El servidor y la aplicación de escritorio usan un bloqueo exclusivo del perfil. En Linux o al ejecutar `--disk-host` desde una sesión interactiva de Windows, las preferencias de montaje activan un listener local exclusivo de WebDAV, sin API de administración. En Windows, [las letras de unidad dependen de la sesión](https://learn.microsoft.com/en-us/windows/win32/services/services-and-redirected-drives). Usa `--disk-host-service` para ofrecer carpetas y ejecuta el receptor en la sesión que vaya a usar las unidades. La letra puede cambiar al reiniciar.

## Validation

```powershell
./scripts/test.ps1 -Tests virtual-disk,webui-security

# Also exercise real temporary Windows mappings, read, create, replace and launch a system fixture.
$env:QUICNET_TEST_NATIVE_DRIVE = '1'
./scripts/test.ps1 -Tests virtual-disk

# UI fixture tests; set the existing project browser/runtime overrides if needed.
node QuicPunchTests/Tests/VirtualDiskBrowserTests.mjs
```

The host tests cover ACL isolation, role downgrade, expiration, revocation of open transfers, traversal/junction rejection, read-only and delete permissions, simultaneous snapshots, stale writers, shared path leases, incomplete/corrupt uploads, crash cleanup, generated JSON framing, duplex requests, CSRF/origin checks and case-preserving WebDAV paths. Browser fixtures cover navigation, administrator selection, grants, uploads, escaping untrusted names and desktop/mobile layout. These tests do not replace an interoperability test between physical Android and desktop devices over WAN/Tor.
