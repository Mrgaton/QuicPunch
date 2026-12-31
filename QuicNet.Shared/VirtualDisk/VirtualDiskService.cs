using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text.Json;

namespace QuicNet.VirtualDisk;

/// <summary>Host-side authority. A null actor is the local UI; remote actors are authenticated certificate hashes.</summary>
public sealed class VirtualDiskService : IDisposable
{
    public const int ChunkBytes = 128 * 1024;
    public const long MaxFileBytes = 10L * 1024 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly Func<string, bool> _trusted;
    private readonly Func<string, bool> _explorer;
    private readonly string _store;
    private readonly string _journal;
    public IVirtualDiskDocuments? Documents { get; set; }
    internal Func<string, FileStream> CreateUploadStream { get; init; } =
        static path => new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    public string InboxPath { get; }
    public event Action<DiskReceipt>? FileReceived;
    private readonly HashSet<string> _pendingCleanup = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, StoredDiskShare> _shares = new();
    private readonly Dictionary<Guid, Transfer> _transfers = new();
    private readonly Dictionary<Guid, Lease> _leases = new();
    private readonly Queue<DiskAudit> _audit = new();
    private readonly Timer _cleanup;
    private bool _disposed;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed class Transfer(string? actor, Guid share, string path, Stream stream, bool writing,
        string? version, long length, string? temporary = null, Guid leaseId = default, string? destination = null)
    {
        public readonly string? Actor = actor;
        public readonly Guid Share = share;
        public readonly string Path = path;
        public readonly Stream Stream = stream;
        public readonly bool Writing = writing;
        public readonly string? Version = version;
        public readonly long Length = length;
        public readonly string? Temporary = temporary;
        public readonly Guid LeaseId = leaseId;
        public readonly string? Destination = destination;
        public DateTime Touched = DateTime.UtcNow;
        public readonly IncrementalHash? ReceivedHash = writing ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        public readonly XxHash128? SentHash = !writing && version == null ? new() : null;
        public long SentBytes;
        public bool Verifying;
        public bool Cancelled;
    }
    private sealed record Lease(string? Actor, Guid Share, string Path, DateTime ExpiresUtc, string? Version);

    internal static VirtualDiskService ForNode(QuicPunch.QuicPunch node) => new(node.NodeAppDataPath,
        hash => { try { return node.IsTrustedPeer(Convert.FromBase64String(hash)); } catch (FormatException) { return false; } },
        hash => { try { return node.PeerStore?.Permission(Convert.FromBase64String(hash), QuicPunch.Permissions.PermissionCatalog.DiskExplore).Allowed == true; } catch (FormatException) { return false; } });

    public VirtualDiskService(string storageDirectory, Func<string, bool> trusted, Func<string, bool> explorer)
    {
        _trusted = trusted;
        _explorer = explorer;
        Directory.CreateDirectory(storageDirectory);
        _store = System.IO.Path.Combine(storageDirectory, "virtual-disks.json");
        _journal = System.IO.Path.Combine(storageDirectory, "virtual-disk-uploads.json");
        InboxPath = System.IO.Path.Combine(storageDirectory, "Received files");
        if (File.Exists(_store))
        {
            // Corrupt ACLs fail closed; never silently replace them with broader grants.
            foreach (var share in JsonSerializer.Deserialize(File.ReadAllBytes(_store), DiskJsonContext.Default.StoredDiskShareArray) ?? [])
                _shares.Add(share.Id, share);
        }
        if (File.Exists(_journal))
            foreach (string temp in JsonSerializer.Deserialize(File.ReadAllBytes(_journal), DiskJsonContext.Default.StringArray) ?? []) _pendingCleanup.Add(temp);
        CleanupAbandoned();
        _cleanup = new(_ => { lock (_gate) { if (!_disposed) { ExpireTransfers(); CleanupAbandoned(); } } }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public DiskReply Execute(string? actor, DiskRequest request) => Execute(actor, request, CancellationToken.None);

    internal DiskReply Execute(string? actor, DiskRequest request, CancellationToken token)
    {
        Transfer? reserved = null;
        try
        {
            DiskRequest auditRequest;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                ExpireTransfers();
                if (request.Path == null || request.Operation == null || request.Recipient == null) throw new ArgumentException("Solicitud inválida.");
                if (actor != null && !_trusted(actor)) throw new UnauthorizedAccessException("Contacto sin autorización.");
                auditRequest = RequestForAudit(request);
                if (request.Operation != "commit")
                {
                    var reply = ExecuteCore(actor, request, token: token);
                    if (request.Operation is not ("read" or "write" or "list" or "shares" or "audit")) Audit(actor, auditRequest, reply.Success);
                    return reply;
                }
                reserved = GetTransfer(actor, request.TransferId, true);
                reserved.Verifying = true;
            }

            // Only the reservation owner can touch this stream. Revocation can still mark
            // it cancelled, and its temporary file remains journalled and counts against quota.
            string hash = VerifyUpload(reserved, request.Sha256);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_disposed || reserved.Cancelled || (actor != null && !_trusted(actor)) ||
                    !_transfers.TryGetValue(request.TransferId, out var current) || current != reserved)
                    throw new UnauthorizedAccessException();
                reserved.Verifying = false;
                reserved = null; // ExecuteCore now owns close, including failed authorization.
                var reply = ExecuteCore(actor, request, hash);
                Audit(actor, auditRequest, reply.Success);
                return reply;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or CryptographicException)
        {
            lock (_gate) Audit(actor, request, false);
            // Do not leak absolute paths or OS diagnostics to a remote caller.
            string code = ex is UnauthorizedAccessException ? "Denied" : ex is DiskConflictException ? "Conflict" : ex is DiskLockedException ? "Locked" : ex is VolumeUnavailableException ? "VolumeUnavailable" : "Failed";
            return new(false, actor == null || ex is DiskConflictException or DiskLockedException or VolumeUnavailableException ? ex.Message : code == "Denied"
                ? "Acceso no autorizado o permiso revocado." : "Operación no disponible; revisa la ruta, los permisos o si el archivo está en uso.", code);
        }
        finally
        {
            if (reserved != null)
                lock (_gate)
                {
                    reserved.Verifying = false;
                    Close(request.TransferId);
                }
        }
    }

    private static string VerifyUpload(Transfer transfer, string? expected)
    {
        if (transfer.Stream.Length != transfer.Length) throw new IOException("Transferencia incompleta.");
        if (transfer.Stream is FileStream file) file.Flush(true); else transfer.Stream.Flush();
        transfer.Stream.Position = 0;
        string hash = Convert.ToHexString(SHA256.HashData(transfer.Stream));
        string received = Convert.ToHexString(transfer.ReceivedHash!.GetHashAndReset());
        if (hash != received || (expected != null && !hash.Equals(expected, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("La comprobación de integridad ha fallado.");
        return hash;
    }

    private DiskReply ExecuteCore(string? actor, DiskRequest r, string? verifiedHash = null, CancellationToken token = default)
    {
        bool explores = actor == null || _explorer(actor);
        switch (r.Operation)
        {
            case "shares":
                return new(true, CanExplore: explores, Shares: _shares.Values.Where(s => actor == null || s.Recipient == actor)
                    .Where(Active).Select(s => View(s, actor == null)).ToArray());
            case "audit":
                if (actor != null) throw new UnauthorizedAccessException();
                return new(true, Audit: _audit.ToArray());
            case "explore":
                if (!explores) throw new UnauthorizedAccessException();
                if (Documents != null)
                    return new(true, CanExplore: true, Entries: Documents.GetRoots());
                if (string.IsNullOrEmpty(r.Path))
                    return new(true, CanExplore: true, Entries: DriveInfo.GetDrives()
                        .Select(DriveEntry).ToArray());
                string location = CheckedAbsolute(r.Path);
                string? identity = WindowsDiskVolume.Identify(System.IO.Path.GetPathRoot(location)!);
                if (r.Version != null && r.Version != VolumeVersion(identity)) throw new VolumeUnavailableException();
                return List(location, true, r.Skip) with { Version = VolumeVersion(identity) };
            case "outbox":
            case "inbox":
            case "deposit-inbox":
                if (actor != null) throw new UnauthorizedAccessException();
                if (!_trusted(r.Recipient)) throw new UnauthorizedAccessException();
                bool isInbox = r.Operation != "outbox";
                bool depositInbox = r.Operation == "deposit-inbox";
                // Each sender gets a separate inbox, never access to other contacts' files.
                string inbox = isInbox
                    ? System.IO.Path.Combine(InboxPath, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(r.Recipient)))[..16])
                    : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_store)!, "Sent files", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(inbox);
                if (isInbox && _shares.Values.FirstOrDefault(s => s.Root == inbox && s.Recipient == r.Recipient && !s.AdministratorGrant) is { } existing)
                {
                    if (r.ExpiresUtc is DateTime until && until.ToUniversalTime() <= DateTime.UtcNow) throw new ArgumentException("La autorización ya ha caducado.");
                    var renewed = existing with { ExpiresUtc = r.ExpiresUtc?.ToUniversalTime(), Writable = !depositInbox, AllowDelete = false, UploadOnly = depositInbox };
                    _shares[existing.Id] = renewed;
                    try { Save(); } catch { _shares[existing.Id] = existing; throw; }
                    if (renewed.UploadOnly != existing.UploadOnly || existing.ExpiresUtc <= DateTime.UtcNow) CloseRemoteAccess(existing.Id);
                    return new(true, Shares: [View(renewed, true)]);
                }
                return ExecuteCore(null, r with { Operation = depositInbox ? "grant-deposit" : "grant", Path = inbox, Writable = isInbox && !depositInbox, AllowDelete = false });
            case "grant":
            case "grant-file":
            case "grant-deposit":
            {
                if (!explores) throw new UnauthorizedAccessException();
                bool singleFile = r.Operation == "grant-file";
                bool uploadOnly = r.Operation == "grant-deposit";
                if (uploadOnly && (actor != null || r.Writable || IsDocumentRoot(r.Path) || Documents != null && !r.Path.StartsWith(InboxPath + System.IO.Path.DirectorySeparatorChar, PathComparison)))
                    throw new UnauthorizedAccessException();
                if (singleFile && (r.Writable || IsDocumentRoot(r.Path) || Documents != null)) throw new UnauthorizedAccessException();
                if (Documents != null && actor != null && !IsDocumentRoot(r.Path)) throw new UnauthorizedAccessException();
                string recipient = actor ?? r.Recipient;
                if (!_trusted(recipient)) throw new UnauthorizedAccessException();
                string root = IsDocumentRoot(r.Path) ? DocumentStore.ValidateRoot(r.Path, r.Writable) : CheckedAbsolute(r.Path);
                if (singleFile ? !File.Exists(root) : !IsDocumentRoot(root) && !Directory.Exists(root))
                    throw new IOException(singleFile ? "Selecciona un archivo." : "Selecciona una carpeta o un disco.");
                if (r.ExpiresUtc is DateTime expiry && expiry.ToUniversalTime() <= DateTime.UtcNow) throw new ArgumentException("La autorización ya ha caducado.");
                var expired = _shares.Values.Where(s => s.ExpiresUtc <= DateTime.UtcNow).ToArray();
                if (_shares.Count - expired.Length >= 256) throw new IOException("Límite de recursos compartidos alcanzado.");
                string? volume = null;
                if (OperatingSystem.IsWindows() && !IsDocumentRoot(root))
                {
                    string drive = System.IO.Path.GetPathRoot(root)!;
                    volume = WindowsDiskVolume.Identify(drive);
                    if (r.Version != null && r.Version != VolumeVersion(volume)) throw new VolumeUnavailableException();
                    if (volume == null && (string.Equals(root, drive, PathComparison) || new DriveInfo(drive).DriveType == DriveType.Removable))
                        throw new IOException("No se pudo identificar el disco de forma segura.");
                }
                var share = new StoredDiskShare(Guid.NewGuid(), root, recipient, r.Writable, r.Writable && r.AllowDelete,
                    r.ExpiresUtc?.ToUniversalTime(), actor != null, singleFile, uploadOnly, volume);
                foreach (var oldShare in expired) _shares.Remove(oldShare.Id);
                _shares.Add(share.Id, share);
                try { Save(); }
                catch
                {
                    _shares.Remove(share.Id);
                    foreach (var oldShare in expired) _shares.Add(oldShare.Id, oldShare);
                    throw;
                }
                foreach (var oldShare in expired) CloseShareAccess(oldShare.Id);
                return new(true, Shares: [View(share, actor == null)]);
            }
            case "revoke":
            {
                if (actor != null && (!explores || !_shares.TryGetValue(r.ShareId, out var owned) || owned.Recipient != actor)) throw new UnauthorizedAccessException();
                if (_shares.Remove(r.ShareId, out var old))
                {
                    try { Save(); } catch { _shares.Add(old.Id, old); throw; }
                    CloseShareAccess(r.ShareId);
                }
                return new(true);
            }
            case "update-grant":
            {
                if (actor != null || !_shares.TryGetValue(r.ShareId, out var current) || !_trusted(current.Recipient))
                    throw new UnauthorizedAccessException();
                DateTime? expiry = r.ExpiresUtc?.ToUniversalTime();
                if (expiry <= DateTime.UtcNow) throw new ArgumentException("La autorización ya ha caducado.");
                if ((current.SingleFile || current.UploadOnly) && r.Writable) throw new UnauthorizedAccessException();
                if (IsDocumentRoot(current.Root) && r.Writable && !current.Writable)
                    DocumentStore.ValidateRoot(current.Root, true);
                var updated = current with { Writable = r.Writable, AllowDelete = r.Writable && r.AllowDelete, ExpiresUtc = expiry };
                _shares[current.Id] = updated;
                try { Save(); } catch { _shares[current.Id] = current; throw; }
                if (current.ExpiresUtc <= DateTime.UtcNow)
                    CloseShareAccess(current.Id);
                else if (current.Writable && !updated.Writable)
                    CloseRemoteAccess(current.Id, writersOnly: true);
                return new(true, Shares: [View(updated, true)]);
            }
            case "list":
            {
                var share = Authorize(actor, r.ShareId);
                if (actor != null && share.UploadOnly)
                {
                    if (r.Path.Length != 0) throw new UnauthorizedAccessException();
                    CheckedAbsolute(CurrentRoot(share));
                    return new(true, Entries: []);
                }
                if (share.SingleFile)
                {
                    if (r.Path.Length != 0 || r.Skip < 0) throw new UnauthorizedAccessException();
                    var file = new FileInfo(CheckedAbsolute(CurrentRoot(share)));
                    return new(true, Entries: r.Skip == 0 ? [new(file.Name, file.Name, false, file.Length, file.LastWriteTimeUtc)] : []);
                }
                string resolved = Resolve(share, r.Path);
                return IsDocumentRoot(share.Root) ? DocumentStore.List(share.Root, r.Path, r.Skip) : List(resolved, false, r.Skip, r.Path);
            }
            case "file-metadata":
            {
                var share = Authorize(actor, r.ShareId);
                if (actor != null && share.UploadOnly) throw new UnauthorizedAccessException();
                string path = Resolve(share, r.Path, allowMissingLeaf: IsDocumentRoot(share.Root));
                if (!IsDocumentRoot(path)) return new(true, Length: new FileInfo(path).Length);
                var document = DocumentPath(path);
                var entry = DocumentStore.Stat(document.Root, document.Path);
                if (entry == null || entry.Directory) throw new FileNotFoundException();
                if (entry.Length > MaxFileBytes) throw new IOException("Archivo demasiado grande.");
                return entry.Length < 0 ? new(false, "Tamaño desconocido.", "UnknownLength") : new(true, Length: entry.Length);
            }
            case "open-read":
            {
                EnsureTransferCapacity(actor);
                var share = Authorize(actor, r.ShareId);
                if (actor != null && share.UploadOnly) throw new UnauthorizedAccessException();
                string path = Resolve(share, r.Path);
                var stream = OpenRead(path, token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    // Legacy peers and explicit version lookups require the full content version up front.
                    string? version = null;
                    if (!r.StreamHash || r.Version != null)
                    {
                        version = Convert.ToHexString(SHA256.HashData(stream));
                        stream.Position = 0;
                        if (r.Version != null && r.Version != version) throw new DiskConflictException();
                    }
                    var id = Guid.NewGuid();
                    _transfers.Add(id, new(actor, r.ShareId, r.Path, stream, false, version, stream.Length));
                    return new(true, TransferId: id, Version: version, Length: stream.Length, StreamHash: version == null);
                }
                catch { stream.Dispose(); throw; }
            }
            case "read":
            {
                var transfer = GetTransfer(actor, r.TransferId, false);
                if (r.Offset < 0 || r.Offset > transfer.Length || r.Length < 0) throw new ArgumentException("Rango inválido.");
                transfer.Stream.Position = r.Offset;
                long requested = r.Length > 0 ? Math.Min(ChunkBytes, r.Length) : ChunkBytes;
                byte[] buffer = new byte[(int)Math.Min(requested, transfer.Length - r.Offset)];
                transfer.Stream.ReadExactly(buffer);
                transfer.SentHash?.Append(buffer);
                transfer.SentBytes += buffer.Length;
                return new(true, Data: buffer, Version: transfer.Version, Length: transfer.Length);
            }
            case "begin-write":
            {
                EnsureTransferCapacity(actor);
                if (r.Length < 0 || r.Length > MaxFileBytes) throw new ArgumentException("Tamaño de archivo no admitido.");
                if (_transfers.Values.Where(t => t.Writing).Sum(t => t.Length) + r.Length > 2 * MaxFileBytes)
                    throw new IOException("El límite de almacenamiento reservado para transferencias está ocupado.");
                var share = Authorize(actor, r.ShareId, write: true);
                if (actor != null && share.UploadOnly && (r.Version != null || r.LeaseId != Guid.Empty || r.Path.Contains('/')))
                    throw new UnauthorizedAccessException();
                if (IsDocumentRoot(share.Root)) DocumentStore.ValidateRoot(share.Root, true);
                string path = Resolve(share, r.Path, allowMissingLeaf: true);
                if (string.IsNullOrEmpty(r.Path.Trim('/')) || path.Equals(share.Root, PathComparison)) throw new UnauthorizedAccessException();
                var lease = CheckLease(actor, path, r.LeaseId);
                string? expected = r.Version ?? lease?.Version;
                CheckVersion(path, expected);
                if (IsDocumentRoot(path) && expected != null) throw new IOException("Android no permite reemplazos seguros aquí. Envía el archivo con otro nombre.");
                // A unique sibling permits atomic publication without exposing partially uploaded files.
                string temp = System.IO.Path.Combine(IsDocumentRoot(path) ? System.IO.Path.GetDirectoryName(_store)! : System.IO.Path.GetDirectoryName(path)!, ".quicnet-upload-" + Guid.NewGuid().ToString("N"));
                var stream = CreateUploadStream(temp);
                var id = Guid.NewGuid();
                _transfers.Add(id, new(actor, r.ShareId, r.Path, stream, true, expected, r.Length, temp, r.LeaseId, path));
                try { SaveJournal(); }
                catch { Close(id); throw; }
                return new(true, TransferId: id);
            }
            case "write":
            {
                var transfer = GetTransfer(actor, r.TransferId, true);
                if (r.Data == null || r.Data.Length > ChunkBytes || r.Offset != transfer.Stream.Length || r.Data.Length > transfer.Length - r.Offset)
                    throw new ArgumentException("Bloque de escritura inválido.");
                transfer.Stream.Write(r.Data);
                transfer.ReceivedHash!.AppendData(r.Data);
                return new(true, Length: transfer.Stream.Length);
            }
            case "commit":
            {
                var transfer = GetTransfer(actor, r.TransferId, true);
                try
                {
                    string hash = verifiedHash ?? throw new IOException("Falta la verificación de la transferencia.");
                    var share = Authorize(actor, transfer.Share, write: true);
                    string target = Resolve(share, transfer.Path, allowMissingLeaf: true);
                    CheckLease(actor, target, transfer.LeaseId);
                    CheckVersion(target, transfer.Version);
                    transfer.Stream.Dispose();
                    // No overwrite on a create: even a local concurrent creator wins safely.
                    if (IsDocumentRoot(target))
                    {
                        var (root, relative) = DocumentPath(target);
                        DocumentStore.Publish(root, relative, transfer.Temporary!, transfer.Version);
                    }
                    else if (transfer.Version == null) File.Move(transfer.Temporary!, target);
                    else File.Replace(transfer.Temporary!, target, destinationBackupFileName: null);
                    if (actor != null && !IsDocumentRoot(target)) ReceivedFileSafety.MarkFromInternet(target);
                    if (transfer.LeaseId != Guid.Empty && _leases.TryGetValue(transfer.LeaseId, out var held))
                        _leases[transfer.LeaseId] = held with { Version = hash };
                    // Notification delivery cannot turn a successful publication into a failed upload.
                    if (actor != null) try { FileReceived?.Invoke(new(actor, transfer.Share, transfer.Path, transfer.Length)); } catch { }
                    return new(true, Version: hash, Length: transfer.Length);
                }
                finally { Close(r.TransferId); }
            }
            case "close":
                if (_transfers.TryGetValue(r.TransferId, out var closing) && closing.Actor != actor) throw new UnauthorizedAccessException();
                if (closing?.SentHash is { } sent)
                {
                    try { return new(true, Length: closing.SentBytes, Xxh128: Convert.ToHexString(sent.GetCurrentHash())); }
                    finally { Close(r.TransferId); }
                }
                Close(r.TransferId); return new(true);
            case "mkdir":
            {
                var share = Authorize(actor, r.ShareId, write: true);
                if (actor != null && share.UploadOnly) throw new UnauthorizedAccessException();
                string target = Resolve(share, r.Path, allowMissingLeaf: true);
                CheckLease(actor, target, r.LeaseId);
                if (FileExists(target) || DirectoryExists(target)) throw new DiskConflictException();
                if (IsDocumentRoot(target)) { var (root, relative) = DocumentPath(target); DocumentStore.CreateDirectory(root, relative); }
                else Directory.CreateDirectory(target);
                return new(true);
            }
            case "delete":
            {
                var share = Authorize(actor, r.ShareId, write: true);
                if (!share.AllowDelete) throw new UnauthorizedAccessException();
                string path = Resolve(share, r.Path);
                var lease = CheckLease(actor, path, r.LeaseId);
                if (string.IsNullOrEmpty(r.Path.Trim('/')) || path.Equals(share.Root, PathComparison)) throw new UnauthorizedAccessException();
                if (!DirectoryExists(path)) CheckVersion(path, r.Version ?? lease?.Version);
                if (IsDocumentRoot(path)) { var (root, relative) = DocumentPath(path); DocumentStore.Delete(root, relative); }
                else if (Directory.Exists(path)) Directory.Delete(path, recursive: false);
                else File.Delete(path);
                return new(true);
            }
            case "lock":
            {
                var share = Authorize(actor, r.ShareId, write: true);
                if (actor != null && share.UploadOnly) throw new UnauthorizedAccessException();
                string path = Resolve(share, r.Path, allowMissingLeaf: true);
                if (IsDocumentRoot(path)) throw new IOException("El proveedor de Android no admite bloqueos WebDAV. Usa la vista de archivos.");
                if (Directory.Exists(path)) throw new IOException("Solo se admiten bloqueos de archivos.");
                var lease = CheckLease(actor, path, r.LeaseId);
                Guid id = r.LeaseId == Guid.Empty ? Guid.NewGuid() : r.LeaseId;
                if (r.LeaseId == Guid.Empty && _leases.Count >= 128) throw new IOException("Demasiados archivos bloqueados.");
                if (r.LeaseId == Guid.Empty && _leases.Count(l => l.Value.Actor == actor) >= 16) throw new IOException("Demasiados bloqueos para este contacto.");
                string? version = lease?.Version;
                if (r.LeaseId == Guid.Empty && File.Exists(path))
                {
                    using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    version = Convert.ToHexString(SHA256.HashData(source));
                }
                _leases[id] = new(actor, r.ShareId, path, DateTime.UtcNow.AddSeconds(120), version);
                return new(true, LeaseId: id, Version: version);
            }
            case "unlock":
                if (!_leases.TryGetValue(r.LeaseId, out var release) || release.Actor != actor || release.Share != r.ShareId ||
                    !release.Path.Equals(Resolve(Authorize(actor, r.ShareId, write: true), r.Path, allowMissingLeaf: true), PathComparison)) throw new UnauthorizedAccessException();
                _leases.Remove(r.LeaseId); return new(true);
            default: throw new ArgumentException("Operación desconocida.");
        }
    }

    private bool Active(StoredDiskShare share) => (share.ExpiresUtc == null || share.ExpiresUtc > DateTime.UtcNow) &&
        _trusted(share.Recipient) && (!share.AdministratorGrant || _explorer(share.Recipient));

    private StoredDiskShare Authorize(string? actor, Guid id, bool write = false)
    {
        if (!_shares.TryGetValue(id, out var share) || !Active(share) || (actor != null && share.Recipient != actor) ||
            (write && (share.SingleFile || (actor != null && !share.Writable && !share.UploadOnly))))
            throw new UnauthorizedAccessException();
        return share;
    }

    private void CloseRemoteAccess(Guid share, bool writersOnly = false) => CloseShareAccess(share, remoteOnly: true, writersOnly);

    private void CloseShareAccess(Guid share, bool remoteOnly = false, bool writersOnly = false)
    {
        foreach (var id in _transfers.Where(t => t.Value.Share == share && (!remoteOnly || t.Value.Actor != null) && (!writersOnly || t.Value.Writing)).Select(t => t.Key).ToArray()) Close(id);
        foreach (var id in _leases.Where(l => l.Value.Share == share && (!remoteOnly || l.Value.Actor != null)).Select(l => l.Key).ToArray()) _leases.Remove(id);
    }

    private Transfer GetTransfer(string? actor, Guid id, bool writing)
    {
        if (!_transfers.TryGetValue(id, out var transfer) || transfer.Actor != actor || transfer.Writing != writing) throw new UnauthorizedAccessException();
        if (transfer.Verifying) throw new DiskLockedException();
        try
        {
            var share = Authorize(actor, transfer.Share, write: writing);
            if (writing && IsDocumentRoot(share.Root)) DocumentStore.ValidateRoot(share.Root, true);
            string resolved = Resolve(share, transfer.Path, allowMissingLeaf: writing);
            if (writing && !string.Equals(resolved, transfer.Destination, PathComparison))
                throw new IOException("La ubicación ha cambiado. Vuelve a iniciar el envío.");
        }
        catch { Close(id); throw; }
        transfer.Touched = DateTime.UtcNow;
        return transfer;
    }

    private string Resolve(StoredDiskShare share, string relative, bool allowMissingLeaf = false)
    {
        if (share.SingleFile)
        {
            if (!relative.Equals(System.IO.Path.GetFileName(share.Root), PathComparison)) throw new UnauthorizedAccessException();
            return CheckedAbsolute(CurrentRoot(share));
        }
        if (System.IO.Path.IsPathRooted(relative) || relative.Contains('\\') || relative.Contains(':') || relative.Contains('\0') || relative.Length > 4096) throw new UnauthorizedAccessException();
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ') || p.StartsWith(".quicnet-", StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException();
        if (IsDocumentRoot(share.Root))
        {
            DocumentStore.ValidateRoot(share.Root, false);
            string normalized = string.Join('/', parts);
            if (!allowMissingLeaf && DocumentStore.Stat(share.Root, normalized) == null) throw new FileNotFoundException();
            // The fragment is internal only; callers can never submit arbitrary document IDs.
            return share.Root + "#" + Uri.EscapeDataString(normalized);
        }
        string root = CheckedAbsolute(CurrentRoot(share));
        string combined = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, System.IO.Path.Combine(new[] { "" }.Concat(parts).ToArray())));
        string prefix = System.IO.Path.EndsInDirectorySeparator(root) ? root : root + System.IO.Path.DirectorySeparatorChar;
        if (!combined.Equals(root, PathComparison) && !combined.StartsWith(prefix, PathComparison))
            throw new UnauthorizedAccessException();
        return CheckedAbsolute(combined, allowMissingLeaf);
    }

    private static string CheckedAbsolute(string input, bool allowMissingLeaf = false)
    {
        if (!System.IO.Path.IsPathFullyQualified(input) || input.Length > 4096 || input.IndexOf('\0') >= 0) throw new UnauthorizedAccessException();
        string full = System.IO.Path.GetFullPath(input);
        if (OperatingSystem.IsWindows() && (full.StartsWith("\\\\") || full.AsSpan(2).Contains(':'))) throw new UnauthorizedAccessException();
        string root = System.IO.Path.GetPathRoot(full)!;
        string current = root;
        var parts = full[root.Length..].Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = -1; i < parts.Length; i++)
        {
            if (i >= 0)
            {
                string name = parts[i];
                if (name.EndsWith('.') || name.EndsWith(' ') || name.StartsWith(".quicnet-", StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException();
                current = System.IO.Path.Combine(current, name);
            }
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("Los enlaces y puntos de montaje indirectos no están permitidos.");
            }
            catch (FileNotFoundException) when (allowMissingLeaf && i == parts.Length - 1) { }
        }
        return System.IO.Path.TrimEndingDirectorySeparator(full);
    }

    // Bind a Windows selection to the observed volume across the confirmation dialog.
    // Older clients omit Version. Avoid disclosing raw volume GUIDs in listings.
    private static string? VolumeVersion(string? identity) => identity == null ? null :
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));

    private static DiskEntry DriveEntry(DriveInfo drive)
    {
        string label = drive.Name;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady &&
                    drive.VolumeLabel is { Length: > 0 } name) label = $"{name} ({drive.Name})";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return new DiskEntry(label, drive.RootDirectory.FullName, true);
    }

    private static DiskReply List(string absolute, bool exploration, int skip, string relative = "")
    {
        if (skip < 0 || skip > 1_000_000) throw new ArgumentException("Página inválida.");
        var entries = new List<DiskEntry>();
        int jsonBudget = 0;
        int count = 0;
        foreach (var item in new DirectoryInfo(absolute).EnumerateFileSystemInfos())
        {
            if (item.Name.StartsWith(".quicnet-", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (count++ < skip) continue;
                if (entries.Count == 200) return new(true, CanExplore: exploration, Entries: entries.ToArray(), More: true);
                bool directory = (item.Attributes & FileAttributes.Directory) != 0;
                string path = exploration ? item.FullName : string.IsNullOrEmpty(relative) ? item.Name : relative.TrimEnd('/') + "/" + item.Name;
                int cost = 200 + 6 * (item.Name.Length + path.Length);
                if (entries.Count > 0 && jsonBudget + cost > 240 * 1024) return new(true, CanExplore: exploration, Entries: entries.ToArray(), More: true);
                jsonBudget += cost;
                entries.Add(new(item.Name, path, directory, directory ? 0 : ((FileInfo)item).Length, item.LastWriteTimeUtc));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new(true, CanExplore: exploration, Entries: entries.ToArray());
    }

    private void CheckVersion(string path, string? expected)
    {
        if (!FileExists(path)) { if (expected != null) throw new DiskConflictException(); return; }
        if (expected == null) throw new DiskConflictException();
        using var source = OpenRead(path);
        if (!Convert.ToHexString(SHA256.HashData(source)).Equals(expected, StringComparison.Ordinal)) throw new DiskConflictException();
    }

    private void EnsureTransferCapacity(string? actor)
    {
        if (_transfers.Count >= 32 || _transfers.Count(t => t.Value.Actor == actor) >= 4) throw new IOException("Demasiadas transferencias abiertas.");
    }
    private static bool IsDocumentRoot(string path) => path.StartsWith("content://", StringComparison.Ordinal);
    private IVirtualDiskDocuments DocumentStore => Documents ?? throw new UnauthorizedAccessException("Proveedor de documentos no disponible.");
    private static (string Root, string Path) DocumentPath(string key)
    {
        int fragment = key.IndexOf('#');
        return fragment < 0 ? (key, "") : (key[..fragment], Uri.UnescapeDataString(key[(fragment + 1)..]));
    }
    private Stream OpenRead(string path, CancellationToken token = default)
    {
        if (!IsDocumentRoot(path)) return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var (root, relative) = DocumentPath(path);
        return DocumentStore.OpenRead(root, relative, token);
    }
    private bool FileExists(string path)
    {
        if (!IsDocumentRoot(path)) return File.Exists(path);
        var (root, relative) = DocumentPath(path);
        return DocumentStore.Stat(root, relative) is { Directory: false };
    }
    private bool DirectoryExists(string path)
    {
        if (!IsDocumentRoot(path)) return Directory.Exists(path);
        var (root, relative) = DocumentPath(path);
        return DocumentStore.Stat(root, relative) is { Directory: true };
    }
    private void ExpireTransfers()
    {
        foreach (var id in _leases.Where(l => l.Value.ExpiresUtc <= DateTime.UtcNow || !_shares.TryGetValue(l.Value.Share, out var share) || !Active(share)).Select(l => l.Key).ToArray()) _leases.Remove(id);
        foreach (var id in _transfers.Where(t => t.Value.Touched < DateTime.UtcNow.AddMinutes(-2) ||
            !_shares.TryGetValue(t.Value.Share, out var s) || !Active(s)).Select(t => t.Key).ToArray()) Close(id);
    }
    private Lease? CheckLease(string? actor, string path, Guid id)
    {
        var held = _leases.FirstOrDefault(l => l.Value.Path.Equals(path, PathComparison));
        if (held.Value == null) { if (id != Guid.Empty) throw new DiskLockedException(); return null; }
        if (held.Key != id || held.Value.Actor != actor) throw new DiskLockedException();
        return held.Value;
    }
    private void Close(Guid id)
    {
        if (_transfers.TryGetValue(id, out var active) && active.Verifying)
        {
            active.Cancelled = true;
            return;
        }
        if (!_transfers.Remove(id, out var transfer)) return;
        transfer.Stream.Dispose();
        transfer.ReceivedHash?.Dispose();
        if (transfer.Temporary != null)
        {
            _pendingCleanup.Add(transfer.Temporary);
            CleanupAbandoned();
        }
    }
    private DiskRequest RequestForAudit(DiskRequest r) => _transfers.TryGetValue(r.TransferId, out var t) ? r with { ShareId = t.Share, Path = t.Path } : r;
    private void CleanupAbandoned()
    {
        foreach (string path in _pendingCleanup.ToArray())
        {
            string name = System.IO.Path.GetFileName(path);
            if (!name.StartsWith(".quicnet-upload-", StringComparison.Ordinal) || name.Length != ".quicnet-upload-".Length + 32 ||
                !name[".quicnet-upload-".Length..].All(Uri.IsHexDigit)) { _pendingCleanup.Remove(path); continue; }
            try
            {
                // Journal entries only authorize deleting our exact temporary filenames in a non-link parent.
                CheckedAbsolute(System.IO.Path.GetDirectoryName(path)!);
                File.Delete(path); _pendingCleanup.Remove(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        try { SaveJournal(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { global::QuicPunch.QuicPunchLog.Recovered("Drive journal not saved", ex); }
    }
    private void SaveJournal()
    {
        string temp = _journal + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, _transfers.Values.Where(t => t.Temporary != null).Select(t => t.Temporary!).Concat(_pendingCleanup).Distinct().ToArray(), DiskJsonContext.Default.StringArray);
                file.Flush(true);
            }
            File.Move(temp, _journal, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private static string CurrentRoot(StoredDiskShare share) => share.Volume == null ? share.Root
        : WindowsDiskVolume.Resolve(share.Root, share.Volume) ?? throw new VolumeUnavailableException();

    private sealed class VolumeUnavailableException() : IOException("El disco original está desconectado. Vuelve a conectarlo para continuar.");

    private DiskShare View(StoredDiskShare s, bool owner)
    {
        string? root = s.Volume == null ? s.Root : WindowsDiskVolume.Resolve(s.Root, s.Volume);
        string name = IsDocumentRoot(s.Root) ? DocumentStore.GetName(s.Root)
            : System.IO.Path.GetDirectoryName(s.Root) == InboxPath ? "Bandeja de recepción"
            : System.IO.Path.GetFileName(s.Root) is { Length: > 0 } leaf ? leaf : s.Root;
        return new(s.Id, name, s.Recipient, s.Writable || s.UploadOnly, s.AllowDelete, s.ExpiresUtc, owner ? root ?? s.Root : null,
            s.AdministratorGrant, s.SingleFile, s.UploadOnly, root == null,
            CanReplace: (owner || s.Writable) && !s.SingleFile && !s.UploadOnly && root != null && !IsDocumentRoot(s.Root),
            FileMetadata: true);
    }
    private void Save()
    {
        string temp = _store + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(file, _shares.Values.ToArray(), DiskJsonContext.Default.StoredDiskShareArray); file.Flush(true); }
            File.Move(temp, _store, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private void Audit(string? actor, DiskRequest r, bool success)
    {
        _audit.Enqueue(new(DateTime.UtcNow, actor ?? "local", r.Operation, r.ShareId, r.Path, success));
        while (_audit.Count > 500) _audit.Dequeue();
    }
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return; _disposed = true; _cleanup.Dispose();
            foreach (var id in _transfers.Keys.ToArray()) Close(id);
        }
    }
}

internal sealed class DiskConflictException() : IOException("El archivo ha cambiado o ya existe. Actualiza antes de sobrescribirlo.");
internal sealed class DiskLockedException() : IOException("El archivo está bloqueado por otra operación o el bloqueo ha caducado.");
