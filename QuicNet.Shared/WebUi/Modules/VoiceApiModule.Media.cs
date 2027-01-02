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

/// <summary>Cameras, received native video, codecs and the FFmpeg installation.</summary>
internal sealed partial class VoiceApiModule
{
    private async Task<bool> HandleMediaRouteAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        var audio = _voiceHandler.AudioService;
        if (path == "/api/voice/cameras" && req.HttpMethod == "GET")
        {
            var cameras = WebUiServer.Instance?.PlatformScreenCapture?.Cameras() ?? await FfmpegScreenEncoder.CamerasAsync().ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp,cameras).ConfigureAwait(false);return true;
        }
        if (path == "/api/voice/native-video" && req.HttpMethod == "GET")
        {
            if (req.QueryString["refresh"] == "1") await NativeVideoRuntime.Instance.DetectAsync().ConfigureAwait(false);
            else await NativeVideoRuntime.Instance.EnsureCapabilitiesAsync().ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new QuicNet.Serialization.NativeVideoSnapshot(NativeVideoRuntime.Instance.Capabilities,
                VoiceCallHandler.ActiveCalls.Values.Select(s => new NativeVideoPeerCapabilities(s.Peer.Id.ToString(), s.Peer.Name,
                    s.NativeVideoCapabilities, s.VerifiedProfiles, s.ScreenReception, s.ComfortableFps, s.ReceivedScreenTiming, s.SentScreenTiming)).ToArray(),
                NativeVideoRuntime.Instance.States, _voiceHandler.ScreenEncoder.Statistics ?? WebUiServer.Instance?.PlatformScreenCapture?.Statistics,
                VoiceCallHandler.ActiveCalls.Values.Select(s => s.ScreenTransport).ToArray(),
                _voiceHandler.ScreenEncoder.Profile ?? _voiceHandler.PlatformScreenProfile)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/native-video/playback" && req.HttpMethod == "POST")
        {
            using var doc=await WebUiContext.ReadJsonAsync(req,path).ConfigureAwait(false);
            var options=doc.RootElement.Deserialize(NativeVideoJsonContext.Default.NativePlaybackOptions) ?? throw new ArgumentException("Missing playback options.");
            if (req.QueryString["peer"] is { } id)
            {
                if (!Guid.TryParse(id, out var videoPeer) || !VoiceCallHandler.ActiveCalls.ContainsKey(videoPeer) ||
                    !NativeVideoRuntime.Instance.ConfigureStream(videoPeer.ToString(), req.QueryString["inherit"] == "1" ? null : options))
                    throw new ArgumentException("La transmisión ya no está disponible.");
            }
            else if (NativeVideoRuntime.Instance.Configure(options)) _ = VoiceCallHandler.BroadcastScreenCodecCapabilitiesAsync();
            await WebUiContext.WriteJsonAsync(resp,new QuicNet.Serialization.VoiceApiModuleMessage20(true)).ConfigureAwait(false);return true;
        }
        if (path == "/api/voice/native-video/layout" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req,path).ConfigureAwait(false);
            var layout = doc.RootElement.Deserialize<NativeVideoLayout>(NativeVideoJsonContext.Default.NativeVideoLayout) ?? throw new ArgumentException("Missing layout.");
            // A delayed resize or detach must not recreate a stopped receiver.
            if (layout.peerId == "local" || Guid.TryParse(layout.peerId, out var videoPeer) &&
                VoiceCallHandler.ActiveCalls.TryGetValue(videoPeer, out var call) && call.IsRemoteScreenSharing)
                await NativeVideoRuntime.Instance.LayoutAsync(layout).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp,new QuicNet.Serialization.VoiceApiModuleMessage20(true)).ConfigureAwait(false);return true;
        }
        if (path is "/api/voice/ffmpeg/install" or "/api/voice/ffmpeg/choose" && req.HttpMethod == "POST")
        {
            if (!req.IsLocal)
            {
                await WebUiContext.WriteJsonAsync(resp, new FfmpegInstallResult(false, "Abre QuicNet en el equipo local para instalar FFmpeg."), 403).ConfigureAwait(false);
                return true;
            }
            var server = WebUiServer.Instance;
            // WinGet descarga por su cuenta. El paquete de Linux lo descarga QuicNet, así que ya va por Tor.
            if (path.EndsWith("/install", StringComparison.Ordinal) && !LinuxFfmpegPackage.IsSupported && server != null)
            {
                using var doc = await WebUiContext.ReadJsonAsync(req, path, allowEmpty: true).ConfigureAwait(false);
                if (!await server.OutsideTor.ConfirmAsync(resp, doc.RootElement, "install", "ffmpeg").ConfigureAwait(false)) return true;
            }
            var token = server?.Lifetime ?? CancellationToken.None;
            FfmpegInstallResult result;
            if (path.EndsWith("/choose", StringComparison.Ordinal))
            {
                if (!LinuxFfmpegPackage.IsSupported || server?.FfmpegExecutablePicker is not { } pick)
                    result = new(false, "Abre la ventana de QuicNet en Linux para elegir el archivo.");
                else if (await pick().ConfigureAwait(false) is { } executable)
                    result = await LinuxFfmpegPackage.SelectAsync(executable, token).ConfigureAwait(false);
                else
                    result = new(true, "No se seleccionó ningún archivo.");
            }
            else
                result = LinuxFfmpegPackage.IsSupported
                    ? await LinuxFfmpegPackage.InstallAsync(token).ConfigureAwait(false)
                    : await FfmpegInstallation.InstallWithWinGetAsync(token).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, result).ConfigureAwait(false);
            return true;
        }
        if (path is "/api/voice/media-capabilities" or "/api/voice/screen-share/gpu-codecs" && req.HttpMethod == "GET")
        {
            bool refresh = req.QueryString["refresh"] == "1";
            var lifetime = WebUiServer.Instance?.Lifetime ?? CancellationToken.None;
            var ffmpeg = await FfmpegInstallation.GetStatusAsync(refresh, lifetime).ConfigureAwait(false);
            bool wayland = LinuxScreenPortal.IsWayland;
            string? captureError = wayland ? await LinuxScreenPortal.CheckAsync(refresh, lifetime).ConfigureAwait(false) : null;
            bool portal = wayland && captureError == null;
            if (ffmpeg.platform == "linux")
            {
                bool x11 = !wayland && FfmpegScreenEncoder.CaptureAvailable;
                ffmpeg = ffmpeg with {
                    nativeCaptureSupported = x11 || portal,
                    captureBackend = wayland ? "wayland" : x11 ? "x11" : null,
                    captureError = captureError,
                    canInstallForUser = LinuxFfmpegPackage.IsSupported && (x11 || portal) && 
                        (ffmpeg.executable == null || ffmpeg.executable != LinuxFfmpegPackage.Executable && ffmpeg.executable != LinuxFfmpegPackage.Bundled)
                };
            }
            ffmpeg = ffmpeg with
            {
                canInstallForUser = req.IsLocal && ffmpeg.canInstallForUser,
                canChooseExecutable = req.IsLocal && ffmpeg.platform == "linux" && ffmpeg.nativeCaptureSupported &&
                    WebUiServer.Instance?.FfmpegExecutablePicker != null
            };
            var platformCapture = WebUiServer.Instance?.PlatformScreenCapture;
            var nativeEncoders = platformCapture?.Encoders() ?? (ffmpeg.installed
                ? await _voiceHandler.ScreenEncoder.CapabilitiesAsync(lifetime, refresh, portal).ConfigureAwait(false) : []);
            await SystemAudioCapture.CheckAsync(refresh, lifetime).ConfigureAwait(false);
            var displays = ScreenCaptureInventory.Displays();
            var encoders = new List<object>
            {
                new global::QuicNet.Serialization.VoiceApiModuleMessage17("h264", "H.264 / AVC", (bool?)null, (int?)null, "4-12 Mbps", "FFmpeg verifica la recepción con vídeo de muestra y anuncia el resultado a los participantes."),
                new global::QuicNet.Serialization.VoiceApiModuleMessage17("hevc", "H.265 / HEVC", (bool?)null, (int?)null, "4-12 Mbps", "FFmpeg verifica la recepción con vídeo de muestra y anuncia el resultado a los participantes."),
                new global::QuicNet.Serialization.VoiceApiModuleMessage17("vp9", "VP9", (bool?)null, (int?)null, "4-12 Mbps", "FFmpeg verifica la recepción con vídeo de muestra y anuncia el resultado a los participantes."),
                new global::QuicNet.Serialization.VoiceApiModuleMessage17("av1", "AV1", (bool?)null, (int?)null, "3-10 Mbps", "FFmpeg verifica la recepción con vídeo de muestra y anuncia el resultado a los participantes.")
            };

            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage18("FFmpeg nativo · GPU / CPU", (platformCapture != null || ffmpeg.nativeCaptureSupported) && nativeEncoders.Any(e => e.Available), nativeEncoders, FfmpegScreenEncoder.Sources(displays), displays, new[] { 15, 24, 30, 60, 90, 120, 144 }, new[] { 360, 480, 720, 1080, 1440, 2160 }, 7680, 4320, audio.BackendName, (bool?)null, (int?)null, 30000000, encoders, ffmpeg)
                { systemAudioExcludesCall = SystemAudioCapture.IsSupported, waylandControl = LinuxRemoteInput.WaylandSupported }).ConfigureAwait(false);
            return true;
        }
        return false;
    }
}
