// QuicNet como servicio de un servidor Linux: usuario propio sin privilegios, avisos a systemd de que está listo y de que sigue
// vivo, y dos ayudantes de root que solo existen mientras atienden una petición: administrar el equipo e instalar una versión
// nueva. Mismo patrón que QuicNet.Relay/RelayService.cs.
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using QuicNet.Administration;
using QuicNet.Hosting;

namespace QuicNet;

internal static class SystemService
{
    internal const string HelperCommand = "admin-helper";
    private const string Name = "quicnet", User = "quicnet", DataPath = "/var/lib/quicnet", ProfilePath = DataPath + "/profile",
        ProgramFolder = "/usr/local/lib/quicnet", Program = ProgramFolder + "/QuicNet", Link = "/usr/local/bin/quicnet", Units = "/etc/systemd/system/", UsersFile = "/etc/sysusers.d/quicnet.conf";

    // WatchdogSec vigila el propio programa, no Internet: sin red el nodo sigue sano y reiniciarlo cortaría lo que funciona en casa.
    internal static string Service(bool admin) => $"""
        [Unit]
        Description=QuicNet node
        Documentation=https://github.com/Mrgaton/QuicPunch
        Wants=network-online.target
        After=network-online.target
        StartLimitIntervalSec=0

        [Service]
        Type=notify
        ExecStart={Program} {EngineLauncher.Foreground} --data {ProfilePath}
        User={User}
        Group={User}
        {(admin ? "SupplementaryGroups=systemd-journal\n" : "")}Environment=HOME={DataPath}
        StateDirectory=quicnet
        StateDirectoryMode=0700
        Restart=always
        RestartSec=2
        RestartSteps=6
        RestartMaxDelaySec=60
        WatchdogSec=120
        TimeoutStartSec=120
        TimeoutStopSec=20
        LimitNOFILE=65536
        CapabilityBoundingSet=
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

    internal const string HelperSocket = $"""
        [Unit]
        Description=QuicNet system administration requests

        [Socket]
        ListenStream={SystemHelper.SocketPath}
        SocketUser={User}
        SocketGroup={User}
        SocketMode=0600
        DirectoryMode=0755
        Accept=yes
        MaxConnections=4

        [Install]
        WantedBy=sockets.target

        """;

    // Solo habla con systemd: no tiene red, ni acceso a los datos del nodo, ni puede escribir en el disco.
    internal const string HelperService = $"""
        [Unit]
        Description=QuicNet system administration helper
        CollectMode=inactive-or-failed

        [Service]
        ExecStart={Program} {HelperCommand}
        StandardInput=socket
        StandardOutput=socket
        StandardError=journal
        Environment=HOME=/tmp
        RuntimeMaxSec=120
        PrivateNetwork=yes
        ProtectSystem=strict
        ProtectHome=yes
        PrivateTmp=yes
        PrivateDevices=yes
        InaccessiblePaths=-{DataPath}
        ProtectKernelTunables=yes
        ProtectKernelModules=yes
        RestrictAddressFamilies=AF_UNIX
        NoNewPrivileges=yes
        CapabilityBoundingSet=

        """;

    internal const string UpdateSocket = $"""
        [Unit]
        Description=QuicNet updates

        [Socket]
        ListenStream={ServerUpdate.SocketPath}
        SocketUser={User}
        SocketGroup={User}
        SocketMode=0600
        DirectoryMode=0755
        Accept=yes
        MaxConnections=1

        [Install]
        WantedBy=sockets.target

        """;

    // Solo puede escribir en la carpeta del programa, y solo lo que lleve la firma de QuicNet.
    internal const string UpdateService = $"""
        [Unit]
        Description=QuicNet update helper
        CollectMode=inactive-or-failed

        [Service]
        ExecStart={Program} {ServerUpdate.Command}
        StandardInput=socket
        StandardOutput=socket
        StandardError=journal
        Environment=HOME=/tmp
        RuntimeMaxSec=900
        PrivateNetwork=yes
        ProtectSystem=strict
        ReadWritePaths={ProgramFolder}
        ProtectHome=yes
        PrivateTmp=yes
        PrivateDevices=yes
        InaccessiblePaths=-{DataPath}
        ProtectKernelTunables=yes
        ProtectKernelModules=yes
        RestrictAddressFamilies=AF_UNIX
        NoNewPrivileges=yes
        CapabilityBoundingSet=

        """;

    private static bool Ready()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/run/systemd/system")) { Console.Error.WriteLine("Esto instala un servicio de systemd y este equipo no lo usa. Arranca el núcleo con «quicnet engine»."); return false; }
        if (!Environment.IsPrivilegedProcess) { Console.Error.WriteLine("Ejecuta esta orden como root, por ejemplo con sudo."); return false; }
        return true;
    }

    internal static bool Installed => OperatingSystem.IsLinux() && File.Exists($"{Units}{Name}.service");

    /// <summary>La carpeta del servicio instalado, para quien puede hablar con él.</summary>
    internal static string? InstalledData() => Installed && Environment.IsPrivilegedProcess ? ProfilePath : null;

    /// <summary>systemd arranca y vigila este proceso.</summary>
    internal static bool Supervised => Environment.GetEnvironmentVariable("NOTIFY_SOCKET") is { Length: > 0 };

    internal static async Task<int> InstallAsync(string[] args)
    {
        string? services = null;
        bool power = false;
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "--power") power = true;
            else if (args[i] == "--admin" && i + 1 < args.Length) services = args[++i];
            else { Console.Error.WriteLine(EngineCommands.Usage); return 2; }
        string? policy = services == null && !power ? null : $"""
            # Lo que QuicNet puede cambiar en este equipo a distancia, para los contactos con el permiso «Administrar el sistema».
            # Servicios que se pueden iniciar, parar y reiniciar, separados por espacios. Un asterisco son todos.
            services={services}
            # Reiniciar y apagar el equipo.
            power={(power ? "yes" : "no")}

            """;
        if (policy != null) SystemHelperPolicy.Parse(policy.Split('\n'));
        if (!Ready()) return 1;
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            Console.Error.WriteLine("Esta compilación de desarrollo necesita el SDK de .NET y no se puede instalar. Usa la publicada con «dotnet publish -p:PublishAot=true».");
            return 1;
        }

        Directory.CreateDirectory(ProgramFolder);
        // El programa lleva dentro todo lo que necesita. Se copia quien ejecuta la orden, así que reinstalar también actualiza.
        string current = Environment.ProcessPath!;
        if (Path.GetFullPath(current) != Program) Replace(current, Program);
        File.Delete(Link);
        File.CreateSymbolicLink(Link, Program);

        Directory.CreateDirectory(Path.GetDirectoryName(UsersFile)!);
        File.WriteAllText(UsersFile, $"u {User} - \"QuicNet node\" {DataPath}\n");
        var users = await CommandAsync("systemd-sysusers", UsersFile).ConfigureAwait(false);
        if (!users.Works) { Console.Error.WriteLine("No se pudo crear el usuario del servicio. " + users.Output); return 1; }

        // Reinstalar para actualizar no cambia lo que ya se había permitido.
        bool admin = policy != null || File.Exists(SystemHelperPolicy.Path);
        if (policy != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SystemHelperPolicy.Path)!);
            File.WriteAllText(SystemHelperPolicy.Path, policy);
            File.SetUnixFileMode(SystemHelperPolicy.Path, (UnixFileMode)0b110_100_100);
        }
        File.WriteAllText($"{Units}{Name}.service", Service(admin));
        if (admin)
        {
            File.WriteAllText($"{Units}{Name}-admin.socket", HelperSocket);
            File.WriteAllText($"{Units}{Name}-admin@.service", HelperService);
        }
        File.WriteAllText($"{Units}{Name}-update.socket", UpdateSocket);
        File.WriteAllText($"{Units}{Name}-update@.service", UpdateService);
        await CommandAsync("systemctl", "daemon-reload").ConfigureAwait(false);
        await CommandAsync("systemctl", "enable", "--now", Name + "-update.socket").ConfigureAwait(false);
        await CommandAsync("systemctl", "enable", Name).ConfigureAwait(false);
        if (admin) await CommandAsync("systemctl", "enable", "--now", Name + "-admin.socket").ConfigureAwait(false);
        var (started, problem) = await CommandAsync("systemctl", "restart", Name).ConfigureAwait(false);
        if (!started)
        {
            Console.Error.WriteLine($"El servicio está instalado pero no ha arrancado. {problem}");
            Console.Error.WriteLine((await CommandAsync("journalctl", "-u", Name, "-n", "20", "--no-pager", "-o", "cat").ConfigureAwait(false)).Output);
            return 1;
        }
        Console.WriteLine($"""
            QuicNet está en marcha y arranca con el equipo.
              Configurarlo   sudo quicnet setup --name "{Environment.MachineName}"
              Estado         sudo quicnet status
              Actualizar     se hace solo; «sudo quicnet update auto off» lo desactiva
              Registro       journalctl -u {Name}
              Administración {(admin ? SystemHelperPolicy.Path : "desactivada; se activa con «sudo quicnet install --admin \"servicio\"»")}
              Retirarlo      sudo quicnet uninstall
            """);
        return 0;
    }

    // Renombrar deja funcionando al programa en uso con su copia anterior.
    private static void Replace(string source, string target)
    {
        File.Copy(source, target + ".new", overwrite: true);
        File.SetUnixFileMode(target + ".new", (UnixFileMode)0b111_101_101);
        File.Move(target + ".new", target, overwrite: true);
    }

    internal static async Task<int> UninstallAsync()
    {
        if (!Ready()) return 1;
        await CommandAsync("systemctl", "disable", "--now", Name, Name + "-admin.socket", Name + "-update.socket").ConfigureAwait(false);
        foreach (string path in new[] { $"{Units}{Name}.service", $"{Units}{Name}-admin.socket", $"{Units}{Name}-admin@.service", $"{Units}{Name}-update.socket", $"{Units}{Name}-update@.service", Link, UsersFile, SystemHelperPolicy.Path }) File.Delete(path);
        if (Directory.Exists(ProgramFolder))
        {
            foreach (string suffix in new[] { "", ".new", ".previous" }) File.Delete(Program + suffix);
            if (!Directory.EnumerateFileSystemEntries(ProgramFolder).Any()) Directory.Delete(ProgramFolder);
        }
        await CommandAsync("systemctl", "daemon-reload").ConfigureAwait(false);
        Console.WriteLine($"Retirado. Su identidad y sus contactos siguen en {DataPath}, por si lo instalas de nuevo.");
        return 0;
    }

    private static async Task<(bool Works, string Output)> CommandAsync(string program, params string[] arguments)
    {
        try
        {
            var (code, output) = await SystemInspector.RunAsync(program, arguments, default).ConfigureAwait(false);
            return (code == 0, output.Trim());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { return (false, ex.Message); }
    }

    /// <summary>Una petición de administración, como root, por el socket que abre systemd.</summary>
    internal static async Task<int> RunHelperAsync()
    {
        if (!OperatingSystem.IsLinux() || !Environment.IsPrivilegedProcess) { Console.Error.WriteLine("Lo arranca systemd."); return 1; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        await using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        SystemReply reply;
        try
        {
            var request = await SystemWire.ReadRequestAsync(input, timeout.Token).ConfigureAwait(false);
            reply = await SystemHelper.ExecuteAsync(request, SystemHelperPolicy.Load(), SystemInspector.RunAsync, Console.Error.WriteLine, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine(ex.Message);
            reply = new(SystemReply.Failed, ex is InvalidDataException ? ex.Message : "El ayudante de administración no ha podido completar la petición.");
        }
        await output.WriteAsync(SystemWire.Encode(reply)).ConfigureAwait(false);
        return 0;
    }

    /// <summary>Avisa a systemd. No hace nada fuera de él.</summary>
    internal static void Notify(string state)
    {
        if (Environment.GetEnvironmentVariable("NOTIFY_SOCKET") is not { Length: > 0 } path) return;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            socket.SendTo(Encoding.ASCII.GetBytes(state), new UnixDomainSocketEndPoint(path[0] == '@' ? "\0" + path[1..] : path));
        }
        catch (SocketException ex) { Console.Error.WriteLine($"No se pudo avisar a systemd: {ex.Message}"); }
    }

    /// <summary>Si alguna tarea interna se queda bloqueada, deja de avisar y systemd reinicia el servicio.</summary>
    internal static async Task FeedWatchdogAsync(Func<bool> healthy, CancellationToken stop)
    {
        if (!long.TryParse(Environment.GetEnvironmentVariable("WATCHDOG_USEC"), out long limit) || limit <= 0) { await Task.Delay(Timeout.Infinite, stop).ConfigureAwait(false); return; }
        using var timer = new PeriodicTimer(TimeSpan.FromMicroseconds(limit / 3));
        bool warned = false;
        do
        {
            if (healthy()) { Notify("WATCHDOG=1"); warned = false; }
            else if (!warned) { warned = true; Console.Error.WriteLine("[WATCHDOG] Una tarea interna no avanza. systemd reiniciará el servicio."); }
        }
        while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false));
    }
}
