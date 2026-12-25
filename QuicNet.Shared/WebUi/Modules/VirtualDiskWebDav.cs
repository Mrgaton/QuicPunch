using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using System.Runtime.InteropServices;
using QuicNet.VirtualDisk;

namespace QuicNet.WebUi.Modules;

/// <summary>Loopback-only WebDAV class 1 bridge. Each unpredictable capability addresses exactly one remote share.</summary>
internal sealed class VirtualDiskWebDav(VirtualDiskApiModule api, string? profile = null)
{
    private sealed record Mount(Guid Peer, Guid Share, string Name, string? Certificate);
    private readonly ConcurrentDictionary<string, Mount> _mounts = new();
    private readonly ConcurrentDictionary<string, string> _mappedPaths = new();
    private readonly ConcurrentDictionary<string, LinuxDiskMount> _linux = new();
    private readonly SemaphoreSlim _removals = new(1, 1);
    private const string PendingMessage = "Acceso revocado. El sistema aún no ha confirmado el desmontaje. Cierra los archivos abiertos y vuelve a intentarlo.";
    private sealed record Removal(Guid Peer, Guid Share, string Fingerprint, bool Linux);
    private readonly ConcurrentDictionary<string, Removal> _pending = LoadRemovals(profile);
    private static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string MappingId(string path) => Fingerprint(path.Replace("\\DavWWWRoot", "", StringComparison.OrdinalIgnoreCase)
        .TrimEnd('\\').ToUpperInvariant());

    // Store neither the DAV capability nor the drive letter. A letter can be reused after reboot.
    private static ConcurrentDictionary<string, Removal> LoadRemovals(string? folder)
    {
        var result = new ConcurrentDictionary<string, Removal>();
        if (folder == null || !Directory.Exists(folder)) return result;
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "dav-*.pending"))
            {
                if (Path.GetFileNameWithoutExtension(path).Split('-') is not ["dav", var peer, var share, var platform, var hash] ||
                    !Guid.TryParseExact(peer, "N", out var p) || !Guid.TryParseExact(share, "N", out var s) ||
                    platform is not ("linux" or "win") || hash.Length != 64 || !hash.All(Uri.IsHexDigit)) continue;
                result[hash] = new(p, s, hash, platform == "linux");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { WebUiServer.LogEvent("[DISK] No se pudieron leer los desmontajes pendientes."); }
        return result;
    }

    private string Marker(Removal item) => Path.Combine(profile!,
        $"dav-{item.Peer:N}-{item.Share:N}-{(item.Linux ? "linux" : "win")}-{item.Fingerprint}.pending");

    private void RememberRemoval(string token, Mount mount)
    {
        bool linux = _linux.ContainsKey(token);
        if (!_mappedPaths.TryGetValue(token, out var mappedPath) && !linux) return;
        var item = new Removal(mount.Peer, mount.Share, linux ? Fingerprint(token) : MappingId(mappedPath!), linux);
        if (!_pending.TryAdd(token, item)) return;
        if (profile == null) return;
        try { using var marker = new FileStream(Marker(item), FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { WebUiServer.LogEvent("[DISK] No se pudo guardar el desmontaje pendiente."); }
    }
    private volatile bool _stopped;
    private static readonly XNamespace Dav = "DAV:";
    private const string Prefix = "/virtual-disk-dav/";
    // HTTP headers precede the body. Bind the opaque ETag only after a complete,
    // verified GET. Unknown/evicted tags fail the host's write precondition.
    private readonly Dictionary<string, string> _versions = new();
    private readonly Queue<string> _versionOrder = new();

    private void RememberVersion(string tag, string version)
    {
        lock (_versions)
        {
            if (_versions.Count >= 1024) _versions.Remove(_versionOrder.Dequeue());
            _versionOrder.Enqueue(tag);
            _versions[tag] = version;
        }
    }

    private string? ResolveVersion(string? header)
    {
        if (header == null) return null;
        string tag = header.Trim('"');
        lock (_versions) return _versions.GetValueOrDefault(tag, tag);
    }

    internal IEnumerable<DiskMountStatus> Active => _mounts.Select(item => new DiskMountStatus(
        item.Value.Peer, item.Value.Share, item.Value.Name, false, true,
        _mappedPaths.TryGetValue(item.Key, out var path) ? FindWindowsMapping(path) : _linux.GetValueOrDefault(item.Key)?.Location, null))
        .Concat(_pending.Values.Select(item => new DiskMountStatus(item.Peer, item.Share, "Unidad pendiente de retirada",
            false, false, null, PendingMessage, true))).DistinctBy(m => (m.PeerId, m.ShareId));

    internal async Task<DiskReply> CreateAsync(Guid peer, Guid share, int port, bool native,
        string? expectedCertificate = null, DiskReply? inventory = null)
    {
        if (_pending.Values.Any(m => m.Peer == peer && m.Share == share))
            return new(false, PendingMessage, "RemovalPending");
        string? certificate = api.Handler.ConnectedCertificate(peer);
        if (peer != Guid.Empty && (!api.Trusted(peer, certificate) || expectedCertificate != null && certificate != expectedCertificate))
            return new(false, "Conecta primero con el contacto autorizado.", "Disconnected");
        var allowed = inventory ?? await api.ExecuteAsync(peer, new("shares"));
        if (!allowed.Success || allowed.Shares?.FirstOrDefault(s => s.Id == share) is not { } resource)
            return new(false, "Recurso no autorizado.", "Denied");
        if (resource.VolumeUnavailable) return new(false, "El disco compartido no está conectado.", "VolumeUnavailable");
        if (peer != Guid.Empty && resource.UploadOnly)
            return new(false, "Envía archivos a esta bandeja desde el Disco virtual.", "Denied");
        string? existing = _mounts.FirstOrDefault(item => item.Value.Peer == peer && item.Value.Share == share).Key;
        if (existing == null && _mounts.Count >= 32) return new(false, "Desconecta una unidad antes de crear otra.");
        string token = existing ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var registration = new Mount(peer, share, resource.Name, certificate);
        if (peer != Guid.Empty && !api.Trusted(peer, certificate)) return new(false, "Acceso revocado.", "Denied");
        _mounts[token] = registration;
        if (_stopped)
        {
            await RemoveTokenAsync(token);
            return new(false, "El disco virtual se está cerrando.");
        }
        string url = $"http://127.0.0.1:{port}{Prefix}{token}/";
        string unc = $"\\\\127.0.0.1@{port}\\DavWWWRoot\\virtual-disk-dav\\{token}";
        string? code = null;
        if (native && OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
        {
            if (_linux.GetValueOrDefault(token)?.Location == null)
            {
                if (_linux.TryGetValue(token, out var old) && !old.TryStop())
                {
                    var result = await RemoveTokenAsync(token);
                    return result.Success ? new(false, "Montaje cancelado.", "Cancelled") : result;
                }
                _linux.TryRemove(token, out _);
                if (await LinuxDiskMount.StartAsync(peer, share, url) is { } mount)
                {
                    _linux[token] = mount;
                    if (mount.Location == null || !StillAuthorized())
                    {
                        var result = await RemoveTokenAsync(token, registration);
                        return result.Success ? new(false, "Montaje cancelado.", "Cancelled") : result;
                    }
                }
            }
            if (StillAuthorized() && _linux.GetValueOrDefault(token)?.Location is { } path)
                return new(true, Code: "Mounted", MountUrl: url, NativePath: path);
            code = "ManualMount";
        }
        else if (native && OperatingSystem.IsWindows())
        {
            if (FindWindowsMapping(unc) == null) await MapWindowsDriveAsync(unc);
            var probe = ProbeWindows(MappingId(unc));
            bool mapped = probe.Drive != null;
            if (mapped || !probe.Known) _mappedPaths[token] = unc;
            code = mapped ? "Mounted" : "ManualMount";
        }
        if (!StillAuthorized())
        {
            var result = await RemoveTokenAsync(token, registration);
            return result.Success ? new(false, "Acceso revocado.", "Denied") : result;
        }
        return new(true, Code: code, MountUrl: url, NativePath: OperatingSystem.IsWindows() ? unc : url);

        bool StillAuthorized() => !_stopped && _mounts.ContainsKey(token) && (peer == Guid.Empty || api.Trusted(peer, certificate));
    }

    internal async Task<DiskReply> RemoveAsync(Guid peer, Guid share)
    {
        var keys = _mounts.Where(m => m.Value.Peer == peer && m.Value.Share == share).Select(m => m.Key)
            .Concat(_pending.Where(m => m.Value.Peer == peer && m.Value.Share == share).Select(m => m.Key)).Distinct().ToArray();
        foreach (var key in keys) await RemoveTokenAsync(key);
        return _pending.Values.Any(m => m.Peer == peer && m.Share == share)
            ? new(false, PendingMessage, "RemovalPending") : new(true, Code: "Unmounted");
    }

    internal Task<DiskReply> RemoveAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsLoopback ||
            !uri.AbsolutePath.StartsWith(Prefix, StringComparison.Ordinal))
            return Task.FromResult(new DiskReply(false, "Dirección de montaje inválida."));
        string token = uri.AbsolutePath[Prefix.Length..].TrimEnd('/');
        if (token.Length != 64 || !token.All(Uri.IsHexDigit))
            return Task.FromResult(new DiskReply(false, "Dirección de montaje inválida."));
        if (_mounts.ContainsKey(token) || _pending.ContainsKey(token)) return RemoveTokenAsync(token);
        // After restart the retry marker has only a fingerprint.
        string hash = OperatingSystem.IsWindows()
            ? MappingId($"\\\\127.0.0.1@{uri.Port}\\DavWWWRoot\\virtual-disk-dav\\{token}") : Fingerprint(token);
        return RemoveTokenAsync(hash);
    }

    private async Task<DiskReply> RemoveTokenAsync(string token, Mount? late = null)
    {
        // Revocation does not wait for another share's OS command to finish.
        _mounts.TryRemove(token, out var mount);
        if ((mount ?? late) is { } revoked && !_pending.ContainsKey(token)) RememberRemoval(token, revoked);
        await _removals.WaitAsync();
        try
        {
            if (!_pending.TryGetValue(token, out var item)) return new(true, Code: "Unmounted");
            bool removed;
            if (item.Linux)
            {
                removed = _linux.TryGetValue(token, out var linux) ? linux.TryStop() :
                    OperatingSystem.IsLinux() && !LinuxDiskMount.Mounted(LinuxDiskMount.DirectoryFor(item.Peer, item.Share));
            }
            else
            {
                removed = OperatingSystem.IsWindows() && await RemoveWindowsAsync(
                    () => ProbeWindows(item.Fingerprint), drive => ProbeWindows(item.Fingerprint).Drive == drive
                        ? RunNetAsync(drive, "/delete", "/y") : Task.FromResult(false));
            }
            if (!removed) return new(false, PendingMessage, "RemovalPending");
            if (profile != null) File.Delete(Marker(item));
            _linux.TryRemove(token, out _);
            _mappedPaths.TryRemove(token, out _);
            _pending.TryRemove(token, out _);
            return new(true, Code: "Unmounted");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return new(false, PendingMessage, "RemovalPending"); }
        finally { _removals.Release(); }
    }

    internal void Clear()
    {
        _stopped = true;
        foreach (string token in _mounts.Keys) _ = RemoveTokenAsync(token);
    }

    public async Task<bool> HandleAsync(HttpListenerRequest req, HttpListenerResponse resp)
    {
        string absolute = req.Url?.AbsolutePath ?? "";
        if (!absolute.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        string rest = absolute[Prefix.Length..];
        int slash = rest.IndexOf('/');
        string token = slash < 0 ? rest : rest[..slash];
        if (_stopped || !_mounts.TryGetValue(token, out var mount)) { resp.StatusCode = 404; return true; }
        if (mount.Peer != Guid.Empty)
        {
            if (api.Handler.ConnectedCertificate(mount.Peer) is not { } current) { resp.StatusCode = 503; return true; }
            if (current != mount.Certificate || !api.Trusted(mount.Peer, current))
            { _ = RemoveTokenAsync(token); resp.StatusCode = 403; return true; }
        }
        var shares = await api.ExecuteAsync(mount.Peer, new("shares"));
        var share = shares.Shares?.FirstOrDefault(s => s.Id == mount.Share);
        if (!shares.Success || share == null || (mount.Peer != Guid.Empty && share.UploadOnly)) { _ = RemoveTokenAsync(token); resp.StatusCode = 403; return true; }
        string relative = slash < 0 ? "" : Uri.UnescapeDataString(rest[(slash + 1)..]).TrimEnd('/');
        // Never render file content as HTML in the app origin.
        resp.ContentType = "application/octet-stream";
        resp.Headers["Content-Disposition"] = "attachment";
        resp.Headers["DAV"] = "1";
        bool supportsLocks = share.Writable && share.CanReplace != false;
        resp.Headers["Allow"] = "OPTIONS, PROPFIND, GET, HEAD" +
            (share.Writable ? ", PUT, MKCOL" : "") + (supportsLocks ? ", LOCK, UNLOCK" : "") + (share.AllowDelete ? ", DELETE" : "");
        string lockText = req.Headers["If"] ?? req.Headers["Lock-Token"] ?? "";
        Guid leaseId = Guid.Empty;
        const string lockPrefix = "opaquelocktoken:";
        int lockStart = lockText.IndexOf(lockPrefix, StringComparison.Ordinal);
        if (lockStart >= 0 && lockText.Length >= lockStart + lockPrefix.Length + 36) Guid.TryParse(lockText.Substring(lockStart + lockPrefix.Length, 36), out leaseId);
        async Task<DiskReply> FileMetadataAsync()
        {
            if (share.FileMetadata)
            {
                var metadata = await api.ExecuteAsync(mount.Peer, new("file-metadata", ShareId: mount.Share, Path: relative));
                if (metadata.Code != "UnknownLength") return metadata;
            }
            // Older peers and providers with unknown length need a stable snapshot.
            var file = await api.ExecuteAsync(mount.Peer, new("open-read", ShareId: mount.Share, Path: relative, StreamHash: true));
            if (file.Success) await api.ExecuteAsync(mount.Peer, new("close", TransferId: file.TransferId));
            return file;
        }
        switch (req.HttpMethod)
        {
            case "OPTIONS": resp.StatusCode = 200; break;
            case "PROPFIND":
            {
                if (req.Headers["Depth"] is not ("0" or "1")) { resp.StatusCode = 403; break; }
                var listing = await api.ExecuteAsync(mount.Peer, new("list", ShareId: mount.Share, Path: relative));
                var items = new List<DiskEntry>();
                if (listing.Success)
                {
                    items.Add(new(share.Name, relative, true));
                    if (req.Headers["Depth"] == "1")
                    {
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        while (listing.Success)
                        {
                            var entries = listing.Entries ?? [];
                            if (entries.Length > 10_000 - seen.Count) { resp.StatusCode = 507; return true; }
                            if ((entries.Length == 0 && (listing.More || seen.Count > 0)) ||
                                entries.Any(entry => !seen.Add(entry.Path)))
                            { resp.StatusCode = 502; return true; }
                            items.AddRange(entries);
                            if (!listing.More) break;
                            listing = await api.ExecuteAsync(mount.Peer, new("list", ShareId: mount.Share, Path: relative, Skip: seen.Count));
                        }
                        if (!listing.Success) { resp.StatusCode = 403; break; }
                    }
                }
                else
                {
                    var file = await FileMetadataAsync();
                    if (!file.Success) { resp.StatusCode = 404; break; }
                    items.Add(new(System.IO.Path.GetFileName(relative), relative, false, file.Length));
                }
                string basePath = Prefix + token + "/";
                var document = new XDocument(new XElement(Dav + "multistatus", items.Select(item =>
                    new XElement(Dav + "response", new XElement(Dav + "href", basePath + string.Join('/', item.Path.Split('/').Select(Uri.EscapeDataString)) + (item.Directory && item.Path.Length > 0 ? "/" : "")),
                        new XElement(Dav + "propstat", new XElement(Dav + "prop",
                            new XElement(Dav + "displayname", item.Name),
                            new XElement(Dav + "resourcetype", item.Directory ? new XElement(Dav + "collection") : null),
                            new XElement(Dav + "getcontentlength", item.Length),
                            new XElement(Dav + "getlastmodified", (item.ModifiedUtc ?? DateTime.UtcNow).ToString("R")),
                            new XElement(Dav + "supportedlock", supportsLocks ? new XElement(Dav + "lockentry", new XElement(Dav + "lockscope", new XElement(Dav + "exclusive")), new XElement(Dav + "locktype", new XElement(Dav + "write"))) : null)),
                            new XElement(Dav + "status", "HTTP/1.1 200 OK"))))));
                byte[] body = Encoding.UTF8.GetBytes(document.ToString());
                resp.StatusCode = 207; resp.ContentType = "application/xml; charset=utf-8"; resp.ContentLength64 = body.Length;
                await resp.OutputStream.WriteAsync(body); break;
            }
            case "HEAD":
            {
                var metadata = await FileMetadataAsync();
                if (!metadata.Success || metadata.Length < 0) { resp.StatusCode = 404; break; }
                if (metadata.Version != null) resp.Headers["ETag"] = '"' + metadata.Version + '"';
                resp.Headers["Accept-Ranges"] = "bytes";
                resp.ContentLength64 = metadata.Length;
                break;
            }
            case "GET":
            {
                string? validator = req.Headers["If-Range"];
                // A conditional resume requires the whole-file version to rule out
                // mixing snapshots. Ordinary range reads never request that version.
                bool conditional = req.HttpMethod == "GET" && validator != null && req.Headers["Range"] != null;
                var read = await api.ExecuteAsync(mount.Peer, new("open-read", ShareId: mount.Share, Path: relative, StreamHash: !conditional));
                if (!read.Success) { resp.StatusCode = 404; break; }
                await using var reader = api.Reader(mount.Peer, read);
                try
                {
                    if (read.Version != null) resp.Headers["ETag"] = '"' + read.Version + '"';
                    resp.Headers["Accept-Ranges"] = "bytes";
                    long offset = 0, end = read.Length;
                    if (req.HttpMethod == "GET" && (!conditional || validator!.StartsWith('"') && validator.EndsWith('"') && ResolveVersion(validator) == read.Version)
                        && RangeHeaderValue.TryParse(req.Headers["Range"], out var range)
                        && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) && range.Ranges.Count == 1)
                    {
                        var bytes = range.Ranges.First();
                        offset = bytes.From ?? Math.Max(0, read.Length - bytes.To!.Value);
                        if (offset >= read.Length)
                        {
                            resp.StatusCode = 416;
                            resp.Headers["Content-Range"] = $"bytes */{read.Length}";
                            resp.ContentLength64 = 0;
                            break;
                        }
                        if (bytes.From.HasValue && bytes.To is long last && last < end) end = last + 1;
                        resp.StatusCode = 206;
                        if (conditional) resp.Headers["ETag"] = validator;
                        resp.Headers["Content-Range"] = $"bytes {offset}-{end - 1}/{read.Length}";
                    }
                    resp.ContentLength64 = end - offset;
                    Action<string>? remember = null;
                    if (read.StreamHash && share.Writable && share.CanReplace != false && resp.StatusCode == 200)
                    {
                        string tag = "read-" + Guid.NewGuid().ToString("N");
                        resp.Headers["ETag"] = '"' + tag + '"';
                        remember = version => RememberVersion(tag, version);
                    }
                    await reader.CopyAsync(resp.OutputStream, offset, end, CancellationToken.None, remember);
                }
                catch { resp.Abort(); return true; }
                break;
            }
            case "PUT":
            {
                if (!share.Writable) { resp.StatusCode = 403; break; }
                if (req.ContentLength64 < 0 || req.ContentLength64 > VirtualDiskService.MaxFileBytes) { resp.StatusCode = 413; break; }
                // Overwrites require a content version. Class 1 clients that omit it fail safely.
                string? version = ResolveVersion(req.Headers["If-Match"]);
                if (version != null && share.CanReplace == false) { resp.StatusCode = 412; break; }
                var write = await api.ExecuteAsync(mount.Peer, new("begin-write", ShareId: mount.Share, Path: relative, Length: req.ContentLength64, Version: version, LeaseId: leaseId));
                if (!write.Success) { resp.StatusCode = write.Code == "Conflict" ? 412 : write.Code == "Locked" ? 423 : 403; break; }
                try
                {
                    byte[] buffer = new byte[VirtualDiskService.ChunkBytes]; long offset = 0;
                    var sent = new Queue<Task<DiskReply>>();
                    int window = mount.Peer == Guid.Empty ? 1 : api.Handler.Window(mount.Peer);
                    while (offset < req.ContentLength64)
                    {
                        int count = (int)Math.Min(buffer.Length, req.ContentLength64 - offset);
                        await req.InputStream.ReadExactlyAsync(buffer.AsMemory(0, count));
                        var block = new DiskRequest("write", TransferId: write.TransferId, Offset: offset, Data: buffer[..count]);
                        sent.Enqueue(mount.Peer == Guid.Empty ? api.ExecuteAsync(mount.Peer, block) : await api.Handler.BeginAsync(mount.Peer, block, CancellationToken.None));
                        while (sent.Count >= window)
                            if (!(await sent.Dequeue()).Success) { resp.StatusCode = 403; return true; }
                        offset += count;
                    }
                    while (sent.TryDequeue(out var pending))
                        if (!(await pending).Success) { resp.StatusCode = 403; return true; }
                    var commit = await api.ExecuteAsync(mount.Peer, new("commit", TransferId: write.TransferId));
                    resp.StatusCode = commit.Success ? version == null ? 201 : 204 : commit.Code == "Conflict" ? 412 : 403;
                    if (commit.Success) resp.Headers["ETag"] = '"' + commit.Version + '"';
                }
                finally { await api.ExecuteAsync(mount.Peer, new("close", TransferId: write.TransferId)); }
                break;
            }
            case "MKCOL":
            case "DELETE":
            {
                var result = await api.ExecuteAsync(mount.Peer, new(req.HttpMethod == "MKCOL" ? "mkdir" : "delete", ShareId: mount.Share, Path: relative, Version: ResolveVersion(req.Headers["If-Match"]), LeaseId: leaseId));
                resp.StatusCode = result.Success ? req.HttpMethod == "MKCOL" ? 201 : 204 : result.Code == "Conflict" ? 412 : 403;
                break;
            }
            case "LOCK":
            case "UNLOCK":
            {
                if (req.Headers["Depth"] is not (null or "0" or "infinity")) { resp.StatusCode = 400; break; }
                var result = await api.ExecuteAsync(mount.Peer, new(req.HttpMethod == "LOCK" ? "lock" : "unlock", ShareId: mount.Share, Path: relative, LeaseId: leaseId));
                if (!result.Success) { resp.StatusCode = result.Code == "Locked" ? 423 : 403; break; }
                if (req.HttpMethod == "UNLOCK") { resp.StatusCode = 204; break; }
                string lockToken = "opaquelocktoken:" + result.LeaseId;
                resp.Headers["Lock-Token"] = "<" + lockToken + ">";
                var xml = new XElement(Dav + "prop", new XElement(Dav + "lockdiscovery", new XElement(Dav + "activelock",
                    new XElement(Dav + "lockscope", new XElement(Dav + "exclusive")), new XElement(Dav + "locktype", new XElement(Dav + "write")),
                    new XElement(Dav + "depth", "0"), new XElement(Dav + "timeout", "Second-120"), new XElement(Dav + "locktoken", new XElement(Dav + "href", lockToken)))));
                byte[] body = Encoding.UTF8.GetBytes(xml.ToString());
                resp.ContentType = "application/xml; charset=utf-8"; resp.ContentLength64 = body.Length; await resp.OutputStream.WriteAsync(body);
                break;
            }
            default: resp.StatusCode = 405; break;
        }
        WebUiServer.LogEvent($"[DISK DAV] {req.HttpMethod}: {resp.StatusCode}");
        return true;
    }

    internal static Task<bool> MapWindowsDriveAsync(string nativePath) => RunNetAsync("*", nativePath, "/persistent:no");

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetGetConnectionW(string localName, StringBuilder remoteName, ref int length);

    internal static async Task<bool> RemoveWindowsAsync(Func<(bool Known, string? Drive)> probe, Func<string, Task<bool>> remove)
    {
        var before = probe();
        if (!before.Known || before.Drive == null) return before.Known;
        if (!await remove(before.Drive)) return false;
        return probe() is (true, null);
    }

    internal static string? FindWindowsMapping(string nativePath) => ProbeWindows(MappingId(nativePath)).Drive;

    private static (bool Known, string? Drive) ProbeWindows(string expected)
    {
        if (!OperatingSystem.IsWindows()) return (false, null);
        bool known = true;
        // Query the mapping table, never probe volume readiness (an unrelated offline drive can block that).
        for (char letter = 'A'; letter <= 'Z'; letter++)
        {
            int length = 2048; var remote = new StringBuilder(length);
            int result = WNetGetConnectionW(letter + ":", remote, ref length);
            if (result == 0 && remote.ToString().StartsWith(@"\\127.0.0.1@", StringComparison.OrdinalIgnoreCase) &&
                remote.ToString().Contains(@"\virtual-disk-dav\", StringComparison.OrdinalIgnoreCase) &&
                MappingId(remote.ToString()) == expected) return (true, letter + ":");
            // ERROR_NOT_CONNECTED and ERROR_BAD_DEVICE are ordinary absent mappings.
            if (result is not (0 or 2250 or 1200)) known = false;
        }
        return (known, null);
    }

    private static async Task<bool> RunNetAsync(params string[] args)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var info = new ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "net.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("use"); foreach (string arg in args) info.ArgumentList.Add(arg);
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return false; }
        using var process = started;
        if (process == null) return false;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) { try { process.Kill(); } catch { } return false; }
        await Task.WhenAll(output, error);
        return process.ExitCode == 0;
    }
}
