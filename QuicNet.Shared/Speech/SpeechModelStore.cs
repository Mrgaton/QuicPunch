using System.Security.Cryptography;

namespace QuicNet.Speech;

/// <summary>Un archivo del modelo. Sin calidad es común a todas; con calidad solo se descarga para esa.</summary>
internal sealed record SpeechAsset(string Name, string Url, long Size, string Sha256, string Quality = "");
internal sealed record SpeechAssetFile(string name, long size);
internal sealed record SpeechQuality(string id, long size, bool installed);
internal sealed record SpeechStatus(bool installed, bool downloading, long received, long total, string error, string model, string revision, SpeechAssetFile[] files,
    string quality, string target, SpeechQuality[] qualities);

/// <summary>
/// Reconocimiento de voz local: descarga el modelo solo cuando el usuario lo pide, lo comprueba contra
/// el SHA-256 fijado aquí y lo guarda en su carpeta de datos. El audio nunca pasa por esta clase:
/// lo procesa la interfaz (wwwroot/speech-worker.js) en el propio equipo.
/// </summary>
internal sealed class SpeechModelStore
{
    internal const string Model = "Parakeet Ultra 0.6B v3";
    // Al cambiar cualquier archivo cambia la carpeta y se retira la versión anterior.
    internal const string Revision = "parakeet-ultra-1024c48-ort-1.31.1";
    private const string Weights = "https://huggingface.co/Olicorne/parakeet-tdt-0.6b-v3-ultra-onnx/resolve/1024c48eabd5238be40858ec784ddd2c67ab0a5a/";

    // Las dos calidades usan el mismo decodificador; solo cambia el codificador (4 u 8 bits).
    internal static readonly SpeechAsset[] DefaultAssets =
    [
        new("vocab.txt", Weights + "vocab.txt", 93_939, "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d"),
        new("decoder.onnx", Weights + "int8/decoder_joint-model.int8.onnx", 18_203_490, "667ffde2242a560923cba6bc7f69ef03d736f8a36ca9588f2e6f9fa818cf2fc1"),
        new("runtime.wasm", "https://cdn.jsdelivr.net/npm/onnxruntime-web@1.31.1/dist/ort-wasm-simd-threaded.asyncify.wasm", 28_747_738, "ca319e9539cd0f1e291cf56074760121eaf39650f5dbf84b6e52c07f4b2944ec"),
        new("encoder.onnx", Weights + "int8/encoder-model.int8.onnx", 649_431_593, "714047d70be4b612dce02e0ab2f9e0d6552f78adc421f408d154070796bc2dcf", "full"),
        new("encoder.onnx", Weights + "w4a8/encoder-model.w4a8.onnx", 383_355_483, "500fe613585f866a9c96bfcea11219d3694eaf1f619e99e92ade788005fb8f35", "light")
    ];

    private readonly SpeechAsset[] _assets;
    private readonly string[] _qualities;
    private readonly string _root;
    private readonly HttpMessageHandler? _handler;
    private readonly CancellationToken _lifetime;
    private readonly object _gate = new();
    private CancellationTokenSource? _download;
    private Task _work = Task.CompletedTask;
    private long _received;
    private string _error = "";
    private string _quality;
    private string _target = "";
    private bool _installed;

    internal SpeechModelStore(string dataPath, CancellationToken lifetime, SpeechAsset[]? assets = null, HttpMessageHandler? handler = null)
    {
        _root = Path.Combine(dataPath, "speech");
        _assets = assets ?? DefaultAssets;
        _qualities = [.. _assets.Select(asset => asset.Quality).Where(quality => quality.Length > 0).Distinct()];
        if (_qualities.Length == 0) _qualities = [""];
        _handler = handler;
        _lifetime = lifetime;
        // Los archivos se comprobaron al descargarlos; aquí basta con que estén completos.
        string chosen = ReadChoice();
        _quality = _qualities.Contains(chosen) && IsReady(chosen) ? chosen : _qualities.FirstOrDefault(IsReady) ?? _qualities[0];
        _installed = IsReady(_quality);
    }

    private string Folder => Path.Combine(_root, Revision);
    private string ChoicePath => Path.Combine(Folder, "quality.txt");
    private string FilePath(SpeechAsset asset) => Path.Combine(Folder, asset.Quality.Length == 0 ? asset.Name : asset.Quality + "-" + asset.Name);
    private IEnumerable<SpeechAsset> AssetsFor(string quality) => _assets.Where(asset => asset.Quality.Length == 0 || asset.Quality == quality);
    private long SizeOf(string quality) => AssetsFor(quality).Sum(asset => asset.Size);
    private bool IsReady(string quality) => AssetsFor(quality).All(IsComplete);
    internal Task Completion { get { lock (_gate) return _work; } }

    private string ReadChoice()
    {
        try { return File.Exists(ChoicePath) ? File.ReadAllText(ChoicePath).Trim() : ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    private void SaveChoice(string quality)
    {
        // Si no se puede guardar, al reiniciar se usa la primera calidad descargada.
        try { File.WriteAllText(ChoicePath, quality); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal SpeechStatus Status
    {
        get
        {
            lock (_gate)
            {
                bool downloading = _download != null;
                long total = SizeOf(downloading ? _target : _quality);
                return new(_installed, downloading, downloading ? Interlocked.Read(ref _received) : _installed ? total : Interlocked.Read(ref _received), total,
                    _error, Model, Revision, [.. AssetsFor(_quality).Select(asset => new SpeechAssetFile(asset.Name, asset.Size))],
                    _installed ? _quality : "", downloading ? _target : "",
                    [.. _qualities.Select(quality => new SpeechQuality(quality, SizeOf(quality), IsReady(quality)))]);
            }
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
            return _installed && AssetsFor(_quality).FirstOrDefault(asset => asset.Name == name) is { } asset ? FilePath(asset) : null;
    }

    /// <summary>Descarga una calidad; si ya está descargada, pasa a usarla sin descargar nada.</summary>
    internal void Install(string? quality = null)
    {
        lock (_gate)
        {
            if (_download != null) return;
            string target = quality != null && _qualities.Contains(quality) ? quality : _quality;
            if (IsReady(target))
            {
                _quality = target;
                _installed = true;
                _error = "";
                SaveChoice(target);
                return;
            }
            var download = _download = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            _target = target;
            _error = "";
            Interlocked.Exchange(ref _received, 0);
            var previous = _work;
            _work = Task.Run(() => RunAsync(previous, download, target));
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
            _installed = false;
            Interlocked.Exchange(ref _received, 0);
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _installed = IsReady(_quality);
                _error = "No se pudo borrar el modelo porque se está usando. Vuelve a intentarlo en unos segundos.";
            }
        }
    }

    private async Task RunAsync(Task previous, CancellationTokenSource download, string quality)
    {
        string error = "";
        bool installed = false;
        try
        {
            await previous.ConfigureAwait(false);
            await DownloadAllAsync(quality, download.Token).ConfigureAwait(false);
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
            // Si falla el cambio de calidad, la que ya había sigue sirviendo.
            if (installed)
            {
                _quality = quality;
                _installed = true;
                SaveChoice(quality);
            }
            else _installed = _installed && IsReady(_quality);
            _error = error;
            _download = null;
        }
        download.Dispose();
    }

    private async Task DownloadAllAsync(string quality, CancellationToken token)
    {
        SpeechAsset[] wanted = [.. AssetsFor(quality)];
        Directory.CreateDirectory(Folder);
        foreach (string old in Directory.GetDirectories(_root))
            if (Path.GetFileName(old) != Revision) Directory.Delete(old, recursive: true);

        long missing = wanted.Where(asset => !IsComplete(asset)).Sum(asset => asset.Size - PartialLength(asset));
        if (FreeSpace() is long free && free < missing + 50L * 1024 * 1024)
            throw new InvalidDataException($"No hay espacio suficiente: hacen falta {missing / 1_000_000 + 50} MB libres.");

        using var http = new HttpClient(_handler ?? QuicPunch.SecureNetwork.CreateHandler(redirect: true), disposeHandler: _handler == null)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        long done = 0;
        foreach (var asset in wanted)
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
                    if (attempt >= 3 || ex is HttpRequestException { StatusCode: < System.Net.HttpStatusCode.InternalServerError } || (ex.HResult & 0xFFFF) is 0x70 or 0x27) throw;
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
