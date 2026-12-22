using System.Buffers.Binary;
using System.Security.Cryptography;

namespace QuicPunch.Helpers;

internal sealed partial class PqIdentity
{
    // One file per scoped contact. An expired signed list is never treated as
    // an empty one. Only authenticated sessions advance a device's high water mark.
    private sealed class Trust
    {
        internal long Revision, Expires;
        internal readonly Dictionary<string,int> Generations = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Revoked = new(StringComparer.Ordinal);
    }

    private readonly object _trustLock = new();
    private readonly Dictionary<string,Trust> _trust = new();
    internal event Action<string>? TrustChanged;

    private static byte[] Key(byte[] cert, bool root) =>
        Output(b => PqNative.CredentialKey(cert,cert.Length,root ? 1 : 0,b,b.Length),4096);
    internal static byte[] DeviceId(byte[] cert) =>
        Sha3Crypto.Hash384([.. "QuicNet/device/v2\0"u8, .. Key(cert,false)]);

    private Trust Load(string pin)
    {
        if (_trust.TryGetValue(pin,out var cached)) return cached;
        var state = new Trust();
        string path = _profile + "." + pin + ".trust";
        if (_profile != null && File.Exists(path))
        {
            byte[] data = ReadLimited(path, 32768);
            if (data.Length < 85 || !CryptographicOperations.FixedTimeEquals(
                Sha3Crypto.Hmac256(MailboxSecret,data.AsSpan(0,data.Length-32)),data.AsSpan(data.Length-32)))
                throw new CryptographicException("Invalid device ledger.");
            using var input = new MemoryStream(data,0,data.Length-32,false);
            using var reader = new BinaryReader(input);
            if (reader.ReadByte()!=Scope || Convert.ToHexString(reader.ReadBytes(32))!=pin)
                throw new InvalidDataException("Mismatched ledger.");
            state.Revision = reader.ReadInt64();
            state.Expires = reader.ReadInt64();
            int devices = reader.ReadUInt16();
            for (int i=0;i<devices;i++) state.Generations.Add(Convert.ToHexString(reader.ReadBytes(48)),reader.ReadInt32());
            int revoked = reader.ReadUInt16();
            for (int i=0;i<revoked;i++) state.Revoked.Add(Convert.ToHexString(reader.ReadBytes(48)));
            if (input.Position != input.Length || state.Revoked.Count!=revoked) throw new InvalidDataException();
        }
        if (_trust.Count >= 512)
        {
            if (_profile != null) _trust.Clear();
            else
            {
                string? unused = _trust.FirstOrDefault(e => e.Value.Revision==0 && e.Value.Generations.Count==0).Key;
                if (unused == null) throw new InvalidDataException("Ephemeral trust ledger is full.");
                _trust.Remove(unused);
            }
        }
        return _trust[pin] = state;
    }

    private void Save(string pin,Trust state)
    {
        if (_profile == null) return;
        try
        {
            using var output = new MemoryStream();
            using var writer = new BinaryWriter(output);
            writer.Write(Scope);
            writer.Write(Convert.FromHexString(pin));
            writer.Write(state.Revision);
            writer.Write(state.Expires);
            writer.Write(checked((ushort)state.Generations.Count));
            foreach (var pair in state.Generations) { writer.Write(Convert.FromHexString(pair.Key)); writer.Write(pair.Value); }
            writer.Write(checked((ushort)state.Revoked.Count));
            foreach (var id in state.Revoked) writer.Write(Convert.FromHexString(id));
            writer.Write(Sha3Crypto.Hmac256(MailboxSecret,output.ToArray()));
            WriteNew(_profile+"."+pin+".trust",output.ToArray(),replace:true);
        }
        catch { _trust.Remove(pin); throw; }
    }

    internal bool Accepts(byte[] pin, byte[] cert, bool commit = false)
    {
        if (_disposed || !Validate(cert,Scope,pin,out int generation)) return false;
        string root = Convert.ToHexString(pin), id = Convert.ToHexString(DeviceId(cert));
        lock (_trustLock)
        {
            var state = Load(root);
            if (state.Revoked.Contains(id) || (state.Revision!=0 && state.Expires<=DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                return false;
            int previous = state.Generations.GetValueOrDefault(id);
            if (generation < previous) return false;
            if (commit && generation > previous)
            {
                if (previous == 0 && state.Generations.Count>=256) return false;
                state.Generations[id] = generation;
                Save(root,state);
            }
            return true;
        }
    }

    internal byte[] SignRevocations(long revision, DateTimeOffset expires, IReadOnlyList<byte[]> revoked)
    {
        if (_profile == null || revision<=0 || revoked.Count>256 || revoked.Any(id=>id.Length!=48))
            throw new ArgumentException("Invalid device list.");
        ObjectDisposedException.ThrowIf(_disposed,this);
        byte[] key = ReadKey(_profile+".seal");
        try
        {
            byte[] plain = Open(ReadLimited(_profile,98304),key,Scope,false);
            try
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(plain);
                if (length<=0 || length>MaxCertificate || length>plain.Length-4) throw new InvalidDataException();
                byte[] root = plain[4..(4+length)];
                try
                {
                    using var bytes = new MemoryStream();
                    using var writer = new BinaryWriter(bytes);
                    writer.Write("QPR2"u8); writer.Write(Scope); writer.Write(Pin);
                    writer.Write(revision); writer.Write(expires.ToUnixTimeSeconds());
                    foreach (var id in revoked) writer.Write(id);
                    byte[] message = bytes.ToArray(), signature = new byte[SignatureBytes];
                    if (PqNative.Sign(root,root.Length,message,message.Length,signature)!=1) throw new CryptographicException();
                    return [.. message,.. signature];
                }
                finally { CryptographicOperations.ZeroMemory(root); }
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private (long Revision, long Expires, HashSet<string> Revoked) VerifyRevocations(
        byte[] pin, byte[] credential, byte[] record, bool historical = false)
    {
        int n = record.Length-SignatureBytes;
        if (n<53 || n>53+256*48 || (n-53)%48!=0 || !record.AsSpan(0,4).SequenceEqual("QPR2"u8) ||
            record[4]!=Scope || !record.AsSpan(5,32).SequenceEqual(pin) || !Validate(credential,Scope,pin,out _))
            throw new InvalidDataException("Invalid revocation list.");
        byte[] root = Key(credential,true);
        if (PqNative.VerifySpki(root,root.Length,record[..n],n,record[n..],SignatureBytes)!=1)
            throw new CryptographicException("Invalid authority signature.");
        long revision = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(37));
        long expires = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(45));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (revision <= 0 || expires <= 0 || (!historical && expires <= now) || expires > now + 90 * 86400)
            throw new InvalidDataException("Invalid authority revision or lifetime.");
        var revoked = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 53; i < n; i += 48)
            if (!revoked.Add(Convert.ToHexString(record, i, 48)))
                throw new InvalidDataException("Duplicate revoked device.");
        return (revision, expires, revoked);
    }

    internal void ValidateRecoveryLists(byte[]? snapshot, byte[]? replacement)
    {
        if ((replacement ?? snapshot) is not { } current) return;
        var active = VerifyRevocations(Pin, Certificate, current);
        if (snapshot != null && replacement != null)
        {
            // An expired list is evidence of prior revocations only. It can
            // never become the active list, even during interrupted restores.
            var prior = VerifyRevocations(Pin, Certificate, snapshot, historical: true);
            if (active.Revision < prior.Revision || !active.Revoked.IsSupersetOf(prior.Revoked) ||
                (active.Revision == prior.Revision &&
                 (active.Expires != prior.Expires || !active.Revoked.SetEquals(prior.Revoked))))
                throw new InvalidDataException("Revocation rollback during recovery.");
        }
        if (active.Revoked.Contains(Convert.ToHexString(DeviceId(Certificate))))
            throw new CryptographicException("Revoked recovery device.");
    }

    internal void ApplyRevocations(byte[] pin, byte[] credential, byte[] record, bool allowDuplicate = false)
    {
        var (revision, expires, next) = VerifyRevocations(pin, credential, record);
        string owner = Convert.ToHexString(pin);
        lock (_trustLock)
        {
            var state = Load(owner);
            if (revision < state.Revision || !next.IsSupersetOf(state.Revoked))
                throw new InvalidDataException("Revocation rollback.");
            if (revision == state.Revision)
            {
                if (allowDuplicate && state.Expires==expires && state.Revoked.SetEquals(next)) return;
                throw new InvalidDataException("Stale authority revision.");
            }
            state.Revoked.UnionWith(next);
            state.Revision=revision;
            state.Expires=expires;
            Save(owner,state);
        }
        // Notify live channels immediately after the durable commit. Cache
        // cleanup must never prevent revocation or block another listener.
        TrustChanged?.Invoke(owner);
        if (_profile == null) return;
        foreach (string id in next)
        {
            try { File.Delete(_profile + "." + owner + "." + id + ".meet"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                QuicPunchLog.Info("[IDENTITY] Revoked reunion cache could not be removed. Access remains blocked.");
            }
        }
    }
}
