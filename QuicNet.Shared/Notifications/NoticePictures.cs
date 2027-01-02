// Fotos de los contactos para los avisos del sistema. Windows y Linux no abren siempre el AVIF del perfil, así que la interfaz
// las dibuja en PNG (notice-pictures.js) y aquí se guardan para cuando la ventana está cerrada.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using QuicNet.WebUi;

namespace QuicNet.Notifications;

internal sealed class NoticePictures
{
    internal const string Route = "/api/app/notice-pictures";
    internal const int MaxBytes = 256 * 1024, MaxSide = 512, MaxPictures = 512;
    private readonly string _directory;
    private readonly Func<Guid, bool> _trusted;
    private readonly object _gate = new();
    // Contact and what its picture was drawn from, which is also part of the file name.
    private readonly ConcurrentDictionary<Guid, string> _versions = new();

    internal NoticePictures(string directory, Func<Guid, bool> trusted)
    {
        (_directory, _trusted) = (directory, trusted);
        Directory.CreateDirectory(directory);
        foreach (string path in Directory.EnumerateFiles(directory, "*.png"))
            if (Path.GetFileNameWithoutExtension(path).Split('-') is [var id, var version] && Guid.TryParseExact(id, "N", out var peer) && IsVersion(version))
                _versions[peer] = version;
    }

    private static bool IsVersion(string? version) => version is { Length: 16 } && version.All(char.IsAsciiHexDigitLower);
    private string PathOf(Guid peer, string version) => Path.Combine(_directory, $"{peer:N}-{version}.png");

    /// <summary>The file with the picture of a trusted contact, or null.</summary>
    internal string? Find(Guid peer) =>
        _versions.TryGetValue(peer, out var version) && _trusted(peer) && PathOf(peer, version) is var path && File.Exists(path) ? path : null;

    internal static bool IsPicture(ReadOnlySpan<byte> bytes) => bytes.Length is > 45 and <= MaxBytes &&
        bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) && bytes[12..16].SequenceEqual("IHDR"u8) &&
        BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]) is >= 32 and <= MaxSide and var width && BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]) == width;

    internal void Set(Guid peer, string version, byte[] bytes)
    {
        if (!IsVersion(version) || !IsPicture(bytes)) throw new InvalidDataException("La foto del aviso no es válida.");
        if (!_trusted(peer)) throw new InvalidDataException("Solo se guardan fotos de contactos de confianza.");
        lock (_gate)
        {
            if (!_versions.ContainsKey(peer) && _versions.Count >= MaxPictures) throw new InvalidDataException("Se ha alcanzado el límite de fotos guardadas.");
            string path = PathOf(peer, version);
            File.WriteAllBytes(path + ".tmp", bytes);
            File.Move(path + ".tmp", path, true);
            if (_versions.TryGetValue(peer, out var previous) && previous != version) Delete(PathOf(peer, previous));
            _versions[peer] = version;
        }
    }

    internal void Forget(Guid peer)
    {
        lock (_gate) if (_versions.TryRemove(peer, out var version)) Delete(PathOf(peer, version));
    }

    private Dictionary<string, string> Current()
    {
        lock (_gate)
        {
            // Whoever is no longer a contact leaves nothing behind.
            foreach (var (peer, version) in _versions)
                if (!_trusted(peer) && _versions.TryRemove(peer, out _)) Delete(PathOf(peer, version));
            return _versions.ToDictionary(entry => entry.Key.ToString(), entry => entry.Value);
        }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { QuicPunch.QuicPunchLog.Recovered("Notice picture still in use", ex); }
    }

    internal async Task<bool> HandleAsync(string path, HttpListenerRequest request, HttpListenerResponse response)
    {
        if (path != Route) return false;
        if (request.HttpMethod == "POST")
        {
            if (!Guid.TryParse(request.QueryString["peer"], out var peer)) throw new InvalidDataException("Contacto no válido.");
            Set(peer, request.QueryString["v"] ?? "", await WebUiContext.ReadRequestBytesAsync(request, MaxBytes).ConfigureAwait(false));
            response.StatusCode = 204;
            return true;
        }
        await WebUiContext.WriteJsonAsync(response, Current()).ConfigureAwait(false);
        return true;
    }
}
