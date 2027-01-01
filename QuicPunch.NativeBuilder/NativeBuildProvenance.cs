using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class NativeBuildProvenance
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const string ManifestName = "native-provenance.json";

    internal static void RecordDesktop(string root, string rid, string destination, string toolchain, params string[] files) =>
        Record(root, rid, destination, toolchain, files.Select(name => (name, Path.Combine(destination, name))));

    internal static void RecordAndroid(string root, string rid, string toolchain)
    {
        var (destination, files) = AndroidAssets(root, rid);
        Record(root, rid, destination, toolchain, files);
    }

    internal static void VerifyAndroid(string root, string rid)
    {
        var (directory, files) = AndroidAssets(root, rid);
        string manifestPath = Path.Combine(directory, ManifestName);
        if (!File.Exists(manifestPath))
            throw new InvalidDataException($"Missing native provenance for {rid}. Rebuild with QuicPunch.AndroidProbe/build-native-android.sh.");
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), Json)
            ?? throw new InvalidDataException("Invalid native provenance manifest.");
        var expected = CreateManifest(root, rid, manifest.Toolchain, files);
        if (manifest.Abi != expected.Abi || manifest.TlsGroups != expected.TlsGroups || manifest.Rid != expected.Rid || manifest.MsQuicCommit != expected.MsQuicCommit ||
            manifest.OpenSslCommit != expected.OpenSslCommit || manifest.OpenSslVersion != expected.OpenSslVersion || manifest.OpusVersion != expected.OpusVersion ||
            string.IsNullOrWhiteSpace(manifest.Toolchain) || !manifest.Inputs.SequenceEqual(expected.Inputs) ||
            !manifest.Files.SequenceEqual(expected.Files))
            throw new InvalidDataException($"The {rid} native libraries do not match the source lock or their verified hashes. Rebuild them before packaging.");
        Console.WriteLine($"Verified native provenance for {rid}: MsQuic {manifest.MsQuicCommit}, OpenSSL {manifest.OpenSslVersion}, Opus {manifest.OpusVersion}.");
    }

    private static void Record(string root, string rid, string directory, string toolchain, IEnumerable<(string Name, string Path)> files)
    {
        var manifest = CreateManifest(root, rid, toolchain, files);
        string path = Path.Combine(directory, ManifestName);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(manifest, Json));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static Manifest CreateManifest(string root, string rid, string toolchain, IEnumerable<(string Name, string Path)> files)
    {
        const string builder = "QuicPunch.NativeBuilder/";
        const string bridge = "QuicPunch.AndroidProbe/native/";
        string[] inputs = [builder + "native-build.lock.json", builder + "msquic-openssl-pqc.patch",
            builder + "msquic-callback-query.patch", builder + "msquic-ack-frequency.patch", builder + "msquic-migration-guard.patch", builder + "msquic-openssl4.patch", builder + "msquic-cms.patch", builder + "msquic-bbr-implicit.patch", builder + "msquic-mask.patch",
            builder + "Program.cs", builder + "NativeBuilder.Linux.cs", builder + "NativeBuildProvenance.cs", bridge + "qp_identity.h", bridge + "qp_transport.c", bridge + "qp_opus.c", bridge + "qp_platform.h", bridge + "qp_datagram_queue.h"];
        string[] platformInputs = rid.StartsWith("android-", StringComparison.Ordinal)
            ? [bridge + "qp_probe.c", "QuicPunch.AndroidProbe/build-native-android.sh"]
            : [bridge + "CMakeLists.txt"];
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, inputs[0])));
        var pin = document.RootElement;
        return new(2, pin.GetProperty("tlsGroups").GetString()!, rid, pin.GetProperty("msQuicCommit").GetString()!, pin.GetProperty("openSslCommit").GetString()!,
            pin.GetProperty("openSslVersion").GetString()!, pin.GetProperty("opusVersion").GetString()!, toolchain,
            inputs.Concat(platformInputs).Select(name => new Entry(name, SourceHash(Path.Combine(root, name)))).ToArray(),
            files.Select(file => new Entry(file.Name, FileHash(file.Path))).ToArray());
    }

    private static (string Directory, (string Name, string Path)[] Files) AndroidAssets(string root, string rid)
    {
        var (directory, msquic) = rid switch
        {
            "android-arm64" => (Path.Combine(root, "QuicPunch.AndroidProbe/native/arm64-v8a"),
                Path.Combine(root, "QuicPunch/runtimes/android-arm64/native/libmsquic.so")),
            "android-x64" => (Path.Combine(root, "QuicPunch.AndroidProbe/bin/native/x86_64"), (string?)null),
            _ => throw new ArgumentOutOfRangeException(nameof(rid))
        };
        return (directory, [("libmsquic.so", msquic ?? Path.Combine(directory, "libmsquic.so")),
            ("libqp_transport.so", Path.Combine(directory, "libqp_transport.so")),
            ("libqp_probe.so", Path.Combine(directory, "libqp_probe.so"))]);
    }

    private static string SourceHash(string path) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal))));

    private static string FileHash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private sealed record Entry(string Name, string Sha256);
    private sealed record Manifest(int Abi, string TlsGroups, string Rid, string MsQuicCommit, string OpenSslCommit, string OpenSslVersion,
        string OpusVersion, string Toolchain, Entry[] Inputs, Entry[] Files);
}
