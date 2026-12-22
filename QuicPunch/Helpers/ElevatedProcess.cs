namespace QuicPunch.Helpers;

/// <summary>
/// Un proceso de Windows con permisos de administrador no puede cargar ni ejecutar nada que un
/// programa sin ellos pueda sustituir: sería una forma de saltarse UAC.
/// </summary>
internal static class ElevatedProcess
{
    internal static bool Restricted => OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess;

    /// <summary>Carpeta solo escribible por administradores para lo que el proceso elevado extrae.</summary>
    internal static string ExtractionDirectory => ExtractionDirectoryFor(Environment.ProcessPath,
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));

    // La copia de inicio ya vive en Archivos de programa; un ejecutable elevado desde otro sitio no sirve de base.
    internal static string ExtractionDirectoryFor(string? executable, string programFiles) =>
        Path.GetDirectoryName(executable) is { Length: > 0 } folder && IsInside(folder, programFiles)
            ? folder : Path.Combine(programFiles, "QuicNet");

    internal static bool IsProtected(string path) => new[]
    {
        Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.Windows
    }.Any(folder => IsInside(path, Environment.GetFolderPath(folder)));

    internal static bool IsInside(string path, string folder) =>
        folder.Length > 0 && Path.IsPathFullyQualified(path) &&
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
}
