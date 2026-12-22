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
    internal const int ZoneIdLength = 16;
    internal const int RevisionHeader = 1 + ZoneIdLength + sizeof(ushort) * 2;
    // The stream's 16-bit length includes the outer zone ID and the whole signed revision.
    internal static void ValidateFrameSize(int payload, int certificate, int signature)
    {
        if (payload is < 1 or > MaximumPayloadLength || certificate is < 1 or > PqIdentity.MaxCertificate ||
            signature != PqIdentity.SignatureBytes || ZoneIdLength + RevisionHeader + payload + certificate + signature > ushort.MaxValue)
            throw new InvalidDataException("Revisión VPN de tamaño inválido.");
    }
    private static ReadOnlySpan<byte> SignatureContext => "QuicNet VPN zone revision v2\0"u8;

    public static SignedVpnZone Issue(VpnZone zone, PqIdentity identity, DateTimeOffset now)
    {
        zone.Validate();
        CheckLifetime(zone, now);
        if (!VpnZone.SameIdentity(zone.Owner, Convert.ToHexString(identity.Pin)))
            throw new InvalidDataException("Solo el propietario puede firmar la configuración de una zona.");
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(zone, SharedJsonContext.Default.VpnZone);
        ValidateFrameSize(payload.Length, identity.Certificate.Length, PqIdentity.SignatureBytes);
        return new(payload, identity.Sign(SignedBytes(payload)), identity.Certificate.ToArray());
    }

    public VpnZone Verify(Guid expectedZone, string expectedOwner, DateTimeOffset now, bool allowExpired = false)
    {
        if (Payload is not { Length: > 0 and <= MaximumPayloadLength } || Signature is not { Length: PqIdentity.SignatureBytes } ||
            OwnerCertificate is not { Length: > 0 and <= PqIdentity.MaxCertificate })
            throw new InvalidDataException("La configuración firmada de la zona está incompleta o excede sus límites.");

        if (!PqIdentity.Validate(OwnerCertificate,1,Convert.FromHexString(expectedOwner),out _) ||
            !PqIdentity.Verify(OwnerCertificate,SignedBytes(Payload),Signature))
            throw new InvalidDataException("La firma no pertenece al propietario autorizado de la zona.");

        var zone = JsonSerializer.Deserialize(Payload, SharedJsonContext.Default.VpnZone)
            ?? throw new InvalidDataException("Configuración de zona vacía.");
        zone.Validate();
        if (zone.Id != expectedZone || !VpnZone.SameIdentity(zone.Owner, expectedOwner))
            throw new InvalidDataException("La revisión firmada corresponde a otra zona o propietario.");
        CheckLifetime(zone, now, allowExpired);
        return zone;
    }

    private static void CheckLifetime(VpnZone zone, DateTimeOffset now, bool allowExpired = false)
    {
        if ((!allowExpired && zone.ValidUntil <= now) || zone.ValidUntil > now + MaximumLifetime + TimeSpan.FromMinutes(5))
            throw new InvalidDataException("La revisión de la zona ha caducado o su vigencia excede el límite.");
    }

    private static byte[] SignedBytes(byte[] payload) => [.. SignatureContext, .. payload];
}
