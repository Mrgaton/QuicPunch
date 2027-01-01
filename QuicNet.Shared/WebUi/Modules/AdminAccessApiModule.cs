// API local de la verificación en dos pasos. Las rutas admin-2fa configuran este equipo; admin-access
// consulta o abre nuestro acceso con código en el equipo de un contacto.
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuicNet.Protocols;
using QuicNet.Serialization;
using QuicPunch.Helpers;

namespace QuicNet.WebUi.Modules;

internal sealed class AdminAccessApiModule : IDisposable
{
    private sealed record Setup(byte[] Secret, long Created);
    private static readonly TimeSpan SetupLifetime = TimeSpan.FromMinutes(10);
    private const string SetupExpired = "Este código QR ha caducado. Cierra y vuelve a empezar.";
    private static bool Expired(Setup setup) => Environment.TickCount64 - setup.Created > SetupLifetime.TotalMilliseconds;

    private readonly QuicPunch.QuicPunch _node;
    private readonly VoiceCallHandler _voice;
    private readonly AdminAccessHandler _handler;
    private readonly Dictionary<string, Setup> _setups = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    internal AdminAccessHandler Handler => _handler;

    internal AdminAccessApiModule(QuicPunch.QuicPunch node, VoiceCallHandler voice, Action<string, string, string> notify)
    {
        _node = node;
        _voice = voice;
        _handler = new AdminAccessHandler(node);
        _handler.Attempted += (peer, unlock, minutes) =>
        {
            string name = peer.TryGetCertificateHash(out var hash) && node.PeerStore?.TryGet(hash, out var saved) == true &&
                !string.IsNullOrWhiteSpace(saved!.Name) ? saved.Name : peer.Name ?? "Un contacto";
            string pin = hash == null ? "" : Convert.ToHexString(hash);
            if (unlock.Ok)
                notify("Acceso con código abierto", unlock.UsedRecoveryCode
                    ? $"{name} ha usado un código de recuperación. Tiene acceso durante {Duration(minutes)}."
                    : $"{name} ha introducido el código. Tiene acceso durante {Duration(minutes)}.", pin);
            else
                notify("Códigos incorrectos", $"{name} ha fallado varias veces el código. Queda bloqueado un tiempo.", pin);
        };
        node.RegisterProtocol(_handler);
    }

    internal static string Duration(int minutes) => minutes < 60 ? $"{minutes} minutos"
        : minutes == 60 ? "1 hora" : $"{minutes / 60} horas";

    internal async Task<bool> HandleRequestAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (req.HttpMethod != "POST" || !(path == "/api/admin-access" || path.StartsWith("/api/admin-2fa/", StringComparison.Ordinal)))
            return false;
        using var document = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
        var body = document.RootElement;
        if (path == "/api/admin-access") await RemoteAsync(body, resp).ConfigureAwait(false);
        else await LocalAsync(path["/api/admin-2fa/".Length..], body, resp).ConfigureAwait(false);
        return true;
    }

    private async Task RemoteAsync(JsonElement body, HttpListenerResponse resp)
    {
        Guid peerId = WebUiContext.ParseGuid(body, "peerId");
        var action = Text(body, "action") switch
        {
            "status" => AdminAccessAction.Status, "unlock" => AdminAccessAction.Unlock, "lock" => AdminAccessAction.Lock,
            "require" => AdminAccessAction.Require,
            _ => throw new InvalidDataException("Unknown admin access action.")
        };
        AdminAccessReply? reply;
        string text = action == AdminAccessAction.Require ? Text(body, "capability") : Text(body, "code").Replace(" ", "");
        try { reply = await _handler.SendAsync(peerId, action, text, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException or System.Net.Quic.QuicException)
        {
            await Fail(resp, ex is InvalidOperationException ? ex.Message : "El contacto no ha respondido.", 409).ConfigureAwait(false);
            return;
        }
        await WebUiContext.WriteJsonAsync(resp, new AdminAccessState(true, reply != null,
            reply?.Level.ToString().ToLowerInvariant() ?? "none", reply?.Result?.ToString(), reply?.ActiveSeconds ?? 0,
            reply?.RetrySeconds ?? 0, reply?.AttemptsLeft ?? 0, reply?.DurationMinutes ?? 0,
            reply?.UsedRecoveryCode ?? false)).ConfigureAwait(false);
    }

    private async Task LocalAsync(string operation, JsonElement body, HttpListenerResponse resp)
    {
        byte[] pin = WebUiContext.ParseCertHash(Text(body, "certHash"));
        if (_node.PeerStore is not { } store || !store.TryGet(pin, out var saved) || saved == null)
        {
            await Fail(resp, "Guarda antes este contacto.", 404).ConfigureAwait(false);
            return;
        }
        if (operation == "close")
        {
            store.Verification.Lock(pin);
            await Done(resp).ConfigureAwait(false);
            return;
        }
        if (!_node.IsTrustedPeer(pin))
        {
            await Fail(resp, "Confirma antes la identidad de este contacto.", 409).ConfigureAwait(false);
            return;
        }
        bool protectedNow = store.Verification.Status(pin).Configured;
        string key = Convert.ToHexString(pin);

        switch (operation)
        {
            case "setup":
            case "confirm":
                // El QR y los códigos de recuperación son secretos: no pueden salir por una pantalla compartida.
                if (VoiceCallHandler.IsLocalScreenSharing || _voice.IsControlledRemotely)
                {
                    await Fail(resp, "Deja de compartir la pantalla de este equipo para configurar la verificación. El código QR es secreto.", 423).ConfigureAwait(false);
                    return;
                }
                if (operation == "setup") await SetupAsync(store, pin, key, saved.Name, protectedNow, body, resp).ConfigureAwait(false);
                else await ConfirmAsync(store, pin, key, body, resp).ConfigureAwait(false);
                return;

            case "disable":
                if (protectedNow)
                {
                    var check = store.Verification.Verify(pin, Text(body, "code"));
                    if (!check.Ok) { await Fail(resp, Explain(check), 403).ConfigureAwait(false); return; }
                }
                // Sin código, lo que lo pedía vuelve a preguntarse. Solo si el usuario acepta el riesgo queda permitido.
                store.Permissions.SetCodeWaived(pin, body.TryGetProperty("waive", out var waive) && waive.GetBoolean());
                store.Verification.Remove(pin);
                await Done(resp).ConfigureAwait(false);
                return;

            case "configure":
                if (protectedNow)
                {
                    var check = store.Verification.Verify(pin, Text(body, "code"));
                    if (!check.Ok) { await Fail(resp, Explain(check), 403).ConfigureAwait(false); return; }
                }
                if (!store.Verification.Configure(pin, Minutes(body), Scope(body)))
                {
                    await Fail(resp, Explain(new(AdminUnlockResult.NotConfigured)), 409).ConfigureAwait(false);
                    return;
                }
                await Done(resp).ConfigureAwait(false);
                return;

            default:
                await Fail(resp, "Not found.", 404).ConfigureAwait(false);
                return;
        }
    }

    private async Task SetupAsync(PeerStore store, byte[] pin, string key, string? name, bool protectedNow,
        JsonElement body, HttpListenerResponse resp)
    {
        byte[] secret;
        if (Text(body, "secret") is { Length: > 0 } own)
        {
            if (Totp.TryParseSecret(own, out secret) is { } problem) { await Fail(resp, problem, 400).ConfigureAwait(false); return; }
        }
        else secret = RandomNumberGenerator.GetBytes(Totp.SecretBytes);

        long created = Environment.TickCount64;
        if (Text(body, "replaces") is { Length: > 0 } shown)
        {
            // Quien conoce la clave pendiente ya pasó la comprobación, y un código no se puede usar dos veces.
            // Cambiarla no alarga el plazo.
            Setup? pending;
            lock (_gate) _setups.TryGetValue(key, out pending);
            if (pending == null || Expired(pending) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Totp.ToBase32(pending.Secret)), Encoding.UTF8.GetBytes(shown)))
            {
                await Fail(resp, SetupExpired, 410).ConfigureAwait(false);
                return;
            }
            created = pending.Created;
        }
        else if (protectedNow)
        {
            var check = store.Verification.Verify(pin, Text(body, "currentCode"));
            if (!check.Ok) { await Fail(resp, Explain(check), 403).ConfigureAwait(false); return; }
        }
        lock (_gate)
        {
            foreach (var old in _setups.Where(item => Expired(item.Value)).ToArray())
                _setups.Remove(old.Key);
            _setups[key] = new(secret, created);
        }
        // La app de autenticación muestra «QuicNet (este equipo)» y debajo quién entra.
        string local = Trim(_node.CurrentPeer?.Name, "Equipo", 30);
        string account = Trim(name, "Contacto", 24);
        await WebUiContext.WriteJsonAsync(resp, new AdminSetupState(true, Totp.ToBase32(secret),
            Totp.Uri(secret, $"QuicNet ({local})", account), local, account)).ConfigureAwait(false);
    }

    // El QR tiene una capacidad limitada y el nombre del equipo va dos veces: se corta por su longitud ya
    // codificada, sin partir un emoji.
    internal static string Trim(string? value, string fallback, int encodedBudget)
    {
        value = (string.IsNullOrWhiteSpace(value) ? fallback : value.Trim()).Replace(':', ' ');
        var result = new System.Text.StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            encodedBudget -= Uri.EscapeDataString(rune.ToString()).Length;
            if (encodedBudget < 0) break;
            result.Append(rune.ToString());
        }
        return result.Length == 0 ? fallback : result.ToString();
    }

    private async Task ConfirmAsync(PeerStore store, byte[] pin, string key, JsonElement body, HttpListenerResponse resp)
    {
        Setup? setup;
        lock (_gate) _setups.TryGetValue(key, out setup);
        if (setup == null || Expired(setup))
        {
            await Fail(resp, SetupExpired, 410).ConfigureAwait(false);
            return;
        }
        if (store.Verification.Enable(pin, setup.Secret, Text(body, "code"), Minutes(body), Scope(body)) is not { } recovery)
        {
            await Fail(resp, "El código no coincide. Comprueba que la hora del móvil y de este equipo sea correcta.", 403).ConfigureAwait(false);
            return;
        }
        try { store.Permissions.SetCodeWaived(pin, false); }
        catch
        {
            store.Verification.Remove(pin);
            throw;
        }
        lock (_gate) _setups.Remove(key);
        WebUiServer.BroadcastStatusUpdate();
        await WebUiContext.WriteJsonAsync(resp, new AdminRecoveryState(true, recovery)).ConfigureAwait(false);
    }

    private static int Minutes(JsonElement body)
    {
        int minutes = body.TryGetProperty("minutes", out var value) && value.TryGetInt32(out int parsed)
            ? parsed : AdminVerification.DefaultDurationMinutes;
        return AdminVerification.Durations.Contains(minutes) ? minutes : throw new InvalidDataException("Duración no válida.");
    }

    private static AdminPassScope Scope(JsonElement body) => Text(body, "scope") switch
    {
        "" or "address" => AdminPassScope.Address, "session" => AdminPassScope.Session, "any" => AdminPassScope.Any,
        _ => throw new InvalidDataException("Alcance no válido.")
    };

    internal static string Explain(AdminUnlock result) => result.Result switch
    {
        AdminUnlockResult.CodeAlreadyUsed => "Ese código ya se ha usado. Espera a que cambie en la app.",
        AdminUnlockResult.Locked => $"Demasiados intentos. Vuelve a probar en {Math.Max(1, (int)Math.Ceiling(result.RetryAfter.TotalMinutes))} min.",
        AdminUnlockResult.NotConfigured => "Este contacto no tiene la verificación configurada.",
        _ => "El código no es correcto."
    };

    private static string Text(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static Task Done(HttpListenerResponse resp)
    {
        WebUiServer.BroadcastStatusUpdate();
        return WebUiContext.WriteJsonAsync(resp, new PeerApiModuleMessage11(true));
    }

    private static Task Fail(HttpListenerResponse resp, string error, int status) =>
        WebUiContext.WriteJsonAsync(resp, new PeerApiModuleMessage3(false, error), status);

    public void Dispose() => _handler.Dispose();
}
