using System.IO.Compression;
using System.Security.Cryptography;

namespace QuicNet.Updates;

public static class UpdateCompression
{
    public const int Level = 19, WindowLog = 27;
    public static async Task CompressAsync(string input, string output, CancellationToken ct = default)
        => await CompressAsync(input, output, null, ct);

    public static async Task CompressAsync(string input, string output, byte[]? dictionaryBytes, CancellationToken ct = default, int level = Level)
    {
        using var dictionary = CreateDictionary(dictionaryBytes);
        await using var source = File.OpenRead(input);
        await using var destination = File.Create(output);
        await using var compressor = new ZstandardStream(destination, new ZstandardCompressionOptions
        {
            Quality = level,
            WindowLog2 = WindowLog,
            EnableLongDistanceMatching = true,
            Dictionary = dictionary
        }, leaveOpen: true);
        await source.CopyToAsync(compressor, ct);
    }

    public static Task DecompressAsync(string input, string output, long expectedSize, CancellationToken ct = default)
        => DecompressAsync(input, output, expectedSize, null, null, ct);

    public static Task DecompressAsync(string input, string output, long expectedSize, byte[] dictionaryBytes, CancellationToken ct = default)
        => DecompressAsync(input, output, expectedSize, null, dictionaryBytes, ct);

    internal static async Task DecompressAsync(string input, string output, long expectedSize, Action<byte[]>? verifyHash, CancellationToken ct)
        => await DecompressAsync(input, output, expectedSize, verifyHash, null, ct);

    private static ZstandardDictionary? CreateDictionary(byte[]? bytes)
    {
        if (bytes == null) return null;
        if (bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024) throw new InvalidDataException("Tamaño del diccionario Zstandard inválido.");
        return ZstandardDictionary.Create(bytes);
    }

    private static async Task DecompressAsync(string input, string output, long expectedSize, Action<byte[]>? verifyHash, byte[]? dictionaryBytes, CancellationToken ct)
    {
        if (expectedSize <= 0 || expectedSize > 512L * 1024 * 1024) throw new InvalidDataException("Tamaño descomprimido inválido.");
        using var dictionary = CreateDictionary(dictionaryBytes);
        await using var source = File.OpenRead(input);
        await using var decoder = new ZstandardStream(source, new ZstandardDecompressionOptions
        {
            MaxWindowLog2 = WindowLog,
            Dictionary = dictionary
        }, leaveOpen: true);
        await using var destination = File.Create(output);
        using var hash = verifyHash == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long total = 0;
        int count;
        while ((count = await decoder.ReadAsync(buffer, ct)) > 0)
        {
            total += count;
            if (total > expectedSize) throw new InvalidDataException("Zstandard supera el tamaño firmado.");
            hash?.AppendData(buffer.AsSpan(0, count));
            await destination.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        if (total != expectedSize) throw new InvalidDataException("La actualización descomprimida está incompleta.");
        if (hash != null) verifyHash!(hash.GetHashAndReset());
    }
}
