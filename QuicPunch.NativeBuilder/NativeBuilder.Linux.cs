// Lo propio de Linux: la compilación cruzada de ARM64 desde x64 y las comprobaciones de las bibliotecas,
// hechas con readelf para que valgan también con archivos de otra arquitectura.
using System.Runtime.InteropServices;

internal static partial class NativeBuilder
{
    private const string LinuxArmRid = "linux-arm64";
    private const string ArmTriplet = "aarch64-linux-gnu";

    private static bool IsLinuxRid(string rid) => rid is LinuxRid or LinuxArmRid;

    private static string ArchitectureOf(string rid) => rid == LinuxArmRid ? "arm64" : "x64";

    private static string PlatformOf(string rid) => rid == WindowsRid ? "windows" : "linux";

    private static bool IsCross(string rid) => rid == LinuxArmRid && RuntimeInformation.ProcessArchitecture != Architecture.Arm64;

    private static string OpenSslBuildDirectory(string sourceDirectory, string rid) =>
        Path.Combine(sourceDirectory, "build", PlatformOf(rid), ArchitectureOf(rid) + "_openssl", "_deps", "opensslquic-build");

    /// <summary>-OneBranch is what makes MsQuic pass its GCC toolchain file and the compiler prefix to OpenSSL.</summary>
    private static void AddLinuxTarget(List<string> arguments, string sourceDirectory, string rid)
    {
        arguments.AddRange(["-Arch", ArchitectureOf(rid), "-Platform", "linux"]);
        if (IsCross(rid))
            arguments.AddRange(["-OneBranch", "-ToolchainFile", Path.Combine(sourceDirectory, "cmake", "toolchains", "aarch64-linux.cmake")]);
    }

    private static IEnumerable<string> BridgeToolchain(string rid) => !IsCross(rid) ? [] :
        ["-DCMAKE_SYSTEM_NAME=Linux", "-DCMAKE_SYSTEM_PROCESSOR=aarch64", $"-DCMAKE_C_COMPILER={ArmTriplet}-gcc",
            $"-DCMAKE_CXX_COMPILER={ArmTriplet}-g++"];

    private static void VerifyLinuxLibrary(Toolchain tools, string library, string rid, string exportPrefix)
    {
        string readelf = FindTool("readelf", tools.Path);
        string header = Run(readelf, ["-hW", library], null, tools.Path, captureOutput: true);
        if (!header.Contains(rid == LinuxArmRid ? "AArch64" : "X86-64", StringComparison.Ordinal))
            throw new InvalidDataException($"{Path.GetFileName(library)} was not built for {rid}.");
        if (DependencyRegex().IsMatch(Run(readelf, ["-dW", library], null, tools.Path, captureOutput: true)))
            throw new InvalidDataException($"{Path.GetFileName(library)} unexpectedly has a dynamic dependency on libssl or libcrypto.");

        // OpenSSL's assembly passes arguments to its own helpers in registers that the dynamic linker overwrites
        // when it resolves a function on its first call. An exported helper is called that way and crashes, but
        // only on processors that choose that code (AVX-512 for SHA-3). A hidden one is always called directly.
        string[] exported = [.. Run(readelf, ["--dyn-syms", "-W", library], null, tools.Path, captureOutput: true)
            .Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(field => field.Length >= 8 && field[4] is "GLOBAL" or "WEAK" && field[6] is not ("UND" or "ABS"))
            .Select(field => field[7]).Where(name => !name.StartsWith(exportPrefix, StringComparison.Ordinal))];
        if (exported.Length != 0)
            throw new InvalidDataException($"{Path.GetFileName(library)} exports {exported.Length} internal symbols, such as " +
                $"{string.Join(", ", exported.Take(3))}. Only {exportPrefix}* may be visible.");
        Console.WriteLine($"Verified {Path.GetFileName(library)} for {rid}: only {exportPrefix}* is exported.");
    }
}
