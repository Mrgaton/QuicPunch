using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using QuicNet.Serialization;
using QuicPunch.Helpers;

namespace QuicNet.Vpn;

internal sealed record SignedVpnZone(byte[] Payload, byte[] Signature, byte[] OwnerCertificate)
{
    internal static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(7);
    internal const int MaximumPayloadLength = 58 * 1024;
    private static ReadOnlySpan<byte> SignatureContext => "QuicNet VPN zone revision v1\0"u8;

    public static SignedVpnZone Issue(VpnZone zone, X509Certificate2 certificate, ECDsa key, DateTimeOffset now)
    {
        zone.Validate();
        CheckLifetime(zone, now);
        if (!VpnZone.SameIdentity(zone.Owner, CertificateIdentity(certificate)))
            throw new InvalidDataException("Solo el propietario puede firmar la configuración de una zona.");
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(zone, SharedJsonContext.Default.VpnZone);
        if (payload.Length > MaximumPayloadLength) throw new InvalidDataException("Configuración de zona demasiado grande.");
        return new(payload, Sha3Crypto.SignData(key, SignedBytes(payload)), certificate.RawData);
    }

    public VpnZone Verify(Guid expectedZone, string expectedOwner, DateTimeOffset now, bool allowExpired = false)
    {
        if (Payload is not { Length: > 0 and <= MaximumPayloadLength } || Signature is not { Length: 64 } ||
            OwnerCertificate is not { Length: > 0 and <= 4096 })
            throw new InvalidDataException("La configuración firmada de la zona está incompleta o excede sus límites.");

        using var certificate = X509CertificateLoader.LoadCertificate(OwnerCertificate);
        using var key = certificate.GetECDsaPublicKey();
        if (key?.KeySize != 256 || !VpnZone.SameIdentity(CertificateIdentity(certificate), expectedOwner) ||
            !Sha3Crypto.VerifyData(key, SignedBytes(Payload), Signature))
            throw new InvalidDataException("La firma no pertenece al propietario autorizado de la zona.");

        var zone = JsonSerializer.Deserialize(Payload, SharedJsonContext.Default.VpnZone)
            ?? throw new InvalidDataException("Configuración de zona vacía.");
        zone.Validate();
        if (zone.Id != expectedZone || !VpnZone.SameIdentity(zone.Owner, expectedOwner))
            throw new InvalidDataException("La revisión firmada corresponde a otra zona o propietario.");
        CheckLifetime(zone, now, allowExpired);
        return zone;
    }

    private static string CertificateIdentity(X509Certificate2 certificate) => Convert.ToHexString(Sha3Crypto.Hash256(certificate.GetPublicKey()));

    private static void CheckLifetime(VpnZone zone, DateTimeOffset now, bool allowExpired = false)
    {
        if ((!allowExpired && zone.ValidUntil <= now) || zone.ValidUntil > now + MaximumLifetime + TimeSpan.FromMinutes(5))
            throw new InvalidDataException("La revisión de la zona ha caducado o su vigencia excede el límite.");
    }

    private static byte[] SignedBytes(byte[] payload) => [.. SignatureContext, .. payload];
}
