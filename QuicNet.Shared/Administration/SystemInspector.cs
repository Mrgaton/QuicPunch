// Lo que se puede mirar de este equipo sin privilegios. El estado general sale en cualquier sistema; los servicios y los
// registros, solo donde hay systemd.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using QuicNet.Updates;

namespace QuicNet.Administration;

internal sealed class SystemInspector
{
    internal delegate Task<(int Code, string Output)> Runner(string program, string[] arguments, CancellationToken token);

    private const int MaxOutput = 512 * 1024;
    private readonly Runner _run;
    internal bool HasServices { get; }

    internal SystemInspector(Runner? run = null, bool? hasServices = null)
    {
        _run = run ?? RunAsync;
        HasServices = hasServices ?? OperatingSystem.IsLinux() && Directory.Exists("/run/systemd/system");
    }

    internal static SystemStatus Status(QuicPunch.NodeHealth health)
    {
        string system = RuntimeInformation.OSDescription;
        double[] load = [];
        long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, available = 0, uptime = Environment.TickCount64 / 1000;
        if (OperatingSystem.IsLinux())
        {
            system = Lines("/etc/os-release").FirstOrDefault(line => line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))?[12..].Trim('"') ?? system;
            load = (Lines("/proc/loadavg").FirstOrDefault() ?? "").Split(' ').Take(3)
                .Select(part => double.TryParse(part, CultureInfo.InvariantCulture, out double value) ? value : 0).ToArray();
            var memory = Lines("/proc/meminfo");
            total = Memory(memory, "MemTotal:") ?? total;
            available = Memory(memory, "MemAvailable:") ?? 0;
        }
        var problems = health.Transports.Where(item => item is { Wanted: true, Running: false })
            .Select(item => $"{item.Name}: {item.LastError ?? "todavía no está en marcha"}")
            .Concat(health.Workers.Where(item => !item.Running).Select(item => $"{item.Name}: {item.LastError}")).ToArray();
        return new(Environment.MachineName, system, ReleaseIdentity.Version, RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            Environment.ProcessorCount, uptime, load, total, available, Disks(), File.Exists("/run/reboot-required"),
            (long)(DateTime.UtcNow - Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds, problems);
    }

    private static long? Memory(string[] lines, string name) =>
        lines.FirstOrDefault(line => line.StartsWith(name, StringComparison.Ordinal))?[name.Length..].Replace("kB", "").Trim() is { } value &&
        long.TryParse(value, CultureInfo.InvariantCulture, out long kilobytes) ? kilobytes * 1024 : null;

    private static string[] Lines(string path)
    {
        try { return File.ReadAllLines(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static SystemDisk[] Disks()
    {
        var found = new List<SystemDisk>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            // Una unidad de red caída bloquearía la respuesta: solo discos de este equipo.
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.TotalSize < 64L << 20 ||
                    drive.DriveFormat is "squashfs" or "overlay" or "tmpfs" or "devtmpfs" or "efivarfs") continue;
                // El mismo sistema de archivos montado en varios sitios se cuenta una vez.
                if (found.Any(disk => disk.Total == drive.TotalSize && disk.Free == drive.AvailableFreeSpace)) continue;
                found.Add(new(drive.Name, drive.TotalSize, drive.AvailableFreeSpace));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (found.Count == 32) break;
        }
        return [.. found];
    }

    internal async Task<SystemService[]> ServicesAsync(CancellationToken token)
    {
        // La salida en JSON de systemctl no existe en todas las versiones en uso.
        string output = await ReadAsync("systemctl", ["list-units", "--type=service", "--all", "--plain", "--no-legend", "--no-pager", "--full"], token).ConfigureAwait(false);
        return output.Split('\n').Select(line => line.Split(' ', 5, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(part => part.Length >= 4 && part[1] != "not-found" && SystemWire.NormalizeService(part[0]) == part[0])
            .Select(part => new SystemService(part[0], part.Length > 4 ? part[4] : "", part[2], part[3])).Take(1000).ToArray();
    }

    internal async Task<SystemService?> ServiceAsync(string name, CancellationToken token)
    {
        string output = await ReadAsync("systemctl", ["show", "--no-pager",
            "--property=Id,Description,LoadState,ActiveState,SubState,UnitFileState,NRestarts,MemoryCurrent,StateChangeTimestamp", "--", name], token).ConfigureAwait(false);
        var values = output.Split('\n').Select(line => line.Split('=', 2)).Where(pair => pair.Length == 2)
            .GroupBy(pair => pair[0]).ToDictionary(group => group.Key, group => group.First()[1].Trim());
        string Value(string key) => values.GetValueOrDefault(key) ?? "";
        if (Value("LoadState") is "" or "not-found") return null;
        return new(Value("Id"), Value("Description"), Value("ActiveState"), Value("SubState"), Value("UnitFileState") is { Length: > 0 } enabled ? enabled : null,
            int.TryParse(Value("NRestarts"), out int restarts) ? restarts : 0, long.TryParse(Value("MemoryCurrent"), out long memory) ? memory : 0,
            Value("StateChangeTimestamp") is { Length: > 0 } since ? since : null);
    }

    internal async Task<string[]> LogsAsync(string name, int count, CancellationToken token)
    {
        string output = await ReadAsync("journalctl", ["--no-pager", "--quiet", "--output=short-iso",
            "--lines=" + Math.Clamp(count <= 0 ? 100 : count, 1, SystemWire.MaxLines), "--unit=" + name], token).ConfigureAwait(false);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // Lo último es lo que importa si no cabe todo.
        int size = 0, first = lines.Length;
        while (first > 0 && (size += Math.Min(lines[first - 1].Length, 4000)) < 128 * 1024) first--;
        return lines[first..].Select(line => line.Length > 4000 ? line[..4000] + "…" : line).ToArray();
    }

    private async Task<string> ReadAsync(string program, string[] arguments, CancellationToken token)
    {
        var (code, output) = await _run(program, arguments, token).ConfigureAwait(false);
        return code == 0 ? output : throw new InvalidOperationException(output.Trim() is { Length: > 0 } text ? text[..Math.Min(text.Length, 500)] : $"{program} ha terminado con el código {code}.");
    }

    internal static async Task<(int Code, string Output)> RunAsync(string program, string[] arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        // Los estados se interpretan: no pueden depender del idioma del equipo.
        start.Environment["LC_ALL"] = "C.UTF-8";
        start.Environment["SYSTEMD_COLORS"] = "0";
        using var process = Process.Start(start) ?? throw new IOException("No se pudo ejecutar " + program + ".");
        process.StandardInput.Close();
        try
        {
            var output = ReadLimitedAsync(process.StandardOutput, token);
            var errors = ReadLimitedAsync(process.StandardError, token);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            string text = await output.ConfigureAwait(false), problem = await errors.ConfigureAwait(false);
            return (process.ExitCode, process.ExitCode == 0 ? text : problem + text);
        }
        catch { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } throw; }
    }

    private static async Task<string> ReadLimitedAsync(StreamReader reader, CancellationToken token)
    {
        var text = new System.Text.StringBuilder();
        char[] buffer = new char[8192];
        int read;
        // Lo que sobra se lee y se descarta: si no, el programa se quedaría esperando.
        while ((read = await reader.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            if (text.Length < MaxOutput) text.Append(buffer, 0, Math.Min(read, MaxOutput - text.Length));
        return text.ToString();
    }
}
