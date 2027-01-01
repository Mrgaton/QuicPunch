// Permisos guardados junto a la agenda, en un JSON que también se puede editar a mano en un servidor. Se relee
// al cambiar y falla cerrado: un archivo ilegible nunca permite nada por sí solo.
using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QuicPunch.Helpers;

namespace QuicPunch.Permissions;

public sealed class PermissionPolicy : IDisposable
{
    private const int Version = 1, MaxProfiles = 32, MaxName = 40;

    private readonly string _path;
    private readonly Func<DateTime> _utcNow;
    private readonly object _sync = new();
    private PermissionState _state = PermissionState.Initial;
    private (long Length, long Ticks) _loaded;
    private string? _fault;
    private bool _disposed;
    private FileSystemWatcher? _watcher;
    private Timer? _reload, _expiry;

    /// <summary>Han cambiado las reglas, por la aplicación, a mano o porque caducó un permiso temporal.</summary>
    public event Action<PermissionChange>? Changed;

    public PermissionPolicy(string path, bool watch = true, Func<DateTime>? utcNow = null)
    {
        _path = Path.GetFullPath(path);
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);
        lock (_sync) { Read(); ScheduleExpiry(); }
        if (watch) Watch();
    }

    public static string PathFor(string addressBook) => Path.GetFileName(addressBook) == "peers.v2.db"
        ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(addressBook))!, "permissions.json")
        : Path.ChangeExtension(Path.GetFullPath(addressBook), ".permissions.json");

    public string FilePath => _path;
    public PermissionState State { get { lock (_sync) return _state; } }
    /// <summary>Por qué no se pudo leer el archivo. Se siguen aplicando las últimas reglas leídas.</summary>
    public string? Fault { get { lock (_sync) return _fault; } }

    public static string Key(byte[] pin) => Convert.ToHexString(pin);

    /// <summary>Lo elegido para un contacto, sin contar pases de dos pasos ni si hay alguien delante.</summary>
    public (PermissionEffect Effect, PermissionSource Source, DateTime? UntilUtc) Resolve(byte[] pin, PermissionCapability capability) =>
        State.Resolve(Key(pin), capability, _utcNow());

    public void SetUnattended(bool unattended) => Update(null, state => state with { Unattended = unattended });

    /// <summary>Con efecto nulo la capacidad vuelve a heredar. En los perfiles de fábrica, elegir el valor que ya
    /// tenían de origen hace lo mismo: no queda como cambio.</summary>
    public void SetProfileRule(string profile, string capability, PermissionEffect? effect) => Update(null, state =>
    {
        var current = state.Profiles.GetValueOrDefault(profile) ?? throw new ArgumentException("Ese perfil ya no existe.");
        var known = Known(capability);
        var changed = state with { Profiles = state.Profiles.SetItem(profile, current with { Rules = Apply(current.Rules, capability, effect) }) };
        return effect == null || changed.Overrides(profile, known) ? changed
            : state with { Profiles = state.Profiles.SetItem(profile, current with { Rules = current.Rules.Remove(known.Id) }) };
    });

    public PermissionProfile AddProfile(string name, string? copyFrom = null)
    {
        PermissionProfile? added = null;
        Update(null, state =>
        {
            if (state.Profiles.Count >= MaxProfiles) throw new ArgumentException($"Puedes tener hasta {MaxProfiles} perfiles.");
            string clean = UniqueName(state, name, null), id;
            do id = "p-" + Guid.NewGuid().ToString("N")[..12]; while (state.Profiles.ContainsKey(id));
            var rules = PermissionProfile.NoRules;
            if (copyFrom != null)
            {
                if (!state.Profiles.ContainsKey(copyFrom)) throw new ArgumentException("Ese perfil ya no existe.");
                // Se copia lo que hace, no de quién lo hereda: después cambian por separado.
                rules = copyFrom == PermissionProfile.AdministratorId
                    ? PermissionCatalog.All.Aggregate(rules, (all, item) => all.Add(item.Id, state.ResolveProfile(copyFrom, item).Effect))
                    : copyFrom == PermissionProfile.DefaultId ? rules : state.Profiles[copyFrom].Rules;
            }
            added = new(id, clean, rules);
            return state with { Profiles = state.Profiles.Add(id, added) };
        });
        return added!;
    }

    public void RenameProfile(string profile, string name) => Update(null, state =>
    {
        var current = state.Profiles.GetValueOrDefault(profile) ?? throw new ArgumentException("Ese perfil ya no existe.");
        if (current.BuiltIn) throw new ArgumentException("Este perfil no cambia de nombre.");
        return state with { Profiles = state.Profiles.SetItem(profile, current with { Name = UniqueName(state, name, profile) }) };
    });

    /// <summary>Quita todo lo cambiado en el perfil y vuelve a heredar.</summary>
    public void ResetProfile(string profile) => Update(null, state =>
    {
        var current = state.Profiles.GetValueOrDefault(profile) ?? throw new ArgumentException("Ese perfil ya no existe.");
        return state with { Profiles = state.Profiles.SetItem(profile, current with { Rules = PermissionProfile.NoRules }) };
    });

    /// <summary>Sus contactos pasan al perfil «Contacto».</summary>
    public void RemoveProfile(string profile) => Update(null, state =>
    {
        if (profile is PermissionProfile.DefaultId or PermissionProfile.AdministratorId) throw new ArgumentException("Este perfil no se puede borrar.");
        return state with
        {
            Profiles = state.Profiles.Remove(profile),
            Contacts = state.Contacts.SetItems(state.Contacts.Where(item => item.Value.Profile == profile)
                .Select(item => KeyValuePair.Create(item.Key, item.Value with { Profile = PermissionProfile.DefaultId })))
        };
    });

    public void SetContactProfile(byte[] pin, string profile) => Update(pin, state => state.Profiles.ContainsKey(profile)
        ? With(state, pin, contact => contact with { Profile = profile }) : throw new ArgumentException("Ese perfil ya no existe."));

    /// <summary>Regla propia de un contacto. Con duración es temporal y al acabar vuelve lo que hubiera.</summary>
    public void SetContactRule(byte[] pin, string capability, PermissionEffect? effect, TimeSpan? duration = null) =>
        Update(pin, state => With(state, pin, contact =>
        {
            var known = Known(capability);
            var temporary = contact.Temporary.Remove(known.Id);
            if (duration is not { } time) return contact with { Rules = Apply(contact.Rules, capability, effect), Temporary = temporary };
            if (effect == null || !known.Effects.Contains(effect.Value)) throw new ArgumentException("Ese valor no sirve para este permiso.");
            if (time <= TimeSpan.Zero || time > TimeSpan.FromDays(365)) throw new ArgumentException("La duración no es válida.");
            return contact with { Temporary = temporary.Add(known.Id, new(effect.Value, _utcNow() + time)) };
        }));

    public void SetCodeWaived(byte[] pin, bool waived) => Update(pin, state => With(state, pin, contact => contact with { CodeWaived = waived }));

    /// <summary>Quita las excepciones del contacto y deja solo su perfil.</summary>
    public void ResetContact(byte[] pin) => Update(pin, state => With(state, pin,
        contact => PermissionContact.None with { Profile = contact.Profile, CodeWaived = contact.CodeWaived }));

    /// <summary>Olvida al contacto: vuelve al perfil «Contacto».</summary>
    public void Forget(byte[] pin) => Update(pin, state => state with { Contacts = state.Contacts.Remove(Key(pin)) });

    /// <summary>Lo que un cambio dejaría, sin aplicarlo.</summary>
    internal PermissionState Preview(Action<PermissionPolicy> change)
    {
        using var copy = new PermissionPolicy(this);
        change(copy);
        return copy.State;
    }

    // Copia en memoria para Preview: nunca escribe.
    private PermissionPolicy(PermissionPolicy source)
    {
        _path = "";
        _utcNow = source._utcNow;
        _state = source.State;
    }

    // Conversión de los permisos de versiones anteriores. No toca a un contacto que ya tenga reglas nuevas.
    internal void Import(IEnumerable<(byte[] Pin, PeerProfile Profile, string[] Automatic)> contacts) => Update(null, state =>
    {
        foreach (var (pin, profile, automatic) in contacts)
        {
            if (state.Contacts.ContainsKey(Key(pin))) continue;
            state = With(state, pin, contact => contact with
            {
                Profile = profile == PeerProfile.Friend ? PermissionProfile.DefaultId : PermissionProfile.AdministratorId,
                CodeWaived = profile == PeerProfile.Administrator,
                // El administrador ya podía todo; sus permisos sueltos eran restos de cuando no lo era.
                Rules = profile != PeerProfile.Friend ? contact.Rules : PermissionCatalog.FromLegacy(automatic)
                    .Aggregate(contact.Rules, (rules, id) => rules.SetItem(id, PermissionEffect.Allow))
            });
        }
        return state;
    });

    private static PermissionCapability Known(string capability) =>
        PermissionCatalog.Find(capability) ?? throw new ArgumentException("Ese permiso no existe en esta versión.");

    private static ImmutableDictionary<string, PermissionEffect> Apply(ImmutableDictionary<string, PermissionEffect> rules,
        string capability, PermissionEffect? effect)
    {
        var known = Known(capability);
        if (effect == null) return rules.Remove(known.Id);
        if (!known.Effects.Contains(effect.Value)) throw new ArgumentException("Ese valor no sirve para este permiso.");
        return rules.SetItem(known.Id, effect.Value);
    }

    private static PermissionState With(PermissionState state, byte[] pin, Func<PermissionContact, PermissionContact> change)
    {
        string key = Key(pin);
        var contact = change(state.Contact(key));
        return state with { Contacts = contact.Empty ? state.Contacts.Remove(key) : state.Contacts.SetItem(key, contact) };
    }

    private static string UniqueName(PermissionState state, string? name, string? except)
    {
        string clean = string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length is 0 or > MaxName) throw new ArgumentException($"Escribe un nombre de hasta {MaxName} caracteres.");
        if (state.Profiles.Values.Any(item => item.Id != except && string.Equals(item.Name, clean, StringComparison.CurrentCultureIgnoreCase)))
            throw new ArgumentException("Ya hay un perfil con ese nombre.");
        return clean;
    }

    private void Update(byte[]? pin, Func<PermissionState, PermissionState> change)
    {
        PermissionState before, after;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            before = _state;
            after = change(before);
            if (ReferenceEquals(before, after) && _fault == null) return;
            Write(after);
            _state = after;
            _fault = null;
            ScheduleExpiry();
        }
        Raise(new(pin?.ToArray(), before, after));
    }

    private void Raise(PermissionChange change)
    {
        foreach (Action<PermissionChange> observer in Changed?.GetInvocationList() ?? [])
            try { observer(change); }
            catch (Exception ex) { QuicPunchLog.Info("[PERMISSIONS] Observer failed: " + ex.Message); }
    }

    private void ScheduleExpiry()
    {
        if (_disposed || _path.Length == 0) return;
        DateTime? next = _state.Contacts.Values.SelectMany(contact => contact.Temporary.Values)
            .Select(rule => (DateTime?)rule.UntilUtc).Min();
        if (next == null) { _expiry?.Change(Timeout.Infinite, Timeout.Infinite); return; }
        _expiry ??= new Timer(_ => { try { Expire(); } catch (Exception ex) { QuicPunchLog.Info("[PERMISSIONS] Expiry failed: " + ex.Message); } });
        // El reloj puede cambiar mientras tanto: se revisa al menos una vez por hora.
        _expiry.Change((long)Math.Clamp((next.Value - _utcNow()).TotalMilliseconds + 20, 50, 3_600_000), Timeout.Infinite);
    }

    internal void Expire()
    {
        PermissionState before, after;
        lock (_sync)
        {
            if (_disposed) return;
            before = _state;
            var now = _utcNow();
            var contacts = before.Contacts;
            foreach (var (key, contact) in before.Contacts)
            {
                var ended = contact.Temporary.Where(rule => rule.Value.UntilUtc <= now).Select(rule => rule.Key).ToArray();
                if (ended.Length == 0) continue;
                var left = contact with { Temporary = contact.Temporary.RemoveRange(ended) };
                contacts = left.Empty ? contacts.Remove(key) : contacts.SetItem(key, left);
            }
            after = ReferenceEquals(contacts, before.Contacts) ? before : before with { Contacts = contacts };
            if (!ReferenceEquals(before, after))
            {
                _state = after;
                // Sin guardar tampoco vuelve a valer: la fecha ya ha pasado.
                if (_fault == null)
                    try { Write(after); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { QuicPunchLog.Info("[PERMISSIONS] Could not save: " + ex.Message); }
            }
            ScheduleExpiry();
        }
        if (!ReferenceEquals(before, after)) Raise(new(null, before, after));
    }

    private void Watch()
    {
        _reload = new Timer(_ => { try { Reload(); } catch (Exception ex) { QuicPunchLog.Info("[PERMISSIONS] Reload failed: " + ex.Message); } });
        _watcher = new FileSystemWatcher(Path.GetDirectoryName(_path)!, Path.GetFileName(_path))
        { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
        void Touched() { try { _reload.Change(300, Timeout.Infinite); } catch (ObjectDisposedException) { } }
        _watcher.Created += (_, _) => Touched();
        _watcher.Changed += (_, _) => Touched();
        _watcher.Deleted += (_, _) => Touched();
        _watcher.Renamed += (_, _) => Touched();
        _watcher.EnableRaisingEvents = true;
    }

    internal void Reload()
    {
        PermissionState before, after;
        string? fault;
        lock (_sync)
        {
            if (_disposed || Stamp() == _loaded) return;
            before = _state;
            fault = _fault;
            Read();
            after = _state;
            ScheduleExpiry();
            if (ReferenceEquals(before, after) && fault == _fault) return;
        }
        Raise(new(null, before, after));
    }

    private (long, long) Stamp()
    {
        var file = new FileInfo(_path);
        return file.Exists ? (file.Length, file.LastWriteTimeUtc.Ticks) : (0L, 0L);
    }

    private void Read()
    {
        _loaded = Stamp();
        if (_loaded == (0L, 0L))
        {
            // Borrar el archivo devuelve los valores de fábrica, que nunca permiten nada delicado.
            _state = PermissionState.Initial;
            _fault = null;
            return;
        }
        try
        {
            _state = Parse(File.ReadAllBytes(_path));
            _fault = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
                                    or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
        {
            _fault = ex.Message;
            // En marcha, una errata al editar a mano no cambia lo que ya estaba en vigor. Al arrancar quedan los
            // valores de fábrica, que nunca permiten nada delicado.
            QuicPunchLog.Info("[PERMISSIONS] The rules could not be read: " + ex.Message);
        }
    }

    internal static PermissionState Parse(byte[] json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = document.RootElement;
        int version = root.GetProperty("version").GetInt32();
        if (version != Version) throw new InvalidDataException($"Versión de permisos no compatible: {version}.");
        var profiles = ImmutableDictionary.CreateBuilder<string, PermissionProfile>(StringComparer.Ordinal);
        foreach (var item in root.GetProperty("profiles").EnumerateObject())
            profiles[item.Name] = new(item.Name, item.Value.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } text
                ? text : item.Name, Rules(item.Value));
        foreach (string id in new[] { PermissionProfile.DefaultId, PermissionProfile.AdministratorId })
            profiles[id] = PermissionState.Initial.Profiles[id] with { Rules = profiles.GetValueOrDefault(id)?.Rules ?? PermissionProfile.NoRules };

        var contacts = ImmutableDictionary.CreateBuilder<string, PermissionContact>(StringComparer.Ordinal);
        if (root.TryGetProperty("contacts", out var saved))
            foreach (var item in saved.EnumerateObject())
            {
                string profile = item.Value.TryGetProperty("profile", out var chosen) ? chosen.GetString() ?? "" : PermissionProfile.DefaultId;
                if (!profiles.ContainsKey(profile)) throw new InvalidDataException($"El perfil «{profile}» no existe.");
                var temporary = PermissionContact.None.Temporary;
                if (item.Value.TryGetProperty("temporary", out var timed))
                    foreach (var rule in timed.EnumerateObject())
                        temporary = temporary.SetItem(rule.Name, new(Effect(rule.Value.GetProperty("effect"), rule.Name),
                            rule.Value.GetProperty("until").GetDateTimeOffset().UtcDateTime));
                contacts[Key(Convert.FromHexString(item.Name))] = new(profile, Rules(item.Value), temporary,
                    item.Value.TryGetProperty("withoutCode", out var waived) && waived.GetBoolean());
            }
        return new(root.TryGetProperty("unattended", out var alone) && alone.GetBoolean(), profiles.ToImmutable(), contacts.ToImmutable());

        static ImmutableDictionary<string, PermissionEffect> Rules(JsonElement owner)
        {
            var rules = PermissionProfile.NoRules;
            if (owner.TryGetProperty("rules", out var values))
                foreach (var rule in values.EnumerateObject()) rules = rules.SetItem(rule.Name, Effect(rule.Value, rule.Name));
            return rules;
        }
        // Una regla desconocida se conserva: puede ser de una versión posterior. Un valor desconocido es una errata.
        static PermissionEffect Effect(JsonElement value, string rule) => value.GetString() switch
        {
            "deny" => PermissionEffect.Deny, "ask" => PermissionEffect.Ask, "code" => PermissionEffect.Code, "allow" => PermissionEffect.Allow,
            var other => throw new InvalidDataException($"Valor no válido en «{rule}»: {other}.")
        };
    }

    private void Write(PermissionState state)
    {
        if (_path.Length == 0) return;
        if (_fault != null) try { File.Copy(_path, _path + ".unreadable", overwrite: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteNumber("version", Version);
            json.WriteBoolean("unattended", state.Unattended);
            json.WriteStartObject("profiles");
            foreach (var profile in state.Profiles.Values.OrderBy(item => !item.BuiltIn).ThenBy(item => item.Id, StringComparer.Ordinal))
            {
                json.WriteStartObject(profile.Id);
                json.WriteString("name", profile.Name);
                WriteRules(json, profile.Rules);
                json.WriteEndObject();
            }
            json.WriteEndObject();
            json.WriteStartObject("contacts");
            foreach (var (key, contact) in state.Contacts.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                json.WriteStartObject(key);
                json.WriteString("profile", contact.Profile);
                if (contact.CodeWaived) json.WriteBoolean("withoutCode", true);
                if (!contact.Rules.IsEmpty) WriteRules(json, contact.Rules);
                if (!contact.Temporary.IsEmpty)
                {
                    json.WriteStartObject("temporary");
                    foreach (var (capability, rule) in contact.Temporary.OrderBy(item => item.Key, StringComparer.Ordinal))
                    {
                        json.WriteStartObject(capability);
                        json.WriteString("effect", Text(rule.Effect));
                        json.WriteString("until", rule.UntilUtc);
                        json.WriteEndObject();
                    }
                    json.WriteEndObject();
                }
                json.WriteEndObject();
            }
            json.WriteEndObject();
            json.WriteEndObject();
        }
        PqIdentity.WriteNew(_path, buffer.ToArray(), replace: true);
        _loaded = Stamp();
    }

    private static void WriteRules(Utf8JsonWriter json, ImmutableDictionary<string, PermissionEffect> rules)
    {
        json.WriteStartObject("rules");
        foreach (var (capability, effect) in rules.OrderBy(item => item.Key, StringComparer.Ordinal)) json.WriteString(capability, Text(effect));
        json.WriteEndObject();
    }

    public static string Text(PermissionEffect effect) => effect.ToString().ToLowerInvariant();

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _watcher?.Dispose();
            _reload?.Dispose();
            _expiry?.Dispose();
        }
    }
}
