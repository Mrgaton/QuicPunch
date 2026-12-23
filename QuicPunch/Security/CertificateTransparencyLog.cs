using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Formats.Asn1;
using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuicPunch;

// SCT parsing and signature verification adapted from SharedCodeTests/HttpHelper_Doh_CT.cs.
internal static class CertificateTransparencyLog
{
    private const string EmbeddedSctListOid = "1.3.6.1.4.1.11129.2.4.2";

    private const string CtLogListUrl = "https://www.gstatic.com/ct/log_list/v3/log_list.json";
    private const string CtLogListSignatureUrl = "https://www.gstatic.com/ct/log_list/v3/log_list.sig";

    private const int MinimumValidScts = 2;
    private const byte SctVersionV1 = 0;
    private const byte SctSignatureTypeCertificateTimestamp = 0;
    private const ushort CtLogEntryTypePrecertificate = 1;

    private static readonly TimeSpan MaximumFutureSctSkew = TimeSpan.FromHours(24);
    private static readonly Asn1Tag ContextSpecific3 = new(TagClass.ContextSpecific, 3);

    // Google key for the detached signature that accompanies log_list.json.
    private static readonly byte[] GoogleCtLogListPublicKeySpki = Convert.FromBase64String(
        "MIICIjANBgkqhkiG9w0BAQEFAAOCAg8AMIICCgKCAgEAsu0BHGnQ++W2CTdyZyxvHHRALOZPlnu/VMVgo2m+JZ8MNbAOH2cgXb8mvOj8flsX/qPMuKIaauO+PwROMjiqfUpcFm80Kl7i97ZQyBDYKm3MkEYYpGN+skAR2OebX9G2DfDqFY8+jUpOOWtBNr3LrmVcwx+FcFdMjGDlrZ5JRmoJ/SeGKiORkbbu9eY1Wd0uVhz/xI5bQb0OgII7hEj+i/IPbJqOHgB8xQ5zWAJJ0DmG+FM6o7gk403v6W3S8qRYiR84c50KppGwe4YqSMkFbLDleGQWLoaDSpEWtESisb4JiLaY4H+Kk0EyAhPSb+49JfUozYl+lf7iFN3qRq/SIXXTh6z0S7Qa8EYDhKGCrpI03/+qprwy+my6fpWHi6aUIk4holUCmWvFxZDfixoxK0RlqbFDl2JXMBquwlQpm8u5wrsic1ksIv9z8x9zh4PJqNpCah0ciemI3YGRQqSe/mRRXBiSn9YQBUPcaeqCYan+snGADFwHuXCd9xIAdFBolw9R9HTedHGUfVXPJDiF4VusfX6BRR/qaadB+bqEArF/TzuDUr6FvOR4o8lUUxgLuZ/7HO+bHnaPFKYHHSm++z1lVDhhYuSZ8ax3T0C3FZpb7HMjZtpEorSV5ElKJEJwrhrBCMOD8L01EoSPrGlS1w22i9uGHMn/uGQKo28u7AsCAwEAAQ==");

    private static readonly Lazy<LogSnapshot> Bundled = new(() =>
        Parse(ReadResource("json"), ReadResource("sig")));
    private static LogSnapshot? updated;
    private static long nextRefresh = long.MinValue;

    private sealed record LogSnapshot(DateTimeOffset Date, IReadOnlyDictionary<string, TrustedLogInfo> Logs);

    private static byte[] ReadResource(string extension)
    {
        using var stream = typeof(CertificateTransparencyLog).Assembly
            .GetManifestResourceStream("QuicPunch.log_list." + extension)!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    internal static int BundledLogCount => Bundled.Value.Logs.Count;

    // Never initiate network I/O inside TLS validation. Refresh only after a direct DoH success.
    internal static void ScheduleRefresh()
    {
        long now = Environment.TickCount64;
        long due = Volatile.Read(ref nextRefresh);
        if (now >= due && Interlocked.CompareExchange(ref nextRefresh, now + 86400000, due) == due)
            _ = RefreshAsync();
    }

    private static async Task RefreshAsync()
    {
        try
        {
            using var client = new HttpClient(SecureNetwork.CreateHandler())
            {
                MaxResponseContentBufferSize = 1024 * 1024,
                Timeout = TimeSpan.FromSeconds(15)
            };
            var data = await client.GetByteArrayAsync(CtLogListUrl).ConfigureAwait(false);
            var signature = await client.GetByteArrayAsync(CtLogListSignatureUrl).ConfigureAwait(false);
            var candidate = Parse(data, signature);
            if (candidate.Date > (Volatile.Read(ref updated) ?? Bundled.Value).Date &&
                candidate.Date <= DateTimeOffset.UtcNow.AddDays(1))
                Volatile.Write(ref updated, candidate);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
            InvalidDataException or CryptographicException or JsonException or FormatException)
        {
            System.Diagnostics.Trace.TraceWarning("[CT] List refresh failed. Retaining verified logs.");
        }
    }

    internal static bool VerifyGoogleLogListSignature(byte[] logListBytes, byte[] signatureBytes)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(GoogleCtLogListPublicKeySpki, out _);
        return rsa.VerifyData(logListBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static LogSnapshot Parse(byte[] logListBytes, byte[] signatureBytes)
    {
        if (!VerifyGoogleLogListSignature(logListBytes, signatureBytes))
            throw new CryptographicException("Invalid CT list signature.");

        var logList = JsonSerializer.Deserialize(logListBytes, CtJson.Default.LogList);
        if (logList?.Operators is null)
            throw new InvalidDataException("Unable to deserialize Google CT log list.");

        var parsedLogs = new Dictionary<string, TrustedLogInfo>(StringComparer.Ordinal);

        foreach (var ctOperator in logList.Operators)
        {
            AddOperatorLogs(ctOperator?.Logs, parsedLogs);
            AddOperatorLogs(ctOperator?.TiledLogs, parsedLogs);
        }

        if (parsedLogs.Count == 0)
            throw new InvalidDataException("The verified CT log list did not contain usable log keys.");

        return new LogSnapshot(DateTimeOffset.Parse(logList.LogListTimestamp!, CultureInfo.InvariantCulture), parsedLogs);
    }

    private static void AddOperatorLogs(IEnumerable<Log>? logs, IDictionary<string, TrustedLogInfo> destination)
    {
        if (logs is null) return;

        foreach (var log in logs)
        {
            if (string.IsNullOrWhiteSpace(log.LogId) || string.IsNullOrWhiteSpace(log.Key))
                continue;

            byte[] logIdBytes;
            byte[] keyBytes;

            try
            {
                logIdBytes = Convert.FromBase64String(log.LogId);
                keyBytes = Convert.FromBase64String(log.Key);
            }
            catch (FormatException)
            {
                continue;
            }

            if (logIdBytes.Length != 32) continue;

            ECDsa? ecdsaKey = null;
            RSA? rsaKey = null;

            try
            {
                ecdsaKey = ECDsa.Create();
                ecdsaKey.ImportSubjectPublicKeyInfo(keyBytes, out _);
            }
            catch (CryptographicException)
            {
                ecdsaKey?.Dispose();
                ecdsaKey = null;

                try
                {
                    rsaKey = RSA.Create();
                    rsaKey.ImportSubjectPublicKeyInfo(keyBytes, out _);
                }
                catch (CryptographicException)
                {
                    rsaKey?.Dispose();
                    continue; // Key is neither valid ECDSA nor RSA, skip log
                }
            }

            destination[log.LogId] = new TrustedLogInfo(log.State, ecdsaKey, rsaKey);
        }
    }

    internal static bool Verify(object sender, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors != SslPolicyErrors.None || cert is not X509Certificate2 leaf || chain is null)
            return false;

        if (chain.ChainStatus.Any(status => (status.Status & X509ChainStatusFlags.Revoked) != 0))
            return false;

        var trustedLogs = (Volatile.Read(ref updated) ?? Bundled.Value).Logs;
        DateTimeOffset utcNow = DateTimeOffset.UtcNow;

        if (!IsCertificateTimeValid(leaf, utcNow))
        {
            return false;
        }

        if (!TryGetIssuerKeyHashCandidates(chain, leaf, out var issuerKeyHashCandidates))
        {
            return false;
        }

        var sctExtension = leaf.Extensions[EmbeddedSctListOid];
        if (sctExtension is null)
        {
            return false;
        }

        if (!TryExtractScts(sctExtension.RawData, out var scts))
        {
            return false;
        }

        if (!TryGetTbsCertificateWithoutSct(leaf, out byte[]? tbsWithoutSct))
        {
            return false;
        }

        int validScts = 0;
        var validLogIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var sct in scts)
        {
            if (sct.Version != SctVersionV1)
                continue;

            if (!IsSctTimestampPlausible(sct.Timestamp, leaf, utcNow))
                continue;

            string logIdBase64 = Convert.ToBase64String(sct.LogId);

            if (!trustedLogs.TryGetValue(logIdBase64, out var logInfo))
                continue;

            if (!IsAcceptedLogState(logInfo.State, sct.Timestamp))
                continue;

            // Ensure we don't double-count SCTs from the same Log ID
            if (!validLogIds.Add(logIdBase64))
                continue;

            if (VerifySctSignatureAgainstAnyIssuerHash(sct, logInfo, issuerKeyHashCandidates, tbsWithoutSct))
                validScts++;
        }

        return validScts >= MinimumValidScts;
    }

    private static bool IsCertificateTimeValid(X509Certificate2 certificate, DateTimeOffset utcNow)
    {
        var now = utcNow.UtcDateTime;
        return now >= certificate.NotBefore.ToUniversalTime() && now <= certificate.NotAfter.ToUniversalTime();
    }

    private static bool TryGetIssuerKeyHashCandidates(X509Chain chain, X509Certificate2 leaf, [NotNullWhen(true)] out List<byte[]>? issuerKeyHashes)
    {
        issuerKeyHashes = null;
        if (chain.ChainElements.Count < 2) return false;

        var seenHashes = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<byte[]>();

        // Try to locate the specific issuer by matching Subject/Issuer string
        for (int i = 1; i < chain.ChainElements.Count; i++)
        {
            var candidate = chain.ChainElements[i].Certificate;
            if (string.Equals(candidate.Subject, leaf.Issuer, StringComparison.OrdinalIgnoreCase))
                AddIssuerKeyHashCandidate(candidate, candidates, seenHashes);
        }

        // Include remaining issuers to support delegated precertificate-signing certs.
        for (int i = 1; i < chain.ChainElements.Count; i++)
            AddIssuerKeyHashCandidate(chain.ChainElements[i].Certificate, candidates, seenHashes);

        if (candidates.Count == 0)
            return false;

        issuerKeyHashes = candidates;
        return true;
    }

    private static void AddIssuerKeyHashCandidate(X509Certificate2 certificate, ICollection<byte[]> destination, ISet<string> seenHashes)
    {
        if (!TryComputeSubjectPublicKeyHash(certificate, out var hash))
            return;

        string hashId = Convert.ToHexString(hash);
        if (!seenHashes.Add(hashId))
            return;

        destination.Add(hash);
    }

    private static bool TryComputeSubjectPublicKeyHash(X509Certificate2 certificate, [NotNullWhen(true)] out byte[]? hash)
    {
        hash = null;

        try
        {
            byte[] subjectPublicKeyInfo = certificate.PublicKey.ExportSubjectPublicKeyInfo();
            hash = SHA256.HashData(subjectPublicKeyInfo);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    internal static bool IsAcceptedLogState(State? state, ulong sctTimestamp)
    {
        if (state is null) return false;

        if (state.Usable is not null)
            return IsOnOrAfterStateTimestamp(state.Usable, sctTimestamp);
        // A frozen log signs nothing new; what it signed until that moment is still valid.
        if (state.Readonly is not null)
            return !TryGetStateTimestampMilliseconds(state.Readonly, out ulong readonlyTimestamp) || sctTimestamp <= readonlyTimestamp;
        if (state.Qualified is not null)
            return IsOnOrAfterStateTimestamp(state.Qualified, sctTimestamp);
        if (state.Retired is not null && TryGetStateTimestampMilliseconds(state.Retired, out ulong retiredTimestamp))
            return sctTimestamp <= retiredTimestamp;

        return false;
    }

    private static bool IsOnOrAfterStateTimestamp(StateInfo state, ulong sctTimestamp)
    {
        if (!TryGetStateTimestampMilliseconds(state, out ulong stateTimestamp))
            return true;

        return sctTimestamp >= stateTimestamp;
    }

    private static bool TryGetStateTimestampMilliseconds(StateInfo state, out ulong timestampMs)
    {
        timestampMs = 0;
        if (string.IsNullOrWhiteSpace(state.Timestamp)) return false;

        if (!DateTimeOffset.TryParse(state.Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp))
            return false;

        long unixMs = timestamp.ToUnixTimeMilliseconds();
        if (unixMs < 0) return false;

        timestampMs = (ulong)unixMs;
        return true;
    }

    private static bool VerifySctSignatureAgainstAnyIssuerHash(in SctData sct, TrustedLogInfo logInfo, IReadOnlyList<byte[]> issuerKeyHashes, byte[] tbsWithoutSct)
    {
        foreach (var issuerKeyHash in issuerKeyHashes)
        {
            if (VerifySctSignature(sct, logInfo, issuerKeyHash, tbsWithoutSct))
                return true;
        }

        return false;
    }

    private static bool VerifySctSignature(in SctData sct, TrustedLogInfo logInfo, byte[] issuerKeyHash, byte[] tbsWithoutSct)
    {
        HashAlgorithmName? hashAlgorithm = sct.HashAlgorithm switch
        {
            2 => HashAlgorithmName.SHA1,
            4 => HashAlgorithmName.SHA256,
            5 => HashAlgorithmName.SHA384,
            6 => HashAlgorithmName.SHA512,
            _ => null
        };

        if (hashAlgorithm is null)
            return false;

        byte[] signedData = BuildSignedDataForEmbeddedSct(sct, issuerKeyHash, tbsWithoutSct);

        try
        {
            if (logInfo.EcdsaKey is not null && sct.SignatureAlgorithm == 3)
            {
                return logInfo.EcdsaKey.VerifyData(signedData, sct.Signature, hashAlgorithm.Value, DSASignatureFormat.Rfc3279DerSequence);
            }

            if (logInfo.RsaKey is not null && sct.SignatureAlgorithm == 1)
            {
                return logInfo.RsaKey.VerifyData(signedData, sct.Signature, hashAlgorithm.Value, RSASignaturePadding.Pkcs1);
            }
        }
        catch (CryptographicException)
        {
            // Invalid signature format
        }

        return false;
    }

    private static bool IsSctTimestampPlausible(ulong sctTimestamp, X509Certificate2 leaf, DateTimeOffset utcNow)
    {
        if (!TryConvertMillisecondsToDateTimeOffset(sctTimestamp, out var sctDateTime))
            return false;

        if (sctDateTime > utcNow + MaximumFutureSctSkew)
            return false;

        if (sctDateTime.UtcDateTime > leaf.NotAfter.ToUniversalTime())
            return false;

        return true;
    }

    private static bool TryConvertMillisecondsToDateTimeOffset(ulong unixMilliseconds, out DateTimeOffset value)
    {
        value = default;
        if (unixMilliseconds > long.MaxValue)
            return false;

        try
        {
            value = DateTimeOffset.FromUnixTimeMilliseconds((long)unixMilliseconds);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static byte[] BuildSignedDataForEmbeddedSct(in SctData sct, byte[] issuerKeyHash, byte[] tbsWithoutSct)
    {
        int totalLength = 12 + issuerKeyHash.Length + 3 + tbsWithoutSct.Length + 2 + sct.Extensions.Length;
        byte[] signedData = new byte[totalLength];

        var span = signedData.AsSpan();

        span[0] = sct.Version;
        span[1] = SctSignatureTypeCertificateTimestamp;

        BinaryPrimitives.WriteUInt64BigEndian(span.Slice(2, 8), sct.Timestamp);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(10, 2), CtLogEntryTypePrecertificate);

        issuerKeyHash.CopyTo(span.Slice(12));
        int offset = 12 + issuerKeyHash.Length;

        // Write 24-bit length for TBS
        span[offset++] = (byte)((tbsWithoutSct.Length >> 16) & 0xFF);
        span[offset++] = (byte)((tbsWithoutSct.Length >> 8) & 0xFF);
        span[offset++] = (byte)(tbsWithoutSct.Length & 0xFF);

        tbsWithoutSct.CopyTo(span.Slice(offset));
        offset += tbsWithoutSct.Length;

        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), (ushort)sct.Extensions.Length);
        offset += 2;

        if (sct.Extensions.Length > 0)
            sct.Extensions.CopyTo(span.Slice(offset));

        return signedData;
    }

    private static bool TryGetTbsCertificateWithoutSct(X509Certificate2 certificate, [NotNullWhen(true)] out byte[]? tbsWithoutSct)
    {
        tbsWithoutSct = null;
        try
        {
            var certReader = new AsnReader(certificate.RawData, AsnEncodingRules.DER);
            var certSequence = certReader.ReadSequence();
            var tbsEncoded = certSequence.ReadEncodedValue();

            var tbsReader = new AsnReader(tbsEncoded, AsnEncodingRules.DER);
            var tbsSequence = tbsReader.ReadSequence();

            var writer = new AsnWriter(AsnEncodingRules.DER);
            writer.PushSequence();

            bool removedSct = false;

            while (tbsSequence.HasData)
            {
                Asn1Tag tag = tbsSequence.PeekTag();

                if (tag.HasSameClassAndValue(ContextSpecific3))
                {
                    var extensionsWrapper = tbsSequence.ReadSequence(ContextSpecific3);
                    var extensionsSequence = extensionsWrapper.ReadSequence();
                    var retainedExtensions = new List<ReadOnlyMemory<byte>>();

                    while (extensionsSequence.HasData)
                    {
                        var extensionEncoded = extensionsSequence.ReadEncodedValue();
                        var extensionReader = new AsnReader(extensionEncoded, AsnEncodingRules.DER);
                        var extensionSequence = extensionReader.ReadSequence();
                        string extensionOid = extensionSequence.ReadObjectIdentifier();

                        if (string.Equals(extensionOid, EmbeddedSctListOid, StringComparison.Ordinal))
                            removedSct = true;
                        else
                            retainedExtensions.Add(extensionEncoded);
                    }

                    // Only write the extensions block [3] if there are remaining extensions
                    if (retainedExtensions.Count > 0)
                    {
                        writer.PushSequence(ContextSpecific3);
                        writer.PushSequence();
                        foreach (var ext in retainedExtensions)
                            writer.WriteEncodedValue(ext.Span);
                        writer.PopSequence();
                        writer.PopSequence(ContextSpecific3);
                    }
                }
                else
                {
                    writer.WriteEncodedValue(tbsSequence.ReadEncodedValue().Span);
                }
            }

            writer.PopSequence();

            if (!removedSct) return false;

            tbsWithoutSct = writer.Encode();
            return true;
        }
        catch (AsnContentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryExtractScts(byte[] extensionRawData, [NotNullWhen(true)] out List<SctData>? scts)
    {
        scts = null;
        try
        {
            var reader = new AsnReader(extensionRawData, AsnEncodingRules.DER);
            byte[] serializedSctList = reader.ReadOctetString();

            if (reader.HasData || serializedSctList.Length < 2) return false;

            ushort sctListLength = BinaryPrimitives.ReadUInt16BigEndian(serializedSctList.AsSpan(0, 2));
            if (sctListLength != serializedSctList.Length - 2) return false;

            scts = new List<SctData>();
            int offset = 2;

            while (offset < serializedSctList.Length)
            {
                if (serializedSctList.Length - offset < 2) return false;

                ushort sctLength = BinaryPrimitives.ReadUInt16BigEndian(serializedSctList.AsSpan(offset, 2));
                offset += 2;

                if (sctLength == 0 || serializedSctList.Length - offset < sctLength) return false;

                if (!TryParseSct(serializedSctList.AsSpan(offset, sctLength), out var parsedSct))
                    return false;

                scts.Add(parsedSct);
                offset += sctLength;
            }

            return scts.Count > 0;
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    private static bool TryParseSct(ReadOnlySpan<byte> rawSct, out SctData sct)
    {
        sct = default;
        if (rawSct.Length < 47) return false;

        int p = 0;
        byte version = rawSct[p++];
        byte[] logId = rawSct.Slice(p, 32).ToArray();
        p += 32;

        ulong timestamp = BinaryPrimitives.ReadUInt64BigEndian(rawSct.Slice(p, 8));
        p += 8;

        ushort extensionsLength = BinaryPrimitives.ReadUInt16BigEndian(rawSct.Slice(p, 2));
        p += 2;

        if (rawSct.Length - p < extensionsLength + 4) return false;

        byte[] extensions = rawSct.Slice(p, extensionsLength).ToArray();
        p += extensionsLength;

        byte hashAlgorithm = rawSct[p++];
        byte signatureAlgorithm = rawSct[p++];

        ushort signatureLength = BinaryPrimitives.ReadUInt16BigEndian(rawSct.Slice(p, 2));
        p += 2;

        if (signatureLength == 0 || rawSct.Length - p != signatureLength) return false;

        byte[] signature = rawSct.Slice(p, signatureLength).ToArray();

        sct = new SctData(version, logId, timestamp, extensions, hashAlgorithm, signatureAlgorithm, signature);
        return true;
    }

    // --- Modern Models ---

    private sealed class TrustedLogInfo : IDisposable
    {
        public State? State { get; }
        public ECDsa? EcdsaKey { get; }
        public RSA? RsaKey { get; }

        public TrustedLogInfo(State? state, ECDsa? ecdsaKey, RSA? rsaKey)
        {
            State = state;
            EcdsaKey = ecdsaKey;
            RsaKey = rsaKey;
        }

        public void Dispose()
        {
            EcdsaKey?.Dispose();
            RsaKey?.Dispose();
        }
    }

    // Switched to readonly struct to reduce GC allocations on heavy parsing
    private readonly struct SctData
    {
        public byte Version { get; }
        public byte[] LogId { get; }
        public ulong Timestamp { get; }
        public byte[] Extensions { get; }
        public byte HashAlgorithm { get; }
        public byte SignatureAlgorithm { get; }
        public byte[] Signature { get; }

        public SctData(byte version, byte[] logId, ulong timestamp, byte[] extensions, byte hashAlgorithm, byte signatureAlgorithm, byte[] signature)
        {
            Version = version;
            LogId = logId;
            Timestamp = timestamp;
            Extensions = extensions;
            HashAlgorithm = hashAlgorithm;
            SignatureAlgorithm = signatureAlgorithm;
            Signature = signature;
        }
    }

    // Using records for clean, lightweight JSON deserialization targets
    public record LogList(
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("log_list_timestamp")] string? LogListTimestamp,
        [property: JsonPropertyName("operators")] List<Operator>? Operators
    );

    public record Operator(
        [property: JsonPropertyName("logs")] List<Log>? Logs,
        [property: JsonPropertyName("tiled_logs")] List<Log>? TiledLogs
    );

    public record Log(
        [property: JsonPropertyName("log_id")] string? LogId,
        [property: JsonPropertyName("key")] string? Key,
        [property: JsonPropertyName("state")] State? State
    );

    public record State(
        [property: JsonPropertyName("usable")] StateInfo? Usable,
        [property: JsonPropertyName("readonly")] StateInfo? Readonly,
        [property: JsonPropertyName("retired")] StateInfo? Retired,
        [property: JsonPropertyName("qualified")] StateInfo? Qualified,
        [property: JsonPropertyName("pending")] StateInfo? Pending,
        [property: JsonPropertyName("rejected")] StateInfo? Rejected
    );

    public record StateInfo(
        [property: JsonPropertyName("timestamp")] string? Timestamp
    );
}


[JsonSerializable(typeof(CertificateTransparencyLog.LogList))]
internal partial class CtJson : JsonSerializerContext;
