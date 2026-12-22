using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

internal static class DiscoveryAnnouncementTests
{
    public static async Task RunAsync()
    {
        if (JsonSerializer.IsReflectionEnabledByDefault)
            throw new Exception("This regression must run with reflection disabled, like the release APK.");
        var root = Path.Combine(Path.GetTempPath(), "qp-discovery-json-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var sender = new QuicPunch.QuicPunch(appDataPath: Path.Combine(root, "sender"))
                { WanEnabled = false, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            await using var receiver = new QuicPunch.QuicPunch(appDataPath: Path.Combine(root, "receiver"))
                { WanEnabled = false, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            sender.CurrentPeer.Name = "Phone <release>";
            sender.CurrentPeer.Addresses = [IPAddress.Parse("198.51.100.31")];
            sender.CurrentPeer.PortArray = [45678];
            sender.CurrentPeer.WanCandidates = [new(IPAddress.Parse("93.184.216.34"), 45678)];
            sender.TorCurrentPeer.OnionAddress = new string('a', 56) + ".onion";
            sender.TorCurrentPeer.PortArray = [443];
            await receiver.StartAsync();
            receiver.Discovery.WanNostrDiscoveryEnabled = true;
            receiver.Discovery.TorNostrDiscoveryEnabled = true;
            foreach (bool tor in new[] { false, true })
            {
                var payload = tor ? sender.Discovery.GetTorNostrDiscoveryPayload() : sender.Discovery.GetWanNostrDiscoveryPayload();
                if (string.IsNullOrWhiteSpace(payload)) throw new Exception("Trimmed discovery announcement disappeared.");
                using var json = JsonDocument.Parse(payload);
                var peer = tor ? sender.TorCurrentPeer : sender.CurrentPeer;
                string token = json.RootElement.GetProperty(tor ? "tor" : "wan").GetString()!;
                byte[] key = Convert.FromBase64String(json.RootElement.GetProperty("certPubKey").GetString()!);
                byte[] signature = Convert.FromBase64String(json.RootElement.GetProperty("sig").GetString()!);
                if (json.RootElement.EnumerateObject().Count() != (tor ? 6 : 7) || !Guid.TryParseExact(json.RootElement.GetProperty("presence").GetString(), "N", out _) || json.RootElement.GetProperty("name").GetString() != peer.Name ||
                    !PqIdentity.Validate(key,tor ? 2 : 1,peer.CertHash,out _) ||
                    !PqIdentity.Verify(key, Utilities.DiscoveryStatement(token,
                        (tor ? sender.TorCertManager : sender.CertManager).NostrPublicKeyHex,
                        json.RootElement.GetProperty("presence").GetString(),peer.Name,tor,
                        tor ? json.RootElement.GetProperty("issued").GetInt64() : json.RootElement.GetProperty("route").GetProperty("revision").GetInt64(),
                        tor ? null : json.RootElement.GetProperty("mail").GetString()),signature))
                    throw new Exception("Announcement changed its wire contract or lost its authenticated identity.");
                if (tor) receiver.Discovery.OnTorNostrEventDiscovered(sender.TorCertManager.NostrPublicKeyHex, payload);
                else receiver.Discovery.OnWanNostrEventDiscovered(sender.CertManager.NostrPublicKeyHex, payload);
                if (!receiver.Discovery.DiscoveredPeers.TryGetValue(Convert.ToHexString(peer.CertHash), out var discovered) ||
                    !discovered.IsCertVerified || discovered.Name != peer.Name)
                    throw new Exception("A release announcement was not discovered and verified by the other node.");

                receiver.PeerStore!.AddOrUpdate(token, autoConnect: false);
                using var active = Utilities.DecodeEndpointToken(token);
                active.Addresses = [IPAddress.Parse("198.51.100.99")];
                active.PortArray = [12345];
                active.PreferredPort = 12345;
                if (tor) active.OnionAddress = new string('b', 56) + ".onion";
                receiver.PeerStore.AddOrUpdate(active, autoConnect: false);
                receiver.AvailablePeers[active.Id] = active;
                // The exact same announcement is already inside the candidate cooldown.
                if (tor) receiver.Discovery.OnTorNostrEventDiscovered(sender.TorCertManager.NostrPublicKeyHex, payload);
                else receiver.Discovery.OnWanNostrEventDiscovered(sender.CertManager.NostrPublicKeyHex, payload);
                if (!active.PortArray.SequenceEqual(peer.PortArray) || active.PreferredPort != peer.PreferredPort ||
                    !receiver.PeerStore.TryGet(peer.CertHash, out var refreshed) || refreshed!.PreferredPort != peer.PreferredPort || (tor
                    ? active.OnionAddress != peer.OnionAddress
                    : !active.Addresses.SequenceEqual(peer.Addresses)))
                    throw new Exception("Candidate cooldown prevented a verified connection-target refresh.");

                // Signed address changes update saved contacts without granting trust or auto-connect.
                receiver.PeerStore.SetTrusted(peer.CertHash, false);
                peer.PortArray = [54321];
                if (tor) peer.OnionAddress = new string('c', 56) + ".onion";
                else
                {
                    peer.Addresses = [IPAddress.Parse("198.51.100.42")];
                    peer.WanCandidates = [new(IPAddress.Parse("93.184.216.41"), 54321), new(IPAddress.Parse("93.184.216.42"), 12000)];
                }
                sender.InvalidateTokenCache();
                var changedPayload = tor ? sender.Discovery.GetTorNostrDiscoveryPayload() : sender.Discovery.GetWanNostrDiscoveryPayload();
                if (tor) receiver.Discovery.OnTorNostrEventDiscovered(sender.TorCertManager.NostrPublicKeyHex, changedPayload!);
                else receiver.Discovery.OnWanNostrEventDiscovered(sender.CertManager.NostrPublicKeyHex, changedPayload!);
                if (!receiver.PeerStore.TryGet(peer.CertHash, out var saved) || saved == null || saved.Trusted || saved.AutoConnect ||
                    !saved.PortArray.SequenceEqual(peer.PortArray) || !active.PortArray.SequenceEqual(peer.PortArray) || (tor
                        ? saved.OnionAddress != peer.OnionAddress || active.OnionAddress != peer.OnionAddress
                        : !saved.Addresses.SequenceEqual(peer.Addresses) || !active.Addresses.SequenceEqual(peer.Addresses)))
                    throw new Exception("Verified endpoint refresh lost the saved/active address or changed contact permissions.");
                using var reloaded = PeerStore.OpenProfile(Path.Combine(root, "receiver"), watch: false);
                if (!reloaded.TryGet(peer.CertHash, out var persisted) || persisted == null ||
                    !persisted.PortArray.SequenceEqual(peer.PortArray) || persisted.Trusted || persisted.AutoConnect)
                    throw new Exception("Verified endpoint refresh was not persisted with its existing permissions.");

                if (!tor)
                {
                    long oldRevision = json.RootElement.GetProperty("route").GetProperty("revision").GetInt64();
                    receiver.Discovery.OnWanNostrEventDiscovered(sender.CertManager.NostrPublicKeyHex, payload);
                    receiver.Discovery.OnWanNostrEventDiscovered(sender.CertManager.NostrPublicKeyHex,
                        changedPayload!.Replace("93.184.216.42:12000", "93.184.216.42:54321", StringComparison.Ordinal));
                    if (persisted.WanRouteRevision <= oldRevision ||
                        !(persisted.WanCandidates ?? []).SequenceEqual(peer.WanCandidates!) ||
                        !(active.WanCandidates ?? []).SequenceEqual(peer.WanCandidates!) ||
                        !active.PortArray.SequenceEqual(peer.PortArray))
                        throw new Exception("An old or tampered route replaced the current exact pairs.");

                    await using var restarted = new QuicPunch.QuicPunch(appDataPath: Path.Combine(root, "sender"))
                        { WanEnabled = false, EnableUpnp = false };
                    restarted.CurrentPeer.Addresses = peer.Addresses;
                    restarted.CurrentPeer.PortArray = peer.PortArray;
                    restarted.CurrentPeer.WanCandidates = peer.WanCandidates;
                    using var restartJson = JsonDocument.Parse(restarted.Discovery.GetWanNostrDiscoveryPayload()!);
                    if (restartJson.RootElement.GetProperty("route").GetProperty("revision").GetInt64() <= persisted.WanRouteRevision)
                        throw new Exception("Sender restart did not advance its announcement revision.");
                }

                // Neither a bad certificate signature nor an unsigned token may overwrite these endpoints.
                peer.PortArray = [11111]; sender.InvalidateTokenCache();
                string spoofed = (tor ? sender.GetTorToken() : sender.GetWanToken()) ?? throw new Exception("Missing spoofing test token.");
                if (tor) {
                    receiver.Discovery.ProcessTorNostrEndpointToken(spoofed, certPubKey: key, signature: signature);
                    receiver.Discovery.ProcessTorNostrEndpointToken(spoofed);
                } else {
                    receiver.Discovery.ProcessWanNostrEndpointToken(spoofed, certPubKey: key, signature: signature);
                    receiver.Discovery.ProcessWanNostrEndpointToken(spoofed);
                }
                if (!active.PortArray.SequenceEqual(new ushort[] {54321}) ||
                    !receiver.PeerStore.TryGet(peer.CertHash, out saved) || !saved!.PortArray.SequenceEqual(active.PortArray))
                    throw new Exception("Unauthenticated discovery changed saved or active endpoints.");

                var manualAddresses = tor ? new[] { IPAddress.Loopback } : [IPAddress.Parse("198.51.100.55"), IPAddress.Parse("2001:db8::55")];
                string? manualOnion = tor ? new string('d', 56) + ".onion" : null;
                void EditEndpoints(bool locked) => receiver.PeerStore.AddOrUpdate(manualAddresses, [24000, 24002],
                    peer.CertHash, saved.Name, manualOnion, autoConnect: false, peer.NetworkType,
                    continuousWanSearch: false, portMode: PortMode.Range, lockEndpoints: locked);
                void Announce()
                {
                    if (tor) receiver.Discovery.OnTorNostrEventDiscovered(sender.TorCertManager.NostrPublicKeyHex, sender.Discovery.GetTorNostrDiscoveryPayload()!);
                    else receiver.Discovery.OnWanNostrEventDiscovered(sender.CertManager.NostrPublicKeyHex, sender.Discovery.GetWanNostrDiscoveryPayload()!);
                }

                EditEndpoints(true);
                Announce();
                receiver.PeerStore.RecordConnection(peer.CertHash, IPAddress.Parse("198.51.100.99"));
                reloaded.Load();
                if (!reloaded.TryGet(peer.CertHash, out var lockedPeer) || lockedPeer is not { LockEndpoints: true } ||
                    !lockedPeer.Addresses.SequenceEqual(manualAddresses) || lockedPeer.OnionAddress != manualOnion ||
                    !lockedPeer.PortArray.SequenceEqual(new ushort[] {24000, 24002}) || lockedPeer.ConnectionFlags.PortMode != PortMode.Range ||
                    lockedPeer.PreferredPort != 0 || lockedPeer.WanCandidates is { Length: > 0 } ||
                    lockedPeer.LastKnownIp != saved.LastKnownIp || !active.PortArray.SequenceEqual(peer.PortArray))
                    throw new Exception("Locked endpoints did not survive a verified discovery update, connection history and reload.");

                EditEndpoints(false);
                Announce();
                if (!receiver.PeerStore.TryGet(peer.CertHash, out var unlockedPeer) || unlockedPeer is not { LockEndpoints: false } ||
                    !unlockedPeer.PortArray.SequenceEqual(peer.PortArray) ||
                    (tor ? unlockedPeer.OnionAddress != peer.OnionAddress : !unlockedPeer.Addresses.SequenceEqual(peer.Addresses)))
                    throw new Exception("Unlocking did not resume automatic address updates.");
                receiver.AvailablePeers.TryRemove(active.Id, out _);
            }
            Console.WriteLine("[OK] WAN/Tor announcements authenticate with JSON reflection disabled; endpoint refresh bypasses cooldown, persists without granting trust, and rejects unsigned/invalid updates.");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
