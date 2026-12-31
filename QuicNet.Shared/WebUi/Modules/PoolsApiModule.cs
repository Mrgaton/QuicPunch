// API local de los pools de descubrimiento. El secreto solo sale en la respuesta a «invite», «create» y «renew».
using System.Net;
using System.Text.Json;
using QuicNet.Serialization;
using QuicPunch.Discovery;

namespace QuicNet.WebUi.Modules;

internal sealed class PoolsApiModule(QuicPunch.QuicPunch node)
{
    internal async Task<bool> HandleRequestAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (path != "/api/pools") return false;
        resp.Headers["Cache-Control"] = "no-store";
        if (req.HttpMethod == "GET")
        {
            await WebUiContext.WriteJsonAsync(resp, View()).ConfigureAwait(false);
            return true;
        }
        if (req.HttpMethod != "POST") return false;
        using var document = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
        try { await WebUiContext.WriteJsonAsync(resp, await ChangeAsync(document.RootElement).ConfigureAwait(false)).ConfigureAwait(false); }
        catch (ArgumentException ex) { await Fail(resp, ex.Message, 400).ConfigureAwait(false); }
        catch (KeyNotFoundException ex) { await Fail(resp, ex.Message, 404).ConfigureAwait(false); }
        catch (InvalidOperationException ex) { await Fail(resp, ex.Message, 409).ConfigureAwait(false); }
        return true;
    }

    private async Task<object> ChangeAsync(JsonElement body)
    {
        string action = Text(body, "action");
        switch (action)
        {
            case "preview":
                var pool = DiscoveryPool.FromInvitation(Text(body, "invitation"));
                return new PoolPreview(true, pool.Name, Network(pool.Tor), node.Discovery.Pools.Any(item => item.Id == pool.Id));
            case "invite":
                return Invitation(Id(body));
            case "create":
                bool tor = Text(body, "network") switch
                {
                    "tor" => true, "wan" => false, _ => throw new ArgumentException("Elige si el pool usa la conexión directa o Tor.")
                };
                var created = await node.Discovery.CreatePoolAsync(Text(body, "name"), tor).ConfigureAwait(false);
                Changed(action);
                return Invitation(created);
            case "renew":
                var renewed = await node.Discovery.RenewPoolAsync(Id(body)).ConfigureAwait(false);
                Changed(action);
                return Invitation(renewed);
            case "join": await node.Discovery.JoinPoolAsync(Text(body, "invitation"), Text(body, "name")).ConfigureAwait(false); break;
            case "pause": await node.Discovery.SetPoolPausedAsync(Id(body), true).ConfigureAwait(false); break;
            case "resume": await node.Discovery.SetPoolPausedAsync(Id(body), false).ConfigureAwait(false); break;
            case "leave": await node.Discovery.LeavePoolAsync(Id(body)).ConfigureAwait(false); break;
            default: throw new ArgumentException("No se reconoce el cambio.");
        }
        Changed(action);
        return View();
    }

    // Ni el nombre ni el identificador: los registros se comparten para pedir ayuda.
    private static void Changed(string action) => WebUiServer.LogEvent($"[POOLS] {action}");

    private PoolInvitationInfo Invitation(Guid id)
    {
        string invitation = node.Discovery.PoolInvitation(id);
        var pool = node.Discovery.Pools.First(item => item.Id == id);
        return new(true, id.ToString("N"), pool.Name, Network(pool.Tor), invitation);
    }

    private PoolsState View() => new(true, node.Discovery.PoolsFault, PeerDiscoveryManager.MaxPoolsPerNetwork,
        node.Discovery.Pools.Select(pool => new PoolInfo(pool.Id.ToString("N"), pool.Name, Network(pool.Tor), pool.Paused,
            pool.Tor ? node.IsTorStarted : node.IsWanStarted, pool.ConnectedRelays,
            pool.Members.Select(member =>
            {
                bool contact = node.PeerStore?.TryGet(member.CertHash, out var saved) == true && saved != null;
                string name = contact && node.PeerStore!.TryGet(member.CertHash, out var known) && !string.IsNullOrWhiteSpace(known!.Name) ? known.Name : member.Name;
                return new PoolMemberInfo(name, Convert.ToBase64String(member.CertHash), contact);
            }).ToArray())).ToArray());

    private static string Network(bool tor) => tor ? "tor" : "wan";
    private static Guid Id(JsonElement body) => Guid.TryParse(Text(body, "id"), out var id) ? id : throw new ArgumentException("Falta el pool.");
    private static string Text(JsonElement body, string name) => body.ValueKind == JsonValueKind.Object &&
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static Task Fail(HttpListenerResponse resp, string message, int status) => WebUiServer.WriteHttpErrorAsync(resp, message, status);
}
