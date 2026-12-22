using System.Buffers.Binary;
using System.IO.Hashing;
using System.Net;
using QuicPunch.Helpers;

namespace QuicPunch;

public partial class QuicPunch
{
    private const string LocalInvitationPrefix = "qlan1.";

    public static bool IsLocalInvitation(string token) => token.StartsWith(LocalInvitationPrefix, StringComparison.Ordinal);

    public (string Address, string Code)[] GetLocalInvitationCodes()
    {
        int port = LocalBoundPort;
        if (!IsWanStarted || port is <= 0 or > ushort.MaxValue) return [];
        return Discovery.GetLocalInvitationAddresses().Select(address =>
        {
            byte[] ip = address.GetAddressBytes();
            byte[] payload = new byte[32 + 2 + ip.Length];
            CurrentPeer.CertHash.CopyTo(payload, 0);
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(32), (ushort)port);
            ip.CopyTo(payload, 34);
            return (address.ToString(), LocalInvitationPrefix + Convert.ToBase64String(payload));
        }).ToArray();
    }

    private async Task<byte[]> FindPeerFromLocalInvitationAsync(string token, CancellationToken cancellationToken)
    {
        EnsureStarted();
        if (!IsWanStarted) throw new InvalidOperationException("Activa la conexión directa para usar una invitación local.");
        // The code pins the expected identity. Local interface indices belong
        // to the receiving machine and are derived from its current links.
        var payload = new byte[50];
        if (token.Length is not (58 or 74) ||
            !Convert.TryFromBase64Chars(token.AsSpan(LocalInvitationPrefix.Length), payload, out int length) ||
            length is not (38 or 50))
            throw new InvalidDataException("El código de red local no es válido.");

        byte[] hash = payload[..32];
        Guid peerId = new(XxHash128.Hash(hash));
        if (peerId == CurrentPeer.Id) throw new InvalidDataException("Este código pertenece a este dispositivo.");
        var address = new IPAddress(payload.AsSpan(34, length - 34));
        ushort port = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(32));
        if (port == 0 || IPAddress.IsLoopback(address) || !Utilities.IsValidPeerAddress(address) ||
            (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal))
            throw new InvalidDataException("La invitación no contiene un destino de red local válido.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, TransportLifetime(TransportType.Wan));
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var routes = Discovery.ResolveLocalInvitation(new IPEndPoint(address, port));
                if (routes.Length == 0) throw new InvalidOperationException("Este dispositivo no tiene un enlace compatible con la invitación local.");
                TryGetPeerByCertHash(hash, out var peer);
                foreach (var target in routes)
                {
                    if (peer != null && Equals(peer.ActiveEndPoint, target) && ReadLanClock(peer, target) != null)
                        return hash;
                    ProbeLanControl(peerId, hash, target, peer?.HasCertificate == true ? peer : null);
                }
                await Task.Delay(100, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && IsWanStarted)
        {
            throw new IOException("El contacto no respondió a la invitación en la red local.");
        }
    }
}
