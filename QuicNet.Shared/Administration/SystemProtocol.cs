// Lo que viaja en la administración del sistema: una petición con nombre y una respuesta, en JSON con su longitud delante.
// Solo hay operaciones concretas; ejecutar órdenes o abrir un terminal no cabe aquí. Diseño: doc/architecture/system-administration.md
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QuicPunch.Permissions;

namespace QuicNet.Administration;

internal static class SystemOperation
{
    internal const string Access = "access", Status = "status", Services = "services", Service = "service", Logs = "logs",
        Start = "service.start", Stop = "service.stop", Restart = "service.restart", Reboot = "power.reboot", PowerOff = "power.off";

    /// <summary>El permiso que pide. Nulo: solo ser contacto de confianza. Falso si no existe.</summary>
    internal static bool TryGetCapability(string? operation, out string? capability)
    {
        capability = operation switch
        {
            Status or Services or Service or Logs => PermissionCatalog.SystemView,
            Start or Stop or Restart or Reboot or PowerOff => PermissionCatalog.SystemManage,
            _ => null
        };
        return capability != null || operation == Access;
    }

    internal static bool NeedsService(string operation) => operation is Service or Logs or Start or Stop or Restart;
}

internal sealed record SystemRequest(string Operation, string? Target = null, int Count = 0);

/// <param name="Result">«ok», «denied», «code» (falta el código de dos pasos), «unsupported» o «failed».</param>
internal sealed record SystemReply(string Result, string? Message = null)
{
    internal const string Ok = "ok", Denied = "denied", Code = "code", Unsupported = "unsupported", Failed = "failed";
    public SystemAccess? Access { get; init; }
    public SystemStatus? Status { get; init; }
    public SystemService[]? Services { get; init; }
    public string[]? Lines { get; init; }
}

/// <param name="View">«allow», «code» o «deny» para quien pregunta. Igual en <paramref name="Manage"/>.</param>
/// <param name="Operations">Las que este equipo sabe hacer, tenga o no permiso quien pregunta.</param>
/// <param name="Services">Servicios que admiten cambios. «*» son todos.</param>
internal sealed record SystemAccess(string View, string Manage, string[] Operations, string[] Services);

internal sealed record SystemDisk(string Mount, long Total, long Free);

internal sealed record SystemStatus(string Host, string System, string Version, string Architecture, int Processors, long UptimeSeconds,
    double[] Load, long MemoryTotal, long MemoryAvailable, SystemDisk[] Disks, bool RestartNeeded, long NodeUptimeSeconds, string[] Problems);

/// <param name="Active">Estado de systemd: «active», «failed», «inactive»…</param>
internal sealed record SystemService(string Name, string Description, string Active, string Detail, string? Enabled = null,
    int Restarts = 0, long Memory = 0, string? Since = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SystemRequest))]
[JsonSerializable(typeof(SystemReply))]
internal sealed partial class SystemJsonContext : JsonSerializerContext { }

internal static partial class SystemWire
{
    internal const byte Version = 1;
    internal const int MaxRequest = 4096, MaxReply = 1024 * 1024, MaxLines = 500;

    // Un nombre completo, sin comodines ni nada que systemctl pueda tomar por una opción.
    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9:_.\\@-]{0,200}\.service\z", RegexOptions.CultureInvariant)]
    private static partial Regex ServiceName { get; }

    /// <summary>Completa «nginx» como «nginx.service». Nulo si no es un nombre válido.</summary>
    internal static string? NormalizeService(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (!name.EndsWith(".service", StringComparison.Ordinal)) name += ".service";
        return ServiceName.IsMatch(name) ? name : null;
    }

    internal static byte[] Encode(SystemRequest request) => Frame(JsonSerializer.SerializeToUtf8Bytes(request, SystemJsonContext.Default.SystemRequest), MaxRequest);
    internal static byte[] Encode(SystemReply reply) => Frame(JsonSerializer.SerializeToUtf8Bytes(reply, SystemJsonContext.Default.SystemReply), MaxReply);

    private static byte[] Frame(byte[] json, int limit)
    {
        if (json.Length > limit) throw new InvalidDataException("El mensaje de administración es demasiado grande.");
        byte[] frame = new byte[5 + json.Length];
        frame[0] = Version;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), json.Length);
        json.CopyTo(frame, 5);
        return frame;
    }

    internal static async Task<SystemRequest> ReadRequestAsync(Stream stream, CancellationToken token) =>
        JsonSerializer.Deserialize(await ReadAsync(stream, MaxRequest, token).ConfigureAwait(false), SystemJsonContext.Default.SystemRequest)
            is { Operation: not null } request ? request : throw new InvalidDataException("Petición de administración vacía.");

    internal static async Task<SystemReply> ReadReplyAsync(Stream stream, CancellationToken token) =>
        JsonSerializer.Deserialize(await ReadAsync(stream, MaxReply, token).ConfigureAwait(false), SystemJsonContext.Default.SystemReply)
            is { Result: not null } reply ? reply : throw new InvalidDataException("Respuesta de administración vacía.");

    private static async Task<byte[]> ReadAsync(Stream stream, int limit, CancellationToken token)
    {
        byte[] head = new byte[5];
        await stream.ReadExactlyAsync(head, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(1));
        if (head[0] != Version || length is <= 0 || length > limit) throw new InvalidDataException("Mensaje de administración no válido.");
        byte[] json = new byte[length];
        await stream.ReadExactlyAsync(json, token).ConfigureAwait(false);
        return json;
    }
}
