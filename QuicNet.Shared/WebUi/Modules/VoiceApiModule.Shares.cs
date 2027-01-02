// The Compartir panel: what each connection carries besides voice and video, and the notices when it starts by itself.
using System.Net;
using System.Text.Json;
using QuicNet.Protocols;
using QuicPunch.Permissions;

namespace QuicNet.WebUi.Modules;

internal sealed partial class VoiceApiModule
{
    private static string SoundTag(Guid peer) => "sound:" + peer;
    private static string ClipboardTag(Guid peer) => "clipboard:" + peer;

    private void ConnectShares()
    {
        _voiceHandler.HasPlaybackWindow = () => _hub.HasClients;
        _voiceHandler.SharesChanged += () => _hub.Broadcast("shares", _voiceHandler.GetShareStatus());
        _voiceHandler.ShareAsked += (peer, capability, waiting) =>
        {
            string tag = capability == PermissionCatalog.AudioListen ? SoundTag(peer.Id) : ClipboardTag(peer.Id);
            if (!waiting) Withdraw(tag);
            else Notify(peer, capability switch
            {
                PermissionCatalog.AudioListen => "Quiere oír el sonido de este equipo.",
                PermissionCatalog.ClipboardRead => "Quiere recibir lo que copies en este equipo.",
                _ => "Quiere que lo que copie en su equipo se pueda pegar en este."
            }, tag);
        };
        _voiceHandler.ClipboardTaken += (peer, message) => Notify(peer, message, ClipboardTag(peer.Id));
        _voiceHandler.SoundTaken += peer => Notify(peer, "Ya oye el sonido de este equipo, con el permiso que le diste.");
        _voiceHandler.SoundOffered += peer => Notify(peer, "Te está enviando el sonido de su equipo.");
        _voiceHandler.SoundInterrupted += (peer, error) => Notify(peer, "Ha dejado de oír el sonido de este equipo: " + error);

        static void Notify(QuicPunch.PeerInfo peer, string message, string? tag = null) => WebUiServer.Instance?.Notifications?.Publish("screen",
            peer.Name ?? "Compartir", message, "/call.html", Convert.ToHexString(peer.CertHash), tag: tag ?? SoundTag(peer.Id));
    }

    internal bool SendsSound => _voiceHandler.SendsSound;
    internal Task StopSoundAsync() => _voiceHandler.StopAllSoundAsync();
    internal bool SendsClipboard => _voiceHandler.SendsClipboard;
    internal Task StopClipboardAsync() => _voiceHandler.StopAllClipboardAsync();

    private async Task<bool> HandleSharesRouteAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (path != "/api/voice/shares") return false;
        if (req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            var json = doc.RootElement;
            var peer = WebUiContext.ParseGuid(json, "peerId");
            await ((json.GetProperty("kind").GetString(), json.GetProperty("direction").GetString(), json.GetProperty("action").GetString()) switch
            {
                ("clipboard", "out", "start") => _voiceHandler.AskClipboardAsync(peer, sending: true),
                ("clipboard", "out", "stop") => _voiceHandler.StopClipboardAsync(peer, sending: true),
                ("clipboard", "out", "send") => _voiceHandler.SendCopiedNowAsync(peer),
                ("clipboard", "in", "request") => _voiceHandler.AskClipboardAsync(peer, sending: false),
                ("clipboard", "in", "stop") => _voiceHandler.StopClipboardAsync(peer, sending: false),
                ("audio", "out", "start") => _voiceHandler.StartSoundAsync(peer),
                ("audio", "out", "stop") => _voiceHandler.StopSoundAsync(peer),
                ("audio", "in", "request") => _voiceHandler.RequestSoundAsync(peer),
                ("audio", "in", "stop") => _voiceHandler.StopReceivingSoundAsync(peer),
                ("audio", "in", "volume") => SetVolume(peer, json.GetProperty("volume").GetSingle()),
                _ => throw new ArgumentException("Acción desconocida.")
            }).ConfigureAwait(false);
        }
        else if (req.HttpMethod != "GET") return false;
        await WebUiContext.WriteJsonAsync(resp, _voiceHandler.GetShareStatus()).ConfigureAwait(false);
        return true;

        Task SetVolume(Guid peer, float volume)
        {
            if (!float.IsFinite(volume)) throw new ArgumentException("El volumen no es válido.");
            if (!VoiceCallHandler.ActiveCalls.ContainsKey(peer)) throw new ArgumentException("La llamada ha terminado.");
            _voiceHandler.AudioService.SetSoundVolume(peer, volume);
            return Task.CompletedTask;
        }
    }
}
