// La ventana vista desde el núcleo. Es otro proceso: se abre cuando hace falta, su memoria se libera al cerrarla y, si falla,
// el núcleo sigue con las llamadas y los archivos y la vuelve a abrir.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using QuicNet.Hosting;
using QuicNet.Video;
using QuicNet.Watch.Services;

namespace QuicNet;

/// <param name="start">Abre el proceso, oculto o no y en esa sesión, y devuelve con qué código termina.</param>
internal sealed class EngineWindows(Func<string?, string> address, Func<bool, Dictionary<string, string>?, Task<int>> start, CancellationToken lifetime)
    : INativeVideoRelay, IRemoteSessionClipboard, IWatchFilePicker, IDisposable
{
    // La conexión dura más que el resto del núcleo: por ella se le pide a la ventana que se cierre.
    private readonly CancellationTokenSource _ended = new();
    private static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(1);
    private readonly Lock _gate = new();
    private WindowLink? _link;
    private bool _starting, _requested;
    private string? _route;
    private long _lastCrash = -1;
    private volatile bool _background;
    private readonly ConcurrentDictionary<Guid, bool> _waitingKey = new();
    private readonly ConcurrentDictionary<string, NativeVideoState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _peers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Una ventana se ha conectado o ya no queda ninguna.</summary>
    internal Action<bool>? Changed { get; init; }
    /// <summary>El usuario la ha cerrado.</summary>
    internal Action? Closed { get; init; }
    /// <summary>Se cierra sola una y otra vez.</summary>
    internal Action? Failing { get; init; }
    /// <summary>No ha podido abrirse, con una explicación para el usuario.</summary>
    internal Action<string>? Failed { get; init; }

    internal bool IsOpen { get { lock (_gate) return _link != null || _starting; } }
    /// <summary>No hay ventana a la vista.</summary>
    internal bool InBackground => _background || !IsOpen;

    /// <param name="hidden">Solo para comprobar que la página carga.</param>
    internal void Open(string? route, Dictionary<string, string>? session = null, bool hidden = false)
    {
        if (lifetime.IsCancellationRequested) return;
        lock (_gate)
        {
            if (_link is { } link)
            {
                link.Send(WindowMessages.Show, route);
                return;
            }
            _requested |= !hidden;
            _route = route ?? _route;
            if (_starting) return;
            _starting = true;
        }
        try { _ = WatchStartAsync(start(hidden, session)); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            lock (_gate) _starting = false;
            Failed?.Invoke(ex.Message);
        }
    }

    private async Task WatchStartAsync(Task<int> ended)
    {
        int code = await ended.ConfigureAwait(false);
        lock (_gate)
        {
            // Si llegó a conectarse, es la conexión la que cuenta cómo terminó.
            if (!_starting) return;
            _starting = false;
        }
        if (code != 0) Crashed("code " + code);
    }

    /// <summary>Atiende a una ventana mientras dure. También llega aquí la que sobrevivió a un reinicio del núcleo.</summary>
    internal async Task AttachAsync(Stream stream)
    {
        using var link = new WindowLink(stream);
        bool closed = false;
        WindowLink? previous;
        string? route;
        bool requested;
        lock (_gate)
        {
            (previous, _link, _starting, route, _route, requested, _requested) = (_link, link, false, _route, null, _requested, false);
            _background = false;
        }
        previous?.Send(WindowMessages.Close);
        link.Send(WindowMessages.Load, address(route));
        if (requested) link.Send(WindowMessages.Show);
        _states.Clear();
        NativeVideoRuntime.Instance.AttachRelay(this);
        Changed?.Invoke(true);
        await link.RunAsync(message =>
        {
            switch (message.Type)
            {
                case WindowMessages.Background: _background = message.Text == "1"; break;
                case WindowMessages.Closing: closed = true; break;
                case WindowMessages.Failed: closed = true; _ = Task.Run(() => Failed?.Invoke(message.Text ?? "")); break;
                case WindowMessages.Log: WebUiServer.LogEvent(message.Text ?? ""); break;
                case WindowMessages.Capabilities when Read(message, NativeVideoJsonContext.Default.NativeVideoCapabilities) is { } capabilities:
                    NativeVideoRuntime.Instance.RelayCapabilities(capabilities);
                    break;
                case WindowMessages.State when Read(message, NativeVideoJsonContext.Default.NativeVideoState) is { } state:
                    _states[state.peerId] = state;
                    NativeVideoRuntime.Instance.RelayState(state);
                    break;
                case WindowMessages.KeyFrame when Guid.TryParse(message.Text, out var peer): NativeVideoRuntime.Instance.RelayKeyFrameNeeded(peer); break;
            }
        }, null, _ended.Token).ConfigureAwait(false);

        bool last;
        lock (_gate)
        {
            last = _link == link;
            if (last) _link = null;
        }
        if (!last) return;
        NativeVideoRuntime.Instance.DetachRelay(this);
        _states.Clear();
        _peers.Clear();
        _waitingKey.Clear();
        if (lifetime.IsCancellationRequested) return;
        if (closed) { Changed?.Invoke(false); Closed?.Invoke(); }
        else Crashed("connection lost");
    }

    // Un fallo suelto se arregla abriendo otra. Si se repite, insistir solo molestaría.
    private void Crashed(string reason)
    {
        if (lifetime.IsCancellationRequested) return;
        WebUiServer.LogEvent("[WINDOW] The window ended unexpectedly: " + reason);
        bool again;
        lock (_gate)
        {
            long now = Stopwatch.GetTimestamp();
            again = _lastCrash < 0 || Stopwatch.GetElapsedTime(_lastCrash, now) > CrashWindow;
            _lastCrash = now;
        }
        if (again) Open(null);
        else { Changed?.Invoke(false); Failing?.Invoke(); }
    }

    /// <summary>Cierra la ventana y espera a que lo haga: su archivo y sus datos pueden estar a punto de cambiar.</summary>
    internal async Task CloseAsync(TimeSpan limit)
    {
        long started = Stopwatch.GetTimestamp();
        WindowLink? link;
        lock (_gate) link = _link;
        link?.Send(WindowMessages.Close);
        while (link != null && Stopwatch.GetElapsedTime(started) < limit)
        {
            await Task.Delay(50).ConfigureAwait(false);
            lock (_gate) if (_link != link) return;
        }
    }

    /// <summary>Windows solo deja ponerse delante a quien tiene el foco: la ventana se lo cede al núcleo para que su diálogo se vea.</summary>
    internal async Task GrantForegroundAsync()
    {
        WindowLink? link;
        lock (_gate) link = _link;
        if (link != null) await link.RequestAsync(WindowMessages.Foreground, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
    }

    public void Dispose() => _ended.Cancel();

    private WindowLink Link { get { lock (_gate) return _link ?? throw new InvalidOperationException("No hay ninguna ventana abierta."); } }
    private void Send(string type, string? text = null, JsonElement? data = null)
    {
        WindowLink? link;
        lock (_gate) link = _link;
        link?.Send(new WindowMessage(type, text, Data: data));
    }

    internal static T? Read<T>(WindowMessage message, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        try { return message.Data?.Deserialize(type); }
        catch (JsonException) { return null; }
    }

    // Vídeo.
    public async Task LayoutAsync(NativeVideoLayout layout)
    {
        _peers[layout.peerId] = true;
        await Link.RequestAsync(WindowMessages.Layout, null, JsonSerializer.SerializeToElement(layout, NativeVideoJsonContext.Default.NativeVideoLayout)).ConfigureAwait(false);
    }

    public async Task StopAsync(string peer)
    {
        WindowLink? link;
        lock (_gate) link = _link;
        _peers.TryRemove(peer, out _);
        _states.TryRemove(peer, out _);
        if (Guid.TryParse(peer, out var id)) _waitingKey.TryRemove(id, out _);
        try { if (link != null) await link.RequestAsync(WindowMessages.Stop, peer).ConfigureAwait(false); }
        catch (IOException) { /* Sin ventana no queda nada que parar. */ }
    }

    public async Task<NativeVideoCapabilities> CapabilitiesAsync(bool refresh)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var reply = await Link.RequestAsync(WindowMessages.Detect, refresh ? "1" : null, token: timeout.Token).ConfigureAwait(false);
            if (Read(reply, NativeVideoJsonContext.Default.NativeVideoCapabilities) is { } found) return found;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { }
        return NativeVideoRuntime.Instance.Capabilities;
    }

    public void Enqueue(Guid peer, byte codec, byte[] packet)
    {
        WindowLink? link;
        lock (_gate) link = _link;
        if (link == null || packet.Length == 0) return;
        bool key = (packet[0] & 1) != 0;
        // Después de perder un fotograma, los siguientes no se pueden descodificar hasta que llegue uno completo.
        if (!key && _waitingKey.ContainsKey(peer)) return;
        if (link.SendVideo(peer, codec, packet))
        {
            if (key) _waitingKey.TryRemove(peer, out _);
            _peers.TryAdd(peer.ToString(), true);
        }
        else if (_waitingKey.TryAdd(peer, true) || key) NativeVideoRuntime.Instance.RelayKeyFrameNeeded(peer);
    }

    public void Configure(NativePlaybackOptions options) =>
        Send(WindowMessages.Options, data: JsonSerializer.SerializeToElement(options, NativeVideoJsonContext.Default.NativePlaybackOptions));

    public bool ConfigureStream(string peer, NativePlaybackOptions? options)
    {
        if (!_peers.ContainsKey(peer)) return false;
        Send(WindowMessages.StreamOptions, peer, options == null ? null : JsonSerializer.SerializeToElement(options, NativeVideoJsonContext.Default.NativePlaybackOptions));
        return true;
    }

    public void SetControlledPeer(Guid? peer) => Send(WindowMessages.Controlled, peer?.ToString());
    public void MoveCursor(NativeVideoCursor cursor) => Send(WindowMessages.Cursor, data: JsonSerializer.SerializeToElement(cursor, NativeVideoJsonContext.Default.NativeVideoCursor));
    public NativeVideoState[] States => [.. _states.Values];

    // Portapapeles compartido en Linux, donde solo una ventana puede usarlo.
    public async Task<ClipboardContent?> ReadAsync(long known = -1) =>
        (await Link.RequestAsync(WindowMessages.ReadClipboard, known.ToString()).ConfigureAwait(false)).Data is { } data &&
        data.Deserialize(WindowJsonContext.Default.WindowClipboard) is { } read
            ? new(read.Sequence, read.Text == null ? null : Encoding.UTF8.GetString(read.Text), read.Private, read.TooLarge) : null;

    public async Task<long?> WriteAsync(string text, Func<bool> permitted) => permitted() && long.TryParse((await Link.RequestAsync(
        WindowMessages.WriteClipboard, Convert.ToBase64String(Encoding.UTF8.GetBytes(text))).ConfigureAwait(false)).Text, out long sequence) ? sequence : null;

    // Diálogos para elegir archivos.
    public async Task<string?> PickVideoFileAsync() => (await Link.RequestAsync(WindowMessages.PickVideo).ConfigureAwait(false)).Text;
    internal async Task<string?> PickFfmpegAsync() => (await Link.RequestAsync(WindowMessages.PickFfmpeg).ConfigureAwait(false)).Text;
}
