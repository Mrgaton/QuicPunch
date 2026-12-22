using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace QuicPunch.Helpers
{
    // Compact endpoint tokens shared in invitations: encoding, decoding and signed statements.
    public static partial class Utilities
    {
        private const int MaxEndpointTokenAddresses = 32;
        private const int EndpointTokenCertificateHashLength = 32;
        private const int MaxEndpointTokenBytes = 4096;

        public static string EncodeEndpointToken(PeerInfo p)
        {
            if (p == null)
                throw new ArgumentNullException(nameof(p), "PeerInfo cannot be null when encoding endpoint token.");

            if (p.ConnectionFlags.IsTor || p.NetworkType == QuicPunch.NetworkType.Tor)
            {
                if (string.IsNullOrWhiteSpace(p.OnionAddress))
                    throw new ArgumentException("OnionAddress cannot be null or empty for Tor network type.", nameof(p));

                if (!p.TryGetCertificateHash(out var torCertHash) || torCertHash.Length != EndpointTokenCertificateHashLength)
                    throw new ArgumentException("Peer certificate hash must be exactly 32 bytes.", nameof(p));

                int torPort = p.PortArray?.Length > 0 ? p.PortArray[0] : 443;
                if (torPort is < 1 or > 65535)
                    throw new ArgumentOutOfRangeException(nameof(p), "Tor port must be in the range 1..65535.");

                Span<byte> tokenBytes = stackalloc byte[TorTokenBinaryLength];
                tokenBytes[0] = 0x7e; // v2 onion, reserved mode 3

                if (!TryBase32Decode(p.OnionAddress.AsSpan(), tokenBytes.Slice(1, 35), out int decodedLen) || decodedLen != 35)
                    throw new ArgumentException($"Invalid Tor v3 onion address '{p.OnionAddress}': expected 35 decoded bytes (56 base32 characters).", nameof(p));

                BinaryPrimitives.WriteUInt16LittleEndian(tokenBytes.Slice(36, 2), (ushort)torPort);
                torCertHash.CopyTo(tokenBytes.Slice(38, EndpointTokenCertificateHashLength));

                return Base64Url.EncodeToString(tokenBytes);
            }

            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);

            var rawAddresses = p.Addresses ?? Array.Empty<IPAddress>();
            var addresses = rawAddresses.Length > 0
                ? rawAddresses.Select(EndpointAddressCodec.Normalize).Where(EndpointAddressCodec.CanAdvertise).Distinct().Take(MaxEndpointTokenAddresses).ToList()
                : GetValidLocalIPAddresses().Take(MaxEndpointTokenAddresses).ToList();

            if (addresses.Count == 0)
                throw new InvalidOperationException("Peer has no valid IP address to publish in an endpoint token.");

            ushort[] portArray = PortAdvertisementCodec.Normalize(p.PortArray);

            if (portArray.Length == 0)
                throw new InvalidOperationException("Peer endpoint token requires at least one valid port.");

            PortMode normalizedMode = PortAdvertisementCodec.ResolveMode(portArray, p.ConnectionFlags.PortMode);
            portArray = PortAdvertisementCodec.NormalizeForMode(portArray, normalizedMode);
            p.PortArray = portArray;
            bool extended = addresses.Any(a => a.AddressFamily == AddressFamily.InterNetworkV6);
            bool multipleAddresses = addresses.Count > 1 || extended;
            p.ConnectionFlags.MultipleIps = multipleAddresses;
            p.ConnectionFlags.PortMode = normalizedMode;

            bool hasHostPort = p.PreferredPort > 0;
            // Mode 3 was reserved. The remaining fields encode all 12 WAN layouts.
            w.Write((byte)(6 | (multipleAddresses ? 1 : 0) | (hasHostPort ? 8 : 0) | ((int)normalizedMode << 4)));

            if (multipleAddresses)
            {
                w.Write((byte)(addresses.Count | (extended ? 128 : 0)));
                foreach (IPAddress address in addresses)
                    EndpointAddressCodec.Write(w, address, extended);
            }
            else
            {
                w.Write(addresses[0].GetAddressBytes());
            }

            switch (normalizedMode)
            {
                case PortMode.Single:
                    w.Write((ushort)portArray[0]);
                    break;
                case PortMode.Multiple:
                    if (portArray.Length > PortAdvertisementCodec.MaxExplicitPorts)
                        throw new InvalidOperationException($"Too many ports ({portArray.Length}) for Multiple port mode. Maximum is {PortAdvertisementCodec.MaxExplicitPorts}.");
                    w.Write((byte)portArray.Length);
                    foreach (ushort port in portArray)
                        w.Write((ushort)port);
                    break;
                case PortMode.Range:
                    w.Write((ushort)portArray.Min());
                    w.Write((ushort)portArray.Max());
                    break;
            }

            if (!p.TryGetCertificateHash(out var certHash) || certHash.Length != EndpointTokenCertificateHashLength)
                throw new ArgumentException("Peer certificate hash must be exactly 32 bytes.", nameof(p));

            if (hasHostPort) w.Write(p.PreferredPort);
            w.Write(certHash);

            return Base64Url.EncodeToString(ms.ToArray());
        }

        public static PeerInfo DecodeEndpointToken(string t)
        {
            if (string.IsNullOrWhiteSpace(t))
                throw new ArgumentNullException(nameof(t), "Token cannot be null or empty.");

            t = t.Trim();

            if (t.Contains("protred?uri=", StringComparison.OrdinalIgnoreCase))
            {
                var uriParam = t.Substring(t.IndexOf("protred?uri=", StringComparison.OrdinalIgnoreCase) + 12);
                t = System.Web.HttpUtility.UrlDecode(System.Web.HttpUtility.UrlDecode(uriParam));
            }

            if (t.StartsWith("qp://", StringComparison.OrdinalIgnoreCase))
                t = t.Substring(5);
            else if (t.StartsWith("QPHP://", StringComparison.OrdinalIgnoreCase))
                t = t.Substring(7);
            else if (t.Contains("://"))
                t = t.Substring(t.IndexOf("://") + 3);

            t = t.Trim('/');

            if (t.EndsWith(".onion", StringComparison.OrdinalIgnoreCase) || t.Contains(".onion:"))
            {
                var onionPeer = new PeerInfo
                {
                    NetworkType = QuicPunch.NetworkType.Tor,
                    ConnectionFlags = new ConnectionFlags { IsTor = true }
                };
                var parts = t.Split(':');
                onionPeer.OnionAddress = parts[0];
                ushort port = 443;
                if (parts.Length > 1 && ushort.TryParse(parts[1], out ushort parsedPort)) port = parsedPort;
                if (port is < 1 or > 65535)
                    throw new InvalidDataException("Tor endpoint port must be in the range 1..65535.");
                onionPeer.PortArray = [port];
                return onionPeer;
            }

            byte[] rawToken = Base64Url.DecodeFromChars(t);
            if (rawToken.Length == 0 || rawToken.Length > MaxEndpointTokenBytes)
                throw new InvalidDataException($"Endpoint token size is invalid ({rawToken.Length} bytes).");

            byte layout = rawToken[0];
            bool isTor = layout == 0x7e;
            if (!isTor && ((layout & 0xc6) != 6 || (layout >> 4) > 2))
                throw new InvalidDataException("This invitation needs an updated QuicNet v2 token.");
            var flags = new ConnectionFlags {
                ExternalPortMayDiffer = !isTor && (layout >> 4) != 0,
                IsTor = isTor, MultipleIps = (layout & 1) != 0,
                HasHostPort = (layout & 8) != 0, PortMode = (PortMode)((layout >> 4) & 3)
            };
            if (isTor)
            {
                if (rawToken.Length != TorTokenBinaryLength)
                    throw new InvalidDataException($"Invalid Tor endpoint token size: expected {TorTokenBinaryLength} bytes, got {rawToken.Length}.");

                ReadOnlySpan<byte> span = rawToken.AsSpan();
                var torPeer = new PeerInfo
                {
                    NetworkType = QuicPunch.NetworkType.Tor,
                    ConnectionFlags = new ConnectionFlags { IsTor = true }
                };

                ReadOnlySpan<byte> rawOnion = span.Slice(1, 35);
                torPeer.OnionAddress = Base32Encode(rawOnion).ToLowerInvariant() + ".onion";

                ushort port = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(36, 2));
                if (port == 0)
                    throw new InvalidDataException("Tor endpoint token contains port 0.");
                torPeer.PortArray = [port];

                byte[] torHash = span.Slice(38, EndpointTokenCertificateHashLength).ToArray();
                torPeer.SetCertificateHash(torHash);

                return torPeer;
            }

            return DecodeModernWanEndpointToken(rawToken, flags);
        }

        private static PeerInfo DecodeModernWanEndpointToken(ReadOnlySpan<byte> span, ConnectionFlags flags)
        {
            const int MinWanTokenLength = 1 + 4 + 2 + EndpointTokenCertificateHashLength;
            if (span.Length < MinWanTokenLength)
                throw new InvalidDataException($"WAN endpoint token size is too short ({span.Length} < {MinWanTokenLength} bytes).");

            var peer = new PeerInfo
            {
                ConnectionFlags = flags,
                NetworkType = QuicPunch.NetworkType.Static
            };

            try
            {
                int offset = 1;

                var allAddresses = new List<IPAddress>();
                int header = flags.MultipleIps ? span[offset++] : 1;
                bool extended = (header & 128) != 0;
                int addressCount = header & 127;

                if (addressCount is < 1 or > MaxEndpointTokenAddresses)
                    throw new InvalidDataException($"Token address count exceeds maximum allowed ({addressCount}).");

                for (int i = 0; i < addressCount; i++)
                {
                    if (offset >= span.Length) throw new InvalidDataException("Truncated address length.");
                    int length = extended ? span[offset++] : 4;
                    if (length is not (4 or 16) || offset + length > span.Length)
                        throw new InvalidDataException("Truncated or invalid peer address in endpoint token.");
                    var ip = EndpointAddressCodec.Normalize(new IPAddress(span.Slice(offset, length)));
                    offset += length;

                    if (!IsValidPeerAddress(ip))
                        throw new InvalidDataException($"Invalid, reserved or dangerous peer address '{ip}'.");

                    if (!allAddresses.Contains(ip))
                        allAddresses.Add(ip);
                }

                switch (flags.PortMode)
                {
                    case PortMode.Single:
                        if (offset + 2 > span.Length)
                            throw new InvalidDataException("Truncated port in endpoint token.");
                        peer.PortArray = [BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset, 2))];
                        offset += 2;
                        break;

                    case PortMode.Range:
                        if (offset + 4 > span.Length)
                            throw new InvalidDataException("Truncated port range in endpoint token.");
                        var minPort = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset, 2));
                        offset += 2;
                        var maxPort = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset, 2));
                        offset += 2;
                        if (minPort == 0 || minPort > maxPort)
                            throw new InvalidDataException("Invalid port range in endpoint token.");
                        peer.PortArray = [minPort, maxPort];
                        if (flags.UsesStructuredPorts)
                        {
                            if (offset + 2 > span.Length)
                                throw new InvalidDataException("Truncated preferred port in endpoint token.");
                            peer.PreferredPort = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset, 2));
                            offset += 2;
                            if (peer.PreferredPort == 0)
                                throw new InvalidDataException("Endpoint token contains preferred port 0.");
                        }
                        break;

                    case PortMode.Multiple:
                        if (offset + 1 > span.Length)
                            throw new InvalidDataException("Truncated port count in endpoint token.");
                        int portCount = span[offset++];
                        if (portCount is < 2 or > PortAdvertisementCodec.MaxExplicitPorts)
                            throw new InvalidDataException($"Endpoint token contains invalid explicit port count {portCount}.");
                        if (offset + (portCount * 2) > span.Length)
                            throw new InvalidDataException("Truncated port array in endpoint token.");

                        ushort[] ports = new ushort[portCount];
                        for (int i = 0; i < portCount; i++)
                        {
                            ports[i] = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset, 2));
                            offset += 2;
                        }
                        if (ports.Any(static port => port == 0) || ports.Distinct().Count() != ports.Length)
                            throw new InvalidDataException("Endpoint token contains invalid or duplicate ports.");
                        peer.PortArray = PortAdvertisementCodec.Normalize(ports);
                        break;

                    default:
                        throw new InvalidDataException("Invalid port mode in endpoint token.");
                }

                if (flags.HasHostPort)
                {
                    if (offset + 2 > span.Length) throw new InvalidDataException("Truncated host port in endpoint token.");
                    peer.PreferredPort = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset, 2));
                    offset += 2;
                    if (peer.PreferredPort == 0) throw new InvalidDataException("Endpoint token contains host port 0.");
                }

                bool hasValidPorts = peer.PortArray is { Length: > 0 } && peer.PortArray.All(static port => port > 0);

                if (!hasValidPorts)
                    throw new InvalidDataException("Endpoint token contains an invalid port configuration.");

                if (offset + EndpointTokenCertificateHashLength != span.Length)
                    throw new InvalidDataException("Endpoint token format mismatch or contains unexpected trailing data.");

                byte[] certHash = span.Slice(offset, EndpointTokenCertificateHashLength).ToArray();
                offset += EndpointTokenCertificateHashLength;

                peer.SetCertificateHash(certHash);
                peer.Addresses = allAddresses.ToArray();
                if (flags.HasHostPort && peer.PortArray.Any(port => port != peer.PreferredPort))
                    peer.ConnectionFlags.ExternalPortMayDiffer = true;
                peer.NetworkType = GetNetworkType(peer.ConnectionFlags);
                return peer;
            }
            catch
            {
                peer.Dispose();
                throw;
            }
        }

        internal static byte[] DiscoveryStatement(string token, string? author, string? presence, string? name, bool tor, long issued = 0, string? mail = null)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8);
            writer.Write("QuicNet/discovery/v2");
            writer.Write(tor);
            writer.Write(token);
            writer.Write(author?.ToLowerInvariant() ?? "");
            writer.Write(presence ?? "");
            writer.Write(name ?? "");
            writer.Write(issued);
            writer.Write(mail ?? "");
            return stream.ToArray();
        }

        public static byte[] SignToken(string token, CertManager signer, string? author = null)
        {
            using var peer = DecodeEndpointToken(token);
            bool tor = peer.NetworkType == QuicPunch.NetworkType.Tor;
            if (signer.Device.Scope != (tor ? 2 : 1) || !CryptographicOperations.FixedTimeEquals(peer.CertHash,signer.Device.Pin))
                throw new CryptographicException("Invitation does not match the signing identity.");
            return signer.Device.Sign(DiscoveryStatement(token,author,null,null,tor));
        }

        public static bool TryVerifyTokenCertificate(string token, ReadOnlySpan<byte> certPublicKey, ReadOnlySpan<byte> signature, out byte[]? certHash, string? author = null)
        {
            certHash = null;
            if (string.IsNullOrWhiteSpace(token) || certPublicKey.IsEmpty || signature.IsEmpty)
                return false;

            try
            {
                using var decodedPeer = DecodeEndpointToken(token);
                if (!decodedPeer.TryGetCertificateHash(out var expectedHash))
                    return false;

                bool tor = decodedPeer.NetworkType == QuicPunch.NetworkType.Tor;
                byte[] der = certPublicKey.ToArray();
                if (!PqIdentity.Validate(der,tor ? 2 : 1,expectedHash,out _) ||
                    !PqIdentity.Verify(der,DiscoveryStatement(token,author,null,null,tor),signature.ToArray())) return false;
                certHash = expectedHash;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
