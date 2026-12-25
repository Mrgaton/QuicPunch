using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicNet.WebUi.Modules;

// Saved contacts: profile, trust, automatic permissions and removal.
internal sealed partial class PeerApiModule
{
    private async Task<bool> HandleSavedPeersRouteAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (path == "/api/peer/profile" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            byte[] hash = WebUiContext.ParseCertHash(doc.RootElement.GetProperty("certHash").GetString() ?? "");
            string value = doc.RootElement.GetProperty("profile").GetString() ?? "";
            var profile = value switch { "friend" => PeerProfile.Friend, "administrator" => PeerProfile.Administrator,
                _ => throw new InvalidDataException("Unknown peer profile.") };
            // Quitar la protección exige un código; bajar a Amigo siempre está permitido.
            if (profile == PeerProfile.Administrator && _qcc.PeerStore?.TryGet(hash, out var current) == true &&
                current!.Profile == PeerProfile.ProtectedAdministrator)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "Este administrador ya está protegido con verificación en dos pasos."), 409).ConfigureAwait(false);
                return true;
            }
            if (_qcc.PeerStore?.SetProfile(hash, profile) != true)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "Guarda antes este contacto."), 404).ConfigureAwait(false);
                return true;
            }
            _voiceHandler.VirtualDevices.RefreshAuthorization(hash);
            WebUiServer.BroadcastStatusUpdate();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage4(true, value)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/peer/automatic-permission" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            byte[] certHash = WebUiContext.ParseCertHash(doc.RootElement.GetProperty("certHash").GetString() ?? "");
            string permission = doc.RootElement.GetProperty("permission").GetString() ?? "";
            bool allowed = doc.RootElement.GetProperty("allowed").GetBoolean();
            if (!PeerStore.SupportedAutomaticPermissions.Contains(permission)) throw new InvalidDataException("Unknown permission.");
            if (_qcc.PeerStore == null || !_qcc.PeerStore.TryGet(certHash, out _))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "Guarda este contacto antes de darle permisos automáticos."), 404).ConfigureAwait(false);
                return true;
            }
            _qcc.PeerStore.SetAutomaticPermission(certHash, permission, allowed);
            WebUiServer.BroadcastStatusUpdate();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage5(true, permission, allowed)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/peer/trust" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            if (!doc.RootElement.TryGetProperty("trust", out var trustEl) || trustEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Indica si confías en esta identidad.");
            bool trust = trustEl.GetBoolean();
            var certHash = ReviewIdentity(peerId);
            if (certHash == null || !doc.RootElement.TryGetProperty("certHash", out var pin) ||
                !string.Equals(pin.GetString(), Convert.ToBase64String(certHash), StringComparison.Ordinal))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "No se encuentra el contacto verificado."), 404).ConfigureAwait(false);
                return true;
            }

            if (trust)
            {
                _qcc.TrustPeer(certHash);
                WebUiServer.LogEvent("[TRUST] Contact identity trusted.");

            }
            else
            {
                // Declining trust acknowledges the identity without hiding or trusting the peer.
                string reviewedHash = Convert.ToBase64String(certHash);
                _preferences.Update(p => p.ReviewedUntrustedPeers = [.. p.ReviewedUntrustedPeers, reviewedHash]);
                _qcc.UntrustPeer(certHash);
                _voiceHandler.VirtualDevices.RefreshAuthorization(certHash);
                WebUiServer.LogEvent("[TRUST] Contact identity left untrusted.");
            }
            WebUiServer.BroadcastStatusUpdate();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage7(true, trust)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/save-peer" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            bool save = !doc.RootElement.TryGetProperty("save", out var saveEl) || saveEl.GetBoolean();
            bool autoConnect = !doc.RootElement.TryGetProperty("autoConnect", out var autoEl) || autoEl.GetBoolean();
            if (!_qcc.AvailablePeers.TryGetValue(peerId, out var peer) || !peer.TryGetCertificateHash(out var hash))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "No se encuentra el contacto."), 404).ConfigureAwait(false);
                return true;
            }
            if (save)
            {
                if (!_qcc.IsTrustedPeer(peer))
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "Marca el contacto como de confianza antes de guardarlo."), 403).ConfigureAwait(false);
                    return true;
                }
                bool saved = _qcc.SavePeer(peer, autoConnect);
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage9(saved, saved, autoConnect), saved ? 200 : 500).ConfigureAwait(false);
            }
            else
            {
                bool removed = _qcc.RemoveSavedPeer(hash);
                if (removed) _voiceHandler.VirtualDevices.RefreshAuthorization(hash);
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage10(removed, false), removed ? 200 : 404).ConfigureAwait(false);
            }
            return true;
        }

        if (path == "/api/saved-peer-update" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string certHashStr = doc.RootElement.GetProperty("certHash").GetString()?.Trim() ?? "";
            byte[] certHash = WebUiContext.ParseCertHash(certHashStr);
            if (certHash.Length != 32) throw new InvalidDataException("Certificate hash must be exactly 32 bytes.");

            string name = doc.RootElement.TryGetProperty("name", out var nEl) ? nEl.GetString()?.Trim() ?? "" : "";
            string onion = doc.RootElement.TryGetProperty("onionAddress", out var oEl) ? oEl.GetString()?.Trim() ?? "" : "";
            PortMode? portMode = doc.RootElement.TryGetProperty("portMode", out var mode) ? (mode.ValueKind == JsonValueKind.String ? mode.GetString() : null) switch
            {
                "Single" => PortMode.Single,
                "Multiple" => PortMode.Multiple,
                "Range" => PortMode.Range,
                _ => throw new InvalidDataException("Elige un puerto, una lista o un rango.")
            } : null;
            List<ushort> ports = new();
            if (doc.RootElement.TryGetProperty("ports", out var pEl))
            {
                if (pEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in pEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var pVal) && pVal >= 1 && pVal <= 65535)
                            ports.Add((ushort)pVal);
                        else if (portMode.HasValue)
                            throw new InvalidDataException("Usa puertos enteros del 1 al 65535.");
                    }
                }
                else if (pEl.ValueKind == JsonValueKind.String && !portMode.HasValue)
                {
                    var str = pEl.GetString() ?? "";
                    foreach (var part in str.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (part.Contains('-'))
                        {
                            var rangeParts = part.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                            if (rangeParts.Length == 2 && ushort.TryParse(rangeParts[0], out var start) && ushort.TryParse(rangeParts[1], out var end) && start >= 1 && end >= start)
                            {
                                for (int p = start; p <= end; p++) ports.Add((ushort)p);
                            }
                        }
                        else if (ushort.TryParse(part, out var singlePort) && singlePort >= 1)
                        {
                            ports.Add(singlePort);
                        }
                    }
                }
            }
            if (portMode switch
            {
                PortMode.Single => ports.Count != 1,
                PortMode.Multiple => ports.Distinct().Count() is < 2 or > PortAdvertisementCodec.MaxExplicitPorts,
                PortMode.Range => ports.Count != 2 || ports[0] >= ports[1],
                _ => false
            })
                throw new InvalidDataException($"Introduce un puerto, dos extremos en orden ascendente o una lista de 2 a {PortAdvertisementCodec.MaxExplicitPorts} puertos distintos, según el modo elegido.");
            ports = ports.Distinct().OrderBy(p => p).ToList();
            if (ports.Count == 0)
                ports.Add(443);

            bool autoConnect = !doc.RootElement.TryGetProperty("autoConnect", out var acEl) || acEl.GetBoolean();
            bool? continuousWanSearch = null;
            if (doc.RootElement.TryGetProperty("continuousWanSearch", out var continuous))
            {
                if (continuous.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("Indica si quieres activar la búsqueda continua para este contacto.");
                continuousWanSearch = continuous.GetBoolean();
            }
            bool? lockEndpoints = null;
            if (doc.RootElement.TryGetProperty("lockEndpoints", out var locked))
            {
                if (locked.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("Indica si quieres bloquear las direcciones y los puertos guardados.");
                lockEndpoints = locked.GetBoolean();
            }
            string netTypeStr = doc.RootElement.TryGetProperty("networkType", out var ntEl) ? ntEl.GetString() ?? "" : "";

            var addressesRaw = doc.RootElement.TryGetProperty("addresses", out var aEl) ? aEl.GetString() ?? "" : "";
            string? addressMode = null;
            if (doc.RootElement.TryGetProperty("addressMode", out var addressModeElement))
            {
                if (addressModeElement.ValueKind != JsonValueKind.String ||
                    (addressMode = addressModeElement.GetString()) is not ("Single" or "Multiple"))
                    throw new InvalidDataException("Elige una dirección IP o varias.");
            }
            var addresses = new List<IPAddress>();
            foreach (var literal in addressesRaw.Split(['\r', '\n', ',', ';', ' ', '\t'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IPAddress.TryParse(literal, out var ip) &&
                    (addressMode != null ? EndpointAddressCodec.CanAdvertise(ip) : Utilities.IsValidPeerAddress(ip)))
                {
                    if (addressMode != null) ip = EndpointAddressCodec.Normalize(ip);
                    if (!addresses.Contains(ip)) addresses.Add(ip);
                }
                else if (addressMode != null)
                    throw new InvalidDataException($"«{literal}» no es una dirección IP válida para guardar.");
            }
            if (string.IsNullOrEmpty(onion) && (addressMode switch
            {
                "Single" => addresses.Count != 1,
                "Multiple" => addresses.Count < 2,
                null => addresses.Count == 0,
                _ => true
            }))
                throw new InvalidDataException("Introduce el número de direcciones IP distintas que indica el modo elegido.");

            if (addresses.Count == 0 && !string.IsNullOrEmpty(onion))
            {
                addresses.Add(IPAddress.Loopback);
            }

            QuicPunch.QuicPunch.NetworkType networkType = !string.IsNullOrEmpty(onion)
                ? QuicPunch.QuicPunch.NetworkType.Tor
                : QuicPunch.QuicPunch.NetworkType.Static;

            if (_qcc.PeerStore == null)
                throw new InvalidOperationException("PeerStore is not initialized.");

            if (netTypeStr == "Tor" && string.IsNullOrWhiteSpace(onion))
                throw new InvalidDataException("Introduce la dirección .onion del contacto Tor.");
            if (_qcc.PeerStore.TryGet(certHash, out var existing) && existing != null &&
                (existing.NetworkType == QuicPunch.QuicPunch.NetworkType.Tor || !string.IsNullOrEmpty(existing.OnionAddress)) !=
                (networkType == QuicPunch.QuicPunch.NetworkType.Tor))
                throw new InvalidDataException("Usa el certificado de la otra red para añadir ese contacto por separado.");

            bool saved = _qcc.PeerStore.AddOrUpdate(
                addresses: addresses,
                portArray: ports.ToArray(),
                certificate: certHash,
                name: string.IsNullOrEmpty(name) ? null : name,
                onionAddress: string.IsNullOrEmpty(onion) ? null : onion,
                autoConnect: autoConnect,
                networkType: networkType,
                continuousWanSearch: networkType == QuicPunch.QuicPunch.NetworkType.Tor ? false : continuousWanSearch,
                portMode: portMode,
                lockEndpoints: lockEndpoints);

            WebUiServer.LogEvent($"[PEER STORE] Saved peer updated: {name} ({Convert.ToBase64String(certHash)})");
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage10(true, saved)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/toggle-saved-peer-autoconnect" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string certHashStr = doc.RootElement.GetProperty("certHash").GetString()?.Trim() ?? "";
            byte[] certHash = WebUiContext.ParseCertHash(certHashStr);
            bool autoConnect = doc.RootElement.GetProperty("autoConnect").GetBoolean();
            bool? continuousWanSearch = null;
            if (doc.RootElement.TryGetProperty("continuousWanSearch", out var continuous))
            {
                if (continuous.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("Indica si quieres activar la búsqueda continua para este contacto.");
                continuousWanSearch = continuous.GetBoolean();
            }

            if (_qcc.PeerStore == null) throw new InvalidOperationException("PeerStore is not initialized.");
            bool toggled = _qcc.PeerStore.ToggleAutoConnect(certHash, autoConnect, save: true,
                continuousWanSearch: continuousWanSearch);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage12(toggled, autoConnect)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/saved-peer-delete" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string certHashStr = doc.RootElement.GetProperty("certHash").GetString()?.Trim() ?? "";
            byte[] certHash = WebUiContext.ParseCertHash(certHashStr);

            bool removed = _qcc.RemoveSavedPeer(certHash);
            if (removed) _voiceHandler.VirtualDevices.RefreshAuthorization(certHash);
            WebUiServer.LogEvent($"[PEER STORE] Deleted saved peer with hash {Convert.ToBase64String(certHash)}");
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage13(true, removed)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/saved-peers-clear-offline" && req.HttpMethod == "POST")
        {
            if (_qcc.PeerStore == null) throw new InvalidOperationException("PeerStore is not initialized.");
            int removedCount = 0;
            // Without a list it only answers who would be removed. With it, nobody outside the list the user saw is touched.
            HashSet<string>? confirmed = null;
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("certHashes", out var hashes) && hashes.ValueKind == JsonValueKind.Array)
                confirmed = hashes.EnumerateArray().Select(hash => hash.GetString() ?? "").ToHashSet(StringComparer.Ordinal);
            var offline = new List<global::QuicNet.Serialization.OfflineSavedPeer>();
            foreach (var sp in _qcc.PeerStore.SavedPeers.ToList())
            {
                bool isOnline = _qcc.AvailablePeers.Values.Any(p =>
                    p.TryGetCertificateHash(out var hash) &&
                    CryptographicOperations.FixedTimeEquals(hash, sp.CertHash) &&
                    p.IsAvailableAndResponsive(TimeSpan.FromMinutes(1)));

                if (!isOnline && confirmed == null)
                    offline.Add(new(Convert.ToBase64String(sp.CertHash), string.IsNullOrWhiteSpace(sp.Name) ? "Contacto sin nombre" : sp.Name));
                else if (!isOnline && confirmed!.Contains(Convert.ToBase64String(sp.CertHash)))
                {
                    if (_qcc.RemoveSavedPeer(sp.CertHash))
                    {
                        _voiceHandler.VirtualDevices.RefreshAuthorization(sp.CertHash);
                        removedCount++;
                    }
                }
            }
            if (confirmed == null)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.OfflineSavedPeers(true, [.. offline])).ConfigureAwait(false);
                return true;
            }
            WebUiServer.LogEvent($"[PEER STORE] Cleared {removedCount} offline saved peer(s).");
            WebUiServer.BroadcastStatusUpdate();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage14(true, removedCount)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/save-all-peers" && req.HttpMethod == "POST")
        {
            int count = 0;
            foreach (var peer in _qcc.AvailablePeers.Values)
                if (_qcc.IsTrustedPeer(peer) && _qcc.TryGetPeerMultiplexer(peer.Id, out var mux) && mux != null && !mux.IsDisposed && _qcc.SavePeer(peer, true)) count++;
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage15(true, count)).ConfigureAwait(false);
            return true;
        }

        return false;
    }
}
