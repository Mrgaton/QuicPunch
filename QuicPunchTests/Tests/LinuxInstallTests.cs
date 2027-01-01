using System.Diagnostics;
using QuicNet;

namespace QuicPunchTests.Tests;

/// <summary>The menu entry of an installed Linux copy, always in a temporary data folder.</summary>
public static class LinuxInstallTests
{
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsLinux()) { Console.WriteLine("SKIP: desktop entries belong to Linux."); return; }
        WindowFailure();
        await UpdateHandoverAsync();
        string root = Directory.CreateTempSubdirectory("quicnet-menu-").FullName;
        try
        {
            string data = Path.Combine(root, "data"), system = Path.Combine(root, "system");
            string entry = Path.Combine(data, "applications", "quicnet.desktop");
            string Program(string name)
            {
                string path = Path.Combine(root, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "#!/bin/sh\nprintf '%s\\n' \"$0\" \"$@\" > \"$QUICNET_TEST_OUTPUT\"\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return path;
            }
            bool Ensure(string executable) => DesktopAppPlatform.EnsureMenuEntry(executable, data, [system]);
            string installed = Program("bin/quicnet"), other = Program("other/QuicNet");

            Check(Ensure(installed), "A release without a menu entry adds it");
            string content = File.ReadAllText(entry);
            Check(!content.Contains("NoDisplay") && !content.Contains("Hidden") && content.Contains("\nName=QuicNet\n") &&
                content.Contains("\nCategories=Network;") && content.Contains("\nStartupWMClass=quicnet\n"), "The entry is visible and names the window");
            string icon = content.Split('\n').Single(line => line.StartsWith("Icon=", StringComparison.Ordinal))["Icon=".Length..];
            Check(File.ReadAllBytes(icon).AsSpan(1, 3).SequenceEqual("PNG"u8), "The icon it names exists");
            Check(Directory.GetFiles(Path.GetDirectoryName(entry)!).Length == 1, "No partial file is left behind");
            await ValidateAsync(entry);

            Check(!Ensure(installed) && !Ensure(other) && File.ReadAllText(entry) == content, "A working entry is kept, also when another copy starts");
            File.WriteAllText(entry, content + "NoDisplay=true\n");
            Check(!Ensure(installed), "A change made by the user to a working entry is kept");
            File.Delete(installed);
            Check(Ensure(other) && File.ReadAllText(entry).Contains($"\nExec=\"{other}\"\n"), "An entry whose program is gone is repaired");

            File.WriteAllText(entry, $"[Desktop Entry]\nType=Application\nName=QuicNet\nExec=\"{other}\" --browser\nTerminal=false\nCategories=Network;\n");
            Check(Ensure(other) && File.ReadAllText(entry) is var upgraded && upgraded.Contains("\nIcon=") && upgraded.Contains($"\nExec=\"{other}\" --browser\n"),
                "The entry of earlier versions gains the icon and keeps its options");

            const string foreign = "[Desktop Entry]\nType=Application\nName=My QuicNet\nExec=/missing\n";
            File.WriteAllText(entry, foreign);
            Check(!Ensure(other) && File.ReadAllText(entry) == foreign, "An entry QuicNet did not create is never replaced");
            File.Delete(entry);
            File.CreateSymbolicLink(entry, Path.Combine(root, "elsewhere.desktop"));
            Check(!Ensure(other) && new FileInfo(entry).LinkTarget != null, "A link is never replaced");
            File.Delete(entry);
            Directory.CreateDirectory(Path.Combine(system, "applications"));
            File.WriteAllText(Path.Combine(system, "applications", "quicnet.desktop"), foreign);
            Check(!Ensure(other) && !File.Exists(entry), "The entry of a system package is not hidden");
            Directory.Delete(system, true);

            // GLib busca el programa sin deshacer %%, así que no abre ninguna ruta con %; el formato sí la admite.
            string percent = Program("100% p/quicnet");
            Check(Ensure(percent) && !Ensure(percent), "A path with a percent sign is written and read back");
            await ValidateAsync(entry);
            File.Delete(percent);

            string odd = Program("odd $HOME `x` \"q\" \\ ñ/quicnet");
            Check(Ensure(odd) && !Ensure(odd), "An unusual path is written and read back");
            await ValidateAsync(entry);
            await LaunchAsync(entry, odd, root);

            Check(DesktopAppPlatform.EnsureLinkEntry(odd, data) && !DesktopAppPlatform.EnsureLinkEntry(odd, data), "The link handler is written once");
            string link = Path.Combine(data, "applications", "quicpunch.desktop");
            Check(File.ReadAllText(link).Contains("\nNoDisplay=true\n"), "The link handler stays out of the menu");
            await ValidateAsync(link);
            Check(DesktopAppPlatform.IsTemporaryPath("/tmp/x/QuicNet") && !DesktopAppPlatform.IsTemporaryPath("/home/user/.local/bin/quicnet"),
                "Temporary copies are not registered");

            string commands = Path.Combine(root, "commands"), command = Path.Combine(commands, "quicnet"), old = Program("old/QuicNet-linux-x64.bin");
            bool Link(string executable) => DesktopAppPlatform.EnsureCommand(executable, commands, [system]);
            Check(Link(old) && new FileInfo(command).LinkTarget == old && !Link(other), "The terminal command is linked once and a working one is kept");
            File.Delete(old);
            Check(Link(other) && new FileInfo(command).LinkTarget == other, "A broken link to QuicNet is repaired");
            File.Delete(command);
            File.CreateSymbolicLink(command, Path.Combine(root, "someone-else"));
            Check(!Link(other), "A link to something else is never replaced");
            File.Delete(command);
            File.WriteAllText(command, "mine");
            Check(!Link(other) && File.ReadAllText(command) == "mine", "Nor is a program of the user");
            File.Delete(command);
            Directory.CreateDirectory(system);
            File.WriteAllText(Path.Combine(system, "quicnet"), "");
            Check(!Link(other) && !Path.Exists(command), "The command of a system installation is not hidden");

            string before = Snapshot();
            DesktopAppPlatform.RegisterLinuxApplication("/home/user/.local/bin/quicnet");
            Check(Snapshot() == before, "A development build leaves the real menu alone");
        }
        finally { Directory.Delete(root, true); }
    }

    private static string Snapshot() => string.Join("\n", new[] { "quicnet.desktop", "quicpunch.desktop" }
        .Select(name => new FileInfo(Path.Combine(DesktopAppPlatform.LinuxDataHome(), "applications", name)))
        .Append(new FileInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "quicnet")))
        .Select(file => file.Exists ? $"{file.Length} {file.LastWriteTimeUtc.Ticks}" : "missing"));

    private static async Task ValidateAsync(string entry)
    {
        if (await RunAsync("desktop-file-validate", [entry]) is not { } result) { Console.WriteLine("SKIP: desktop-file-validate is not installed."); return; }
        Check(result.Code == 0, "desktop-file-validate accepts " + Path.GetFileName(entry) + " " + result.Output);
    }

    // GLib lee la entrada y arranca el programa como lo hacen los menús.
    /// <summary>Every process converts the start time by itself, so the helper that updates reads a slightly different one.</summary>
    private static async Task UpdateHandoverAsync()
    {
        using var original = Process.Start("sleep", "1");
        long started = original.StartTime.ToUniversalTime().Ticks;
        bool refused = false;
        try { await WindowsAutoUpdate.WaitForOriginalAsync(original.Id, started - TimeSpan.TicksPerHour); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused && !original.HasExited, "Another process with the same number is not taken for the original");
        await WindowsAutoUpdate.WaitForOriginalAsync(original.Id, started + TimeSpan.TicksPerMillisecond);
        Check(original.HasExited, "The updater waits for the original although its start time differs by a millisecond");
        await WindowsAutoUpdate.WaitForOriginalAsync(original.Id, started);
        Check(true, "An original that already ended does not stop the update");
    }

    private static void WindowFailure()
    {
        var missing = new Exception("Native code exception.", new DllNotFoundException("Photino.Native"));
        Check(DesktopWindowManager.FailureHint(missing).Contains("WebKitGTK 4.1") && DesktopWindowManager.DescribeFailure(missing).Contains("Photino.Native"),
            "A missing library is named instead of opening the browser");
        Check(DesktopWindowManager.FailureHint(new Exception("Native code exception.", new InvalidOperationException("GTK"))).EndsWith("Motivo: GTK"),
            "Any other failure gives its own reason");
    }

    private static async Task LaunchAsync(string entry, string executable, string root)
    {
        string output = Path.Combine(root, "launched.txt");
        if (await RunAsync("gio", ["launch", entry], ("QUICNET_TEST_OUTPUT", output)) is not { } result) { Console.WriteLine("SKIP: gio is not installed."); return; }
        for (int i = 0; i < 50 && !File.Exists(output); i++) await Task.Delay(100);
        await Task.Delay(100);
        Check(File.Exists(output) && File.ReadAllText(output) == executable + "\n", "The desktop starts exactly that program " + result.Output);
    }

    private static async Task<(int Code, string Output)?> RunAsync(string command, string[] arguments, params (string Name, string Value)[] environment)
    {
        var start = new ProcessStartInfo(command, arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in environment) start.Environment[name] = value;
        try
        {
            using var process = Process.Start(start)!;
            string output = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return (process.ExitCode, output.Trim());
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
}
