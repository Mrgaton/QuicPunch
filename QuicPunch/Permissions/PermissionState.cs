// Las reglas tal como están guardadas, inmutables, y cómo se combinan: gana lo más concreto. Regla temporal del
// contacto, regla del contacto, su perfil, el perfil «Contacto» y, al final, el catálogo.
using System.Collections.Immutable;

namespace QuicPunch.Permissions;

public enum PermissionSource { Untrusted, Temporary, Contact, Profile, Defaults, Catalog }

public sealed record PermissionTemporary(PermissionEffect Effect, DateTime UntilUtc);

/// <param name="Effect">Lo que se aplica ahora mismo.</param>
/// <param name="Configured">Lo elegido, antes de mirar si hay pase abierto o alguien delante.</param>
public readonly record struct PermissionDecision(PermissionEffect Effect, PermissionEffect Configured,
    PermissionSource Source, DateTime? UntilUtc = null)
{
    public bool Allowed => Effect == PermissionEffect.Allow;
    public bool Denied => Effect == PermissionEffect.Deny;
    /// <summary>Denegado a propósito, no porque ahora no haya nadie a quien preguntar: corta también lo que ya estaba en marcha.</summary>
    public bool Blocked => Configured == PermissionEffect.Deny;
}

public sealed record PermissionProfile(string Id, string Name, ImmutableDictionary<string, PermissionEffect> Rules)
{
    /// <summary>«Contacto», del que heredan los perfiles del usuario, y «Administrador». Los demás los crea el usuario.</summary>
    public const string DefaultId = "default", AdministratorId = "administrator";
    internal static readonly ImmutableDictionary<string, PermissionEffect> NoRules =
        ImmutableDictionary.Create<string, PermissionEffect>(StringComparer.Ordinal);
    public bool BuiltIn => Id is DefaultId or AdministratorId;
}

/// <param name="CodeWaived">El usuario aceptó que este contacto use sin código lo que normalmente lo pide.</param>
public sealed record PermissionContact(string Profile, ImmutableDictionary<string, PermissionEffect> Rules,
    ImmutableDictionary<string, PermissionTemporary> Temporary, bool CodeWaived)
{
    internal static readonly PermissionContact None = new(PermissionProfile.DefaultId, PermissionProfile.NoRules,
        ImmutableDictionary.Create<string, PermissionTemporary>(StringComparer.Ordinal), false);
    internal bool Empty => Profile == PermissionProfile.DefaultId && Rules.IsEmpty && Temporary.IsEmpty && !CodeWaived;
}

public sealed record PermissionState(bool Unattended, ImmutableDictionary<string, PermissionProfile> Profiles,
    ImmutableDictionary<string, PermissionContact> Contacts)
{
    internal static PermissionState Initial { get; } = Create();

    private static PermissionState Create()
    {
        var profiles = new[]
        {
            new PermissionProfile(PermissionProfile.DefaultId, "Contacto", PermissionProfile.NoRules),
            new PermissionProfile(PermissionProfile.AdministratorId, "Administrador", PermissionProfile.NoRules)
        };
        return new(false, profiles.ToImmutableDictionary(profile => profile.Id, StringComparer.Ordinal),
            ImmutableDictionary.Create<string, PermissionContact>(StringComparer.Ordinal));
    }

    public PermissionContact Contact(string key) => Contacts.GetValueOrDefault(key) ?? PermissionContact.None;

    /// <summary>Lo que un perfil decide, con lo que hereda de «Contacto» o del catálogo.</summary>
    public (PermissionEffect Effect, PermissionSource Source) ResolveProfile(string profile, PermissionCapability capability)
    {
        if (profile != PermissionProfile.DefaultId && Profiles.TryGetValue(profile, out var chosen))
        {
            if (chosen.Rules.TryGetValue(capability.Id, out var effect)) return (capability.Restrict(effect), PermissionSource.Profile);
            if (profile == PermissionProfile.AdministratorId) return (capability.Administrator, PermissionSource.Profile);
        }
        return Profiles[PermissionProfile.DefaultId].Rules.TryGetValue(capability.Id, out var usual)
            ? (capability.Restrict(usual), PermissionSource.Defaults) : (capability.Default, PermissionSource.Catalog);
    }

    /// <summary>Si la regla propia de un perfil cuenta como cambio. En los de fábrica solo cuando difiere de lo que
    /// heredaría sin ella; en los del usuario siempre, porque fija el valor aunque cambie «Contacto».</summary>
    public bool Overrides(string profile, PermissionCapability capability)
    {
        if (!Profiles.TryGetValue(profile, out var current) || !current.Rules.TryGetValue(capability.Id, out var effect)) return false;
        if (!current.BuiltIn) return true;
        var without = this with { Profiles = Profiles.SetItem(profile, current with { Rules = current.Rules.Remove(capability.Id) }) };
        return without.ResolveProfile(profile, capability).Effect != capability.Restrict(effect);
    }

    /// <summary>Lo elegido para un contacto, sin contar pases de dos pasos.</summary>
    public (PermissionEffect Effect, PermissionSource Source, DateTime? UntilUtc) Resolve(string key, PermissionCapability capability, DateTime utcNow)
    {
        var contact = Contact(key);
        if (contact.Temporary.TryGetValue(capability.Id, out var temporary) && temporary.UntilUtc > utcNow)
            return (capability.Restrict(temporary.Effect), PermissionSource.Temporary, temporary.UntilUtc);
        if (contact.Rules.TryGetValue(capability.Id, out var rule)) return (capability.Restrict(rule), PermissionSource.Contact, null);
        var (effect, source) = ResolveProfile(contact.Profile, capability);
        return (effect, source, null);
    }
}

/// <summary>Un cambio de reglas. Pin nulo: afecta a todos.</summary>
public sealed record PermissionChange(byte[]? Pin, PermissionState Before, PermissionState After)
{
    /// <summary>Se acaba de denegar algo que antes se podía al menos pedir.</summary>
    public bool Revokes(byte[] pin, string capability)
    {
        if (PermissionCatalog.Find(capability) is not { } known) return false;
        string key = PermissionPolicy.Key(pin);
        // Una regla temporal que acaba de caducar sigue en Before: contaba hasta este momento.
        return Before.Resolve(key, known, DateTime.MinValue).Effect != PermissionEffect.Deny &&
            After.Resolve(key, known, DateTime.UtcNow).Effect == PermissionEffect.Deny;
    }
}
