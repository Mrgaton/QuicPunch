// API local de la administración del sistema: lleva una petición de la interfaz al equipo de un contacto y avisa aquí de lo
// que otros cambian en este. Quien decide siempre es el equipo administrado. Diseño: doc/architecture/system-administration.md
using System.Net;
using System.Text.Json;
using QuicNet.Administration;
using QuicNet.Serialization;

namespace QuicNet.WebUi.Modules;

internal sealed class SystemAdminApiModule : IDisposable
{
    private const string Path = "/api/system-admin";
    private readonly SystemAdminHandler _handler;
    internal SystemAdminHandler Handler => _handler;

    internal SystemAdminApiModule(QuicPunch.QuicPunch node, Action<string, string, string> notify)
    {
        _handler = new SystemAdminHandler(node);
        _handler.Changed += (peer, request, reply) =>
        {
            // Lo que no pasa el permiso queda en el registro; avisar de cada intento dejaría a cualquiera llenar los avisos.
            if (reply.Result is not (SystemReply.Ok or SystemReply.Failed)) return;
            string name = peer.TryGetCertificateHash(out var hash) && node.PeerStore?.TryGet(hash, out var saved) == true &&
                !string.IsNullOrWhiteSpace(saved!.Name) ? saved.Name : peer.Name ?? "Un contacto";
            string action = request.Operation switch
            {
                SystemOperation.Start => "iniciar " + request.Target, SystemOperation.Stop => "parar " + request.Target,
                SystemOperation.Restart => "reiniciar " + request.Target, SystemOperation.Reboot => "reiniciar el equipo", _ => "apagar el equipo"
            };
            notify("Administración del sistema", reply.Result == SystemReply.Ok ? $"{name} ha mandado {action}." : $"{name} ha intentado {action}, sin éxito.",
                hash == null ? "" : Convert.ToHexString(hash));
        };
    }

    internal async Task<bool> HandleRequestAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (path != Path || req.HttpMethod != "POST") return false;
        using var document = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
        var body = document.RootElement;
        string operation = Text(body, "operation") ?? "";
        if (!SystemOperation.TryGetCapability(operation, out _)) throw new InvalidDataException("Unknown administration operation.");
        int count = body.TryGetProperty("count", out var value) && value.TryGetInt32(out int number) ? number : 0;
        SystemReply? reply;
        try
        {
            reply = await _handler.SendAsync(WebUiContext.ParseGuid(body, "peerId"), new(operation, Text(body, "target"), count), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException or System.Net.Quic.QuicException)
        {
            await WebUiContext.WriteJsonAsync(resp, new WebUiServerMessage2(false, ex is InvalidOperationException ? ex.Message : "El contacto no ha respondido."), 409).ConfigureAwait(false);
            return true;
        }
        JsonElement? answer = reply == null ? null : JsonSerializer.SerializeToElement(reply, SystemJsonContext.Default.SystemReply);
        await WebUiContext.WriteJsonAsync(resp, new SystemAdminState(true, reply != null, answer)).ConfigureAwait(false);
        return true;
    }

    private static string? Text(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public void Dispose() => _handler.Dispose();
}
