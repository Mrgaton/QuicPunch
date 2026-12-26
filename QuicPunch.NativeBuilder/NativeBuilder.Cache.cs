// Dónde compila el constructor nativo en Linux: una carpeta que no depende de quién compila. OpenSSL y Opus
// dejan dentro de las bibliotecas la ruta desde la que se compilaron, así que una caché bajo HOME publicaría
// el nombre de usuario. Va aparte de Program.cs porque la procedencia registra el hash de ese archivo y la
// ruta de la caché no cambia lo que hacen los binarios.
using System.Runtime.CompilerServices;

internal static partial class NativeBuilder
{
    private const string LinuxCache = "/var/tmp/qp_nb";

    [ModuleInitializer]
    internal static void UseNeutralLinuxCache()
    {
        // Solo al compilar para escritorio. El árbol de CMake de Android sigue apuntando a sus fuentes de siempre.
        string[] args = Environment.GetCommandLineArgs();
        if (!OperatingSystem.IsLinux() || args.Contains("--prepare-source") || args.Contains("--record-android") ||
            args.Contains("--verify-android") ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QUICNET_NATIVE_BUILD_CACHE")))
            return;

        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (new DirectoryInfo(LinuxCache).LinkTarget != null)
            throw new IOException($"{LinuxCache} is a link. Remove it or set QUICNET_NATIVE_BUILD_CACHE.");
        Directory.CreateDirectory(LinuxCache, OwnerOnly);
        // /var/tmp is shared. Only the owner can change the mode, so a folder made by someone else stops the build here.
        File.SetUnixFileMode(LinuxCache, OwnerOnly);
        Environment.SetEnvironmentVariable("QUICNET_NATIVE_BUILD_CACHE", LinuxCache);
    }
}
