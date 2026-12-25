// La puerta del añadido: instala los ganchos, prepara el dispositivo WARP y avisa de cómo ha ido.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace QuicNet.Warp.AddOn;

public sealed class WarpAddOnOptions
{
    /// <summary>Also send UDP (and therefore QUIC) through WARP. Direct peer to peer rarely works through it.</summary>
    public bool Udp { get; init; } = true;

    /// <summary>When WARP cannot be used, let the traffic leave directly instead of failing.</summary>
    public bool FallbackToDirect { get; init; } = true;

    /// <summary>Addresses that must not use WARP, besides this device and the local network.</summary>
    public Func<IPAddress, bool>? Direct { get; init; }

    /// <summary>Where the device is kept. By default, in the user's local application data.</summary>
    public string? AccountPath { get; init; }
}

/// <summary>
/// Sends everything this process connects or sends to the Internet through Cloudflare WARP, by redirecting its own
/// Winsock calls. No administrator rights and no changes to the computer's network. Windows x64 only.
/// </summary>
/// <remarks>Child processes, inbound connections and name lookups (done by Windows outside the process) stay as they are.</remarks>
public static class WarpAddOn
{
    private static readonly Lock Gate = new();

    /// <summary>Completes when the WARP device is ready; fails if it cannot be loaded or registered.</summary>
    public static Task<WarpClient>? Ready { get; private set; }

    public static bool IsActive => Hooks.Active;

    /// <summary>
    /// Starts redirecting. Call it before the program opens connections. A device is registered the first time, which
    /// accepts Cloudflare's terms: pass true only if whoever uses the program has been told.
    /// </summary>
    /// <returns>False where it cannot work; the program then keeps its direct connections.</returns>
    public static bool Start(bool acceptTermsOfService, WarpAddOnOptions? options = null)
    {
        options ??= new WarpAddOnOptions();
        string path = options.AccountPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuicNet", "warp", "device.json");
        if (!File.Exists(path) && !acceptTermsOfService)
        {
            Trace.TraceWarning("WARP add-on not started: there is no device yet and the terms were not accepted.");
            return false;
        }
        return Start(() => CreateAsync(path, acceptTermsOfService), options);
    }

    internal static bool Start(Func<Task<WarpClient>> client, WarpAddOnOptions options)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return false;
        lock (Gate)
        {
            if (Hooks.Active) return true;
            try
            {
                var ready = new TaskCompletionSource<WarpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
                Hooks.Tcp = new TcpRelay(ready.Task, options.FallbackToDirect);
                Hooks.Udp = options.Udp ? new UdpRelay(ready.Task, options.FallbackToDirect) : null;
                Hooks.Direct = options.Direct;
                Hooks.Install();
                Hooks.Active = true;
                Ready = ready.Task;
                _ = PrepareAsync(client, ready);
                return true;
            }
            catch (Exception ex)
            {
                Trace.TraceError("WARP add-on not started: " + ex);
                Stop();
                return false;
            }
        }
    }

    /// <summary>Stops redirecting new traffic. What already goes through WARP is cut.</summary>
    public static void Stop()
    {
        lock (Gate)
        {
            Hooks.Active = false;
            Hooks.Tcp?.Dispose();
            Hooks.Udp?.Dispose();
            Hooks.Tcp = null;
            Hooks.Udp = null;
        }
    }

    private static async Task PrepareAsync(Func<Task<WarpClient>> create, TaskCompletionSource<WarpClient> ready)
    {
        try { ready.SetResult(await Task.Run(create).ConfigureAwait(false)); }
        catch (Exception ex)
        {
            Trace.TraceWarning("WARP add-on has no tunnel: " + ex.Message);
            ready.SetException(ex);
            _ = ready.Task.Exception;
        }
    }

    private static async Task<WarpClient> CreateAsync(string path, bool acceptTerms)
    {
        WarpAccount account;
        if (File.Exists(path)) account = WarpAccount.FromJson(await File.ReadAllTextAsync(path).ConfigureAwait(false));
        else
        {
            using var http = new HttpClient(DirectHandler());
            account = await WarpRegistration.RegisterAsync(http, acceptTerms).ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, account.ToJson()).ConfigureAwait(false);
        }
        foreach (string server in account.Endpoints.Concat(["162.159.198.1", "162.159.198.2", "2606:4700:103::1", "2606:4700:103::2"]))
            if (IPAddress.TryParse(server, out var address)) Hooks.Servers[address] = true;
        if (!WarpClient.IsSupported)
            Trace.TraceError("WARP add-on: msquic.dll is missing, so TCP cannot use WARP. Ship it next to the program.");
        return new WarpClient(account);
    }

    // El alta tiene que salir en directo: todavía no hay túnel por el que ir.
    private static SocketsHttpHandler DirectHandler() => new()
    {
        UseProxy = false,
        ConnectCallback = static async (context, token) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token).ConfigureAwait(false);
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                Task connecting;
                Hooks.Bypass = true;
                try { connecting = socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token).AsTask(); }
                finally { Hooks.Bypass = false; }
                // Las direcciones siguientes se prueban ya fuera de este hilo: se dan por excluidas.
                foreach (var address in addresses) Hooks.Servers[address] = true;
                await connecting.ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };
}
