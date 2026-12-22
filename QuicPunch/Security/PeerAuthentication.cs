using System.Buffers.Binary;
using System.Security.Cryptography;
using QuicPunch.Helpers;

namespace QuicPunch;

internal sealed record AuthorizedPeer(string RootPin, string DeviceDigest, int DeviceGeneration, byte Scope,
    Guid Attempt, bool IsServer, string RoleAgreement, int PolicyVersion, bool MigrationAllowed=false, long Revision=0, Guid Parent=default,
    bool ServerReachable=false);

internal sealed record PeerAuthentication(Guid Attempt, byte[]? Password, byte[] Group, byte[]? ExpectedDevice,
    Func<bool>? StillAllowed = null, Func<bool>? RememberPeer = null, RouteAgreement? Agreement=null)
{
    internal static PeerAuthentication Direct { get; } = new(Guid.Empty, null, [], null);

    // All variable inputs to the signed message have fixed-size canonical digests.
    // Roles refer to this connection, independently of the caller of ConnectPeer.
    internal static byte[] Transcript(bool server, byte scope, Guid attempt, byte[] binding, byte[] group,
        byte[] client, byte[] listener, byte[] clientNonce, byte[] serverNonce)
    {
        if (binding.Length != 32 || clientNonce.Length != 32 || serverNonce.Length != 32 ||
            group.Length is not (0 or 48) || scope is not (1 or 2))
            throw new CryptographicException("Invalid channel binding inputs.");
        byte[] id = new byte[16];
        attempt.TryWriteBytes(id, bigEndian: true, out _);
        return [.. "QuicNet/auth/v2\0quicnet/2\0roles/1\0"u8, 0x11, 0xec, scope, server ? (byte)1 : (byte)0,
            .. id, .. binding, .. Sha3Crypto.Hash384(group), .. Sha3Crypto.Hash384(client),
            .. Sha3Crypto.Hash384(listener), .. clientNonce, .. serverNonce];
    }

    internal async Task<(AuthorizedPeer Peer, byte[] Device)> AuthenticateAsync(IQuicStreamTransport lane, bool server, PqIdentity local,
        byte[] tlsRemote, byte[] expectedPin, byte[] binding, CancellationToken token)
    {
        if (lane.Type != QuicStreamType.Bidirectional || lane.Id != 0 ||
            !PqIdentity.Validate(tlsRemote,local.Scope+2,expectedPin,out int tlsGeneration) ||
            !local.Accepts(local.Pin,local.Certificate) || StillAllowed?.Invoke() == false)
            throw new CryptographicException("Invalid TLS delegation.");

        var stream = lane.Stream;
        byte[] size = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(size,checked((ushort)local.Certificate.Length));
        await stream.WriteAsync(size,token).ConfigureAwait(false);
        await stream.WriteAsync(local.Certificate,token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(size,token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadUInt16BigEndian(size);
        if (length is 0 or > PqIdentity.MaxCertificate) throw new InvalidDataException("Device delegation length.");
        byte[] remote = new byte[length];
        await stream.ReadExactlyAsync(remote,token).ConfigureAwait(false);
        if (!local.Accepts(expectedPin,remote) || !PqIdentity.Validate(remote,local.Scope,expectedPin,out int generation) ||
            generation != tlsGeneration || PqIdentity.DeviceId(remote).AsSpan().SequenceEqual(PqIdentity.DeviceId(tlsRemote)) ||
            (ExpectedDevice != null && !CryptographicOperations.FixedTimeEquals(ExpectedDevice, remote)))
            throw new CryptographicException("Mismatched or revoked signing device.");
        byte[] mine = RandomNumberGenerator.GetBytes(32);
        byte[] theirs = new byte[32];
        await stream.WriteAsync(mine, token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(theirs, token).ConfigureAwait(false);
        byte[] Proof(bool signerIsServer) => [.. Transcript(signerIsServer,local.Scope,Attempt,binding,Group,
            server ? remote : local.Certificate, server ? local.Certificate : remote,
            server ? theirs : mine, server ? mine : theirs),
            .. (Agreement?.Digest ?? Array.Empty<byte>()),
            .. Sha3Crypto.Hash384(server ? tlsRemote : local.TlsCertificate),
            .. Sha3Crypto.Hash384(server ? local.TlsCertificate : tlsRemote)];

        byte[] sign = Proof(server), verify = Proof(!server);
        try
        {
            await stream.WriteAsync(local.Sign(sign),token).ConfigureAwait(false);
            byte[] signature = new byte[PqIdentity.SignatureBytes];
            await stream.ReadExactlyAsync(signature,token).ConfigureAwait(false);
            if (!PqIdentity.Verify(remote,verify,signature)) throw new CryptographicException("Invalid channel proof.");

            // Do not release a password proof until after mutual device authentication.
            byte[] sent = Password == null ? new byte[32] : Sha3Crypto.Hmac256(Password,sign);
            byte[] expected = Password == null ? new byte[32] : Sha3Crypto.Hmac256(Password,verify);
            byte[] received = new byte[32];
            try
            {
                await stream.WriteAsync(sent,token).ConfigureAwait(false);
                await stream.ReadExactlyAsync(received,token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(received,expected) || StillAllowed?.Invoke() == false)
                    throw new CryptographicException("Session authorization denied.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(sent);
                CryptographicOperations.ZeroMemory(expected);
                CryptographicOperations.ZeroMemory(received);
            }
            byte[] list = local.PublishedRevocations();
            BinaryPrimitives.WriteUInt16BigEndian(size,checked((ushort)list.Length));
            await stream.WriteAsync(size,token).ConfigureAwait(false);
            if (list.Length != 0) await stream.WriteAsync(list,token).ConfigureAwait(false);
            await stream.ReadExactlyAsync(size,token).ConfigureAwait(false);
            int bytes = BinaryPrimitives.ReadUInt16BigEndian(size);
            if (bytes > 16384) throw new InvalidDataException("Revocation list too large.");
            if (bytes != 0)
            {
                byte[] listFromPeer = new byte[bytes];
                await stream.ReadExactlyAsync(listFromPeer,token).ConfigureAwait(false);
                local.ApplyRevocations(expectedPin,remote,listFromPeer,allowDuplicate:true);
            }
            if (!local.Accepts(expectedPin,remote) || !local.Accepts(local.Pin,local.Certificate) ||
                StillAllowed?.Invoke()==false) throw new CryptographicException("Revocation during handshake.");
            // The listener supplies fresh random material inside the authenticated
            // stream. Neither the exporter nor the password enters the cache.
            if (local.Scope == 1)
            {
                byte[] secret = new byte[32];
                try
                {
                    if (server)
                    {
                        RandomNumberGenerator.Fill(secret);
                        await stream.WriteAsync(secret,token).ConfigureAwait(false);
                    }
                    else await stream.ReadExactlyAsync(secret,token).ConfigureAwait(false);
                    if (RememberPeer?.Invoke()==true) local.Remember(expectedPin,remote,secret);
                }
                finally { CryptographicOperations.ZeroMemory(secret); }
            }
            await stream.WriteAsync(new byte[] { 2 },token).ConfigureAwait(false);
            lane.CompleteWrites();
            byte[] finish = new byte[1];
            await stream.ReadExactlyAsync(finish,token).ConfigureAwait(false);
            if (finish[0] != 2 || await stream.ReadAsync(finish,token).ConfigureAwait(false) != 0 ||
                StillAllowed?.Invoke() == false) throw new CryptographicException("Missing session confirmation.");
            await lane.WritesClosed.WaitAsync(token).ConfigureAwait(false);
            return (new AuthorizedPeer(Convert.ToHexString(expectedPin),Convert.ToHexString(Sha3Crypto.Hash384(remote)),
                generation,local.Scope,Attempt,server,Agreement==null ? "roles/1" : Convert.ToHexString(Agreement.Digest),
                2,Agreement?.Migratable==true,Agreement?.Revision ?? 0,Agreement?.Parent ?? Guid.Empty,Agreement?.ServerReachable==true),remote);
        }
        finally { CryptographicOperations.ZeroMemory(sign); CryptographicOperations.ZeroMemory(verify); }
    }
}
