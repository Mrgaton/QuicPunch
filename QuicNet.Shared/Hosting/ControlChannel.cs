// El canal por el que las órdenes y las ventanas hablan con el núcleo: un socket en la carpeta de datos que solo pueden usar
// su dueño y root. Cada conexión empieza con una línea de JSON. Una orden recibe otra como respuesta; una ventana se queda con
// la conexión abierta (WindowLink.cs). En Windows es el mismo socket local, protegido por los permisos de la carpeta.
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuicPunch;

namespace QuicNet.Hosting;

/// <param name="Session">Dónde está la pantalla de quien pregunta. Una ventana tiene que abrirse ahí.</param>
internal sealed record ControlRequest(string[] Args, Dictionary<string, string>? Session = null);
internal sealed record ControlReply(int Code, string Text);

[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlReply))]
internal sealed partial class ControlJsonContext : JsonSerializerContext { }

internal sealed partial class ControlChannel : IDisposable
{
    internal const string WindowRequest = "window-link";
    private const int MaxMessage = 2 * 1024 * 1024, MaxClients = 16;
    private readonly string _path;
    private readonly Func<ControlRequest, CancellationToken, Task<ControlReply>> _execute;
    private readonly Func<Stream, ControlRequest, CancellationToken, Task>? _attachWindow;
    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    internal static string PathFor(string data)
    {
        string path = Path.Combine(Path.GetFullPath(data), "control.sock");
        // El sistema corta la ruta de un socket en unos 104 bytes. Una carpeta muy larga usa otra corta, también privada.
        if (Encoding.UTF8.GetByteCount(path) <= 100) return path;
        string name = "quicnet-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..16] + ".sock";
        string? folder = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp")
            : Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        path = Path.Combine(folder ?? "", name);
        return Path.IsPathFullyQualified(path) && Encoding.UTF8.GetByteCount(path) <= 100 ? path :
            throw new InvalidOperationException("La ruta de la carpeta de datos es demasiado larga. Elige otra con --data.");
    }

    internal ControlChannel(string data, Func<ControlRequest, CancellationToken, Task<ControlReply>> execute, Func<Stream, ControlRequest, CancellationToken, Task>? attachWindow = null)
    {
        _execute = execute;
        _attachWindow = attachWindow;
        _path = PathFor(data);
        // El perfil está bloqueado por este proceso: si hay un socket, es de uno que se cerró de golpe.
        File.Delete(_path);
        _listener.Bind(new UnixDomainSocketEndPoint(_path));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _listener.Listen(MaxClients);
    }

    internal async Task ServeAsync(CancellationToken stop)
    {
        using var slots = new SemaphoreSlim(MaxClients, MaxClients);
        while (true)
        {
            await slots.WaitAsync(stop).ConfigureAwait(false);
            Socket client;
            try { client = await _listener.AcceptAsync(stop).ConfigureAwait(false); }
            catch (SocketException ex)
            {
                slots.Release();
                QuicPunchLog.Recovered("Control socket accept failed", ex);
                await Task.Delay(1000, stop).ConfigureAwait(false);
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await AnswerAsync(client, slots, stop).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or JsonException or InvalidDataException) { }
                catch (Exception ex) { QuicPunchLog.Error("[CONTROL] Request failed", ex); }
                finally { client.Dispose(); }
            }, CancellationToken.None);
        }
    }

    private async Task AnswerAsync(Socket client, SemaphoreSlim slots, CancellationToken stop)
    {
        ControlRequest? request;
        await using var stream = new NetworkStream(client);
        bool window;
        try
        {
            if (!IsOwner(client)) return;
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(stop);
            reading.CancelAfter(TimeSpan.FromSeconds(5));
            request = JsonSerializer.Deserialize(await ReadLineAsync(stream, 64 * 1024, reading.Token, exact: true).ConfigureAwait(false), ControlJsonContext.Default.ControlRequest);
            if (request?.Args is not { Length: > 0 }) return;
            window = request.Args[0] == WindowRequest;
            if (!window) await ExecuteAsync(stream, request, stop).ConfigureAwait(false);
        }
        // Una ventana abierta no gasta uno de los turnos de las órdenes.
        finally { try { slots.Release(); } catch (ObjectDisposedException) { } }
        if (window && _attachWindow != null) await _attachWindow(stream, request, stop).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(Stream stream, ControlRequest request, CancellationToken stop)
    {
        using var running = CancellationTokenSource.CreateLinkedTokenSource(stop);
        // Quien cierra el terminal ya no espera la respuesta.
        Task closed = CancelWhenClosedAsync(stream, running);
        ControlReply reply;
        try { reply = await _execute(request, running.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException or TimeoutException or FormatException or
            System.Net.Quic.QuicException or System.Security.Cryptography.CryptographicException || ex is OperationCanceledException && !running.IsCancellationRequested)
        { reply = new(1, ex is OperationCanceledException ? "No hubo respuesta a tiempo." : ex.Message); }
        await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(reply, ControlJsonContext.Default.ControlReply), stop).ConfigureAwait(false);
        await stream.WriteAsync("\n"u8.ToArray(), stop).ConfigureAwait(false);
        // Windows descarta la respuesta si se cierra con esa lectura pendiente: primero cierra quien pregunta, que ya la tiene.
        try { await closed.WaitAsync(TimeSpan.FromSeconds(5), stop).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    private static async Task CancelWhenClosedAsync(Stream stream, CancellationTokenSource running)
    {
        try { if (await stream.ReadAsync(new byte[1]).ConfigureAwait(false) == 0) await running.CancelAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    /// <summary>Los permisos del archivo ya lo impiden; esto cubre el instante entre crearlo y ponérselos.</summary>
    private static bool IsOwner(Socket client)
    {
        if (!OperatingSystem.IsLinux()) return true;
        Span<byte> credentials = stackalloc byte[12];
        if (client.GetRawSocketOption(1, 17, credentials) != credentials.Length) return false;
        uint user = MemoryMarshal.Read<uint>(credentials[4..]);
        return user == 0 || user == geteuid();
    }

    [LibraryImport("libc")] private static partial uint geteuid();

    /// <summary>Nulo si el núcleo no está en marcha.</summary>
    internal static async Task<ControlReply?> SendAsync(string data, ControlRequest request, CancellationToken token = default)
    {
        if (await ConnectAsync(data, request, token).ConfigureAwait(false) is not { } stream) return null;
        await using (stream)
            return JsonSerializer.Deserialize(await ReadLineAsync(stream, MaxMessage, token).ConfigureAwait(false), ControlJsonContext.Default.ControlReply);
    }

    /// <summary>La conexión de una ventana, ya presentada. Nulo si el núcleo no está en marcha.</summary>
    internal static Task<Stream?> ConnectWindowAsync(string data, CancellationToken token) =>
        ConnectAsync(data, new([WindowRequest, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)]), token);

    private static async Task<Stream?> ConnectAsync(string data, ControlRequest request, CancellationToken token)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(PathFor(data)), token).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            byte[] line = [.. JsonSerializer.SerializeToUtf8Bytes(request, ControlJsonContext.Default.ControlRequest), (byte)'\n'];
            await stream.WriteAsync(line, token).ConfigureAwait(false);
            return stream;
        }
        catch (SocketException ex)
        {
            socket.Dispose();
            if (ex.SocketErrorCode != SocketError.AccessDenied) return null;
            throw new UnauthorizedAccessException("Solo puede usarlo el usuario con el que corre QuicNet. En un servidor, prueba con sudo.");
        }
        catch { socket.Dispose(); throw; }
    }

    /// <param name="exact">Sin leer nada de lo que siga: una ventana empieza a enviar en cuanto se presenta.</param>
    private static async Task<byte[]> ReadLineAsync(Stream stream, int limit, CancellationToken token, bool exact = false)
    {
        using var line = new MemoryStream();
        byte[] buffer = new byte[exact ? 1 : 8192];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) throw new IOException("QuicNet ha cerrado la conexión sin contestar.");
            int end = Array.IndexOf(buffer, (byte)'\n', 0, read);
            line.Write(buffer, 0, end < 0 ? read : end);
            if (end >= 0) return line.ToArray();
            if (line.Length > limit) throw new InvalidDataException("El mensaje es demasiado grande.");
        }
    }

    public void Dispose()
    {
        _listener.Dispose();
        File.Delete(_path);
    }
}
