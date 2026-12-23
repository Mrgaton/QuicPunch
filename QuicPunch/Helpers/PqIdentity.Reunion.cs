using System.Buffers.Binary;
using System.Security.Cryptography;

namespace QuicPunch.Helpers;

internal sealed partial class PqIdentity
{
    // This cache is only a prefilter for signed WAN requests. Loss or rotation
    // of either side's cache never grants access or substitutes for ML-KEM/TLS.
    private string ReunionPath(byte[] pin, byte[] device) =>
        _profile + "." + Convert.ToHexString(pin) + "." + Convert.ToHexString(DeviceId(device)) + ".meet";

    private byte[] WrappingKey(byte[] pin, byte[] device) => Sha3Crypto.Hmac256(MailboxSecret,
        [.. "QuicNet/meet/storage/2"u8,Scope,.. Pin,.. DeviceId(Certificate),.. pin,.. DeviceId(device)]);

    internal void Remember(byte[] pin, byte[] device, byte[] secret)
    {
        if (_profile == null || Scope != 1) return;
        lock (_trustLock)
        {
            if (secret.Length != 32 || !Accepts(pin,device) || !Accepts(Pin,Certificate))
                throw new CryptographicException("Untrusted reunion credential.");
            byte[] key = WrappingKey(pin,device);
            byte[] record = new byte[40];
            try
            {
                BinaryPrimitives.WriteInt64BigEndian(record,DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds());
                secret.CopyTo(record,8);
                WriteNew(ReunionPath(pin,device),Seal(record,key,Scope,false),replace:true);
            }
            finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(record); }
        }
    }

    private byte[]? ReunionTag(byte[] pin, byte[] device, Guid attempt, byte[] ciphertext, bool outgoing)
    {
        if (_profile == null || Scope!=1 || !Accepts(pin,device)) return null;
        string path = ReunionPath(pin,device);
        if (!File.Exists(path)) return null;
        byte[] key = WrappingKey(pin,device);
        try
        {
            byte[] record = Open(ReadLimited(path,90),key,Scope,false);
            try
            {
                if (record.Length != 40 || BinaryPrimitives.ReadInt64BigEndian(record)<=DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    return null;
                ReadOnlySpan<byte> secret = record.AsSpan(8);
                byte[] epoch = Sha3Crypto.Hmac256(secret,"QuicNet/meet/id/2"u8)[..16];
                byte[] mac = Sha3Crypto.Hmac256(secret,[.. "QuicNet/meet/probe/2"u8,.. attempt.ToByteArray(),
                    .. (outgoing ? Pin : pin),.. (outgoing ? pin : Pin), .. ciphertext]);
                return [.. epoch,.. mac];
            }
            finally { CryptographicOperations.ZeroMemory(record); }
        }
        catch (FileNotFoundException) { return null; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal byte[] AttachReunion(byte[] pin, byte[] device, Guid attempt, byte[] ciphertext)
    {
        var tag = ReunionTag(pin,device,attempt,ciphertext,true);
        return tag == null ? ciphertext : [..ciphertext,..tag];
    }

    internal bool CheckReunion(byte[] pin, byte[] device, Guid attempt, byte[] payload)
    {
        if (payload.Length==1088) return true;
        if (payload.Length!=1136) return false;
        var tag = ReunionTag(pin,device,attempt,payload[..1088],false);
        // Unknown epoch requires full authentication just like a first encounter.
        return tag == null || !CryptographicOperations.FixedTimeEquals(tag.AsSpan(0,16),payload.AsSpan(1088,16))
            || CryptographicOperations.FixedTimeEquals(tag,payload.AsSpan(1088));
    }

    // Unlike CheckReunion, an unknown epoch or a missing tag is not enough: only this device and the
    // sender can compute the tag, so the request was written for us and not for another contact.
    internal bool ProvesReunion(byte[] pin, byte[] device, Guid attempt, byte[] payload)
    {
        if (payload.Length!=1136) return false;
        var tag = ReunionTag(pin,device,attempt,payload[..1088],false);
        return tag != null && CryptographicOperations.FixedTimeEquals(tag,payload.AsSpan(1088));
    }

    internal byte[] PublishedRevocations() => _profile != null && File.Exists(_profile+".published")
        ? ReadLimited(_profile+".published",16384) : [];

    internal void PublishRevocations(byte[] record)
    {
        if (_profile == null) throw new InvalidOperationException("Ephemeral identity.");
        ApplyRevocations(Pin,Certificate,record,allowDuplicate:true);
        lock (_trustLock)
        {
            if (Load(Convert.ToHexString(Pin)).Revision != BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(37)))
                throw new InvalidDataException("A newer revision already exists.");
            WriteNew(_profile+".published",record,replace:true);
        }
    }
}
