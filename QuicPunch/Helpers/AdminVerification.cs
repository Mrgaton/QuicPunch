// Verificación en dos pasos de los contactos: secretos, códigos de recuperación,
// límite de intentos y el pase temporal que concede un código correcto. La identidad demuestra quién
// pide; el código demuestra que quien tiene tu autenticador lo autoriza ahora.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QuicPunch.Helpers;

public enum AdminUnlockResult { Unlocked, WrongCode, CodeAlreadyUsed, Locked, NotConfigured }

public sealed record AdminUnlock(AdminUnlockResult Result, int AttemptsLeft = 0, TimeSpan RetryAfter = default,
    bool UsedRecoveryCode = false)
{
    public bool Ok => Result == AdminUnlockResult.Unlocked;
}

public sealed record AdminVerificationStatus(bool Configured, int DurationMinutes, int RecoveryCodesLeft,
    TimeSpan ActiveFor, TimeSpan LockedFor, AdminPassScope Scope = AdminPassScope.Address);

/// <summary>Desde dónde vale un pase abierto con un código. Limita lo que se lleva quien robe el equipo o la clave.</summary>
public enum AdminPassScope
{
    /// <summary>La conexión en la que se escribió el código, y las que vuelvan desde la misma dirección IP.</summary>
    Address,
    /// <summary>Solo la conexión en la que se escribió el código: si se corta, hace falta otro.</summary>
    Session,
    /// <summary>Cualquier conexión del contacto mientras dure el pase.</summary>
    Any
}

/// <param name="Session">Se conserva al cambiar de ruta sin perder la conexión.</param>
/// <param name="Address">Nula si no se conoce, como en Tor.</param>
public sealed record AdminPassOrigin(Guid Session, string? Address);

public sealed class AdminVerification : IDisposable
{
    public static readonly int[] Durations = [15, 60, 480];
    public const int DefaultDurationMinutes = 60;
    public const int RecoveryCodeCount = 8;
    private const int FreeAttempts = 5;
    private const string RecoveryAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

    private sealed class Entry
    {
        public byte[] Secret = [];
        public int Duration = DefaultDurationMinutes;
        public long LastStep;
        public int Failures;
        public DateTime LockedUntilUtc;
        public List<string> Recovery = [];
        public AdminPassScope Scope;
    }

    private readonly string _path;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<long> _ticks;
    private readonly object _sync = new();
    private Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private (long Length, long Ticks) _loaded = (-1, -1);
    // Los pases viven solo en memoria y con reloj monotónico: reiniciar o cambiar la hora no los alarga.
    private readonly Dictionary<string, (long Until, AdminPassOrigin? Origin)> _grants = new(StringComparer.Ordinal);
    private Timer? _expiry;
    private bool _disposed;

    /// <summary>Cambió la configuración o el pase de un contacto. Recibe su huella.</summary>
    public event Action<byte[]>? Changed;

    /// <summary>Conexión actual de un contacto. Sin asignar, los pases no se atan a ninguna.</summary>
    public Func<byte[], AdminPassOrigin?>? CurrentOrigin { get; set; }

    public AdminVerification(string path, Func<DateTime>? utcNow = null, Func<long>? ticks = null)
    {
        _path = path;
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);
        _ticks = ticks ?? (static () => Environment.TickCount64);
    }

    private static string Key(byte[] pin) => Convert.ToHexString(pin);

    /// <summary>Hay un pase abierto y la conexión actual es de las que admite.</summary>
    public bool IsElevated(byte[] pin)
    {
        if (!HasPass(pin)) return false;
        var origins = CurrentOrigin;
        var origin = origins?.Invoke(pin);
        lock (_sync) return HasPassLocked(Key(pin), out var issued) && (origins == null || Covers(Key(pin), issued, origin));
    }

    /// <summary>Hay un pase sin caducar, aunque ahora el contacto no esté conectado.</summary>
    public bool HasPass(byte[] pin)
    {
        lock (_sync) return HasPassLocked(Key(pin), out _);
    }

    private bool HasPassLocked(string key, out AdminPassOrigin? origin)
    {
        bool open = _grants.TryGetValue(key, out var grant) && grant.Until > _ticks();
        origin = open ? grant.Origin : null;
        return open;
    }

    private bool Covers(string key, AdminPassOrigin? issued, AdminPassOrigin? current)
    {
        var scope = _entries.GetValueOrDefault(key)?.Scope ?? AdminPassScope.Session;
        if (scope == AdminPassScope.Any) return true;
        if (issued == null || current == null) return false;
        return issued.Session == current.Session ||
            scope == AdminPassScope.Address && issued.Address != null && issued.Address == current.Address;
    }

    /// <summary>Llega una conexión nueva del contacto: si no es de las que admite el pase, se cierra antes de atenderla.</summary>
    internal void Admit(byte[] pin, AdminPassOrigin origin)
    {
        bool closed;
        lock (_sync)
        {
            string key = Key(pin);
            closed = HasPassLocked(key, out var issued) && !Covers(key, issued, origin) && _grants.Remove(key);
        }
        if (!closed) return;
        QuicPunchLog.Info("[2FA] A pass was closed: the contact is back from another connection.");
        Raise(pin);
    }

    public AdminVerificationStatus Status(byte[] pin)
    {
        lock (_sync)
        {
            Load();
            string key = Key(pin);
            var active = _grants.TryGetValue(key, out var grant) && grant.Until > _ticks()
                ? TimeSpan.FromMilliseconds(grant.Until - _ticks()) : TimeSpan.Zero;
            if (!_entries.TryGetValue(key, out var entry))
                return new(false, DefaultDurationMinutes, 0, active, TimeSpan.Zero);
            var locked = entry.LockedUntilUtc - _utcNow();
            return new(true, entry.Duration, entry.Recovery.Count, active,
                locked > TimeSpan.Zero ? locked : TimeSpan.Zero, entry.Scope);
        }
    }

    /// <summary>Guarda el secreto solo si el código demuestra que el autenticador ya lo tiene.</summary>
    public string[]? Enable(byte[] pin, byte[] secret, string code, int durationMinutes,
        AdminPassScope scope = AdminPassScope.Address)
    {
        if (secret.Length is < Totp.MinSecretBytes or > Totp.MaxSecretBytes) throw new ArgumentException("Invalid secret length.", nameof(secret));
        if (!Durations.Contains(durationMinutes)) throw new ArgumentOutOfRangeException(nameof(durationMinutes));
        if (!Enum.IsDefined(scope)) throw new ArgumentOutOfRangeException(nameof(scope));
        string[] codes;
        lock (_sync)
        {
            Load();
            if (Totp.Match(secret, Normalize(code), _utcNow()) is not { } step) return null;
            codes = Enumerable.Range(0, RecoveryCodeCount).Select(_ => NewRecoveryCode()).ToArray();
            _entries[Key(pin)] = new Entry
            {
                Secret = secret.ToArray(), Duration = durationMinutes, Scope = scope, LastStep = step,
                Recovery = codes.Select(value => Fingerprint(Normalize(value))).ToList()
            };
            Save();
            _grants.Remove(Key(pin));
        }
        Raise(pin);
        return codes;
    }

    /// <summary>Comprueba un código y, si es correcto, abre el pase. Acepta también un código de recuperación.</summary>
    public AdminUnlock Unlock(byte[] pin, string code)
    {
        AdminUnlock result;
        var origin = CurrentOrigin?.Invoke(pin);
        lock (_sync)
        {
            result = Check(pin, code);
            if (result.Ok)
            {
                _grants[Key(pin)] = (_ticks() + (long)TimeSpan.FromMinutes(_entries[Key(pin)].Duration).TotalMilliseconds, origin);
                ScheduleExpiry();
            }
        }
        if (result.Ok) Raise(pin);
        return result;
    }

    /// <summary>Comprueba un código sin abrir el pase, para cambiar o quitar la verificación.</summary>
    public AdminUnlock Verify(byte[] pin, string code)
    {
        lock (_sync) return Check(pin, code);
    }

    /// <summary>Cambia cuánto dura y desde dónde vale cada pase. Cierra el que esté abierto.</summary>
    public bool Configure(byte[] pin, int durationMinutes, AdminPassScope scope)
    {
        if (!Durations.Contains(durationMinutes)) throw new ArgumentOutOfRangeException(nameof(durationMinutes));
        if (!Enum.IsDefined(scope)) throw new ArgumentOutOfRangeException(nameof(scope));
        lock (_sync)
        {
            Load();
            if (!_entries.TryGetValue(Key(pin), out var entry)) return false;
            (entry.Duration, entry.Scope) = (durationMinutes, scope);
            Save();
            _grants.Remove(Key(pin));
        }
        Raise(pin);
        return true;
    }

    private AdminUnlock Check(byte[] pin, string code)
    {
        Load();
        if (!_entries.TryGetValue(Key(pin), out var entry)) return new(AdminUnlockResult.NotConfigured);
        var now = _utcNow();
        if (entry.LockedUntilUtc > now) return new(AdminUnlockResult.Locked, RetryAfter: entry.LockedUntilUtc - now);

        code = Normalize(code);
        bool recovery = false;
        if (Totp.Match(entry.Secret, code, now) is { } step)
        {
            // Un código visto por otra persona no vale una segunda vez.
            if (step <= entry.LastStep) return new(AdminUnlockResult.CodeAlreadyUsed, Math.Max(0, FreeAttempts - entry.Failures));
            entry.LastStep = step;
        }
        else if (code.Length == 10 && entry.Recovery.Remove(Fingerprint(code))) recovery = true;
        else
        {
            entry.Failures++;
            if (entry.Failures >= FreeAttempts)
                entry.LockedUntilUtc = now.AddMinutes(Math.Min(60, 1 << Math.Min(6, entry.Failures - FreeAttempts)));
            Save();
            return entry.LockedUntilUtc > now
                ? new(AdminUnlockResult.Locked, RetryAfter: entry.LockedUntilUtc - now)
                : new(AdminUnlockResult.WrongCode, FreeAttempts - entry.Failures);
        }
        entry.Failures = 0;
        entry.LockedUntilUtc = default;
        Save();
        return new(AdminUnlockResult.Unlocked, FreeAttempts, UsedRecoveryCode: recovery);
    }

    /// <summary>Cierra el pase antes de que caduque.</summary>
    public void Lock(byte[] pin)
    {
        bool closed;
        lock (_sync) closed = _grants.Remove(Key(pin));
        if (closed) Raise(pin);
    }

    /// <summary>Olvida el secreto y el pase: lo que pide código vuelve a preguntarse.</summary>
    public void Remove(byte[] pin)
    {
        bool changed;
        lock (_sync)
        {
            changed = _grants.Remove(Key(pin));
            Load();
            if (_entries.Remove(Key(pin))) { Save(); changed = true; }
        }
        if (changed) Raise(pin);
    }

    private void Raise(byte[] pin)
    {
        try { Changed?.Invoke(pin.ToArray()); }
        catch (Exception ex) { QuicPunchLog.Info("[2FA] Observer failed: " + ex.Message); }
    }

    private void ScheduleExpiry()
    {
        if (_disposed) return;
        long now = _ticks();
        long next = _grants.Count == 0 ? Timeout.Infinite : Math.Max(50, _grants.Values.Min(grant => grant.Until) - now + 20);
        _expiry ??= new Timer(_ => Expire(), null, Timeout.Infinite, Timeout.Infinite);
        _expiry.Change(next, Timeout.Infinite);
    }

    internal void Expire()
    {
        byte[][] ended;
        lock (_sync)
        {
            long now = _ticks();
            var keys = _grants.Where(grant => grant.Value.Until <= now).Select(grant => grant.Key).ToArray();
            foreach (string key in keys) _grants.Remove(key);
            ended = keys.Select(Convert.FromHexString).ToArray();
            ScheduleExpiry();
        }
        foreach (byte[] pin in ended) Raise(pin);
    }

    private static string Normalize(string? code) => new((code ?? "").Where(char.IsAsciiLetterOrDigit)
        .Take(16).Select(char.ToUpperInvariant).ToArray());

    private static string NewRecoveryCode()
    {
        var code = new StringBuilder(11);
        for (int i = 0; i < 10; i++)
        {
            if (i == 5) code.Append('-');
            code.Append(RecoveryAlphabet[RandomNumberGenerator.GetInt32(RecoveryAlphabet.Length)]);
        }
        return code.ToString();
    }

    // Diez caracteres al azar y el límite de intentos bastan sin una derivación lenta.
    private static string Fingerprint(string code) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(code)));

    private void Load()
    {
        var file = new FileInfo(_path);
        var stamp = file.Exists ? (file.Length, file.LastWriteTimeUtc.Ticks) : (0L, 0L);
        if (stamp == _loaded) return;
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        if (file.Exists)
        {
            try
            {
                byte[] data = File.ReadAllBytes(_path);
                if (OperatingSystem.IsWindows()) data = ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
                using var document = JsonDocument.Parse(data);
                foreach (var item in document.RootElement.GetProperty("contacts").EnumerateObject())
                    entries[item.Name] = new Entry
                    {
                        Secret = item.Value.GetProperty("secret").GetBytesFromBase64(),
                        Duration = item.Value.GetProperty("minutes").GetInt32(),
                        LastStep = item.Value.GetProperty("lastStep").GetInt64(),
                        Failures = item.Value.GetProperty("failures").GetInt32(),
                        LockedUntilUtc = new DateTime(item.Value.GetProperty("lockedUntil").GetInt64(), DateTimeKind.Utc),
                        Recovery = item.Value.GetProperty("recovery").EnumerateArray().Select(value => value.GetString()!).ToList(),
                        // Las versiones anteriores no lo guardaban. Un valor desconocido se queda en el más estricto.
                        Scope = !item.Value.TryGetProperty("scope", out var scope) ? AdminPassScope.Address
                            : Enum.TryParse(scope.GetString(), ignoreCase: true, out AdminPassScope value) && Enum.IsDefined(value) ? value : AdminPassScope.Session
                    };
                CryptographicOperations.ZeroMemory(data);
            }
            catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or KeyNotFoundException
                                        or InvalidOperationException or FormatException or ArgumentException)
            {
                // Sin secretos legibles nadie obtiene el pase. Se aparta el archivo para no destruirlo.
                QuicPunchLog.Info("[2FA] The verification file could not be read: " + ex.Message);
                entries.Clear();
                try { File.Copy(_path, _path + ".unreadable", overwrite: true); } catch (IOException) { }
            }
        }
        _entries = entries;
        _loaded = stamp;
    }

    private void Save()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartObject("contacts");
            foreach (var (key, entry) in _entries)
            {
                json.WriteStartObject(key);
                json.WriteBase64String("secret", entry.Secret);
                json.WriteNumber("minutes", entry.Duration);
                json.WriteString("scope", entry.Scope.ToString().ToLowerInvariant());
                json.WriteNumber("lastStep", entry.LastStep);
                json.WriteNumber("failures", entry.Failures);
                json.WriteNumber("lockedUntil", entry.LockedUntilUtc.Ticks);
                json.WriteStartArray("recovery");
                foreach (string code in entry.Recovery) json.WriteStringValue(code);
                json.WriteEndArray();
                json.WriteEndObject();
            }
            json.WriteEndObject();
            json.WriteEndObject();
        }
        byte[] data = buffer.ToArray();
        byte[] stored = OperatingSystem.IsWindows() ? ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser) : data;
        PqIdentity.WriteNew(_path, stored, replace: true);
        CryptographicOperations.ZeroMemory(data);
        var file = new FileInfo(_path);
        _loaded = (file.Length, file.LastWriteTimeUtc.Ticks);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _expiry?.Dispose();
            _grants.Clear();
        }
    }
}
