using System.Reflection;
using System.Runtime.InteropServices;

namespace QuicNet.Relay;

internal static class Program
{
    private const string Usage = """
        quicnet-relay run         Start the relay
        quicnet-relay status      Show the relay running on this computer and what needs attention
        quicnet-relay id          Print the relay identifier, creating it the first time
        quicnet-relay install     Install it as a service that updates itself (Linux with systemd, as root)
        quicnet-relay update      Update the installed service now
        quicnet-relay uninstall   Remove the service, keeping its settings and identity
        quicnet-relay compose     Print a compose.yaml for Docker
        quicnet-relay version

        Options for run, status, id and install:
          --config FILE           Settings in JSON; every one is optional
          --domain NAME           Domain, public IP address or "auto": gets a certificate from Let's Encrypt, accepting its terms
          --contact TEXT          Shown on the relay's page
          --access-key KEY        Makes the relay private
          --total-mbps N          Limit for the whole relay
          --monthly-gb N          Limit per calendar month
          --port N                Port to listen on
        """;

    private static readonly Dictionary<string, string> Switches = new()
    {
        ["--config"] = "RELAY_CONFIG", ["--domain"] = "RELAY_DOMAIN", ["--contact"] = "RELAY_CONTACT", ["--access-key"] = "RELAY_ACCESS_KEY",
        ["--total-mbps"] = "RELAY_TOTAL_MBPS", ["--monthly-gb"] = "RELAY_MONTHLY_GB", ["--port"] = "RELAY_PORT"
    };

    // En un hilo aparte: con musl, .NET mide mal la pila del principal y cree que está agotada.
    private static Task<int> Main(string[] args) => Task.Run(() => ExecuteAsync(args));

    private static async Task<int> ExecuteAsync(string[] args)
    {
        try
        {
            string command = args.FirstOrDefault() ?? "";
            switch (command)
            {
                case "version" when args.Length == 1: Console.WriteLine(RelayServer.Version); return 0;
                case "compose" when args.Length == 1:
                    using (var text = Assembly.GetExecutingAssembly().GetManifestResourceStream("compose.yaml")!) text.CopyTo(Console.OpenStandardOutput());
                    return 0;
                case "update" when args.Length == 1: return await new RelayUpdate().RunAsync(default).ConfigureAwait(false);
                case "uninstall" when args.Length == 1: return await RelayService.UninstallAsync().ConfigureAwait(false);
                case "run" or "status" or "id" or "install" when args.Length % 2 == 1: break;
                default: Console.Error.WriteLine(Usage); return 2;
            }
            var given = new Dictionary<string, string>();
            for (int i = 1; i < args.Length; i += 2)
                if (!Switches.TryGetValue(args[i], out string? name) || !given.TryAdd(name, args[i + 1])) { Console.Error.WriteLine(Usage); return 2; }
            // Lo que se pregunta sin decir otra cosa es sobre el servicio instalado, si lo hay.
            bool installed = command != "run" && File.Exists(RelayService.ConfigPath);
            var settings = installed ? RelayService.Settings() : [];
            if (given.TryGetValue("RELAY_CONFIG", out string? file)) given["RELAY_CONFIG"] = Path.GetFullPath(file);
            var options = RelayOptions.Load(null, name => given.GetValueOrDefault(name) ?? (command == "install" ? null : Environment.GetEnvironmentVariable(name)) ?? settings.GetValueOrDefault(name));
            if (command == "install") return await RelayService.InstallAsync(given).ConfigureAwait(false);
            if (command == "status") return await StatusAsync(options).ConfigureAwait(false);
            options = options with { DataDirectory = installed && options.DataDirectory == "" ? RelayService.DataPath : options.DataPath };
            CreatePrivateDirectory(options.DataDirectory);
            // .NET no crea certificados sin carpeta personal, y un servicio no la tiene.
            if (!OperatingSystem.IsWindows() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HOME"))) Environment.SetEnvironmentVariable("HOME", options.DataDirectory);
            using var identity = RelayIdentity.LoadOrCreate(Path.Combine(options.DataDirectory, "identity.key"));
            if (command == "id") { Console.WriteLine(Convert.ToHexStringLower(identity.Id)); return 0; }
            return await RunAsync(options, identity).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or PlatformNotSupportedException or HttpRequestException
            or System.Security.Cryptography.CryptographicException or System.Net.Sockets.SocketException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task<int> RunAsync(RelayOptions options, RelayIdentity identity)
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var starting = new CancellationTokenSource();
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        Console.WriteLine($"QuicNet relay {RelayServer.Version}");
        foreach (string name in Environment.GetEnvironmentVariables().Keys.OfType<string>().Where(name => name.StartsWith("RELAY_") && !RelayOptions.Variables.Contains(name)))
            Console.WriteLine($"Ignored setting: {name} does not exist.");
        try
        {
            await using var host = await RelayHost.StartAsync(options, identity, Console.WriteLine, starting.Token).ConfigureAwait(false);
            Console.WriteLine($"Relay {Convert.ToHexStringLower(identity.Id)}");
            Console.WriteLine($"Listening on port {host.Server.Port} (TCP).");
            RelayService.Notify("READY=1");
            await stop.Task.ConfigureAwait(false);
            Console.WriteLine("Stopping.");
            RelayService.Notify("STOPPING=1");
        }
        catch (OperationCanceledException) when (starting.IsCancellationRequested) { }
        return 0;

        void Stop(PosixSignalContext signal) { signal.Cancel = true; starting.Cancel(); stop.TrySetResult(); }
    }

    private static async Task<int> StatusAsync(RelayOptions options)
    {
        if (options.AdminPort == 0) { Console.WriteLine("Statistics are disabled (adminPort is 0)."); return 0; }
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        try { Console.WriteLine(await http.GetStringAsync($"http://127.0.0.1:{options.AdminPort}/status").ConfigureAwait(false)); return 0; }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { Console.Error.WriteLine("The relay is not running on this computer."); return 1; }
    }
}
