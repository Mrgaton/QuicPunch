using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using QuicNet.VirtualDisk;

namespace QuicNet.WebUi.Modules;

internal sealed partial class VirtualDiskApiModule
{
    private readonly CancellationTokenSource _stop;
    private readonly string _preferencesPath;
    private readonly SemaphoreSlim _mountChanges = new(1, 1);
    private volatile DiskMountPreference[] _preferences = [];
    private readonly ConcurrentDictionary<(Guid, Guid), string> _problems = new();
    private string? _mountWarning;
    private int _disposed, _started;
    private static bool AutoSupported => OperatingSystem.IsWindows() && Environment.UserInteractive ||
        OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid();

    internal bool Trusted(Guid peer, string? certificate) =>
        certificate != null && Handler.ConnectedCertificate(peer) == certificate && _qcc.IsTrustedPeer(Convert.FromBase64String(certificate));

    private void LoadMounts()
    {
        if (!AutoSupported || !File.Exists(_preferencesPath)) return;
        try
        {
            var entries = JsonSerializer.Deserialize(File.ReadAllBytes(_preferencesPath), DiskJsonContext.Default.DiskMountPreferenceArray);
            if (entries == null || entries.Length > 32 ||
                entries.Any(p => p == null || p.PeerId == Guid.Empty || p.ShareId == Guid.Empty || string.IsNullOrEmpty(p.Certificate)
                    || new Guid(System.IO.Hashing.XxHash128.Hash(Convert.FromBase64String(p.Certificate))) != p.PeerId)
                || entries.DistinctBy(p => (p.PeerId, p.ShareId)).Count() != entries.Length)
                throw new JsonException();
            _preferences = entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            _mountWarning = "No se pudo leer virtual-disk-mounts.json. Se ha pausado el montaje automático.";
        }
    }

    private void SaveMounts(DiskMountPreference[] entries)
    {
        string temp = _preferencesPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(JsonSerializer.SerializeToUtf8Bytes(entries, DiskJsonContext.Default.DiskMountPreferenceArray));
                file.Flush(flushToDisk: true); // A power cut must leave the old file or the new one, never an empty one.
            }
            File.Move(temp, _preferencesPath, true);
            _preferences = entries;
        }
        finally { File.Delete(temp); }
    }

    internal DiskMountList MountList()
    {
        var mounts = _dav.Active.ToDictionary(m => (m.PeerId, m.ShareId));
        foreach (var item in _preferences)
        {
            var key = (item.PeerId, item.ShareId);
            var status = mounts.GetValueOrDefault(key) ?? new DiskMountStatus(item.PeerId, item.ShareId, item.Name, true, false, null, null);
            mounts[key] = status with { Automatic = true, Problem = status.Problem ?? _problems.GetValueOrDefault(key) };
        }
        return new(AutoSupported && _mountWarning == null, OperatingSystem.IsLinux(), Handler.ConnectedPeers.ToArray(), mounts.Values.ToArray(), _mountWarning);
    }

    private async Task<DiskReply> ChangeMountAsync(string path, Guid peer, JsonElement root, int port)
    {
        await _mountChanges.WaitAsync(_lifetime);
        try
        {
            if (path == "/api/virtual-disk/unmount" && root.TryGetProperty("url", out var url))
            {
                return await _dav.RemoveAsync(url.GetString() ?? "");
            }
            Guid share = WebUiContext.ParseGuid(root, "shareId");
            if (path == "/api/virtual-disk/open-mount")
            {
                var location = _dav.Active.FirstOrDefault(m => m.PeerId == peer && m.ShareId == share)?.Drive;
                if (location == null) return new(false, "La unidad ya no está montada.");
                // Only open a mapped root resolved by the backend, never a path from the browser or a peer.
                var info = OperatingSystem.IsWindows()
                    ? new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                        { ArgumentList = { location + Path.DirectorySeparatorChar } }
                    : new ProcessStartInfo("/usr/bin/xdg-open") { ArgumentList = { location } };
                info.UseShellExecute = false;
                try { using var process = Process.Start(info); return new(process != null); }
                catch (System.ComponentModel.Win32Exception) { return new(false, "No se pudo abrir el explorador del sistema."); }
            }
            if (path == "/api/virtual-disk/mount")
                return await _dav.CreateAsync(peer, share, port, AutoSupported && root.TryGetProperty("native", out var native) && native.GetBoolean());

            var rest = _preferences.Where(p => p.PeerId != peer || p.ShareId != share).ToArray();
            if (path == "/api/virtual-disk/unmount" || !root.GetProperty("enabled").GetBoolean())
            {
                var result = path == "/api/virtual-disk/unmount" ? await _dav.RemoveAsync(peer, share) : new DiskReply(true);
                if (rest.Length != _preferences.Length)
                {
                    try { SaveMounts(rest); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _preferences = rest;
                        _mountWarning = "No se pudo guardar la retirada. Revisa el montaje automático antes de reiniciar.";
                        return new(false, _mountWarning, "PreferenceError");
                    }
                }
                _problems.TryRemove((peer, share), out _);
                _nextMapping.TryRemove((peer, share), out _);
                return result;
            }

            var certificate = Handler.ConnectedCertificate(peer);
            if (!AutoSupported || _mountWarning != null || peer == Guid.Empty || !Trusted(peer, certificate))
                return new(false, _mountWarning ?? "Conecta con un contacto autorizado para activar el montaje automático.");
            if (rest.Length >= 32) return new(false, "Ya hay 32 unidades automáticas.");
            var reply = await ExecuteAsync(peer, new("shares"));
            if (!reply.Success || reply.Shares?.FirstOrDefault(s => s.Id == share) is not { UploadOnly: false } resource || !Trusted(peer, certificate))
                return new(false, "El contacto no comparte este recurso contigo.");
            SaveMounts([.. rest, new(peer, share, certificate!, resource.Name)]);
            StartAutoMounts(port);
            return new(true);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        { return new(false, "No se pudo completar el montaje. Comprueba la conexión y los permisos del perfil."); }
        finally { _mountChanges.Release(); }
    }

    internal void StartAutoMounts(int port)
    {
        if (!AutoSupported || Interlocked.Exchange(ref _started, 1) != 0) return;
        _ = Task.Run(() => MonitorMountsAsync(port));
    }

    // The disk host never serves the UI or the administrative API. Windows services
    // have a separate logon session and must not map interactive drive letters.
    internal IDisposable? StartHeadlessMounts()
    {
        if (_preferences.Length == 0 || OperatingSystem.IsWindows() && !Environment.UserInteractive) return null;
        for (int port = 18730; port < 18750; port++)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/virtual-disk-dav/");
            try { listener.Start(); }
            catch (HttpListenerException) { listener.Close(); continue; }
            _ = ListenDavAsync(listener);
            StartAutoMounts(port);
            return listener;
        }
        Console.Error.WriteLine("No hay puerto local disponible para montar unidades.");
        return null;
    }

    private async Task ListenDavAsync(HttpListener listener)
    {
        var slots = new SemaphoreSlim(16);
        try
        {
            while (listener.IsListening && !_lifetime.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync();
                if (!slots.Wait(0))
                {
                    context.Response.StatusCode = 503;
                    context.Response.Close();
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var request = context.Request;
                        var response = context.Response;
                        response.Headers["Cache-Control"] = "no-store";
                        response.Headers["X-Content-Type-Options"] = "nosniff";
                        response.Headers["Content-Security-Policy"] = "default-src 'none'";
                        if (!string.IsNullOrEmpty(request.Headers["Origin"])) response.StatusCode = 403;
                        else if (!await _dav.HandleAsync(request, response)) response.StatusCode = 404;
                        response.Close();
                    }
                    catch { try { context.Response.Abort(); } catch { } }
                    finally { slots.Release(); }
                });
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException || _lifetime.IsCancellationRequested) { }
    }

    private readonly ConcurrentDictionary<Guid, DateTime> _nextConnection = new();
    private readonly ConcurrentDictionary<(Guid, Guid), DateTime> _nextMapping = new();

    private async Task MonitorMountsAsync(int port)
    {
        // A slow peer must not delay reconnection or revocation on the others.
        var checks = new Dictionary<Guid, Task>();
        using var clock = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                foreach (var id in checks.Where(pair => pair.Value.IsCompleted).Select(pair => pair.Key).ToArray())
                    checks.Remove(id);
                foreach (var group in _preferences.GroupBy(p => p.PeerId))
                    if (!checks.ContainsKey(group.Key)) checks[group.Key] = CheckPeerAsync(group, port);
            } while (await clock.WaitForNextTickAsync(_lifetime));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task CheckPeerAsync(IGrouping<Guid, DiskMountPreference> group, int port)
    {
        var peer = group.Key;
        var certificate = group.First().Certificate;
        try
        {
            if (!_qcc.IsTrustedPeer(Convert.FromBase64String(certificate)) ||
                Handler.ConnectedCertificate(peer) is { } current && current != certificate)
            {
                foreach (var entry in group) await ForgetAsync(entry);
                return;
            }
            if (Handler.ConnectedCertificate(peer) == null)
            {
                foreach (var item in group) _problems[(peer, item.ShareId)] = "Esperando conexión";
                if (_qcc.AvailablePeers.TryGetValue(peer, out var contact) && contact.TryGetCertificateHash(out var hash)
                    && Convert.ToBase64String(hash) == certificate && _nextConnection.GetValueOrDefault(peer) <= DateTime.UtcNow
                    && _connecting.TryAdd(peer, 0))
                {
                    _nextConnection[peer] = DateTime.UtcNow.AddMinutes(2);
                    _ = ConnectAsync(contact);
                }
                return;
            }
            _nextConnection.TryRemove(peer, out _);
            var reply = await ExecuteAsync(peer, new("shares"));
            if (!reply.Success || reply.Shares == null) return;
            var mapped = _dav.Active.Where(m => m.PeerId == peer && m.Drive != null).Select(m => m.ShareId).ToHashSet();
            foreach (var entry in group)
            {
                var key = (peer, entry.ShareId);
                if (reply.Shares.FirstOrDefault(s => s.Id == entry.ShareId) is not { UploadOnly: false } resource)
                {
                    await ForgetAsync(entry);
                    continue;
                }
                if (resource.VolumeUnavailable) { _problems[key] = "Disco desconectado"; continue; }
                if (mapped.Contains(entry.ShareId))
                {
                    _problems.TryRemove(key, out _);
                    _nextMapping.TryRemove(key, out _);
                    continue;
                }
                if (_nextMapping.GetValueOrDefault(key) > DateTime.UtcNow) continue;
                await _mountChanges.WaitAsync(_lifetime);
                try
                {
                    if (!_preferences.Contains(entry)) continue;
                    _nextMapping[key] = DateTime.UtcNow.AddMinutes(1);
                    var mount = await _dav.CreateAsync(peer, entry.ShareId, port, true, entry.Certificate, reply);
                    if (mount.Code == "Mounted") _problems.TryRemove(key, out _);
                    else _problems[key] = mount.Error ?? "Montaje pendiente. Revisa los requisitos del sistema.";
                }
                finally { _mountChanges.Release(); }
            }
        }
        catch (Exception) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            foreach (var item in group) _problems[(peer, item.ShareId)] = "No se pudo conectar. Se volverá a intentar.";
            if (ex is not (IOException or TimeoutException or OperationCanceledException))
                WebUiServer.LogEvent("[DISK] Montaje automático: " + ex.GetType().Name);
        }
    }

    private async Task ForgetAsync(DiskMountPreference entry)
    {
        await _mountChanges.WaitAsync(_lifetime);
        try
        {
            if (!_preferences.Contains(entry)) return;
            await _dav.RemoveAsync(entry.PeerId, entry.ShareId);
            _problems.TryRemove((entry.PeerId, entry.ShareId), out _);
            _nextMapping.TryRemove((entry.PeerId, entry.ShareId), out _);
            try { SaveMounts(_preferences.Where(p => p != entry).ToArray()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { _problems[(entry.PeerId, entry.ShareId)] = "No se pudo retirar el acceso del perfil."; }
        }
        finally { _mountChanges.Release(); }
    }
}
