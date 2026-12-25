using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace QuicNet.WebUi;

/// <summary>
/// Lo que abre otro programa (navegador, visor, instalador) queda fuera del alcance de SecureNetwork.
/// Con Tor activado, el servidor local solo lo abre si la petición trae el permiso que la interfaz obtiene
/// tras mostrar el aviso y su cuenta atrás (external-links.js): un fallo de la interfaz no basta para salir de Tor.
/// </summary>
internal sealed class OutsideTorGate(Func<bool> torActive, TimeProvider? clock = null)
{
    internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, (string Action, long Issued)> _tickets = new(StringComparer.Ordinal);

    internal string Issue(string kind, string target)
    {
        string ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        lock (_tickets)
        {
            foreach (var old in _tickets.Where(item => _clock.GetElapsedTime(item.Value.Issued) > Lifetime).Select(item => item.Key).ToArray())
                _tickets.Remove(old);
            while (_tickets.Count >= 32) _tickets.Remove(_tickets.MinBy(item => item.Value.Issued).Key);
            _tickets[ticket] = (kind + "\n" + target, _clock.GetTimestamp());
        }
        return ticket;
    }

    // Un permiso vale una vez, solo para lo que mostraba el aviso y nunca antes de que acabe la cuenta atrás.
    internal bool Redeem(string? ticket, string kind, string target)
    {
        if (string.IsNullOrEmpty(ticket)) return false;
        lock (_tickets)
        {
            if (!_tickets.Remove(ticket, out var saved)) return false;
            var elapsed = _clock.GetElapsedTime(saved.Issued);
            return saved.Action == kind + "\n" + target && elapsed >= Wait && elapsed <= Lifetime;
        }
    }

    /// <summary>True when the action may go on. Otherwise the response already asks the interface to show the warning.</summary>
    internal async Task<bool> ConfirmAsync(HttpListenerResponse response, JsonElement body, string kind, string target, bool always = false)
    {
        if (!always && !torActive()) return true;
        string? ticket = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("outsideTor", out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (Redeem(ticket, kind, target)) return true;
        await WebUiContext.WriteJsonAsync(response, new Serialization.OutsideTorRequired(false, "Confirma antes que esto se abra fuera de Tor.",
            new(Issue(kind, target), (int)Wait.TotalMilliseconds, kind, target)), 409).ConfigureAwait(false);
        return false;
    }

    /// <summary>Only addresses that belong in a browser or mail client. Anything else could start an arbitrary program.</summary>
    internal static Uri ParseExternal(string? value)
    {
        if (value is not { Length: > 0 and <= 8192 } || value.Any(char.IsControl) || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "mailto") || uri.Scheme != "mailto" && uri.Host.Length == 0)
            throw new InvalidDataException("QuicNet solo abre enlaces web y de correo.");
        if (uri.IdnHost.TrimEnd('.').EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("El navegador normal no abre direcciones .onion. Copia el enlace y ábrelo en Tor Browser.");
        return uri;
    }
}
