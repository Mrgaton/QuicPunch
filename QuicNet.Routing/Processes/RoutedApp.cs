// Arranca un programa con su propia pasarela, sigue a sus procesos y avisa de lo que salga por fuera de ella.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace QuicNet.Routing;

/// <summary>How the program is told to use the gateway.</summary>
public enum AppIntegration
{
    /// <summary>Chromium switches for known browsers, environment variables for everything else.</summary>
    Auto,

    /// <summary>HTTP_PROXY, HTTPS_PROXY and ALL_PROXY: .NET, curl, git, Python, Go and many others.</summary>
    Environment,

    /// <summary>Command line switches of Chromium, Edge and Electron applications.</summary>
    Chromium,

    /// <summary>Nothing: the program is configured by the caller, for example with <see cref="RoutedApp.Gateway"/>.</summary>
    None
}

/// <summary>A socket of the application that does not go through its gateway.</summary>
public sealed record RouteLeak(int ProcessId, ProtocolType Protocol, IPEndPoint Local, IPEndPoint? Remote, DateTimeOffset Seen)
{
    public override string ToString() => Remote != null
        ? $"process {ProcessId}: {Protocol} connection straight to {Remote}"
        : $"process {ProcessId}: {Protocol} socket on {Local}, which may send outside the tunnel";
}

public sealed record RoutedAppOptions
{
    public required RouteProfile Profile { get; init; }
    public required string FileName { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public AppIntegration Integration { get; init; }

    /// <summary>Ends the application the moment it is seen leaving the tunnel.</summary>
    public bool TerminateOnLeak { get; init; }

    /// <summary>
    /// How often its sockets are inspected. This is sampling: a connection shorter than this is not seen, so an
    /// empty <see cref="RoutedApp.Leaks"/> does not prove that nothing left directly.
    /// </summary>
    public TimeSpan InspectInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>The port of the gateway; zero picks a free one.</summary>
    public int GatewayPort { get; init; }

    /// <summary>Captures the output of the program instead of sharing this console.</summary>
    public bool RedirectOutput { get; init; }
}

/// <summary>
/// One application bound to one tunnel. The gateway only admits its processes, and their sockets are watched.
/// This guides programs that honor a proxy and catches the lasting connections of the ones that do not; it cannot
/// force them nor see the very short ones. For that, use an isolated network namespace (Linux) or the in-process hooks.
/// </summary>
public sealed class RoutedApp : IAsyncDisposable
{
    private readonly ProcessTree tree;
    private readonly RoutedAppOptions options;
    private readonly ConcurrentDictionary<(int, ProtocolType, string), RouteLeak> leaks = new();
    private readonly CancellationTokenSource stop = new();
    private readonly string? profileFolder;
    private readonly Task watching;
    private int[] everSeen = [];

    private RoutedApp(RoutedAppOptions options, LocalGateway gateway, Process process, ProcessTree tree, string? profileFolder)
    {
        this.options = options;
        this.tree = tree;
        this.profileFolder = profileFolder;
        Gateway = gateway;
        Process = process;
        watching = WatchAsync();
    }

    public LocalGateway Gateway { get; }
    public Process Process { get; }
    public IReadOnlyCollection<RouteLeak> Leaks => [.. leaks.Values.OrderBy(leak => leak.Seen)];

    /// <summary>Every process of the application that was seen, the ones that already ended included.</summary>
    public IReadOnlyCollection<int> ProcessIds => everSeen;

    public event Action<RouteLeak>? Leaked;

    public static RoutedApp Start(AppRouter router, RoutedAppOptions options)
    {
        ProcessTree? tree = null;
        LocalGateway? gateway = null;
        Process? process = null;
        try
        {
            gateway = new LocalGateway(router, options.Profile, new GatewayOptions
            {
                Port = options.GatewayPort,
                Authorize = client => tree != null && Owns(tree, client, gateway!.Endpoint)
            });
            var start = new ProcessStartInfo(options.FileName) { UseShellExecute = false, RedirectStandardOutput = options.RedirectOutput };
            var arguments = new List<string>(options.Arguments);
            string? profileFolder = Configure(start, arguments, gateway, options);
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            process = Process.Start(start) ?? throw new IOException($"Could not start {options.FileName}.");
            tree = new ProcessTree(process, killWithHost: true);
            return new RoutedApp(options, gateway, process, tree, profileFolder);
        }
        catch
        {
            process?.Dispose();
            tree?.Dispose();
            gateway?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    // El cliente es de la aplicación si el extremo que dice ser pertenece a uno de sus procesos.
    private static bool Owns(ProcessTree tree, IPEndPoint client, IPEndPoint gateway) =>
        ProcessSockets.IsSupported && ProcessSockets.Of(tree.Ids()).Any(socket =>
            socket.Protocol == ProtocolType.Tcp && socket.Local.Port == client.Port && socket.Remote?.Port == gateway.Port);

    internal static bool IsChromium(string fileName) => Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant()
        is "chrome" or "msedge" or "brave" or "vivaldi" or "opera" or "chromium" or "chromium-browser" or "google-chrome" or "brave-browser";

    private static string? Configure(ProcessStartInfo start, List<string> arguments, LocalGateway gateway, RoutedAppOptions options)
    {
        var integration = options.Integration == AppIntegration.Auto
            ? IsChromium(options.FileName) ? AppIntegration.Chromium : AppIntegration.Environment
            : options.Integration;
        string? folder = null;
        if (integration == AppIntegration.Chromium)
        {
            // Carpeta de perfil propia: con la de siempre, un navegador ya abierto se queda la ventana y no usa el proxy.
            folder = Directory.CreateTempSubdirectory("quicroute-").FullName;
            arguments.InsertRange(0, [
                $"--proxy-server=socks5://{gateway.Endpoint}", "--user-data-dir=" + folder, "--no-first-run", "--no-default-browser-check",
                "--disable-quic", "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--disable-background-networking"
            ]);
        }
        else if (integration == AppIntegration.Environment)
        {
            foreach (var (name, value) in new[] {
                ("HTTP_PROXY", gateway.HttpProxyUrl), ("HTTPS_PROXY", gateway.HttpProxyUrl), ("ALL_PROXY", gateway.SocksProxyUrl),
                ("NO_PROXY", "localhost,127.0.0.1,::1") })
            {
                start.Environment[name] = value;
                start.Environment[name.ToLowerInvariant()] = value;
            }
        }
        foreach (var (name, value) in options.Environment) start.Environment[name] = value;
        return folder;
    }

    private async Task WatchAsync()
    {
        if (!ProcessSockets.IsSupported) return;
        var seen = new HashSet<int>();
        using var timer = new PeriodicTimer(options.InspectInterval);
        try
        {
            do
            {
                var ids = tree.Ids();
                if (ids.Count == 0) continue;
                if (ids.Any(id => !seen.Contains(id)))
                {
                    seen.UnionWith(ids);
                    everSeen = [.. seen];
                }
                Inspect(ids);
            } while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { }
    }

    private void Inspect(HashSet<int> ids)
    {
        foreach (var socket in ProcessSockets.Of(ids))
        {
            bool outside = socket.Protocol == ProtocolType.Tcp
                ? socket.Remote is { } remote && !IsLoopback(remote.Address)
                : !IsLoopback(socket.Local.Address);
            if (!outside) continue;
            var leak = new RouteLeak(socket.ProcessId, socket.Protocol, socket.Local, socket.Remote, DateTimeOffset.UtcNow);
            if (!leaks.TryAdd((socket.ProcessId, socket.Protocol, (socket.Remote ?? socket.Local).ToString()), leak)) continue;
            Leaked?.Invoke(leak);
            if (options.TerminateOnLeak) tree.Kill();
        }
    }

    private static bool IsLoopback(IPAddress address) =>
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    public async Task<int> WaitForExitAsync(CancellationToken token = default)
    {
        await Process.WaitForExitAsync(token).ConfigureAwait(false);
        // Algunos programas entregan el trabajo a otro proceso y terminan.
        while (tree.Ids().Count > 0) await Task.Delay(200, token).ConfigureAwait(false);
        return Process.ExitCode;
    }

    public void Terminate() => tree.Kill();

    public async ValueTask DisposeAsync()
    {
        tree.Kill();
        await stop.CancelAsync().ConfigureAwait(false);
        await watching.ConfigureAwait(false);
        await Gateway.DisposeAsync().ConfigureAwait(false);
        tree.Dispose();
        Process.Dispose();
        if (profileFolder == null) return;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try { Directory.Delete(profileFolder, recursive: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(200).ConfigureAwait(false); }
        }
    }
}
