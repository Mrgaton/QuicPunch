using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using QuicNet.Protocols;
using QuicNet.Serialization;
using QuicNet.Video;
using QuicPunch.Helpers;
using PeerInfo = QuicPunch.PeerInfo;

namespace QuicNet.WebUi.Modules;

/// <summary>Remote keyboard and mouse control.</summary>
internal sealed partial class VoiceApiModule
{
    private async Task<bool> HandleRemoteInputRouteAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (path == "/api/voice/remote-input/accessibility" && req.HttpMethod == "POST")
        {
            if (WebUiServer.Instance?.PlatformScreenCapture is not IPlatformRemoteInput platform || !platform.OpenRemoteInputSettings())
                throw new ArgumentException("Abre QuicNet en Android para configurar la accesibilidad.");
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage20(true)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/remote-input")
        {
            if (req.HttpMethod == "POST")
            {
                using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                var json = doc.RootElement;
                switch (json.GetProperty("action").GetString())
                {
                    case "request":
                        await _voiceHandler.RequestRemoteInputAsync(WebUiContext.ParseGuid(json, "peerId")).ConfigureAwait(false);
                        break;
                    case "request-with-capture":
                        await _voiceHandler.RequestRemoteInputWithCaptureAsync(WebUiContext.ParseGuid(json, "peerId")).ConfigureAwait(false);
                        break;
                    case "accept":
                    case "decline":
                        await _voiceHandler.RespondRemoteInputAsync(WebUiContext.ParseGuid(json, "id"),
                            json.GetProperty("action").GetString() == "accept",
                            json.TryGetProperty("confirmed", out var confirmed) && confirmed.ValueKind == JsonValueKind.True,
                            json.TryGetProperty("clipboard", out var clipboard) && clipboard.ValueKind == JsonValueKind.True).ConfigureAwait(false);
                        break;
                    case "stop":
                        _voiceHandler.StopRemoteInput(WebUiContext.ParseGuid(json, "id"));
                        break;
                    case "renew":
                        await _voiceHandler.ForwardRemoteInputAsync(WebUiContext.ParseGuid(json, "id"), null).ConfigureAwait(false);
                        break;
                    case "input":
                        var inputs = WebUiContext.ReadJsonValue<RemoteDesktopInput[]>(json.GetProperty("inputs"))
                            ?? throw new ArgumentException("Faltan las entradas remotas.");
                        await _voiceHandler.ForwardRemoteInputAsync(WebUiContext.ParseGuid(json, "id"), inputs).ConfigureAwait(false);
                        break;
                    case "scale":
                        await _voiceHandler.SetRemoteScaleAsync(WebUiContext.ParseGuid(json, "id"), json.GetProperty("level").GetInt32()).ConfigureAwait(false);
                        break;
                    case "clipboard-toggle":
                        await _voiceHandler.SetRemoteClipboardAsync(WebUiContext.ParseGuid(json, "id"),
                            json.GetProperty("enabled").GetBoolean()).ConfigureAwait(false);
                        break;
                    case "clipboard":
                        await _voiceHandler.SendRemoteClipboardAsync(WebUiContext.ParseGuid(json, "id"),
                            json.GetProperty("text").GetString() ?? "").ConfigureAwait(false);
                        break;
                    case "clipboard-send-local":
                        await _voiceHandler.SendLocalClipboardAsync(WebUiContext.ParseGuid(json, "id")).ConfigureAwait(false);
                        break;
                    default: throw new ArgumentException("Acción de control remoto desconocida.");
                }
            }
            else if (req.HttpMethod != "GET") return false;
            await WebUiContext.WriteJsonAsync(resp, _voiceHandler.GetRemoteInputStatus()).ConfigureAwait(false);
            return true;
        }
        return false;
    }
}
