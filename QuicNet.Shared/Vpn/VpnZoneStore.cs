using System.Text.Json;
using QuicNet.Serialization;

namespace QuicNet.Vpn;

/// <param name="Routing">Solo en archivos anteriores: al leerlos pasa a <paramref name="Settings"/>.</param>
/// <param name="File">Nombre de su archivo de configuración y huella de lo último que escribió la aplicación en él.</param>
/// <param name="Deleted">Borrada por su propietario. Se guarda hasta que caduque para poder avisar a los miembros.</param>
internal sealed record StoredVpnZone(Guid Id, string Owner, bool Enabled, int Mtu, SignedVpnZone Revision, VpnZoneRouting? Routing = null,
    VpnZoneSettings? Settings = null, string? File = null, string? FileHash = null, bool Deleted = false);

internal sealed record VpnZoneSnapshot(VpnZone Zone, bool Enabled, int Mtu, VpnZoneSettings Settings)
{
    internal string? File { get; init; }
    internal string? FileHash { get; init; }
    internal bool Deleted { get; init; }
}

/// <summary>Persistent owner pins, revision high-water marks and local adapter preferences.</summary>
internal sealed class VpnZoneStore
{
    private const int MaximumZones = 32;
    private const int MaximumFileSize = 3 * 1024 * 1024;
    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly object _sync = new();
    private Dictionary<Guid, (StoredVpnZone Stored, VpnZone Verified)> _entries = [];

    public VpnZoneStore(string path, TimeProvider? clock = null)
    {
        _path = Path.GetFullPath(path);
        _clock = clock ?? TimeProvider.System;
        if (!File.Exists(_path)) return;
        if (new FileInfo(_path).Length > MaximumFileSize) throw new InvalidDataException("Archivo de zonas demasiado grande.");
        var entries = JsonSerializer.Deserialize(File.ReadAllBytes(_path), SharedJsonContext.Default.StoredVpnZoneArray)
            ?? throw new InvalidDataException("Archivo de zonas vacío.");
        if (entries.Length > MaximumZones) throw new InvalidDataException("Demasiadas zonas guardadas.");
        foreach (var entry in entries)
        {
            if (entry?.Revision is not { Payload: not null, Signature: not null, OwnerCertificate: not null } || !VpnZone.IsIdentity(entry.Owner))
                throw new InvalidDataException("Zona guardada incompleta.");
            ValidateMtu(entry.Mtu);
            var zone = entry.Revision.Verify(entry.Id, entry.Owner, _clock.GetUtcNow(), allowExpired: true);
            var settings = (entry.Settings ?? entry.Routing?.Convert())?.Fit(zone);
            if (!_entries.TryAdd(entry.Id, (entry with { Settings = settings, Routing = null }, zone))) throw new InvalidDataException("Zona duplicada.");
        }
    }

    public VpnZoneSnapshot[] Snapshot()
    {
        lock (_sync)
            return _entries.Values.Select(entry => new VpnZoneSnapshot(
                entry.Verified with { Members = [.. entry.Verified.Members] }, entry.Stored.Enabled, entry.Stored.Mtu,
                entry.Stored.Settings ?? VpnZoneSettings.Default)
            { File = entry.Stored.File, FileHash = entry.Stored.FileHash, Deleted = entry.Stored.Deleted }).ToArray();
    }

    public SignedVpnZone? GetSignedRevision(Guid id, long revision)
    {
        lock (_sync)
            return _entries.TryGetValue(id, out var entry) && entry.Verified.Revision == revision
                ? new([.. entry.Stored.Revision.Payload], [.. entry.Stored.Revision.Signature], [.. entry.Stored.Revision.OwnerCertificate]) : null;
    }

    public bool ApplyRevision(Guid id, string owner, SignedVpnZone signed, bool join = false, long? expectedRevision = null,
        bool initiallyEnabled = true, int initialMtu = 1420, Func<StoredVpnZone, StoredVpnZone>? change = null)
    {
        ValidateMtu(initialMtu);
        // Keep caller-owned buffers out of the persistent state.
        signed = new([.. signed.Payload], [.. signed.Signature], [.. signed.OwnerCertificate]);
        lock (_sync)
        {
            bool exists = _entries.TryGetValue(id, out var current);
            if (!exists && (!join || _entries.Values.Count(entry => !entry.Stored.Deleted) >= MaximumZones))
                throw new InvalidDataException("La zona no se ha aceptado o se ha alcanzado el límite de zonas.");
            if (exists && !VpnZone.SameIdentity(owner, current.Stored.Owner))
                throw new InvalidDataException("La identidad del propietario de la zona ha cambiado.");
            if (expectedRevision.HasValue && expectedRevision.Value != (exists ? current.Verified.Revision : 0))
                throw new InvalidDataException("La zona ha cambiado. Actualiza la vista antes de guardar.");

            var zone = signed.Verify(id, owner, _clock.GetUtcNow());
            if (exists && zone.Revision <= current.Verified.Revision)
            {
                if (zone.Revision == current.Verified.Revision && signed.Payload.AsSpan().SequenceEqual(current.Stored.Revision.Payload))
                    return false;
                throw new InvalidDataException("La revisión recibida es antigua o contradice la revisión guardada.");
            }

            var stored = exists ? current.Stored with
            {
                Revision = signed,
                Settings = zone.Subnet == current.Verified.Subnet ? current.Stored.Settings : current.Stored.Settings?.Fit(zone)
            } : new(id, owner, initiallyEnabled, initialMtu, signed);
            if (change != null) stored = change(stored);
            ValidateMtu(stored.Mtu);
            Commit(new(_entries) { [id] = (stored, zone) });
            return true;
        }
    }

    public void SetLocalPreferences(Guid id, bool enabled, int mtu, long expectedRevision)
    {
        ValidateMtu(mtu);
        lock (_sync)
        {
            if (!_entries.TryGetValue(id, out var current) || current.Verified.Revision != expectedRevision)
                throw new InvalidDataException("La zona ha cambiado. Actualiza la vista antes de guardar.");
            if (current.Stored.Enabled == enabled && current.Stored.Mtu == mtu) return;
            Commit(new(_entries) { [id] = (current.Stored with { Enabled = enabled, Mtu = mtu }, current.Verified) });
        }
    }

    /// <param name="expectedRevision">Nulo cuando el cambio no depende de lo que el usuario estaba viendo.</param>
    public void Update(Guid id, long? expectedRevision, Func<StoredVpnZone, StoredVpnZone> change)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(id, out var current) || expectedRevision is { } expected && current.Verified.Revision != expected)
                throw new InvalidDataException("La zona ha cambiado. Vuelve a abrirla antes de guardar.");
            var next = change(current.Stored);
            ValidateMtu(next.Mtu);
            if (next != current.Stored) Commit(new(_entries) { [id] = (next, current.Verified) });
        }
    }

    public void Remove(Guid id)
    {
        lock (_sync)
        {
            var entries = new Dictionary<Guid, (StoredVpnZone Stored, VpnZone Verified)>(_entries);
            if (entries.Remove(id)) Commit(entries);
        }
    }

    private void Commit(Dictionary<Guid, (StoredVpnZone Stored, VpnZone Verified)> entries)
    {
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(entries.Values.Select(entry => entry.Stored).ToArray(), SharedJsonContext.Default.StoredVpnZoneArray);
        if (content.Length > MaximumFileSize) throw new InvalidDataException("Archivo de zonas demasiado grande.");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(content);
                file.Flush(flushToDisk: true); // A power cut must leave the old file or the new one, never an empty one.
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        _entries = entries;
    }

    internal static void ValidateMtu(int mtu)
    {
        if (mtu is < 1200 or > 9000) throw new InvalidDataException("La MTU debe estar entre 1200 y 9000 bytes.");
    }
}
