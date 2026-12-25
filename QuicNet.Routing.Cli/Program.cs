// quicroute: abre un programa por un túnel y muestra qué salió y si algo se escapó.
using System.Net;
using QuicNet.Routing;
using QuicNet.Routing.Cli;
using QuicNet.Routing.Cli.Linux;
using QuicNet.Warp;

if (args is [NamespaceHost.ShimCommand, .. var shim]) return await NamespaceShim.RunAsync(shim);

const string Usage = """
    quicroute run --tunnel <warp|direct|socks5://[user:password@]address:port> [options] -- program [arguments]

      --rule <destination>=<tunnel|direct|block>   exception by destination; can be repeated (first match wins)
      --chromium        treat the program as Chromium or Electron
      --kill-on-leak    close it as soon as it is seen connecting outside the tunnel (Windows and Linux)
      --isolate         Linux: its own network namespace; only what uses the proxy gets out
      --transparent     Linux, warp only: all of its packets (TCP, UDP, DNS) go through the tunnel
      --dotnet-hook     Windows, warp only: hook a .NET program from inside, for programs that ignore proxies
      --account <file>  WARP device; default in the local application data
      --accept-terms    register a WARP device if there is none (accepts Cloudflare's terms)
    """;

int separator = Array.IndexOf(args, "--");
if (args.Length == 0 || args[0] != "run" || separator < 0 || separator == args.Length - 1)
{
    Console.Error.WriteLine(Usage);
    return 2;
}

string? tunnelName = null, accountPath = null;
var rules = new List<RouteRule>();
bool chromium = false, kill = false, isolate = false, transparent = false, hook = false, acceptTerms = false;
for (int i = 1; i < separator; i++)
{
    string Value() => ++i < separator ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value.");
    switch (args[i])
    {
        case "--tunnel": tunnelName = Value(); break;
        case "--rule":
            string[] rule = Value().Split('=', 2);
            if (rule.Length != 2) { Console.Error.WriteLine("A rule is destination=tunnel."); return 2; }
            rules.Add(new RouteRule(rule[0], rule[1]));
            break;
        case "--account": accountPath = Value(); break;
        case "--chromium": chromium = true; break;
        case "--kill-on-leak": kill = true; break;
        case "--isolate": isolate = true; break;
        case "--transparent": transparent = true; break;
        case "--dotnet-hook": hook = true; break;
        case "--accept-terms": acceptTerms = true; break;
        default: Console.Error.WriteLine($"Unknown option {args[i]}.\n{Usage}"); return 2;
    }
}
string[] command = args[(separator + 1)..];
if (tunnelName == null) { Console.Error.WriteLine(Usage); return 2; }
accountPath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuicNet", "warp", "device.json");

if (hook)
{
    if (tunnelName != "warp" || !OperatingSystem.IsWindows()) { Console.Error.WriteLine("--dotnet-hook needs Windows and --tunnel warp."); return 2; }
    var start = new System.Diagnostics.ProcessStartInfo(command[0]) { UseShellExecute = false };
    foreach (string argument in command.Skip(1)) start.ArgumentList.Add(argument);
    start.Environment["DOTNET_STARTUP_HOOKS"] = Path.Combine(AppContext.BaseDirectory, "QuicNet.Warp.AddOn.dll");
    start.Environment["QUICNET_WARP_ACCOUNT"] = Path.GetFullPath(accountPath);
    if (acceptTerms) start.Environment["QUICNET_WARP_ACCEPT_TERMS"] = "1";
    using var hooked = System.Diagnostics.Process.Start(start)!;
    await hooked.WaitForExitAsync();
    return hooked.ExitCode;
}

var tunnels = new List<IAppTunnel> { new DirectTunnel() };
WarpClient? warp = null;
WarpTunnel? warpTunnel = null;
if (tunnelName == "warp" || rules.Any(rule => rule.Tunnel == "warp"))
{
    WarpAccount account;
    if (File.Exists(accountPath)) account = WarpAccount.FromJson(await File.ReadAllTextAsync(accountPath));
    else if (acceptTerms)
    {
        using var http = new HttpClient();
        account = await WarpRegistration.RegisterAsync(http, acceptTermsOfService: true);
        Directory.CreateDirectory(Path.GetDirectoryName(accountPath)!);
        await File.WriteAllTextAsync(accountPath, account.ToJson());
    }
    else { Console.Error.WriteLine("There is no WARP device yet: add --accept-terms to register one."); return 2; }
    warp = new WarpClient(account);
    warpTunnel = new WarpTunnel(warp, account);
    tunnels.Add(warpTunnel);
}
if (tunnelName.StartsWith("socks5://", StringComparison.Ordinal))
{
    var uri = new Uri(tunnelName);
    string[] user = uri.UserInfo.Split(':', 2);
    tunnels.Add(new Socks5Tunnel(new IPEndPoint(IPAddress.Parse(uri.Host.Trim('[', ']')), uri.Port))
    {
        Name = "socks5",
        UserName = uri.UserInfo.Length > 0 ? Uri.UnescapeDataString(user[0]) : null,
        Password = user.Length > 1 ? Uri.UnescapeDataString(user[1]) : null
    });
    tunnelName = "socks5";
}

await using var owned = warp;
var router = new AppRouter(tunnels);
var profile = new RouteProfile { Name = Path.GetFileName(command[0]), Tunnel = tunnelName, Rules = rules };
router.Validate(profile);
using var interrupted = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; interrupted.Cancel(); };

int exit;
try
{
    if (transparent)
    {
        if (tunnelName != "warp" || rules.Count > 0) { Console.Error.WriteLine("--transparent carries whole packets: warp only, without rules."); return 2; }
        exit = await NamespaceHost.RunTransparentAsync(warpTunnel!, command, token: interrupted.Token);
    }
    else if (isolate)
    {
        await using var gateway = new LocalGateway(router, profile);
        exit = await NamespaceHost.RunProxyAsync(gateway, command, token: interrupted.Token);
    }
    else
    {
        await using var app = RoutedApp.Start(router, new RoutedAppOptions
        {
            Profile = profile,
            FileName = command[0],
            Arguments = command[1..],
            Integration = chromium ? AppIntegration.Chromium : AppIntegration.Auto,
            TerminateOnLeak = kill
        });
        app.Leaked += leak => Console.Error.WriteLine("[route] LEAK " + leak);
        exit = await app.WaitForExitAsync(interrupted.Token);
        Console.Error.WriteLine($"[route] sockets seen outside the tunnel: {app.Leaks.Count} (sampled every 50 ms, short ones can be missed; " +
                                $"processes watched: {app.ProcessIds.Count})");
        if (!router.Metrics.Totals.Any(total => total.Flows > total.Blocked + total.Failed))
            Console.Error.WriteLine("[route] WARNING: nothing went through the tunnel. Either the program did not use the network or " +
                                    "it ignored the proxy and connected directly (see --isolate, --transparent or --dotnet-hook).");
    }
}
catch (OperationCanceledException) { exit = 130; }

// Al programa solo le llega un 502 o un fallo de SOCKS: el motivo se dice aquí, una vez cada uno.
foreach (string error in router.Metrics.Recent.Select(flow => flow.Error).OfType<string>().Distinct().Take(5))
    Console.Error.WriteLine("[route] error: " + error);
foreach (var total in router.Metrics.Totals)
    Console.Error.WriteLine($"[route] {total.Tunnel}: {total.Flows} connections, {total.Blocked} blocked, {total.Failed} failed, " +
                            $"{total.BytesUp} B up, {total.BytesDown} B down, {total.AverageConnectMilliseconds:F0} ms to connect");
return exit;
