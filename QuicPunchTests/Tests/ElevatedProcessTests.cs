using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

// De dónde puede cargar código un proceso elevado. No necesita permisos ni escribe nada.
internal static class ElevatedProcessTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    public static Task RunAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            Check(!ElevatedProcess.Restricted, "Only Windows elevation restricts library locations");
            return Task.CompletedTask;
        }
        const string files = @"C:\Program Files";
        Check(ElevatedProcess.ExtractionDirectoryFor(@"C:\Program Files\QuicNet-S-1-5\QuicNet.exe", files) == @"C:\Program Files\QuicNet-S-1-5",
            "The protected startup copy extracts beside itself");
        foreach (string? outside in new[] { @"C:\Users\a\Downloads\QuicNet.exe", @"C:\Program Files Evil\QuicNet.exe", null })
            Check(ElevatedProcess.ExtractionDirectoryFor(outside, files) == @"C:\Program Files\QuicNet",
                "An executable outside Program Files is not an extraction base: " + outside);
        string program = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Check(ElevatedProcess.IsProtected(Path.Combine(program, "ffmpeg", "bin", "ffmpeg.exe")), "Programs under Program Files are protected");
        Check(!ElevatedProcess.IsProtected(Path.Combine(program, "..", "Users", "ffmpeg.exe")) &&
            !ElevatedProcess.IsProtected(Path.Combine(Path.GetTempPath(), "ffmpeg.exe")) &&
            !ElevatedProcess.IsProtected("ffmpeg.exe"), "Traversal, user folders and bare names are not");
        return Task.CompletedTask;
    }
}
