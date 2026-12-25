// Se ejecuta ya dentro del espacio de red: prepara la interfaz, arranca el programa sin privilegios sobre
// ella y lleva su tráfico hasta el proceso de fuera.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using QuicPunch.Vpn;
using QuicPunch.Vpn.Linux;

namespace QuicNet.Routing.Cli.Linux;

internal static partial class NamespaceShim
{
    // socket uid gid (proxy | tun direcciones mtu) -- programa argumentos
    internal static async Task<int> RunAsync(string[] args)
    {
        int separator = Array.IndexOf(args, "--");
        string path = args[0], uid = args[1], gid = args[2], mode = args[3];
        string[] command = args[(separator + 1)..];
        Run("ip", "link", "set", "lo", "up");
        // En los dos modos: un resolutor del equipo daría nombres, y los delataría, saltándose el aislamiento.
        IsolateNameResolution(Path.GetDirectoryName(path)!);

        using var stop = new CancellationTokenSource();
        var environment = new Dictionary<string, string?>();
        Task serving;
        if (mode == "proxy")
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(512);
            string proxy = $"http://{listener.LocalEndpoint}";
            foreach (var (name, value) in new[] { ("HTTP_PROXY", proxy), ("HTTPS_PROXY", proxy), ("ALL_PROXY", $"socks5h://{listener.LocalEndpoint}"),
                         ("NO_PROXY", "localhost,127.0.0.1,::1") })
                environment[name] = environment[name.ToLowerInvariant()] = value;
            serving = ForwardAsync(listener, path, stop.Token);
        }
        else
        {
            var adapter = CreateTun([.. args[4].Split(',').Select(IPAddress.Parse)], int.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture));
            foreach (string name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" }) environment[name] = null;
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path));
            serving = PumpAsync(adapter, socket, stop.Token);
        }

        // Otro espacio de usuario anidado: el programa vuelve a ser el usuario y no puede tocar la red creada arriba.
        var start = new ProcessStartInfo("unshare") { UseShellExecute = false };
        foreach (string argument in new[] { "--user", "--map-user=" + uid, "--map-group=" + gid, "--" }.Concat(command)) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment)
        {
            if (value == null) start.Environment.Remove(name);
            else start.Environment[name] = value;
        }
        using var app = Process.Start(start) ?? throw new IOException("Could not start the program.");
        var exited = app.WaitForExitAsync();
        // Sin el proceso de fuera no hay salida: el programa se cierra en vez de seguir aislado sin avisar.
        if (await Task.WhenAny(exited, serving) == serving)
        {
            Console.Error.WriteLine("[route] the tunnel process is gone; closing the program.");
            app.Kill(entireProcessTree: true);
        }
        await exited;
        await stop.CancelAsync();
        return app.ExitCode;
    }

    private static async Task ForwardAsync(TcpListener listener, string path, CancellationToken token)
    {
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            while (true)
            {
                var client = await listener.AcceptSocketAsync(lost.Token);
                _ = ServeAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }

        async Task ServeAsync(Socket client)
        {
            using (client)
            using (var outside = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                try { await outside.ConnectAsync(new UnixDomainSocketEndPoint(path), lost.Token); }
                catch (SocketException) { await lost.CancelAsync(); return; }
                catch (OperationCanceledException) { return; }
                try
                {
                    await using var a = new NetworkStream(client);
                    await using var b = new NetworkStream(outside);
                    await Task.WhenAll(CopyAsync(a, b, outside), CopyAsync(b, a, client));
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            }
        }

        async Task CopyAsync(Stream from, Stream to, Socket destination)
        {
            await from.CopyToAsync(to, lost.Token);
            destination.Shutdown(SocketShutdown.Send);
        }
    }

    private static IVpnSession CreateTun(IPAddress[] addresses, int mtu)
    {
        var adapter = new LinuxVpnAdapter("quicroute0");
        foreach (var address in addresses)
        {
            bool six = address.AddressFamily == AddressFamily.InterNetworkV6;
            string[] family = six ? ["-6"] : [];
            if (six && !Socket.OSSupportsIPv6) continue;
            Run("ip", [.. family, "addr", "add", $"{address}/{(six ? 128 : 32)}", "dev", adapter.Name]);
        }
        Run("ip", "link", "set", adapter.Name, "mtu", mtu.ToString(System.Globalization.CultureInfo.InvariantCulture), "up");
        foreach (var address in addresses)
            if (address.AddressFamily == AddressFamily.InterNetwork) Run("ip", "route", "add", "default", "dev", adapter.Name);
            else Run("ip", "-6", "route", "add", "default", "dev", adapter.Name);
        return adapter.StartSession();
    }

    // Los resolutores del equipo se alcanzan por sockets Unix, que atraviesan el espacio de red: hay que taparlos.
    private static void IsolateNameResolution(string folder)
    {
        var link = new FileInfo("/etc/resolv.conf");
        string target = link.LinkTarget is { } value ? Path.GetFullPath(value, "/etc") : link.FullName;
        foreach (string resolver in new[] { "/run/systemd/resolve", "/run/nscd", "/run/avahi-daemon" })
            if (Directory.Exists(resolver)) Run("mount", "-t", "tmpfs", "tmpfs", resolver);
        const string content = "nameserver 1.1.1.1\nnameserver 2606:4700:4700::1111\noptions edns0\n";
        // Con systemd-resolved el archivo real estaba dentro de la carpeta recién tapada: se crea allí.
        if (target.StartsWith("/run/systemd/resolve/", StringComparison.Ordinal)) File.WriteAllText(target, content);
        else
        {
            string replacement = Path.Combine(folder, "resolv.conf");
            File.WriteAllText(replacement, content);
            Run("mount", "--bind", replacement, target);
        }
    }

    private static async Task PumpAsync(IVpnSession session, Socket socket, CancellationToken token)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: true);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var outgoing = Task.Run(() =>
        {
            byte[] frame = new byte[65537];
            try
            {
                while (!stop.IsCancellationRequested && session.IsHealthy)
                {
                    int length = session.ReceivePacket(frame.AsSpan(2));
                    if (length == 0)
                    {
                        session.WaitForPacket(100, stop.Token);
                        continue;
                    }
                    BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)length);
                    stream.Write(frame, 0, length + 2);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        });
        var incoming = Task.Run(async () =>
        {
            byte[] buffer = new byte[65535];
            try
            {
                while (true)
                {
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, 2), stop.Token);
                    int length = BinaryPrimitives.ReadUInt16BigEndian(buffer);
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, length), stop.Token);
                    // El núcleo rechaza lo que no sea un paquete IP; se pierde como en cualquier red.
                    try { session.SendPacket(buffer.AsSpan(0, length)); }
                    catch (System.ComponentModel.Win32Exception) { return; }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        });
        await Task.WhenAny(outgoing, incoming);
        await stop.CancelAsync();
        await Task.WhenAll(outgoing, incoming);
        session.Dispose();
    }

    private static void Run(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardError = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {executable}.");
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException($"{executable} {string.Join(' ', arguments)}: {error.Trim()}");
    }
}
