using System.Net;
using System.Text.Json;
using QuicPunch;
using QuicPunch.Discovery.PortMapping;

namespace QuicNet.WebUi.Modules;

// Local network, WAN and Tor: modes, ports, discovery and router mappings.
internal sealed partial class PeerApiModule
{
    private async Task<bool> HandleNetworkRouteAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (path is "/api/wan/router-ports" or "/api/wan/router-ports/retry")
        {
            if (req.HttpMethod != "POST")
            {
                resp.StatusCode = 405;
                resp.Headers["Allow"] = "POST";
                return true;
            }

            await _routerPortChanges.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                if (path.EndsWith("/retry", StringComparison.Ordinal))
                    await _qcc.RetryRouterPortMappingAsync(_cts.Token).ConfigureAwait(false);
                else
                {
                    using var body = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                    if (body.RootElement.ValueKind != JsonValueKind.Object ||
                        !body.RootElement.TryGetProperty("mode", out var value) || value.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("Selecciona un método de apertura de puertos.");
                    var mode = value.GetString() switch
                    {
                        "automatic" => RouterPortMappingMode.Automatic,
                        "pcp" => RouterPortMappingMode.Pcp,
                        "natpmp" => RouterPortMappingMode.NatPmp,
                        "upnp" => RouterPortMappingMode.Upnp,
                        "disabled" => RouterPortMappingMode.Disabled,
                        _ => throw new InvalidDataException("Método de apertura de puertos desconocido.")
                    };
                    _preferences.Update(p => p.RouterPortMappingMode = mode);
                    await _qcc.SetRouterPortMappingModeAsync(mode, _cts.Token).ConfigureAwait(false);
                }
                WebUiServer.BroadcastStatusUpdate();
            }
            finally { _routerPortChanges.Release(); }
            resp.StatusCode = 204;
            return true;
        }

        if (path == "/api/wan/mobile-data" && req.HttpMethod == "POST")
        {
            using var body = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("largeTransfers", out var value) ||
                value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Indica si los archivos grandes pueden usar los datos móviles.");
            bool allowed = value.GetBoolean();
            _preferences.Update(p => p.LargeTransfersOverMobileData = allowed);
            _qcc.SetAggregateMobileData(allowed);
            WebUiServer.BroadcastStatusUpdate();
            resp.StatusCode = 204;
            return true;
        }

        if (path == "/api/discovery" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            bool enabled = doc.RootElement.GetProperty("enabled").GetBoolean();
            string type = doc.RootElement.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? (typeEl.GetString() ?? "wan").ToLowerInvariant()
                : "wan";

            if (type is not ("wan" or "tor")) throw new InvalidDataException("Tipo de descubrimiento no válido.");
            string acknowledgement = type == "tor" ? "acknowledgeTorPrivacyRisk" : "acknowledgeWanPrivacyRisk";
            if (enabled && (!doc.RootElement.TryGetProperty(acknowledgement, out var risk) || risk.ValueKind != JsonValueKind.True))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false,
                    "Lee y acepta el aviso de privacidad antes de activar el descubrimiento público."), 409).ConfigureAwait(false);
                return true;
            }

            await SetDiscoveryAsync(type, enabled).ConfigureAwait(false);
            bool running = (type == "tor" ? _qcc.Discovery.TorNostrDiscovery : _qcc.Discovery.WanNostrDiscovery)?.IsRunning ?? false;
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage6(true, type, enabled, running)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/connection-mode" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string mode = doc.RootElement.GetProperty("mode").GetString() ?? "";
            var (accepted, _) = _connectionModes.RequestMode(mode, _cts.Token);
            await WebUiContext.WriteJsonAsync(resp, accepted, 202).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/tor-transport" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string? name = doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("mode", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (!Enum.TryParse<TorTransportMode>(name, out var mode) || name != mode.ToString())
                throw new InvalidDataException("Elige Automático, Directa, Snowflake u obfs4.");
            if (mode is TorTransportMode.Snowflake or TorTransportMode.Obfs4 && !TorBridgesAvailable)
                throw new InvalidDataException("Este paquete de QuicNet no incluye los puentes de Tor.");

            var (accepted, _) = _connectionModes.SetTorTransport(() => _preferences.Update(p => p.TorTransportMode = name), _cts.Token);
            WebUiServer.BroadcastStatusUpdate();
            await WebUiContext.WriteJsonAsync(resp, accepted, 202).ConfigureAwait(false);
            return true;
        }

        // Tor no puede descargarse por Tor: el aviso sale siempre, también con la conexión directa activada.
        if (path == "/api/tor-download" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path, allowEmpty: true).ConfigureAwait(false);
            if (WebUiServer.Instance is not { } server ||
                !await server.OutsideTor.ConfirmAsync(resp, doc.RootElement, "tor-download", "https://archive.torproject.org/", always: true).ConfigureAwait(false)) return true;
            _qcc.AllowTorDownload = true;
            var (accepted, _) = _connectionModes.SetTorTransport(static () => { }, _cts.Token);
            await WebUiContext.WriteJsonAsync(resp, accepted, 202).ConfigureAwait(false);
            return true;
        }

        if (path is "/api/wan-start" or "/api/wan-stop" or "/api/tor-start" or "/api/tor-stop" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path, allowEmpty: true).ConfigureAwait(false);
            int port = doc.RootElement.TryGetProperty("port", out var value) ? value.GetInt32() : 0;
            if (port < 0 || port > ushort.MaxValue) throw new InvalidDataException("Puerto no válido.");
            if (port > 0 && path == "/api/tor-start") _preferences.Update(p => p.TorVirtualPort = port);
            await _connectionModes.SetServiceAsync(path.Contains("/wan-") ? "wan" : "tor", path.EndsWith("-start"), port, _cts.Token).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage11(true)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/tor-connect" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string onion = doc.RootElement.GetProperty("onion").GetString()?.Trim() ?? "";
            int port = doc.RootElement.TryGetProperty("port", out var portEl) ? portEl.GetInt32() : 443;
            if (onion.Length == 0) throw new InvalidDataException("Onion address is required.");
            if (!_qcc.IsTorStarted) throw new InvalidOperationException(_qcc.TorUnavailableReason);
            if (onion.Contains(':'))
            {
                string[] parts = onion.Split(':', 2);
                onion = parts[0];
                if (int.TryParse(parts[1], out int parsed)) port = parsed;
            }
            if (port is < 1 or > ushort.MaxValue) throw new InvalidDataException("Port must be between 1 and 65535.");
            await _qcc.ConnectTorAsync(onion, (ushort)port, _cts.Token).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage11(true)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/tor-newnym" && req.HttpMethod == "POST")
        {
            if (_qcc.TorManager == null) throw new InvalidOperationException(_qcc.TorUnavailableReason);
            await _qcc.TorManager.RequestNewCircuitsAsync(_cts.Token).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage11(true)).ConfigureAwait(false);
            return true;
        }

        if ((path == "/api/change-listener-port" || path == "/api/change-port") && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            int port = doc.RootElement.GetProperty("port").GetInt32();
            if (port is <= 0 or > ushort.MaxValue) throw new InvalidDataException("Invalid listener port.");
            bool success = _qcc.RebindListenerPort((ushort)port);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage24(success, _qcc.LocalDiscoveryPort), success ? 200 : 409).ConfigureAwait(false);
            return true;
        }

        return false;
    }
}
