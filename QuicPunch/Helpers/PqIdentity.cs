using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace QuicPunch.Helpers;

internal static partial class PqNative
{
    private const string Library = "qp_transport";
    [LibraryImport(Library, EntryPoint = "qp_key_matches")] internal static partial int KeyMatches(byte[] key,int n,byte[] spki,int length);
    [LibraryImport(Library, EntryPoint = "qp_credential_key")] internal static partial int CredentialKey(byte[] der,int n,int authority,[Out] byte[] key,int capacity);
    [LibraryImport(Library, EntryPoint = "qp_renew_needed")] internal static partial int RenewNeeded(byte[] der,int n,out int generation);
    [LibraryImport(Library, EntryPoint = "qp_verify_spki")] internal static partial int VerifySpki(byte[] key,int kn,byte[] data,int n,byte[] sig,int sn);
    [LibraryImport(Library, EntryPoint = "qp_mail_cert")] internal static partial int MailCert(byte[] device,int dn,byte[] kem,int kn,[Out] byte[] der,int capacity);
    [LibraryImport(Library, EntryPoint = "qp_check_mail")] internal static partial int CheckMail(byte[] device,int dn,byte[] recipient,int rn);
    [LibraryImport(Library, EntryPoint = "qp_mail_cms")] internal static partial int Cms(int opening,byte[] key,int kn,byte[] signer,int sn,byte[] recipient,int rn,byte[] data,int n,[Out] byte[] output,int capacity);
    [LibraryImport(Library, EntryPoint = "qp_kem_public")] internal static partial int KemPublic(byte[] key,int n,[Out] byte[] spki,int limit);
    [LibraryImport(Library, EntryPoint = "qp_probe_secret")] internal static partial int ProbeSecret(byte[] key,int n,int opening,[In,Out] byte[] ciphertext,[Out] byte[] secret);
    [LibraryImport(Library, EntryPoint = "qp_identity_abi")] internal static partial int Abi();
    [LibraryImport(Library, EntryPoint = "qp_keygen")] internal static partial int Generate(int kem, [Out] byte[] key, int capacity);
    [LibraryImport(Library, EntryPoint = "qp_issue")] internal static partial int Issue(byte[] root, int rn, byte[] key, int kn, int scope, uint generation, [Out] byte[] der, int capacity);
    [LibraryImport(Library, EntryPoint = "qp_validate")] internal static partial int Validate(byte[] der, int n, int scope, [Out] byte[] pin);
    [LibraryImport(Library, EntryPoint = "qp_device_pfx")] internal static partial int Pfx(byte[] der, int n, byte[] key, int kn, [Out] byte[] output, int capacity);
    [LibraryImport(Library, EntryPoint = "qp_sign")] internal static partial int Sign(byte[] key, int kn, byte[] data, int n, [Out] byte[] signature);
    [LibraryImport(Library, EntryPoint = "qp_verify")] internal static partial int Verify(byte[] der, int length, byte[] data, int n, byte[] signature, int sn);
}

// Only DER crosses the ABI boundary. The root is never passed to MsQuic.
internal sealed partial class PqIdentity : IDisposable
{
    internal const int SignatureBytes = 3309;
    internal const int MaxCertificate = 16384;
    private readonly byte[] _device;
    private readonly byte[] _tlsKey;
    internal byte[] TlsCertificate { get; }
    private readonly byte[] _kem;
    private readonly byte[] _mailKem;
    internal byte[] MailCertificate { get; }

    internal byte[] Mail(bool opening, byte[] otherCertificate, byte[] message)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Scope != 1 || message.Length is 0 or > 49152) throw new CryptographicException("Invalid WAN mail.");
        byte[] key = opening ? _mailKem : _device;
        byte[] signer = opening ? otherCertificate : Certificate;
        byte[] recipient = opening ? MailCertificate : otherCertificate;
        return Output(b => PqNative.Cms(opening ? 1 : 0, key,key.Length,signer,signer.Length,
            recipient,recipient.Length,message,message.Length,b,b.Length),49152);
    }
    private readonly string? _profile;
    internal byte Scope { get; }
    internal int Generation { get; }
    internal byte[] Certificate { get; }
    internal byte[] Pin { get; } = new byte[32];
    internal byte[] ProbePublicKey { get; }
    internal byte[] MailboxSecret { get; }

    internal static byte[] Encapsulate(byte[] spki, byte[] ciphertext) => ProbeSecret(spki, ciphertext, 0);
    internal byte[] Decapsulate(byte[] ciphertext) => ProbeSecret(_kem, ciphertext, 1);
    private static byte[] ProbeSecret(byte[] key,byte[] ciphertext,int opening)
    {
        byte[] secret = new byte[32];
        if (ciphertext.Length == 1088 && PqNative.ProbeSecret(key,key.Length,opening,ciphertext,secret) == 1) return secret;
        CryptographicOperations.ZeroMemory(secret);
        throw new CryptographicException("Invalid ML-KEM-768 probe credential.");
    }
    internal byte[] NostrSecret { get; }
    private bool _disposed;

    private PqIdentity(byte scope, byte[] device, byte[] certificate, byte[] kem, byte[] mailbox, byte[] nostr, byte[] mailKem, byte[] tlsKey, byte[] tlsCert, string? profile)
    {
        Scope = scope;
        _device = device;
        _tlsKey = tlsKey;
        TlsCertificate = tlsCert;
        _kem = kem;
        _mailKem = mailKem;
        MailCertificate = scope == 1 ? Output(b => PqNative.MailCert(device,device.Length,mailKem,mailKem.Length,b,b.Length)) : [];
        ProbePublicKey = Output(b => PqNative.KemPublic(kem, kem.Length, b, b.Length), 2048);
        _profile = profile;
        Certificate = certificate;
        MailboxSecret = mailbox;
        NostrSecret = nostr;
        Generation = PqNative.Validate(certificate, certificate.Length, scope, Pin);
        if (Generation <= 0 || !Validate(tlsCert,scope+2,Pin,out int tlsGeneration) ||
            tlsGeneration!=Generation || DeviceId(tlsCert).AsSpan().SequenceEqual(DeviceId(certificate)) || mailbox.Length != 32 || nostr.Length != 32)
            throw new CryptographicException("Invalid or expired QuicNet device delegation.");
        byte[] proof = RandomNumberGenerator.GetBytes(32);
        if (!Verify(certificate, proof, Sign(proof)))
            throw new CryptographicException("Device private key mismatch.");
    }

    private static byte[] Output(Func<byte[], int> operation, int limit = MaxCertificate)
    {
        var buffer = new byte[limit];
        try
        {
            int length = operation(buffer);
            if (length <= 0 || length > limit) throw new CryptographicException("OpenSSL rejected the QuicNet v2 credential.");
            return buffer[..length];
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static byte[] Generate(int kem = 0) => Output(b => PqNative.Generate(kem, b, b.Length));

    internal byte[] ExportDevicePfx()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Output(b => PqNative.Pfx(TlsCertificate, TlsCertificate.Length, _tlsKey, _tlsKey.Length, b, b.Length), 32768);
    }

    internal byte[] Sign(byte[] message)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] signature = new byte[SignatureBytes];
        if (PqNative.Sign(_device, _device.Length, message, message.Length, signature) != 1)
            throw new CryptographicException("ML-DSA-65 signing failed.");
        return signature;
    }

    internal static bool Verify(byte[] certificate, byte[] message, byte[] signature) =>
        signature.Length == SignatureBytes && certificate.Length is > 0 and <= MaxCertificate &&
        PqNative.Verify(certificate, certificate.Length, message, message.Length, signature, signature.Length) == 1;

    internal static bool Validate(byte[] certificate, int scope, ReadOnlySpan<byte> expected, out int generation)
    {
        generation = 0;
        if (expected.Length != 32 || certificate.Length is 0 or > MaxCertificate) return false;
        byte[] pin = new byte[32];
        generation = PqNative.Validate(certificate, certificate.Length, scope, pin);
        return generation > 0 && CryptographicOperations.FixedTimeEquals(pin, expected);
    }

    internal static PqIdentity Ephemeral(byte scope = 1)
    {
        byte[] relay = RandomNumberGenerator.GetBytes(32);
        try { return Create(scope, relay, null, null); }
        finally { CryptographicOperations.ZeroMemory(relay); }
    }

    private static PqIdentity Create(byte scope, byte[] nostr, string? profile, byte[]? sealingKey)
    {
        if (PqNative.Abi() != 2) throw new PlatformNotSupportedException("QuicNet identity ABI v2 is required.");
        var sensitive = new List<byte[]>();
        byte[] Take(byte[] data) { sensitive.Add(data); return data; }
        byte[] root = Generate();
        try
        {
            byte[] device = Take(Generate());
            byte[] der = Output(b => PqNative.Issue(root, root.Length, device, device.Length, scope, 1, b, b.Length));
            byte[] tls = Take(Generate());
            byte[] leaf = Output(b => PqNative.Issue(root,root.Length,tls,tls.Length,scope+2,1,b,b.Length));
            var identity = new PqIdentity(scope, device, der, Take(Generate(1)), Take(RandomNumberGenerator.GetBytes(32)),
                Take(nostr.ToArray()), Take(Generate(1)), tls, leaf, profile);
            if (profile != null)
            {
                byte[] bundle = identity.Pack(root);
                try { WriteNew(profile, Seal(bundle, sealingKey!, scope, false)); }
                finally { CryptographicOperations.ZeroMemory(bundle); }
            }
            sensitive.Clear();
            return identity;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(root);
            foreach (var field in sensitive) CryptographicOperations.ZeroMemory(field);
        }
    }

    private byte[] Pack(byte[] root)
    {
        byte[][] fields = [root, _device, Certificate, _kem, MailboxSecret, NostrSecret, _mailKem, _tlsKey, TlsCertificate];
        byte[] result = new byte[fields.Sum(p => p.Length + 4)];
        int offset = 0;
        foreach (byte[] part in fields)
        {
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(offset), part.Length);
            part.CopyTo(result, offset + 4);
            offset += 4 + part.Length;
        }
        return result;
    }

    private static PqIdentity Decode(byte[] plain, byte scope, string? path, byte[]? renewalKey = null)
    {
        int position = 0;
        byte[] Read()
        {
            if (plain.Length - position < 4) throw new InvalidDataException("Missing identity field.");
            int n = BinaryPrimitives.ReadInt32BigEndian(plain.AsSpan(position));
            position += 4;
            if (n <= 0 || n > MaxCertificate || n > plain.Length - position) throw new InvalidDataException("Invalid identity field.");
            position += n;
            return plain[(position-n)..position];
        }
        var sensitive = new List<byte[]>();
        byte[] ReadSecret()
        {
            byte[] field = Read();
            sensitive.Add(field);
            return field;
        }
        byte[] root = Read();
        try
        {
            byte[] device = ReadSecret(), cert = Read(), kem = ReadSecret(), mail = ReadSecret(), nostr = ReadSecret(), mailKem = ReadSecret();
            byte[] tls = ReadSecret(), leaf = Read();
            if (position != plain.Length) throw new InvalidDataException("Trailing profile data.");
            byte[] authority = Key(cert,true);
            if (PqNative.KeyMatches(root,root.Length,authority,authority.Length)!=1)
                throw new CryptographicException("Root mismatch.");
            bool renew = false;
            if (renewalKey != null && path != null && PqNative.RenewNeeded(cert,cert.Length,out int previous) == 1)
            {
                // Only an authenticated local bundle may renew an expired delegation.
                cert = Output(b => PqNative.Issue(root,root.Length,device,device.Length,scope,(uint)previous+1,b,b.Length));
                leaf = Output(b => PqNative.Issue(root,root.Length,tls,tls.Length,scope+2,(uint)previous+1,b,b.Length));
                renew = true;
            }
            var value = new PqIdentity(scope, device, cert, kem, mail, nostr, mailKem, tls, leaf, path);
            CryptographicOperations.ZeroMemory(value.ExportDevicePfx());
            if (renew)
            {
                byte[] bundle = value.Pack(root);
                try { WriteNew(path!, Seal(bundle,renewalKey!,scope,false), replace: true); }
                finally { CryptographicOperations.ZeroMemory(bundle); }
            }
            sensitive.Clear(); // Ownership transferred to the validated identity.
            return value;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(root);
            foreach (var field in sensitive) CryptographicOperations.ZeroMemory(field);
        }
    }

    // Callers hold CertManager's cross-process profile lock. A lost key or an
    // incomplete migration must never lead to a new identity being substituted.
    internal static PqIdentity LoadOrCreate(string path, byte scope, byte[]? nostr)
    {
        string keyPath = path + ".seal";
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        bool approved = File.Exists(Path.Combine(directory, "identity-v2.approved"));
        if (!File.Exists(path) && (approved || File.Exists(path + ".restoring")))
            throw new InvalidDataException("Identidad incompleta. Reanuda la restauración con la copia original.");
        if (!File.Exists(path) && !File.Exists(keyPath))
        {
            if (nostr == null) throw new InvalidDataException("A recovery profile is missing.");
            byte[] fresh = RandomNumberGenerator.GetBytes(32);
            try
            {
                SaveKey(keyPath, fresh);
                try { return Create(scope, nostr, path, fresh); }
                catch { if (!File.Exists(path)) File.Delete(keyPath); throw; }
            }
            finally { CryptographicOperations.ZeroMemory(fresh); }
        }
        byte[] key = ReadKey(keyPath);
        try
        {
            // Crash between creating a new sealing key and the first atomic profile write.
            if (!File.Exists(path) && nostr != null && !approved &&
                File.Exists(Path.Combine(directory,"identity-v2.installing")) && key.Length == 32)
                return Create(scope, nostr, path, key);
            byte[] plain = Open(ReadLimited(path, 98304), key, scope, false);
            try
            {
                var value = Decode(plain, scope, path, key);
                if (nostr != null && !CryptographicOperations.FixedTimeEquals(nostr, value.NostrSecret))
                {
                    value.Dispose();
                    throw new CryptographicException("Nostr identity mismatch. Restore the matching profile.");
                }
                return value;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal byte[] Backup(ReadOnlySpan<byte> password)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_profile == null) throw new InvalidOperationException("Ephemeral identity.");
        byte[] key = ReadKey(_profile + ".seal");
        try
        {
            byte[] plain = Open(ReadLimited(_profile, 98304), key, Scope, false);
            try
            {
                if (!Accepts(Pin, Certificate)) throw new CryptographicException("Cannot export a revoked or expired device.");
                byte[] list = PublishedRevocations();
                if (list.Length == 0)
                {
                    lock (_trustLock)
                        if (Load(Convert.ToHexString(Pin)).Revision != 0)
                            throw new CryptographicException("Missing signed revocation snapshot.");
                    return Seal(plain, password, Scope, true);
                }
                ApplyRevocations(Pin, Certificate, list, allowDuplicate: true);
                if (!Accepts(Pin, Certificate)) throw new CryptographicException("Revoked recovery device.");
                // The optional authority snapshot is authenticated inside the
                // encrypted envelope. A profile still contains just its keys.
                byte[] bundle = new byte[8 + list.Length + plain.Length];
                try
                {
                    "QPB2"u8.CopyTo(bundle);
                    BinaryPrimitives.WriteInt32BigEndian(bundle.AsSpan(4,4), list.Length);
                    list.CopyTo(bundle, 8);
                    plain.CopyTo(bundle, 8 + list.Length);
                    return Seal(bundle, password, Scope, true);
                }
                finally { CryptographicOperations.ZeroMemory(bundle); }
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static void RestoreNew(string path, byte scope, byte[] backup, ReadOnlySpan<byte> password, byte[]? nostr, byte[]? signedRevocations = null)
    {
        // A crash between the two atomic renames must not allow first-run
        // enrollment to replace the imported root. The marker commits only to
        // the encrypted backup. Retrying still requires the correct password.
        string marker = path + ".restoring";
        string keyPath = path + ".seal";
        if (File.Exists(path) || ((File.Exists(keyPath) || File.Exists(path + ".published")) && !File.Exists(marker)) ||
            File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "identity-v2.approved")))
            throw new IOException("An identity already exists.");
        if (backup.Length > 98304) throw new InvalidDataException("Invalid backup size.");
        byte[] digest = Sha3Crypto.Hash384(backup);
        if (File.Exists(marker) && !CryptographicOperations.FixedTimeEquals(ReadLimited(marker, 48), digest))
            throw new InvalidDataException("Reanuda la importación con la misma copia cifrada.");
        byte[] plain = Open(backup, password, scope, true);
        try
        {
            byte[]? snapshot = null;
            if (plain.AsSpan().StartsWith("QPB2"u8))
            {
                if (plain.Length < 8) throw new InvalidDataException("Incomplete recovery snapshot.");
                int length = BinaryPrimitives.ReadInt32BigEndian(plain.AsSpan(4,4));
                if (length is < 1 or > 16384 || 8 + length >= plain.Length)
                    throw new InvalidDataException("Invalid recovery snapshot.");
                snapshot = plain[8..(8 + length)];
                byte[] bundle = plain;
                plain = bundle[(8 + length)..];
                CryptographicOperations.ZeroMemory(bundle);
            }
            using var staged = Decode(plain, scope, path);
            if (nostr != null && !CryptographicOperations.FixedTimeEquals(nostr, staged.NostrSecret))
                throw new CryptographicException("Restore the original Nostr identity first.");
            // Check both snapshots before installing any private key. The
            // independently supplied revision may advance, never roll back,
            // the list carried by the backup.
            staged.ValidateRecoveryLists(snapshot, signedRevocations);
            if (!File.Exists(marker))
            {
                if (File.Exists(path + "." + Convert.ToHexString(staged.Pin) + ".trust"))
                    throw new IOException("An identity ledger already exists.");
                WriteNew(marker, digest);
            }
            if ((signedRevocations ?? snapshot) is { } current)
                staged.PublishRevocations(current);
            else if (staged.Load(Convert.ToHexString(staged.Pin)).Revision != 0)
                throw new InvalidDataException("Resume recovery with the signed revocation list.");
            if (!staged.Accepts(staged.Pin, staged.Certificate))
                throw new CryptographicException("Stale recovery device.");
            bool resume = File.Exists(keyPath);
            byte[] key = resume ? ReadKey(keyPath) : RandomNumberGenerator.GetBytes(32);
            try
            {
                byte[] envelope = Seal(plain, key, scope, false);
                if (!resume) SaveKey(keyPath, key);
                WriteNew(path, envelope);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
            File.Delete(marker);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static byte[] ReadKey(string path)
    {
        byte[] raw = ReadLimited(path, 4096);
        return OperatingSystem.IsWindows() ? ProtectedData.Unprotect(raw,null,DataProtectionScope.CurrentUser) : raw;
    }

    private static void SaveKey(string path, byte[] key) => WriteNew(path, OperatingSystem.IsWindows()
        ? ProtectedData.Protect(key,null,DataProtectionScope.CurrentUser) : key);

    private static byte[] ReadLimited(string path, int max)
    {
        using var file = File.OpenRead(path);
        if (file.Length <= 0 || file.Length > max) throw new InvalidDataException("Invalid credential size.");
        byte[] data = new byte[(int)file.Length];
        file.ReadExactly(data);
        return data;
    }

    internal static void WriteNew(string path, byte[] data, bool replace = false)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temp, options)) { file.Write(data); file.Flush(true); }
            File.Move(temp, path, replace);
        }
        finally { File.Delete(temp); }
    }

    // Authenticated, bounded format. KDF id 2 fixes Argon2id at 64 MiB, 3 passes and 1 lane, for new backups.
    // KDF id 1 is PBKDF2-SHA3-512 at 600k: older backups keep opening.
    // The local profile uses a random 256-bit file key with access restricted to the profile owner.
    private static byte[] Derive(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, bool backup, byte kdf = 1)
    {
        if (backup && kdf == 2 && secret.Length >= 12) return Argon2id.Derive(secret, salt, 32, 64 * 1024, 3);
        if (backup && secret.Length >= 12) return Sha3Crypto.Pbkdf2Sha3_512(secret, salt, 600000, 32);
        if (!backup && secret.Length == 32) return secret.ToArray();
        throw new CryptographicException("Invalid backup password or local key.");
    }

    private static byte[] Seal(byte[] plain, ReadOnlySpan<byte> secret, byte scope, bool backup)
    {
        byte[] output = new byte[50 + plain.Length];
        "QPI2"u8.CopyTo(output);
        output[4] = scope; output[5] = backup ? (byte)2 : (byte)0;
        RandomNumberGenerator.Fill(output.AsSpan(6,28));
        byte[] key = Derive(secret,output.AsSpan(6,16),backup,output[5]);
        try
        {
            using var aes = new AesGcm(key,16);
            aes.Encrypt(output.AsSpan(22,12),plain,output.AsSpan(50),output.AsSpan(34,16),output.AsSpan(0,34));
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] Open(byte[] data, ReadOnlySpan<byte> secret, byte scope, bool backup)
    {
        if (data.Length is < 51 or > 98304 || !data.AsSpan(0,4).SequenceEqual("QPI2"u8) ||
            data[4] != scope || !(backup ? data[5] is 1 or 2 : data[5] == 0)) throw new InvalidDataException("Wrong profile version, purpose or scope.");
        byte[] key = Derive(secret,data.AsSpan(6,16),backup,data[5]);
        byte[] plain = new byte[data.Length - 50];
        try
        {
            using var aes = new AesGcm(key,16);
            aes.Decrypt(data.AsSpan(22,12),data.AsSpan(50),data.AsSpan(34,16),plain,data.AsSpan(0,34));
            return plain;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (byte[] secret in new[] { _device, _kem, MailboxSecret, NostrSecret, _mailKem, _tlsKey })
            CryptographicOperations.ZeroMemory(secret);
    }
}
