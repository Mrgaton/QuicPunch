// API local de permisos: el catálogo y los perfiles, y lo que puede hacer cada contacto.
using System.Net;
using System.Text.Json;
using QuicNet.Serialization;
using QuicPunch.Helpers;
using QuicPunch.Permissions;

namespace QuicNet.WebUi.Modules;

internal sealed class PermissionsApiModule(QuicPunch.QuicPunch node)
{
    internal async Task<bool> HandleRequestAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (path is not ("/api/permissions" or "/api/permissions/contact")) return false;
        if (node.PeerStore is not { } store)
        {
            await Fail(resp, "La agenda de contactos aún no está disponible.", 409).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/permissions" && req.HttpMethod == "GET")
        {
            await WebUiContext.WriteJsonAsync(resp, View(store.Permissions)).ConfigureAwait(false);
            return true;
        }
        if (req.HttpMethod != "POST") return false;
        using var document = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
        try
        {
            if (path == "/api/permissions") await ProfilesAsync(store, document.RootElement, resp).ConfigureAwait(false);
            else await ContactAsync(store, document.RootElement, resp).ConfigureAwait(false);
        }
        catch (ArgumentException ex) { await Fail(resp, ex.Message, 400).ConfigureAwait(false); }
        return true;
    }

    private static async Task ProfilesAsync(PeerStore store, JsonElement body, HttpListenerResponse resp)
    {
        string profile = Text(body, "profile"), action = Text(body, "action");
        Action<PermissionPolicy> change = action switch
        {
            "rule" => policy => policy.SetProfileRule(profile, Text(body, "capability"), Effect(body)),
            "add" => policy => policy.AddProfile(Text(body, "name"), Text(body, "copyFrom") is { Length: > 0 } source ? source : null),
            "rename" => policy => policy.RenameProfile(profile, Text(body, "name")),
            "reset" => policy => policy.ResetProfile(profile),
            "remove" => policy => policy.RemoveProfile(profile),
            "unattended" => policy => policy.SetUnattended(body.TryGetProperty("enabled", out var enabled) && enabled.GetBoolean()),
            _ => throw new ArgumentException("No se reconoce el cambio.")
        };
        var exposed = store.LosesCode(store.Permissions.Preview(change));
        if (exposed.Count != 0)
        {
            // Quien esté delante un momento, o al otro lado de un control remoto, no puede saltarse así el código.
            string names = string.Join(", ", exposed.Take(3).Select(pin => store.TryGet(pin, out var saved) ? saved!.Name ?? "un contacto" : "un contacto"));
            await Fail(resp, $"Este cambio daría acceso sin código a {names}{(exposed.Count > 3 ? " y otros" : "")}, que tienen verificación en dos pasos. " +
                "Decide antes ese permiso en su ficha, donde podrás confirmarlo con un código.", 409).ConfigureAwait(false);
            return;
        }
        change(store.Permissions);
        WebUiServer.LogEvent($"[PERMISSIONS] {action} {profile} {Text(body, "capability")} {Text(body, "effect")}".TrimEnd());
        await WebUiContext.WriteJsonAsync(resp, View(store.Permissions)).ConfigureAwait(false);
    }

    private static async Task ContactAsync(PeerStore store, JsonElement body, HttpListenerResponse resp)
    {
        byte[] pin = WebUiContext.ParseCertHash(Text(body, "certHash"));
        if (!store.TryGet(pin, out var saved) || saved == null)
        {
            await Fail(resp, "Guarda este contacto antes de cambiar sus permisos.", 404).ConfigureAwait(false);
            return;
        }
        string action = Text(body, "action");
        if (action is "" or "get")
        {
            await WebUiContext.WriteJsonAsync(resp, View(store, pin)).ConfigureAwait(false);
            return;
        }
        TimeSpan? duration = body.TryGetProperty("minutes", out var minutes) && minutes.TryGetInt32(out int value) ? TimeSpan.FromMinutes(value) : null;
        Action<PermissionPolicy> change = action switch
        {
            "profile" => policy => policy.SetContactProfile(pin, Text(body, "profile")),
            "rule" => policy => policy.SetContactRule(pin, Text(body, "capability"), Effect(body), duration),
            "reset" => policy => policy.ResetContact(pin),
            _ => throw new ArgumentException("No se reconoce el cambio.")
        };
        if (store.LosesCode(store.Permissions.Preview(change)).Any(exposed => exposed.AsSpan().SequenceEqual(pin)))
        {
            if (Text(body, "code") is not { Length: > 0 } code)
            {
                await WebUiContext.WriteJsonAsync(resp, new PermissionCodeRequired(false, "Escribe un código para permitirlo sin pedirlo.", true), 403).ConfigureAwait(false);
                return;
            }
            var check = store.Verification.Verify(pin, code);
            if (!check.Ok)
            {
                await WebUiContext.WriteJsonAsync(resp, new PermissionCodeRequired(false, AdminAccessApiModule.Explain(check), true), 403).ConfigureAwait(false);
                return;
            }
        }
        change(store.Permissions);
        WebUiServer.LogEvent($"[PERMISSIONS] {saved.Name}: {action} {Text(body, "profile")}{Text(body, "capability")} {Text(body, "effect")}".TrimEnd());
        WebUiServer.BroadcastStatusUpdate();
        await WebUiContext.WriteJsonAsync(resp, View(store, pin)).ConfigureAwait(false);
    }

    private static PermissionsState View(PermissionPolicy policy)
    {
        var state = policy.State;
        var usage = state.Contacts.Values.CountBy(contact => contact.Profile).ToDictionary();
        return new(true, state.Unattended, policy.Fault, policy.FilePath,
            PermissionCatalog.All.Select(item => new PermissionCapabilityInfo(item.Id, item.Name, item.Category, item.Summary, item.Warning,
                PermissionPolicyText(item.Risk), item.Effects.Select(PermissionPolicy.Text).ToArray())).ToArray(),
            state.Profiles.Values.OrderBy(profile => profile.Id != PermissionProfile.DefaultId).ThenBy(profile => profile.Id != PermissionProfile.AdministratorId)
                .ThenBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(profile => new PermissionProfileInfo(profile.Id, profile.Name, profile.BuiltIn, usage.GetValueOrDefault(profile.Id),
                    // Las reglas iguales al origen que ya estuvieran guardadas no se presentan como cambios.
                    profile.Rules.Where(rule => PermissionCatalog.Find(rule.Key) is not { } item || state.Overrides(profile.Id, item))
                        .ToDictionary(rule => rule.Key, rule => PermissionPolicy.Text(rule.Value)),
                    PermissionCatalog.All.ToDictionary(item => item.Id, item => PermissionPolicy.Text(state.ResolveProfile(profile.Id, item).Effect)))).ToArray());
    }

    private static string PermissionPolicyText(PermissionRisk risk) => risk.ToString().ToLowerInvariant();

    private static ContactPermissions View(PeerStore store, byte[] pin)
    {
        var state = store.Permissions.State;
        string key = PermissionPolicy.Key(pin);
        var contact = state.Contact(key);
        // Los protocolos de otros programas solo aparecen si ya tienen una regla.
        var extra = contact.Rules.Keys.Concat(contact.Temporary.Keys).Where(id => id.StartsWith(PermissionCatalog.ProtocolPrefix, StringComparison.Ordinal))
            .Distinct().Select(PermissionCatalog.Find).OfType<PermissionCapability>();
        return new(true, Convert.ToBase64String(pin), contact.Profile, contact.CodeWaived, store.Verification.Status(pin).Configured,
            PermissionCatalog.All.Concat(extra).Select(item =>
            {
                var decision = store.Permission(pin, item.Id);
                var (configured, source, until) = state.Resolve(key, item, DateTime.UtcNow);
                return new ContactPermission(item.Id, PermissionPolicy.Text(configured), PermissionPolicy.Text(decision.Effect),
                    source.ToString().ToLowerInvariant(), PermissionPolicy.Text(state.ResolveProfile(contact.Profile, item).Effect), until);
            }).ToArray());
    }

    private static PermissionEffect? Effect(JsonElement body)
    {
        string text = Text(body, "effect");
        if (text.Length == 0) return null;
        return Enum.TryParse(text, ignoreCase: true, out PermissionEffect effect) && Enum.IsDefined(effect) && !char.IsAsciiDigit(text[0])
            ? effect : throw new ArgumentException("Ese valor no sirve para este permiso.");
    }

    private static string Text(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static Task Fail(HttpListenerResponse resp, string error, int status) =>
        WebUiContext.WriteJsonAsync(resp, new PeerApiModuleMessage3(false, error), status);
}
