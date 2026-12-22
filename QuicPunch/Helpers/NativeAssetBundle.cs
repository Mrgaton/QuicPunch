using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace QuicPunch.Helpers;

/// <summary>Extracts native dependencies embedded in the signed single-file AOT executable.</summary>
internal static class NativeAssetBundle
{
    private static string? _directory;
    private const string NumaLibrary = "libnuma.so.1";
    internal const string SessionNativeDirectoryName = "native";
    internal static string? UserDataDirectory { private get; set; }

    /// <summary>Path of a bundled program, or of its copy beside a development build.</summary>
    internal static string? Find(string name)
    {
        string path = Path.Combine(Prepare() ?? AppContext.BaseDirectory, name);
        return File.Exists(path) ? path : null;
    }

    internal static string? Prepare()
    {
        if (_directory != null) return _directory;
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return null;
        var assembly = typeof(NativeAssetBundle).Assembly;
        string[] resources = assembly.GetManifestResourceNames().Where(n => n.StartsWith("QuicNet.Native.", StringComparison.Ordinal)).Order().ToArray();
        if (resources.Length == 0) return null;
        // Content-addressed files isolate installed releases. A temporary session already owns its directory.
        using var identity = UserDataDirectory == null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var assets = new List<(string Name, byte[] Bytes)>();
        foreach (string resource in resources)
        {
            using var input = assembly.GetManifestResourceStream(resource)!;
            using var output = new MemoryStream();
            input.CopyTo(output);
            byte[] bytes = output.ToArray();
            identity?.AppendData(bytes);
            assets.Add((resource["QuicNet.Native.".Length..], bytes));
        }
        string data = UserDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (OperatingSystem.IsLinux() && !Path.IsPathFullyQualified(data))
            data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        if (!Path.IsPathFullyQualified(data)) throw new IOException("No se encuentra el directorio de datos del usuario.");
        string directory = identity == null ? Path.Combine(data, SessionNativeDirectoryName)
            : Path.Combine(data, "QuicNet", "native", Convert.ToHexString(identity.GetHashAndReset()));
        Directory.CreateDirectory(directory);
        foreach (var asset in assets)
        {
            string path = Path.Combine(directory, asset.Name);
            byte[] expected = SHA256.HashData(asset.Bytes);
            bool valid = File.Exists(path) && CryptographicOperations.FixedTimeEquals(SHA256.HashData(File.ReadAllBytes(path)), expected);
            if (!valid)
            {
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try { File.WriteAllBytes(temporary, asset.Bytes); File.Move(temporary, path, true); }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            if (OperatingSystem.IsLinux() && asset.Name is "quicnet-screencast" or "ffmpeg")
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        if (OperatingSystem.IsWindows() && !SetDllDirectory(directory)) throw new IOException("No se pudo configurar la carpeta de bibliotecas nativas.");
        // Explicit full paths prevent a library beside the downloaded EXE from shadowing embedded assets.
        string? mediaOverride = Environment.GetEnvironmentVariable("QUICNET_MEDIA_LIBRARY_DIRECTORY");
        string[] mediaLibraries = ["avutil-60.dll", "swscale-9.dll", "avcodec-62.dll", "avfilter-11.dll", "nettt_media.dll"];
        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(mediaOverride))
        {
            // Explicit user opt-in permits replacing LGPL libraries with ABI-compatible builds.
            // Other signed native components continue to use the verified embedded bundle.
            mediaOverride = Path.GetFullPath(mediaOverride);
            foreach (string name in mediaLibraries)
            {
                string path = Path.Combine(mediaOverride, name);
                if (!File.Exists(path) || LoadLibraryEx(path, 0, 8) == 0)
                    throw new IOException("No se pudo cargar la biblioteca multimedia alternativa: " + path);
            }
        }
        foreach (var asset in assets.Where(a => a.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).OrderBy(a => a.Name == "Photino.Native.dll" ? 1 : 0))
            if (string.IsNullOrWhiteSpace(mediaOverride) || !mediaLibraries.Contains(asset.Name))
                NativeLibrary.Load(Path.Combine(directory, asset.Name));
        // MsQuic links to libnuma, which many distributions do not install. Prefer the system's copy.
        if (OperatingSystem.IsLinux() && assets.Any(a => a.Name == NumaLibrary) && !NativeLibrary.TryLoad(NumaLibrary, out _))
            NativeLibrary.Load(Path.Combine(directory, NumaLibrary));
        if (OperatingSystem.IsLinux())
            // Optional GUI and FFmpeg dependencies are loaded on first use.
            foreach (var asset in assets.Where(a => a.Name.EndsWith(".so", StringComparison.Ordinal) &&
                a.Name is not ("Photino.Native.so" or "libnettt_media.so")))
                NativeLibrary.Load(Path.Combine(directory, asset.Name));
        return _directory = directory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDllDirectory(string path);
    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryEx(string path, nint file, uint flags);
}
