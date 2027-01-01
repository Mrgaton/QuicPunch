// El único código de la administración que corre como root. systemd lo abre para cada petición, por un socket que solo puede
// usar el servicio, y el propio ayudante decide con un archivo que el servicio no puede cambiar. Aunque alguien tomara el
// control del nodo, solo podría hacer lo que ese archivo permita.
using System.Net.Sockets;
using QuicPunch;

namespace QuicNet.Administration;

/// <param name="Services">Servicios que admiten cambios. «*» son todos.</param>
/// <param name="Power">Reiniciar y apagar el equipo.</param>
internal sealed record SystemHelperPolicy(string[] Services, bool Power)
{
    internal const string Path = "/etc/quicnet/admin.conf", OwnService = "quicnet.service";
    internal static readonly SystemHelperPolicy None = new([], false);

    internal static SystemHelperPolicy Parse(IEnumerable<string> lines)
    {
        string[] services = [];
        bool power = false;
        foreach (string line in lines.Select(line => line.Trim()).Where(line => line.Length > 0 && line[0] != '#'))
        {
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2) throw new InvalidDataException("Línea no válida en " + Path + ": " + line);
            switch (pair[0])
            {
                case "services":
                    services = pair[1].Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Select(name => name == "*" ? name :
                        SystemWire.NormalizeService(name) ?? throw new InvalidDataException("Nombre de servicio no válido en " + Path + ": " + name)).ToArray();
                    break;
                case "power": power = pair[1] == "yes"; break;
                default: throw new InvalidDataException("Ajuste desconocido en " + Path + ": " + pair[0]);
            }
        }
        return new(services, power);
    }

    internal static SystemHelperPolicy Load()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(Path)) return None;
        if ((File.GetUnixFileMode(Path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new InvalidDataException(Path + " solo puede poder cambiarlo root.");
        return Parse(File.ReadLines(Path));
    }

    internal bool Allows(string operation, string? service) => operation switch
    {
        SystemOperation.Reboot or SystemOperation.PowerOff => Power,
        // Parar el propio servicio dejaría el equipo sin nadie que lo vuelva a iniciar.
        SystemOperation.Stop when service == OwnService => false,
        SystemOperation.Start or SystemOperation.Stop or SystemOperation.Restart =>
            service != null && (Services.Contains("*") || Services.Contains(service)),
        _ => false
    };
}

internal static class SystemHelper
{
    internal const string SocketPath = "/run/quicnet/admin.sock";

    /// <summary>Atiende una petición en el lado de root.</summary>
    internal static async Task<SystemReply> ExecuteAsync(SystemRequest request, SystemHelperPolicy policy, SystemInspector.Runner run, Action<string> log, CancellationToken token)
    {
        if (request.Operation == SystemOperation.Access)
        {
            var operations = new List<string>();
            if (policy.Services.Length > 0) operations.AddRange([SystemOperation.Start, SystemOperation.Stop, SystemOperation.Restart]);
            if (policy.Power) operations.AddRange([SystemOperation.Reboot, SystemOperation.PowerOff]);
            return new(SystemReply.Ok) { Access = new("", "", [.. operations], policy.Services) };
        }
        // Se vuelve a comprobar todo: esta es la frontera que protege el equipo, no la del servicio.
        string? service = SystemOperation.NeedsService(request.Operation) ? SystemWire.NormalizeService(request.Target) : null;
        if (!policy.Allows(request.Operation, service))
        {
            log($"Rechazado: {(SystemOperation.TryGetCapability(request.Operation, out _) ? request.Operation : "operación desconocida")} {service}");
            return new(SystemReply.Denied, service == null ? "Este equipo no permite esa operación a distancia." :
                $"Este equipo no permite cambiar {service} a distancia. Se decide en {SystemHelperPolicy.Path}.");
        }
        string[] arguments = request.Operation switch
        {
            // Reiniciar el propio servicio corta esta petición: no se espera a que termine.
            SystemOperation.Restart when service == SystemHelperPolicy.OwnService => ["--no-block", "restart", "--", service],
            SystemOperation.Start => ["start", "--", service!],
            SystemOperation.Stop => ["stop", "--", service!],
            SystemOperation.Restart => ["restart", "--", service!],
            SystemOperation.Reboot => ["--no-block", "reboot"],
            SystemOperation.PowerOff => ["--no-block", "poweroff"],
            _ => throw new InvalidOperationException()
        };
        var (code, output) = await run("systemctl", arguments, token).ConfigureAwait(false);
        log($"{request.Operation} {service}: {(code == 0 ? "hecho" : "error " + code)}");
        return code == 0 ? new(SystemReply.Ok) : new(SystemReply.Failed, output.Trim() is { Length: > 0 } text ? text[..Math.Min(text.Length, 500)] : "systemctl ha fallado.");
    }

    /// <summary>Pide algo al ayudante desde el servicio. Nulo si no está instalado.</summary>
    internal static async Task<SystemReply?> RequestAsync(SystemRequest request, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(SocketPath)) return null;
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), token).ConfigureAwait(false); }
        catch (SocketException ex)
        {
            QuicPunchLog.Info("[ADMIN] The privileged helper does not answer: " + ex.Message);
            return null;
        }
        await using var stream = new NetworkStream(socket);
        await stream.WriteAsync(SystemWire.Encode(request), token).ConfigureAwait(false);
        return await SystemWire.ReadReplyAsync(stream, token).ConfigureAwait(false);
    }
}
