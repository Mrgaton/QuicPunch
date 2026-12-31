// Pools guardados en el perfil. El archivo contiene los secretos: solo lo lee el usuario y no se sobrescribe si está dañado.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuicPunch.Discovery;

internal sealed partial class DiscoveryPoolStore(string? path)
{
    internal sealed record Entry(string Name, bool Tor, byte[] Secret, bool Paused);
    internal sealed record Contents(int Version, Entry[] Pools);

    private readonly object _sync = new();
    private List<(DiscoveryPool Pool, bool Paused)>? _pools;

    /// <summary>Motivo por el que no se pudo leer el archivo. Mientras exista no se guarda nada encima.</summary>
    internal string? Fault { get; private set; }

    internal (DiscoveryPool Pool, bool Paused)[] All { get { lock (_sync) return [.. Load()]; } }

    /// <summary>Aplica el cambio y lo guarda. Si no se puede guardar, no cambia nada.</summary>
    internal void Update(Action<List<(DiscoveryPool Pool, bool Paused)>> change)
    {
        lock (_sync)
        {
            var next = Load().ToList();
            if (Fault != null) throw new InvalidOperationException(Fault);
            change(next);
            Save(next);
            _pools = next;
        }
    }

    private List<(DiscoveryPool Pool, bool Paused)> Load()
    {
        if (_pools != null) return _pools;
        try
        {
            var saved = path != null && File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllBytes(path), PoolJsonContext.Default.Contents) : new(1, []);
            if (saved is not { Version: 1, Pools: not null }) throw new InvalidDataException("Versión desconocida.");
            return _pools = saved.Pools.Select(entry => (new DiscoveryPool(entry.Name, entry.Tor, entry.Secret), entry.Paused)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            // Los detalles de un error de JSON podrían citar parte del archivo.
            QuicPunchLog.Info($"[POOLS] Saved pools not readable ({ex.GetType().Name}).");
            Fault = "No se pueden leer los pools guardados (discovery-pools.json). El archivo se conserva sin cambios.";
            return _pools = [];
        }
    }

    private void Save(List<(DiscoveryPool Pool, bool Paused)> pools)
    {
        if (path == null) return;
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new Contents(1, pools.Select(item =>
            new Entry(item.Pool.Name, item.Pool.Tor, item.Pool.Secret.ToArray(), item.Paused)).ToArray()), PoolJsonContext.Default.Contents);
        string temporary = path + ".tmp";
        try
        {
            File.Delete(temporary);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.WriteThrough };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
            {
                file.Write(json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(Contents))]
    private partial class PoolJsonContext : JsonSerializerContext { }
}
