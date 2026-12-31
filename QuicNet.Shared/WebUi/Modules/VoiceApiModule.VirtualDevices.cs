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

/// <summary>Virtual microphone and camera.</summary>
internal sealed partial class VoiceApiModule
{
    private async Task<bool> HandleVirtualDevicesRouteAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        var audio = _voiceHandler.AudioService;
        if (path is "/api/voice/virtual-devices" or "/api/voice/virtual-devices/support" or "/api/voice/virtual-devices/install"
            or "/api/voice/virtual-devices/rdp-audio" or "/api/voice/virtual-devices/preview"
            or "/api/voice/virtual-devices/sound-settings")
        {
            if (!req.IsLocal)
            {
                await WebUiContext.WriteJsonAsync(resp, new VoiceApiModuleMessage21("Gestiona los dispositivos desde la aplicación local."), 403);
                return true;
            }
            if (path.EndsWith("/sound-settings", StringComparison.Ordinal))
            {
                if (req.HttpMethod != "POST" || !OperatingSystem.IsWindows()) return false;
                using var settings = Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });
                resp.StatusCode = 204;
                return true;
            }
            if (path.EndsWith("/preview", StringComparison.Ordinal))
            {
                if (req.HttpMethod != "GET") return false;
                resp.Headers["Cache-Control"] = "no-store";
                if (!Guid.TryParse(req.QueryString["session"], out var session) ||
                    _voiceHandler.VirtualDevices.Preview(session) is not { } data)
                {
                    resp.StatusCode = 204;
                    return true;
                }
                resp.ContentType = "application/octet-stream";
                resp.ContentLength64 = data.Length;
                try { await resp.OutputStream.WriteAsync(data).ConfigureAwait(false); }
                catch (IOException) { WebUiServer.AbortHttpResponse(resp); }
                return true;
            }
            if (path.EndsWith("/rdp-audio", StringComparison.Ordinal))
            {
                if (req.HttpMethod != "POST") return false;
                using var doc = await WebUiContext.ReadJsonAsync(req, path);
                var json = doc.RootElement;
                if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("confirmed", out var confirmed) ||
                    confirmed.ValueKind != JsonValueKind.True)
                    throw new InvalidDataException("Confirma la prueba de audio de Escritorio remoto.");
                await WebUiContext.WriteJsonAsync(resp, await WindowsRdpAudioTrial.RunAsync().ConfigureAwait(false));
                return true;
            }
            if (path.EndsWith("/install", StringComparison.Ordinal))
            {
                if (req.HttpMethod != "POST") return false;
                using var doc = await WebUiContext.ReadJsonAsync(req, path);
                var json = doc.RootElement;
                if (json.ValueKind != JsonValueKind.Object ||
                    !json.TryGetProperty("confirmed", out var confirmed) || confirmed.ValueKind != JsonValueKind.True ||
                    !json.TryGetProperty("component", out var component) || component.ValueKind != JsonValueKind.String ||
                    component.GetString() is not ("obs" or "ffmpeg" or "vbcable"))
                    throw new InvalidDataException("Confirma el componente que quieres instalar.");
                if (WebUiServer.Instance is { } server &&
                    !await server.OutsideTor.ConfirmAsync(resp, json, "install", component.GetString()!).ConfigureAwait(false)) return true;
                var result = await WindowsVirtualDeviceInstaller.InstallAsync(component.GetString()!,
                    WebUiServer.Instance?.Lifetime ?? CancellationToken.None).ConfigureAwait(false);
                await WebUiContext.WriteJsonAsync(resp, result);
                return true;
            }
            if (path.EndsWith("/support", StringComparison.Ordinal))
            {
                if (req.HttpMethod != "GET") return false;
                var support = WindowsVirtualDevices.Support();
                if (WebUiServer.Instance?.IsTemporary == true)
                    support = support with { cameraInstall = null, microphoneInstall = null, canTestRdpAudio = false };
                else if (support.receiver)
                    support = support with { canOpenSound = true, canUseDefault = true };
                await WebUiContext.WriteJsonAsync(resp, support);
                return true;
            }
            var devices = _voiceHandler.VirtualDevices;
            if (req.HttpMethod == "POST")
            {
                using var doc = await WebUiContext.ReadJsonAsync(req, path);
                var json = doc.RootElement;
                try
                {
                    switch (json.GetProperty("action").GetString())
                    {
                        case "share-microphone":
                            devices.ShareMicrophone(WebUiContext.ParseGuid(json, "peerId"));
                            break;
                        case "request":
                            devices.Request(WebUiContext.ParseGuid(json, "peerId"), json.GetProperty("camera").GetBoolean(),
                                json.GetProperty("microphone").GetBoolean(),
                                WebUiServer.Instance?.IsTemporary != true && json.TryGetProperty("defaultMicrophone", out var useDefault) && useDefault.GetBoolean());
                            break;
                        case "accept" or "deny" or "stop":
                            devices.Respond(WebUiContext.ParseGuid(json, "id"), json.GetProperty("action").GetString()!);
                            break;
                        default: throw new InvalidDataException("Acción de dispositivo desconocida.");
                    }
                }
                catch (ArgumentException error) { throw new InvalidDataException(error.Message, error); }
                catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException)
                {
                    throw new InvalidDataException("Solicitud de dispositivos inválida.", error);
                }
            }
            else if (req.HttpMethod != "GET") return false;
            await WebUiContext.WriteJsonAsync(resp, devices.Status);
            return true;
        }
        return false;
    }
}
