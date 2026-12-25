// API local de la verificación en dos pasos. Las rutas admin-2fa configuran este equipo; admin-access
// consulta o abre nuestro acceso de administrador en el equipo de un contacto.
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using QuicNet.Protocols;
using QuicNet.Serialization;
using QuicPunch.Helpers;

namespace QuicNet.WebUi.Modules;

internal sealed class AdminAccessApiModule : IDisposable
{
    private sealed record Setup(byte[] Secret, long Created);
    private static readonly TimeSpan SetupLifetime = TimeSpan.FromMinutes(10);

    private readonly QuicPunch.QuicPunch _node;
    private readonly VoiceCallHandler _voice;
    private readonly AdminAccessHandler _handler;
    private readonly Dictionary<string, Setup> _setups = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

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
                notify("Acceso de administrador abierto", unlock.UsedRecoveryCode
                    ? $"{name} ha usado un código de recuperación. Tiene acceso durante {Duration(minutes)}."
                    : $"{name} ha introducido el código. Tiene acceso durante {Duration(minutes)}.", pin);
            else
                notify("Códigos incorrectos", $"{name} ha fallado varias veces el código de administrador. Queda bloqueado un tiempo.", pin);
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
            _ => throw new InvalidDataException("Unknown admin access action.")
        };
        AdminAccessReply? reply;
        try { reply = await _handler.SendAsync(peerId, action, Text(body, "code").Replace(" ", ""), CancellationToken.None).ConfigureAwait(false); }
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
        bool protectedNow = saved.Profile == PeerProfile.ProtectedAdministrator && store.Verification.Status(pin).Configured;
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
                if (operation == "setup") await SetupAsync(store, pin, key, saved.Name, protectedNow, Text(body, "currentCode"), resp).ConfigureAwait(false);
                else await ConfirmAsync(store, pin, key, body, resp).ConfigureAwait(false);
                return;

            case "disable":
                if (protectedNow)
                {
                    var check = store.Verification.Verify(pin, Text(body, "code"));
                    if (!check.Ok) { await Fail(resp, Explain(check), 403).ConfigureAwait(false); return; }
                }
                store.SetProfile(pin, PeerProfile.Administrator);
                Refresh(pin);
                await Done(resp).ConfigureAwait(false);
                return;

            default:
                await Fail(resp, "Not found.", 404).ConfigureAwait(false);
                return;
        }
    }

    private async Task SetupAsync(PeerStore store, byte[] pin, string key, string? name, bool protectedNow,
        string currentCode, HttpListenerResponse resp)
    {
        if (protectedNow)
        {
            var check = store.Verification.Verify(pin, currentCode);
            if (!check.Ok) { await Fail(resp, Explain(check), 403).ConfigureAwait(false); return; }
        }
        byte[] secret = RandomNumberGenerator.GetBytes(Totp.SecretBytes);
        lock (_gate)
        {
            foreach (var old in _setups.Where(item => Environment.TickCount64 - item.Value.Created > SetupLifetime.TotalMilliseconds).ToArray())
                _setups.Remove(old.Key);
            _setups[key] = new(secret, Environment.TickCount64);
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
        if (setup == null || Environment.TickCount64 - setup.Created > SetupLifetime.TotalMilliseconds)
        {
            await Fail(resp, "Este código QR ha caducado. Vuelve a empezar.", 410).ConfigureAwait(false);
            return;
        }
        int minutes = body.TryGetProperty("minutes", out var value) && value.TryGetInt32(out int parsed)
            ? parsed : AdminVerification.DefaultDurationMinutes;
        if (!AdminVerification.Durations.Contains(minutes)) throw new InvalidDataException("Duración no válida.");
        if (store.Verification.Enable(pin, setup.Secret, Text(body, "code"), minutes) is not { } recovery)
        {
            await Fail(resp, "El código no coincide. Comprueba que la hora del móvil y de este equipo sea correcta.", 403).ConfigureAwait(false);
            return;
        }
        try { store.SetProfile(pin, PeerProfile.ProtectedAdministrator); }
        catch
        {
            store.Verification.Remove(pin);
            throw;
        }
        lock (_gate) _setups.Remove(key);
        Refresh(pin);
        await WebUiContext.WriteJsonAsync(resp, new AdminRecoveryState(true, recovery)).ConfigureAwait(false);
    }

    private void Refresh(byte[] pin)
    {
        _voice.VirtualDevices.RefreshAuthorization(pin);
        WebUiServer.BroadcastStatusUpdate();
    }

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
