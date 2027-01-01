// El vídeo nativo cuando la ventana está en otro proceso. El núcleo sigue usando NativeVideoRuntime igual; lo que toca a la
// pantalla se pasa a la ventana, que tiene su propio NativeVideoRuntime con la superficie, y vuelve lo que ella cuenta.
namespace QuicNet.Video;

/// <summary>La ventana de otro proceso, vista desde el núcleo.</summary>
internal interface INativeVideoRelay
{
    Task LayoutAsync(NativeVideoLayout layout);
    Task StopAsync(string peer);
    Task<NativeVideoCapabilities> CapabilitiesAsync(bool refresh);
    void Enqueue(Guid peer, byte codec, byte[] packet);
    void Configure(NativePlaybackOptions options);
    bool ConfigureStream(string peer, NativePlaybackOptions? options);
    void SetControlledPeer(Guid? peer);
    void MoveCursor(NativeVideoCursor cursor);
    NativeVideoState[] States { get; }
}

internal sealed partial class NativeVideoRuntime
{
    private volatile INativeVideoRelay? _relay;

    internal void AttachRelay(INativeVideoRelay relay)
    {
        _relay = relay;
        relay.Configure(Playback);
        relay.SetControlledPeer(Guid.TryParse(Volatile.Read(ref _controlledPeer), out var peer) ? peer : null);
    }

    /// <summary>Lo que la última ventana sabía descodificar se conserva: la próxima será igual.</summary>
    internal void DetachRelay(INativeVideoRelay relay) => Interlocked.CompareExchange(ref _relay, null, relay);

    internal void RelayCapabilities(NativeVideoCapabilities capabilities)
    {
        Capabilities = capabilities;
        CapabilitiesChanged?.Invoke(capabilities);
    }

    internal void RelayState(NativeVideoState state) => StateChanged?.Invoke(state);
    internal void RelayKeyFrameNeeded(Guid peer) => KeyFrameNeeded?.Invoke(peer);
}
