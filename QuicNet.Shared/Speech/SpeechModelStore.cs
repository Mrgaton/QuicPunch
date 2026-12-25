using System.Security.Cryptography;

namespace QuicNet.Speech;

internal sealed record SpeechAsset(string Name, string Url, long Size, string Sha256);
internal sealed record SpeechAssetFile(string name, long size);
internal sealed record SpeechStatus(bool installed, bool downloading, long received, long total, string error, string model, string revision, SpeechAssetFile[] files);

/// <summary>
/// Reconocimiento de voz local: descarga el modelo solo cuando el usuario lo pide, lo comprueba contra
/// el SHA-256 fijado aquí y lo guarda en su carpeta de datos. El audio nunca pasa por esta clase:
/// lo procesa la interfaz (wwwroot/speech-worker.js) en el propio equipo.
/// </summary>
internal sealed class SpeechModelStore
{
    internal const string Model = "Parakeet Redux 0.6B v3";
    // Al cambiar cualquier archivo cambia la carpeta y se retira la versión anterior.
    internal const string Revision = "parakeet-redux-w2a8-b7761d0-ort-1.31.1";
    private const string Weights = "https://huggingface.co/Olicorne/parakeet-tdt-0.6b-v3-redux-onnx/resolve/b7761d02c85c0b990d4e7c188b622ed6a4469ae3/";

    internal static readonly SpeechAsset[] DefaultAssets =
    [
        new("vocab.txt", Weights + "vocab.txt", 93_939, "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d"),
        new("decoder.onnx", Weights + "int8/decoder_joint-model.int8.onnx", 18_203_490, "c729ceaebd43ef6581890079505d04ab5b40c0b7a87ca1f78ad6054c1eae3144"),
        new("runtime.wasm", "https://cdn.jsdelivr.net/npm/onnxruntime-web@1.31.1/dist/ort-wasm-simd-threaded.asyncify.wasm", 28_747_738, "ca319e9539cd0f1e291cf56074760121eaf39650f5dbf84b6e52c07f4b2944ec"),
        new("encoder.onnx", Weights + "w2a8/encoder-model.w2a8.onnx", 189_893_007, "7cf42a2785f1d009bdff79d2e9f57165a372923bbfd46c3d65bbd0e332225353")
    ];

    private readonly SpeechAsset[] _assets;
    private readonly string _root;
    private readonly HttpMessageHandler? _handler;
    private readonly CancellationToken _lifetime;
    private readonly object _gate = new();
    private readonly long _total;
    private CancellationTokenSource? _download;
    private Task _work = Task.CompletedTask;
    private long _received;
    private string _error = "";
    private bool _installed;

    internal SpeechModelStore(string dataPath, CancellationToken lifetime, SpeechAsset[]? assets = null, HttpMessageHandler? handler = null)
    {
        _root = Path.Combine(dataPath, "speech");
        _assets = assets ?? DefaultAssets;
        _total = _assets.Sum(asset => asset.Size);
        _handler = handler;
        _lifetime = lifetime;
        // Los archivos se comprobaron al descargarlos; aquí basta con que estén completos.
        _installed = _assets.All(IsComplete);
    }

    private string Folder => Path.Combine(_root, Revision);
    private string FilePath(SpeechAsset asset) => Path.Combine(Folder, asset.Name);
    internal Task Completion { get { lock (_gate) return _work; } }

    internal SpeechStatus Status
    {
        get
        {
            lock (_gate)
                return new(_installed, _download != null, _installed ? _total : Interlocked.Read(ref _received), _total, _error, Model, Revision,
                    [.. _assets.Select(asset => new SpeechAssetFile(asset.Name, asset.Size))]);
        }
    }

    private bool IsComplete(SpeechAsset asset)
    {
        try { return new FileInfo(FilePath(asset)) is { Exists: true } file && file.Length == asset.Size; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal string? Find(string name)
    {
        lock (_gate)
            return _installed && _assets.FirstOrDefault(asset => asset.Name == name) is { } asset ? FilePath(asset) : null;
    }

    internal void Install()
    {
        lock (_gate)
        {
            if (_installed || _download != null) return;
            var download = _download = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            _error = "";
            var previous = _work;
            _work = Task.Run(() => RunAsync(previous, download));
        }
    }

    internal void Cancel()
    {
        lock (_gate) _download?.Cancel();
    }

    internal async Task RemoveAsync()
    {
        Task work;
        lock (_gate)
        {
            _download?.Cancel();
            _installed = false;
            work = _work;
        }
        await work.ConfigureAwait(false);
        lock (_gate)
        {
            if (_download != null) return;
            _error = "";
            Interlocked.Exchange(ref _received, 0);
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _installed = _assets.All(IsComplete);
                _error = "No se pudo borrar el modelo porque se está usando. Vuelve a intentarlo en unos segundos.";
            }
        }
    }

    private async Task RunAsync(Task previous, CancellationTokenSource download)
    {
        string error = "";
        bool installed = false;
        try
        {
            await previous.ConfigureAwait(false);
            await DownloadAllAsync(download.Token).ConfigureAwait(false);
            installed = true;
        }
        catch (OperationCanceledException) when (download.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            error = QuicPunch.SecureNetwork.EgressProblem ?? "No se pudo descargar el modelo. Comprueba la conexión; al reintentar seguirá por donde iba.";
        }
        catch (InvalidDataException ex) { error = ex.Message; }
        catch (UnauthorizedAccessException) { error = "QuicNet no puede escribir en tu carpeta de datos."; }
        catch (IOException) { error = "Se interrumpió la descarga o no hay espacio suficiente. Al reintentar seguirá por donde iba."; }
        catch (Exception ex)
        {
            Diagnostics.CoreErrorReporter.Report("Modelo de voz", ex);
            error = "No se pudo preparar el reconocimiento de voz.";
        }
        lock (_gate)
        {
            _installed = installed;
            _error = error;
            _download = null;
        }
        download.Dispose();
    }

    private async Task DownloadAllAsync(CancellationToken token)
    {
        Directory.CreateDirectory(Folder);
        foreach (string old in Directory.GetDirectories(_root))
            if (Path.GetFileName(old) != Revision) Directory.Delete(old, recursive: true);

        long missing = _assets.Where(asset => !IsComplete(asset)).Sum(asset => asset.Size - PartialLength(asset));
        if (FreeSpace() is long free && free < missing + 50L * 1024 * 1024)
            throw new InvalidDataException($"No hay espacio suficiente: hacen falta {missing / 1_000_000 + 50} MB libres.");

        using var http = new HttpClient(_handler ?? QuicPunch.SecureNetwork.CreateHandler(redirect: true), disposeHandler: _handler == null)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        long done = 0;
        foreach (var asset in _assets)
        {
            Interlocked.Exchange(ref _received, done);
            if (!IsComplete(asset)) await DownloadAsync(http, asset, done, token).ConfigureAwait(false);
            done += asset.Size;
        }
        Interlocked.Exchange(ref _received, done);
    }

    private string PartialPath(SpeechAsset asset) => FilePath(asset) + ".partial";
    private long PartialLength(SpeechAsset asset) => new FileInfo(PartialPath(asset)) is { Exists: true } file ? Math.Min(file.Length, asset.Size) : 0;

    private long? FreeSpace()
    {
        try { return new DriveInfo(Path.GetFullPath(_root)).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    private async Task DownloadAsync(HttpClient http, SpeechAsset asset, long done, CancellationToken token)
    {
        string partial = PartialPath(asset);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        await using (var file = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, useAsync: true))
        {
            if (file.Length > asset.Size) file.SetLength(0);
            int read;
            while ((read = await file.ReadAsync(buffer, token).ConfigureAwait(false)) > 0) hash.AppendData(buffer, 0, read);
            Interlocked.Exchange(ref _received, done + file.Length);

            // Las redes móviles cortan descargas largas: continúa unas cuantas veces antes de avisar.
            for (int attempt = 0; file.Length < asset.Size; attempt++)
            {
                long before = file.Length;
                try { await ReceiveAsync(http, asset, file, hash, buffer, done, token).ConfigureAwait(false); }
                catch (Exception ex) when ((ex is HttpRequestException or IOException or TimeoutException) && !token.IsCancellationRequested)
                {
                    if (file.Length > before) attempt = 0;
                    if (attempt >= 3 || ex is HttpRequestException { StatusCode: not null } || (ex.HResult & 0xFFFF) is 0x70 or 0x27) throw;
                    await Task.Delay(TimeSpan.FromSeconds(1 << attempt), token).ConfigureAwait(false);
                }
            }
        }
        if (!Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(asset.Sha256, StringComparison.Ordinal))
        {
            File.Delete(partial);
            throw new InvalidDataException("El modelo descargado no coincide con el esperado y se ha descartado. Vuelve a intentarlo.");
        }
        File.Move(partial, FilePath(asset), overwrite: true);
    }

    private async Task ReceiveAsync(HttpClient http, SpeechAsset asset, FileStream file, IncrementalHash hash, byte[] buffer, long done, CancellationToken token)
    {
        // Una conexión que deja de enviar datos no debe quedarse esperando para siempre.
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(token);
        stalled.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, asset.Url);
            long offset = file.Length;
            if (offset > 0) request.Headers.Range = new(offset, null);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stalled.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (offset > 0 && (response.StatusCode != System.Net.HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != offset))
            {
                file.SetLength(0);
                hash.GetHashAndReset();
            }
            file.Position = file.Length;
            await using var input = await response.Content.ReadAsStreamAsync(stalled.Token).ConfigureAwait(false);
            int read;
            while ((read = await input.ReadAsync(buffer, stalled.Token).ConfigureAwait(false)) > 0)
            {
                if (file.Position + read > asset.Size) { file.SetLength(0); throw new InvalidDataException("El archivo del modelo supera el tamaño esperado."); }
                await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                Interlocked.Exchange(ref _received, done + file.Position);
                stalled.CancelAfter(TimeSpan.FromSeconds(45));
            }
            if (file.Length < asset.Size) throw new IOException("Descarga incompleta.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(); }
    }
}
