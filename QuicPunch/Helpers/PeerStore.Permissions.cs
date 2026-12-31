// Permisos de cada contacto: une las reglas guardadas, el pase de dos pasos y si hay alguien delante, y convierte
// los perfiles de versiones anteriores.
using QuicPunch.Permissions;

namespace QuicPunch.Helpers;

public sealed partial class PeerStore
{
    private PermissionPolicy? _permissions;

    public PermissionPolicy Permissions
    {
        get
        {
            lock (_sync)
            {
                if (_permissions != null) return _permissions;
                _permissions = new PermissionPolicy(PermissionPolicy.PathFor(_path), _watch);
                _permissions.Changed += PermissionsChanged;
                return _permissions;
            }
        }
    }

    /// <summary>Han cambiado las reglas. Los pases que se abren o caducan llegan por <see cref="PeerModified"/>.</summary>
    public event Action<PermissionChange>? PermissionsUpdated;

    private void PermissionsChanged(PermissionChange change)
    {
        Safe(() => PermissionsUpdated?.Invoke(change));
        foreach (var peer in SavedPeers)
            if (change.Pin == null || change.Pin.AsSpan().SequenceEqual(peer.CertHash)) Safe(() => PeerModified?.Invoke(peer.Copy(), false));
    }

    /// <summary>Lo que un contacto guardado puede hacer ahora. Sin confianza, nada.</summary>
    public PermissionDecision Permission(byte[]? certificate, string capability) =>
        certificate != null && TryGet(certificate, out var peer) && peer!.Trusted
            ? Evaluate(certificate, capability) : new(PermissionEffect.Deny, PermissionEffect.Deny, PermissionSource.Untrusted);

    // Quien llama ya ha comprobado que el contacto es de confianza.
    internal PermissionDecision Evaluate(byte[] certificate, string capability)
    {
        if (PermissionCatalog.Find(capability) is not { } known) return new(PermissionEffect.Deny, PermissionEffect.Deny, PermissionSource.Catalog);
        var state = Permissions.State;
        var (configured, source, until) = Permissions.Resolve(certificate, known);
        var effect = configured;
        if (effect == PermissionEffect.Code)
            effect = state.Contact(PermissionPolicy.Key(certificate)).CodeWaived || Verification.IsElevated(certificate)
                ? PermissionEffect.Allow : known.Restrict(PermissionEffect.Ask);
        // Sin nadie delante, una pregunta solo haría esperar a quien pide.
        if (effect == PermissionEffect.Ask && state.Unattended) effect = PermissionEffect.Deny;
        return new(effect, configured, source, until);
    }

    /// <summary>El contacto tendría que escribir un código para usar esto.</summary>
    public bool NeedsCode(byte[] certificate, string capability) =>
        Permission(certificate, capability).Configured == PermissionEffect.Code &&
        !Permissions.State.Contact(PermissionPolicy.Key(certificate)).CodeWaived && Verification.Status(certificate).Configured;

    /// <summary>El contacto usa con código al menos un permiso, y ya lo tiene configurado.</summary>
    public bool NeedsCode(byte[] certificate) => PermissionCatalog.All.Any(item => item.NeedsCode && NeedsCode(certificate, item.Id));

    /// <summary>Contactos con dos pasos configurados que un cambio dejaría ver o controlar este equipo sin código. Cuenta
    /// también lo que ahora se pregunta: si no, bastaría con quitar antes el código en un paso y permitirlo en el siguiente.</summary>
    public IReadOnlyList<byte[]> LosesCode(PermissionState next)
    {
        var current = Permissions.State;
        var now = DateTime.UtcNow;
        return SavedPeers.Where(peer => peer.Trusted && Verification.Status(peer.CertHash).Configured && PermissionCatalog.All.Any(item =>
        {
            string key = PermissionPolicy.Key(peer.CertHash);
            return item.Administrator == PermissionEffect.Code && !Open(current, key, item) && Open(next, key, item);
        })).Select(peer => peer.CertHash.ToArray()).ToArray();

        bool Open(PermissionState state, string key, PermissionCapability item) => state.Resolve(key, item, now).Effect is var effect &&
            (effect == PermissionEffect.Allow || effect == PermissionEffect.Code && state.Contact(key).CodeWaived);
    }

    // Primero se guardan las reglas nuevas y después se vacían los campos antiguos: si algo falla a medias se repite,
    // y una versión anterior que abra esta agenda encuentra contactos sin privilegios, nunca de más.
    internal void ConvertLegacyPermissions()
    {
        var old = SavedPeers.Where(peer => peer.Profile != PeerProfile.Friend || peer.AutomaticPermissions.Length != 0).ToArray();
        if (old.Length == 0) return;
        Permissions.Import(old.Select(peer => (peer.CertHash, peer.Profile, peer.AutomaticPermissions)));
        lock (_sync)
        {
            foreach (var peer in old)
                if (_peers.TryGetValue(peer.Key, out var current))
                    _peers[peer.Key] = current with { Profile = PeerProfile.Friend, AutomaticPermissions = [] };
            UpdateCacheLocked();
        }
        Save();
    }
}
