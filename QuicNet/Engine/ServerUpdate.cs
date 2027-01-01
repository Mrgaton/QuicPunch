// Actualizar un servidor. El núcleo no tiene permiso para cambiar su propio programa: descarga la versión nueva y se la pasa a
// un ayudante de root que systemd abre solo para esto. El ayudante no se fía del núcleo: comprueba él mismo la firma del
// manifiesto y las huellas, no acepta versiones anteriores y vuelve a la de antes si la nueva no arranca.
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using QuicNet.Administration;
using QuicNet.Updates;

namespace QuicNet;

internal static class ServerUpdate
{
    internal const string Command = "update-helper", SocketPath = "/run/quicnet/update.sock";
    private const string Accepted = "ok";
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(20);

    internal static bool Available => OperatingSystem.IsLinux() && File.Exists(SocketPath);

    internal static async Task<bool> InstallAsync(string package, UpdateArtifact artifact, bool automatic)
    {
        byte[] envelope = await File.ReadAllBytesAsync(AutoUpdateService.EnvelopePath(Path.GetDirectoryName(package)!, artifact)).ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), timeout.Token).ConfigureAwait(false);
        await using var stream = new NetworkStream(socket);
        string answer = await SendAsync(stream, envelope, package, timeout.Token).ConfigureAwait(false);
        // Después de aceptarla, el ayudante reinicia el servicio y con él este proceso.
        return answer == Accepted ? true : throw new IOException(answer.Length == 0 ? "El ayudante de actualización no ha contestado. Mira «journalctl -u 'quicnet-update@*'»." : answer);
    }

    internal static async Task<string> SendAsync(Stream stream, byte[] envelope, string package, CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Puede rechazarla antes de recibirla entera: entonces no hay que enviar el resto.
        Task<string?> answer = reader.ReadLineAsync(token).AsTask();
        Task upload = UploadAsync(stream, envelope, package, sending.Token);
        string text = await answer.ConfigureAwait(false) ?? "";
        await sending.CancelAsync().ConfigureAwait(false);
        try { await upload.ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        return text;
    }

    private static async Task UploadAsync(Stream stream, byte[] envelope, string package, CancellationToken token)
    {
        byte[] length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, envelope.Length);
        await stream.WriteAsync(length, token).ConfigureAwait(false);
        await stream.WriteAsync(envelope, token).ConfigureAwait(false);
        await using var file = File.OpenRead(package);
        await file.CopyToAsync(stream, token).ConfigureAwait(false);
    }

    internal static async Task<int> RunHelperAsync()
    {
        if (!OperatingSystem.IsLinux() || !Environment.IsPrivilegedProcess) { Console.Error.WriteLine("Lo arranca systemd."); return 1; }
        await using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        return await ApplyAsync(input, output, Environment.ProcessPath!, ReleaseIdentity.Build, Parse, RestartAsync, Console.Error.WriteLine).ConfigureAwait(false);
    }

    private static UpdateArtifact Parse(byte[] envelope)
    {
        string channel = UpdateManifest.ClaimedChannel(envelope);
        return UpdateManifest.ParseWithAnchor(envelope, new Uri(ReleaseIdentity.GetFeedUrl(channel)), ReleaseIdentity.DesktopPlatform!,
            UpdateManifest.ReadPublicKey(), channel, UpdateManifest.ReleaseAnchor);
    }

    /// <param name="parse">Comprueba la firma y devuelve lo que se ha publicado.</param>
    /// <param name="restart">Reinicia el servicio y dice si ha quedado funcionando.</param>
    internal static async Task<int> ApplyAsync(Stream input, Stream output, string target, long installed, Func<byte[], UpdateArtifact> parse,
        Func<Task<bool>> restart, Action<string> log)
    {
        string replacement = target + ".new", previous = target + ".previous";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        async Task AnswerAsync(string text)
        {
            try { await output.WriteAsync(Encoding.UTF8.GetBytes(text.ReplaceLineEndings(" ") + "\n")).ConfigureAwait(false); await output.FlushAsync().ConfigureAwait(false); }
            catch (IOException) { }
        }
        UpdateArtifact artifact;
        try
        {
            byte[] length = new byte[4];
            await input.ReadExactlyAsync(length, timeout.Token).ConfigureAwait(false);
            int size = BinaryPrimitives.ReadInt32LittleEndian(length);
            if (size is <= 0 or > UpdateManifest.MaximumManifestBytes) throw new InvalidDataException("El manifiesto no es válido.");
            byte[] envelope = new byte[size];
            await input.ReadExactlyAsync(envelope, timeout.Token).ConfigureAwait(false);
            artifact = parse(envelope);
            if (artifact.Build <= installed) throw new InvalidDataException("El servicio solo cambia a una versión más nueva. Para volver a una anterior, usa su «quicnet install».");
            if (artifact.Sha3_384 is not { Length: 96 }) throw new InvalidDataException("Falta el SHA3-384 de la actualización.");
            File.Delete(replacement);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var file = new FileStream(replacement, options))
            {
                byte[] buffer = new byte[128 * 1024];
                for (long left = artifact.Size; left > 0;)
                {
                    int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), timeout.Token).ConfigureAwait(false);
                    if (count == 0) throw new EndOfStreamException("La versión nueva ha llegado incompleta.");
                    await file.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                    left -= count;
                }
                file.Flush(flushToDisk: true);
            }
            await UpdateManifest.VerifyFileAsync(replacement, artifact, timeout.Token).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(replacement, (UnixFileMode)0b111_101_101);
            File.Copy(target, previous, overwrite: true);
            File.Move(replacement, target, overwrite: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            File.Delete(replacement);
            log("[UPDATE] " + ex.Message);
            await AnswerAsync(ex is OperationCanceledException ? "La versión nueva tardó demasiado en llegar." : ex.Message).ConfigureAwait(false);
            return 1;
        }

        await AnswerAsync(Accepted).ConfigureAwait(false);
        if (await restart().ConfigureAwait(false)) { log($"[UPDATE] QuicNet {artifact.Version} ({artifact.Build}) está en marcha."); return 0; }
        log($"[UPDATE] QuicNet {artifact.Version} no ha arrancado bien. Vuelve la versión anterior.");
        File.Move(previous, target, overwrite: true);
        if (!await restart().ConfigureAwait(false)) log("[UPDATE] La versión anterior tampoco arranca. Revisa «journalctl -u quicnet».");
        return 1;
    }

    private static async Task<bool> RestartAsync()
    {
        // El servicio avisa cuando está listo, así que esto ya espera a que arranque.
        if ((await SystemInspector.RunAsync("systemctl", ["restart", SystemHelperPolicy.OwnService], default).ConfigureAwait(false)).Code != 0) return false;
        await Task.Delay(Settle).ConfigureAwait(false);
        var (code, state) = await SystemInspector.RunAsync("systemctl", ["show", "-p", "ActiveState,NRestarts", SystemHelperPolicy.OwnService], default).ConfigureAwait(false);
        return code == 0 && state.Contains("ActiveState=active", StringComparison.Ordinal) && state.Contains("NRestarts=0", StringComparison.Ordinal);
    }
}
