using System.Net;
using System.Text.Json;
using QuicNet.Settings;
using QuicNet.Protocols;

namespace QuicNet.WebUi.Modules;

internal sealed class LocalProfileApiModule : IDisposable
{
    private readonly QuicPunch.QuicPunch node;
    private readonly AppPreferencesStore preferences;
    private readonly CancellationToken cancellationToken;
    private readonly ChatHandler chat;
    private readonly ProfileAvatarSync avatarSync;
    internal ProfileAvatarStore Avatars { get; }
    internal ProfileAvatarStore TorAvatars { get; }
    public LocalProfileApiModule(QuicPunch.QuicPunch node, AppPreferencesStore preferences, ChatHandler chat, CancellationToken cancellationToken)
    {
        this.node = node; this.preferences = preferences; this.chat = chat; this.cancellationToken = cancellationToken;
        Avatars = new ProfileAvatarStore(Path.Combine(preferences.StorageDirectory, "avatars"));
        TorAvatars = new ProfileAvatarStore(Path.Combine(preferences.StorageDirectory, "avatars-tor"));
        Avatars.Changed += () => WebUiServer.BroadcastStatusUpdate();
        TorAvatars.Changed += () => WebUiServer.BroadcastStatusUpdate();
        avatarSync = new ProfileAvatarSync(node, Avatars, cancellationToken, TorAvatars, () => preferences.GetTorDisplayName(),
            () => WebUiServer.BroadcastStatusUpdate());
        chat.Avatars = Avatars;
        chat.UsesProfileAvatarStream = avatarSync.UsesProfileStream;
        _ = chat.RequestAvatarsAsync(cancellationToken);
    }
    internal string? TorName(Guid peerId) => avatarSync.GetTorName(peerId);

    internal Dictionary<string, string> AvatarVersions() => Avatars.Versions(node.CurrentPeer.Id);

    internal Dictionary<string, string> TorAvatarVersions()
    {
        var versions = new Dictionary<string, string>();
        foreach (var (id, version) in TorAvatars.Versions(node.TorCurrentPeer.Id))
        {
            var peerId = Guid.Parse(id);
            if (peerId == node.TorCurrentPeer.Id || node.IsTrustedPeer(peerId)) versions[id] = version;
        }
        return versions;
    }

    private LocalProfile Snapshot(bool tor)
    {
        var saved = preferences.Snapshot();
        string custom = tor ? saved.TorDisplayName : saved.DisplayName;
        string fallback = tor ? node.TorCertManager.PeerName : LocalUserProfile.DeviceName;
        string version = (tor ? TorAvatars : Avatars).LocalVersion;
        return new LocalProfile(true, custom.Length == 0 ? fallback : custom, custom, fallback,
            version.Length == 0 ? "" : "/api/profile/avatar?v=" + version + (tor ? "&network=tor" : ""));
    }

    private async Task<bool> HandleAvatarAsync(string path, HttpListenerRequest request, HttpListenerResponse response, bool tor)
    {
        if (path != "/api/profile/avatar" && path != "/api/profile/avatar/remove" && !path.StartsWith("/api/profile/avatar/", StringComparison.Ordinal)) return false;
        if (request.HttpMethod == "GET" && path != "/api/profile/avatar/remove")
        {
            Guid? peerId = null;
            var store = tor ? TorAvatars : Avatars;
            if (path != "/api/profile/avatar")
            {
                if (!Guid.TryParse(path["/api/profile/avatar/".Length..], out var id)) { response.StatusCode = 404; return true; }
                if (id == node.TorCurrentPeer.Id) store = TorAvatars;
                else if (id == node.CurrentPeer.Id) store = Avatars;
                else peerId = id;
            }
            byte[]? bytes = peerId is { } remoteId
                ? !tor || node.IsTrustedPeer(remoteId) ? store.Read(remoteId) : null
                : store.Read();
            if (bytes == null) { response.StatusCode = 404; return true; }
            response.ContentType = "image/avif";
            response.Headers["Cache-Control"] = "private, max-age=86400";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            return true;
        }
        if (request.HttpMethod == "POST" && path is "/api/profile/avatar" or "/api/profile/avatar/remove")
        {
            byte[] bytes = path.EndsWith("/remove", StringComparison.Ordinal) ? [] : await WebUiContext.ReadRequestBytesAsync(request, ProfileAvatarStore.MaxBytes).ConfigureAwait(false);
            if (path == "/api/profile/avatar" && !ProfileAvatarStore.IsValid(bytes))
            {
                await WebUiContext.WriteJsonAsync(response, new ProfileError(false, "El avatar debe ser un AVIF cuadrado de hasta 512 × 512 píxeles y 512 KiB. Las animaciones pueden durar hasta 10 segundos."), 400).ConfigureAwait(false);
                return true;
            }
            (tor ? TorAvatars : Avatars).Set(bytes);
            if (!tor) _ = chat.BroadcastAvatarAsync(cancellationToken);
            await WebUiContext.WriteJsonAsync(response, Snapshot(tor)).ConfigureAwait(false);
            return true;
        }
        response.Headers["Allow"] = "GET, POST";
        await WebUiContext.WriteJsonAsync(response, new ProfileError(false, "Método no permitido."), 405).ConfigureAwait(false);
        return true;
    }

    // Serialize edits so preferences and the advertised name always agree.
    private readonly SemaphoreSlim _edits = new(1, 1);
    private async Task PublishWanNameAsync()
    {
        var discovery = node.Discovery.WanNostrDiscovery;
        if (discovery?.IsRunning != true || cancellationToken.IsCancellationRequested) return;
        try { await discovery.PublishNowAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { WebUiServer.LogEvent("Nombre guardado; el anuncio WAN se reintentará en el siguiente ciclo de descubrimiento."); }
    }

    public async Task<bool> HandleRequestAsync(string path, HttpListenerRequest request, HttpListenerResponse response)
    {
        if (path != "/api/profile" && !path.StartsWith("/api/profile/avatar", StringComparison.Ordinal)) return false;
        var network = request.QueryString["network"];
        if (network is not (null or "wan" or "tor")) throw new InvalidDataException("Elige un perfil WAN o Tor.");
        bool tor = network == "tor";
        if (await HandleAvatarAsync(path, request, response, tor).ConfigureAwait(false)) return true;
        if (path != "/api/profile") return false;
        if (request.HttpMethod == "POST")
        {
            using var document = await WebUiContext.ReadJsonAsync(request, path).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("displayName", out var name) ||
                name.ValueKind != JsonValueKind.String || !LocalUserProfile.IsValid(name.GetString()))
            {
                await WebUiContext.WriteJsonAsync(response, new ProfileError(false, "Usa un nombre de hasta 64 caracteres, sin saltos de línea ni caracteres de control."), 400).ConfigureAwait(false);
                return true;
            }
            await _edits.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string displayName = name.GetString()!.Trim();
                preferences.Update(value => { if (tor) value.TorDisplayName = displayName; else value.DisplayName = displayName; });
                if (!tor)
                {
                    LocalUserProfile.Apply(node, preferences.Snapshot());
                    _ = PublishWanNameAsync();
                }
                WebUiServer.BroadcastStatusUpdate();
            }
            finally { _edits.Release(); }
        }
        else if (request.HttpMethod != "GET")
        {
            response.Headers["Allow"] = "GET, POST";
            await WebUiContext.WriteJsonAsync(response, new ProfileError(false, "Método no permitido."), 405).ConfigureAwait(false);
            return true;
        }
        await WebUiContext.WriteJsonAsync(response, Snapshot(tor)).ConfigureAwait(false);
        return true;
    }

    public void Dispose() => avatarSync.Dispose();
}

internal sealed record LocalProfile(bool success, string displayName, string customName, string deviceName, string avatarUrl);
internal sealed record ProfileError(bool success, string error);
