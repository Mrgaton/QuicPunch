using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using QuicNet.VirtualDisk;

namespace QuicNet.WebUi.Modules;

internal sealed partial class VirtualDiskApiModule : IDisposable
{
    private readonly QuicPunch.QuicPunch _qcc;
    internal readonly VirtualDiskService Service;
    internal readonly VirtualDiskHandler Handler;
    private readonly CancellationToken _lifetime;
    private readonly ConcurrentDictionary<Guid, byte> _connecting = new();
    private readonly VirtualDiskWebDav _dav;

    internal VirtualDiskApiModule(QuicPunch.QuicPunch qcc, CancellationToken lifetime)
    {
        _qcc = qcc;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _lifetime = _stop.Token;
        Service = VirtualDiskService.ForNode(qcc);
        Handler = new(Service);
        qcc.RegisterProtocol(Handler);
        _dav = new(this, qcc.NodeAppDataPath);
        _preferencesPath = Path.Combine(qcc.NodeAppDataPath, "virtual-disk-mounts.json");
        LoadMounts();
    }

    public async Task<bool> HandleAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (await _dav.HandleAsync(req, resp)) return true;
        if (!path.StartsWith("/api/virtual-disk/", StringComparison.Ordinal)) return false;
        if (path == "/api/virtual-disk/status" && req.HttpMethod == "GET")
        {
            await WriteAsync(resp, Service.Execute(null, new("shares"))); return true;
        }
        if (path == "/api/virtual-disk/download" && req.HttpMethod == "GET")
        {
            if (!Guid.TryParse(req.QueryString["peerId"], out var peer) || !Guid.TryParse(req.QueryString["shareId"], out var share)) throw new InvalidDataException("Disco inválido.");
            var open = await ExecuteAsync(peer, new("open-read", ShareId: share, Path: req.QueryString["path"] ?? "", StreamHash: true));
            if (!open.Success) { await WriteAsync(resp, open, 403); return true; }
            await using var reader = Reader(peer, open);
            try
            {
                resp.ContentType = "application/octet-stream";
                resp.Headers["Content-Disposition"] = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(System.IO.Path.GetFileName(req.QueryString["path"] ?? "archivo"));
                resp.ContentLength64 = open.Length;
                await reader.CopyAsync(resp.OutputStream, 0, open.Length, _lifetime);
            }
            catch { resp.Abort(); }
            return true;
        }
        if (req.HttpMethod != "POST") { resp.StatusCode = 405; return true; }
        using var doc = await WebUiContext.ReadJsonAsync(req, path);
        var root = doc.RootElement;
        if (path == "/api/virtual-disk/pick-folder")
        {
            if (Service.Documents == null) { await WriteAsync(resp, new(false, "Selector de Android no disponible.")); return true; }
            string? folder = await Service.Documents.PickFolderAsync(_lifetime);
            await WriteAsync(resp, new(folder != null, folder == null ? "Selección cancelada." : null, NativePath: folder,
                Entries: folder == null ? null : [new(Service.Documents.GetName(folder), folder, true)]));
            return true;
        }
        Guid target = Guid.Empty;
        if (root.TryGetProperty("peerId", out var id) && id.ValueKind != JsonValueKind.Null && !string.IsNullOrEmpty(id.GetString()) && !Guid.TryParse(id.GetString(), out target))
            throw new InvalidDataException("Identidad de equipo inválida.");
        if (path == "/api/virtual-disk/save")
        {
            if (Service.Documents == null) { await WriteAsync(resp, new(false, "Selector de Android no disponible.")); return true; }
            Guid share = WebUiContext.ParseGuid(root, "shareId");
            string filePath = root.GetProperty("path").GetString() ?? "";
            await WriteAsync(resp, await SaveDocumentAsync(Service.Documents, target, share, filePath));
            return true;
        }
        if (path == "/api/virtual-disk/mounts")
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(MountList(), DiskJsonContext.Default.DiskMountList);
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes);
            return true;
        }
        if (path is "/api/virtual-disk/mount" or "/api/virtual-disk/unmount" or "/api/virtual-disk/automount" or "/api/virtual-disk/open-mount")
        {
            await WriteAsync(resp, await ChangeMountAsync(path, target, root, req.Url!.Port));
            return true;
        }
        if (path == "/api/virtual-disk/connect")
        {
            if (!_qcc.AvailablePeers.TryGetValue(target, out var peer) || !_qcc.IsTrustedPeer(peer)) { await WriteAsync(resp, new(false, "Contacto no disponible o sin autorización."), 403); return true; }
            if (!Handler.ConnectedPeers.Contains(target) && _connecting.TryAdd(target, 0))
                _ = ConnectAsync(peer);
            await WriteAsync(resp, new(true, Code: Handler.ConnectedPeers.Contains(target) ? "Connected" : "Connecting")); return true;
        }
        if (path != "/api/virtual-disk/operation") { resp.StatusCode = 404; return true; }
        var request = JsonSerializer.Deserialize(root.GetProperty("request").GetRawText(), DiskJsonContext.Default.DiskRequest)
            ?? throw new InvalidDataException("Operación inválida.");
        try { await WriteAsync(resp, await ExecuteAsync(target, request)); }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        { await WriteAsync(resp, new(false, "El dispositivo no responde. Conecta de nuevo o espera su aceptación.", "Disconnected"), 409); }
        return true;
    }

    private async Task<DiskReply> SaveDocumentAsync(IVirtualDiskDocuments documents, Guid target, Guid share, string filePath)
    {
        // Ask for the destination before opening a remote transfer (the picker can stay open indefinitely).
        using var download = await documents.CreateDownloadAsync(System.IO.Path.GetFileName(filePath), _lifetime);
        if (download == null) return new(false, "Guardado cancelado.", "Cancelled");
        var output = download.Stream;
        var opened = await ExecuteAsync(target, new("open-read", ShareId: share, Path: filePath, StreamHash: true));
        if (!opened.Success) return opened;
        await using var reader = Reader(target, opened);
        await reader.CopyAsync(output, 0, opened.Length, _lifetime);
        await output.FlushAsync(_lifetime);
        download.Complete();
        return new(true);
    }

    internal DiskRead Reader(Guid peer, DiskReply opened) => peer == Guid.Empty
        ? new(opened, request => ExecuteAsync(peer, request))
        : new(opened, request => ExecuteAsync(peer, request), request => Handler.BeginAsync(peer, request, _lifetime), Handler.Window(peer));

    internal Task<DiskReply> ExecuteAsync(Guid peer, DiskRequest request) => peer == Guid.Empty
        ? Task.Run(() => Service.Execute(null, request, _lifetime), _lifetime)
        : Handler.RequestAsync(peer, request, _lifetime);

    private async Task ConnectAsync(QuicPunch.PeerInfo peer)
    {
        try { await _qcc.InitQuicConnection(Handler.ProtocolId, peer, cancellationToken: _lifetime).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { WebUiServer.LogEvent("[DISK] " + ex.Message); }
        finally { _connecting.TryRemove(peer.Id, out _); }
    }
    private static async Task WriteAsync(HttpListenerResponse resp, DiskReply reply, int status = 200)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(reply, DiskJsonContext.Default.DiskReply);
        resp.StatusCode = status; resp.ContentType = "application/json; charset=utf-8"; resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _dav.Clear();
        Handler.Dispose();
        Service.Dispose();
        _stop.Dispose();
    }
}
