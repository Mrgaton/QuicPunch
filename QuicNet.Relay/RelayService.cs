// Instalación como servicio de systemd: el propio programa se copia, crea sus unidades y programa sus actualizaciones.
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace QuicNet.Relay;

internal static class RelayService
{
    internal const string Name = "quicnet-relay", ProgramPath = "/usr/local/bin/quicnet-relay", ConfigPath = "/etc/quicnet-relay.conf", DataPath = "/var/lib/quicnet-relay", UpdateFolder = "/var/lib/quicnet-relay-update";
    private const string Units = "/etc/systemd/system/", ModuleFile = "/etc/modules-load.d/quicnet-relay.conf";

    // Usuario propio sin privilegios, sin acceso al resto del sistema y con los ajustes leídos por systemd: así el archivo
    // puede contener una clave de acceso y ser solo de root.
    private const string Service = """
        [Unit]
        Description=QuicNet relay
        Documentation=https://github.com/Mrgaton/QuicPunch
        Wants=network-online.target
        After=network-online.target

        [Service]
        Type=notify
        ExecStart=/usr/local/bin/quicnet-relay run
        EnvironmentFile=/etc/quicnet-relay.conf
        DynamicUser=yes
        StateDirectory=quicnet-relay
        StateDirectoryMode=0700
        Restart=always
        RestartSec=5
        TimeoutStartSec=60
        TimeoutStopSec=20
        LimitNOFILE=65536
        MemoryMax=1G
        AmbientCapabilities=CAP_NET_BIND_SERVICE
        CapabilityBoundingSet=CAP_NET_BIND_SERVICE
        NoNewPrivileges=yes
        ProtectSystem=strict
        ProtectHome=yes
        PrivateTmp=yes
        PrivateDevices=yes
        ProtectKernelTunables=yes
        ProtectKernelModules=yes
        ProtectKernelLogs=yes
        ProtectControlGroups=yes
        ProtectClock=yes
        ProtectHostname=yes
        RestrictNamespaces=yes
        RestrictRealtime=yes
        RestrictSUIDSGID=yes
        LockPersonality=yes
        RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX AF_NETLINK
        SystemCallArchitectures=native
        SystemCallFilter=@system-service
        UMask=0077

        [Install]
        WantedBy=multi-user.target

        """;

    private const string UpdateService = """
        [Unit]
        Description=QuicNet relay update
        Wants=network-online.target
        After=network-online.target

        [Service]
        Type=oneshot
        ExecStart=/usr/local/bin/quicnet-relay update

        """;

    // De madrugada y a una hora distinta en cada equipo: actualizar corta las conexiones en curso unos segundos.
    private const string UpdateTimer = """
        [Unit]
        Description=Daily QuicNet relay update

        [Timer]
        OnCalendar=*-*-* 03:00
        RandomizedDelaySec=3h
        Persistent=true

        [Install]
        WantedBy=timers.target

        """;

    private const string Template = """
        # Settings of the QuicNet relay. After changing them: systemctl restart quicnet-relay

        # Name that points here, your public IP address or "auto". Gets a certificate from Let's Encrypt, accepting its terms.
        #RELAY_DOMAIN=auto
        # Shown on the relay's page.
        #RELAY_CONTACT=
        # Limits: Mbit/s for the whole relay and GB per month. 0 is unlimited.
        #RELAY_TOTAL_MBPS=0
        #RELAY_MONTHLY_GB=0
        # With a key, the relay is private.
        #RELAY_ACCESS_KEY=
        # Port to listen on if 443 is taken.
        #RELAY_PORT=443

        """;

    [System.Runtime.Versioning.SupportedOSPlatformGuard("linux")]
    private static bool Ready()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/run/systemd/system")) { Console.Error.WriteLine("This installs a systemd service, which this computer does not use. Run the relay with Docker or with \"quicnet-relay run\"."); return false; }
        if (!Environment.IsPrivilegedProcess) { Console.Error.WriteLine("Run this command as root, for example with sudo."); return false; }
        return true;
    }

    internal static async Task<int> InstallAsync(IReadOnlyDictionary<string, string> given)
    {
        if (!Ready()) return 1;
        string self = Environment.ProcessPath!;
        if (self != ProgramPath)
        {
            File.Copy(self, ProgramPath + ".new", overwrite: true);
            File.SetUnixFileMode(ProgramPath + ".new", (UnixFileMode)0b111_101_101);
            File.Move(ProgramPath + ".new", ProgramPath, overwrite: true);
        }
        RelayCertificates.WritePrivate(ConfigPath, Encoding.UTF8.GetBytes(Merge(File.Exists(ConfigPath) ? File.ReadAllText(ConfigPath) : Template, given)));
        File.WriteAllText($"{Units}{Name}.service", Service);
        File.WriteAllText($"{Units}{Name}-update.service", UpdateService);
        File.WriteAllText($"{Units}{Name}-update.timer", UpdateTimer);
        if ((await CommandAsync("modprobe", "tcp_bbr").ConfigureAwait(false)).Works) File.WriteAllText(ModuleFile, "tcp_bbr\n");
        await CommandAsync("systemctl", "daemon-reload").ConfigureAwait(false);
        await CommandAsync("systemctl", "enable", Name, $"{Name}-update.timer").ConfigureAwait(false);
        var (started, problem) = await CommandAsync("systemctl", "restart", Name).ConfigureAwait(false);
        await CommandAsync("systemctl", "start", $"{Name}-update.timer").ConfigureAwait(false);
        if (!started)
        {
            Console.Error.WriteLine($"The service was installed but did not start. {problem}");
            Console.Error.WriteLine((await CommandAsync("journalctl", "-u", Name, "-n", "15", "--no-pager", "-o", "cat").ConfigureAwait(false)).Output);
            return 1;
        }
        Console.WriteLine($"""
            The relay is running and starts by itself. It updates every night.
              Settings   {ConfigPath}  (after changing them: systemctl restart {Name})
              Status     quicnet-relay status
              Log        journalctl -u {Name}
              Remove     quicnet-relay uninstall
            """);
        return 0;
    }

    /// <summary>Los ajustes instalados, si este usuario puede leerlos.</summary>
    internal static Dictionary<string, string> Settings()
    {
        try
        {
            return File.ReadLines(ConfigPath).Select(line => line.Trim().Split('=', 2)).Where(pair => pair.Length == 2 && pair[0].StartsWith("RELAY_"))
                .GroupBy(pair => pair[0]).ToDictionary(pairs => pairs.Key, pairs => Unquote(pairs.Last()[1]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string Unquote(string value) => value.Length > 1 && value[0] == '"' && value[^1] == '"' ? value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\") : value;

    /// <summary>Pone los ajustes dados en su línea, comentada o no, y deja el resto del archivo como esté.</summary>
    internal static string Merge(string file, IReadOnlyDictionary<string, string> given)
    {
        var lines = file.TrimEnd().Split('\n').ToList();
        foreach (var (name, value) in given)
        {
            if (value.Any(char.IsControl)) throw new InvalidDataException($"{name} cannot contain line breaks.");
            string line = $"{name}=\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
            int place = lines.FindIndex(item => item.StartsWith(name + "=") || item.StartsWith("#" + name + "="));
            if (place < 0) lines.Add(line);
            else
            {
                lines[place] = line;
                for (int i = lines.Count - 1; i > place; i--) if (lines[i].StartsWith(name + "=")) lines.RemoveAt(i);
            }
        }
        return string.Join('\n', lines) + "\n";
    }

    internal static async Task<int> UninstallAsync()
    {
        if (!Ready()) return 1;
        await CommandAsync("systemctl", "disable", "--now", Name, $"{Name}-update.timer").ConfigureAwait(false);
        foreach (string path in new[] { $"{Units}{Name}.service", $"{Units}{Name}-update.service", $"{Units}{Name}-update.timer", ModuleFile, ProgramPath, ProgramPath + ".old", UpdateFolder + "/installed", UpdateFolder + "/failed" }) File.Delete(path);
        if (Directory.Exists(UpdateFolder)) Directory.Delete(UpdateFolder);
        await CommandAsync("systemctl", "daemon-reload").ConfigureAwait(false);
        Console.WriteLine($"Removed. Its settings ({ConfigPath}) and identity (/var/lib/private/{Name}) are kept, in case you install it again.");
        return 0;
    }

    internal static async Task<(bool Works, string Output)> CommandAsync(string program, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().ConfigureAwait(false);
            return (process.ExitCode == 0, (await output.ConfigureAwait(false) + await errors.ConfigureAwait(false)).Trim());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { return (false, e.Message); }
    }

    /// <summary>Avisa a systemd de que el relé ya atiende o de que se está cerrando.</summary>
    internal static void Notify(string state)
    {
        if (Environment.GetEnvironmentVariable("NOTIFY_SOCKET") is not { Length: > 0 } path) return;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            socket.SendTo(Encoding.ASCII.GetBytes(state), new UnixDomainSocketEndPoint(path[0] == '@' ? "\0" + path[1..] : path));
        }
        catch (SocketException e) { Console.Error.WriteLine($"Could not notify systemd: {e.Message}"); }
    }
}
