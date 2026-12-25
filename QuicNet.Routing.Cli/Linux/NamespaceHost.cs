// Linux: arranca un programa en un espacio de red propio, sin root, y le da salida solo por el socket Unix
// que atiende este proceso. Si este proceso muere, el programa se queda sin red.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace QuicNet.Routing.Cli.Linux;

internal static partial class NamespaceHost
{
    internal const string ShimCommand = "__route-shim";

    /// <summary>The app only has a loopback interface: whatever does not use the proxy fails instead of leaking.</summary>
    internal static Task<int> RunProxyAsync(LocalGateway gateway, string[] command, string[]? self = null,
        Action<ProcessStartInfo>? configure = null, CancellationToken token = default) =>
        RunAsync(["proxy"], command, self, configure, async (connection, stop) =>
        {
            await using var stream = new NetworkStream(connection, ownsSocket: false);
            await gateway.ServeTrustedAsync(stream, () => connection.Shutdown(SocketShutdown.Send), stop);
        }, token);

    /// <summary>The app gets a TUN interface whose packets go through the tunnel: every protocol, no configuration.</summary>
    internal static Task<int> RunTransparentAsync(IPacketTunnel tunnel, string[] command, string[]? self = null,
        Action<ProcessStartInfo>? configure = null, CancellationToken token = default)
    {
        string addresses = string.Join(',', tunnel.Addresses);
        return RunAsync(["tun", addresses, tunnel.Mtu.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            command, self, configure, (connection, stop) => PumpAsync(tunnel, connection, stop), token);
    }

    private static async Task<int> RunAsync(string[] mode, string[] command, string[]? self, Action<ProcessStartInfo>? configure,
        Func<Socket, CancellationToken, Task> serve, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Network namespaces are a Linux feature.");
        // Solo este usuario puede entrar en la carpeta: el socket da salida al túnel sin más credenciales.
        var folder = Directory.CreateTempSubdirectory("quicroute-");
        File.SetUnixFileMode(folder.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string path = Path.Combine(folder.FullName, "route.sock");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var connections = new List<Task>();
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(512);
            var accepting = AcceptAsync();

            var start = new ProcessStartInfo("unshare") { UseShellExecute = false };
            foreach (string argument in new[] { "--user", "--map-root-user", "--net", "--mount", "--pid", "--fork", "--kill-child", "--mount-proc", "--" }
                         .Concat(self ?? SelfCommand()).Append(ShimCommand).Append(path)
                         .Append(getuid().ToString(System.Globalization.CultureInfo.InvariantCulture))
                         .Append(getgid().ToString(System.Globalization.CultureInfo.InvariantCulture))
                         .Concat(mode).Append("--").Concat(command))
                start.ArgumentList.Add(argument);
            configure?.Invoke(start);
            using var process = Process.Start(start) ?? throw new IOException("Could not start unshare.");
            try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await stop.CancelAsync().ConfigureAwait(false);
                await accepting.ConfigureAwait(false);
                await Task.WhenAll(connections).ConfigureAwait(false);
            }
            return process.ExitCode;
        }
        finally { folder.Delete(recursive: true); }

        async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var connection = await listener.AcceptAsync(stop.Token).ConfigureAwait(false);
                    connections.RemoveAll(task => task.IsCompleted);
                    connections.Add(ServeAsync(connection));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        async Task ServeAsync(Socket connection)
        {
            using (connection)
            {
                try { await serve(connection, stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            }
        }
    }

    // Paquetes por el socket como [longitud de 2 bytes][paquete]. Un túnel caído se rehace; mientras, se descartan.
    private static async Task PumpAsync(IPacketTunnel tunnel, Socket connection, CancellationToken token)
    {
        using var writing = new SemaphoreSlim(1, 1);
        await using var stream = new NetworkStream(connection, ownsSocket: false);
        var incoming = System.Threading.Channels.Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new System.Threading.Channels.BoundedChannelOptions(4096) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var delivering = DeliverAsync();
        IPacketLink? link = null;
        long retryAt = 0;
        byte[] buffer = new byte[65537];
        try
        {
            while (true)
            {
                await stream.ReadExactlyAsync(buffer.AsMemory(0, 2), stop.Token).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadUInt16BigEndian(buffer);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, length), stop.Token).ConfigureAwait(false);
                if (link is not { IsOpen: true })
                {
                    if (Environment.TickCount64 < retryAt) continue;
                    retryAt = Environment.TickCount64 + 2000;
                    if (link != null) await link.DisposeAsync().ConfigureAwait(false);
                    try { link = await tunnel.OpenAsync(packet => incoming.Writer.TryWrite(packet), stop.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or TimeoutException)
                    {
                        link = null;
                        Console.Error.WriteLine("[route] tunnel unavailable, nothing leaves: " + ex.Message);
                        continue;
                    }
                }
                try { await link.SendAsync(buffer.AsMemory(0, length), stop.Token).ConfigureAwait(false); }
                catch (IOException) { }
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or SocketException or OperationCanceledException) { }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            if (link != null) await link.DisposeAsync().ConfigureAwait(false);
            await delivering.ConfigureAwait(false);
        }

        async Task DeliverAsync()
        {
            try
            {
                await foreach (var packet in incoming.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
                {
                    if (packet.Length > ushort.MaxValue) continue;
                    byte[] frame = new byte[2 + packet.Length];
                    BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)packet.Length);
                    packet.Span.CopyTo(frame.AsSpan(2));
                    await stream.WriteAsync(frame, stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        }
    }

    // La orden con la que este mismo programa se vuelve a arrancar dentro del espacio de red.
    private static string[] SelfCommand()
    {
        string process = Environment.ProcessPath!;
        return Path.GetFileNameWithoutExtension(process) == "dotnet" ? [process, typeof(NamespaceHost).Assembly.Location] : [process];
    }

    [LibraryImport("libc")]
    private static partial uint getuid();

    [LibraryImport("libc")]
    private static partial uint getgid();
}
