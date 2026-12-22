using System.Buffers.Binary;
using System.Threading.Channels;
using QuicNet.Video;
using QuicPunch;
using QuicPunch.Audio;
using QuicPunch.Helpers;

namespace QuicNet.Protocols;

internal sealed record VirtualDeviceView(Guid id, Guid peerId, string peerName, bool incoming, bool administrator,
    bool camera, bool microphone, string phase, bool? defaultMicrophone = null);
internal sealed record VirtualDeviceStatus(long revision, VirtualDeviceView? session, string? message = null);
internal sealed record VirtualDeviceSupport(bool receiver, string? cameraError, string? microphoneError,
    string? cameraInstall = null, string? microphoneInstall = null, bool canTestRdpAudio = false,
    bool canOpenSound = false, bool canUseDefault = false);

// A separate, non-recoverable QUIC session. Neither the call mixer nor a screen share can
// subscribe to these frames. Opening the stream only permits a request, never capture.
internal sealed class VirtualDeviceHandler(QuicPunch.QuicPunch node, Func<IPlatformScreenCapture?> platform,
    Func<string?> inputDevice) : QuicPunch.QuicPunch.IProtocolHandler, IDisposable
{
    public Guid ProtocolId { get; } = new("53a27f28-d25a-4633-8e6e-cb9f63610501");
    public string ProtocolName => "Dispositivos virtuales";
    public bool SingleSessionPerPeer => true;
    public bool SupportsMailbox => false;
    public bool UsesOwnSessionPermissions => true;
    public bool? IncomingSessionPolicy(PeerInfo peer) => node.IsTrustedPeer(peer);
    public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;
    internal Func<INativeAudioBackend> CreateMicrophone { get; set; } = () =>
        OperatingSystem.IsWindows() ? new WindowsWaveAudioBackend() : new PulseAudioBackend();
    internal Func<bool, CancellationToken, Task>? PrepareCapture { get; set; }
    internal event Action<VirtualDeviceStatus>? Changed;

    private const byte Camera = 1, Microphone = 2, Ready = 3, Denied = 4, Unavailable = 5, Busy = 6;
    private readonly object _gate = new();
    private Session? _current;
    private long _revision;
    private bool _disposed;

    private sealed class Session(PeerInfo peer, byte mask, bool incoming, bool administrator) : IDisposable
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly byte[] Hash = peer.CertHash.ToArray();
        internal readonly PeerInfo Peer = peer;
        internal readonly byte Mask = mask;
        internal readonly bool Incoming = incoming;
        internal volatile bool Admin = administrator;
        internal readonly CancellationTokenSource Stop = new(TimeSpan.FromSeconds(110));
        internal readonly TaskCompletionSource<bool> Consent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Phase = incoming ? administrator ? "starting" : "pending" : "connecting";
        internal bool UseDefault;
        internal volatile WindowsAudioDefaults? Defaults;
        internal readonly long Started = Environment.TickCount64;
        internal WindowsVirtualDevices? Output;
        internal void ApplyDefault()
        {
            lock (this)
            {
                if (!Stop.IsCancellationRequested)
                    Defaults = WindowsAudioDefaults.Begin(install: false);
            }
        }
        internal void RestoreDefault()
        {
            lock (this) Defaults?.Dispose();
        }
        internal bool Video => (Mask & Camera) != 0;
        internal bool Audio => (Mask & Microphone) != 0;
        internal VirtualDeviceView View => new(Id, Peer.Id, Peer.Name ?? "Contacto", Incoming, Admin, Video, Audio, Phase, UseDefault && Phase == "active" ? Defaults?.Applied == true : null);
        public void Dispose() => Stop.Dispose();
    }

    internal byte[]? Preview(Guid sessionId)
    {
        lock (_gate)
        {
            if (_current is not { Incoming: false, Phase: "active" } s ||
                s.Id != sessionId || !Authorized(s)) return null;
            return s.Output?.Preview();
        }
    }

    internal VirtualDeviceStatus Status { get { lock (_gate) return new(_revision, _current?.View); } }

    private void Publish(string? message = null)
    {
        if (_current is { } s)
            QuicPunchLog.Info($"[VIRTUAL] {(s.Incoming ? "share" : "receive")} mask={s.Mask} admin={s.Admin} phase={s.Phase} elapsed={Environment.TickCount64 - s.Started}ms");
        Changed?.Invoke(new(++_revision, _current?.View, message));
    }

    private bool Authorized(Session s) => !s.Stop.IsCancellationRequested && s.Peer.CertHash.AsSpan().SequenceEqual(s.Hash)
        && node.IsTrustedPeer(s.Peer) && (!s.Admin || node.PeerStore?.IsAdministrator(s.Hash) == true);

    internal void RefreshAuthorization(ReadOnlySpan<byte> hash)
    {
        lock (_gate)
        {
            if (_current is not { } s || !hash.SequenceEqual(s.Hash)) return;
            if (!Authorized(s))
            {
                s.Stop.Cancel();
                return;
            }
            if (!s.Incoming || s.Phase != "pending" || node.PeerStore?.IsAdministrator(s.Hash) != true ||
                !s.Consent.TrySetResult(true)) return;
            s.Admin = true;
            s.Phase = "starting";
            Publish();
        }
    }

    private bool Begin(Session s)
    {
        lock (_gate)
        {
            if (_disposed || _current != null || !Authorized(s)) return false;
            if (s.Incoming && !s.Admin && node.PeerStore?.IsAdministrator(s.Hash) == true)
            {
                s.Admin = true;
                s.Phase = "starting";
            }
            _current = s;
            Publish();
            return true;
        }
    }

    private void SetPhase(Session s, string phase)
    {
        lock (_gate)
        {
            if (_current != s || !Authorized(s)) throw new OperationCanceledException();
            if (s.Phase == phase) return;
            s.Phase = phase;
            Publish();
        }
    }

    private void Finish(Session s, string? message)
    {
        lock (_gate)
        {
            if (_current != s) return;
            _current = null;
            Publish(message);
        }
    }

    internal void Request(Guid peerId, bool camera, bool microphone, bool useDefault = false)
    {
        if (!camera && !microphone) throw new ArgumentException("Elige la cámara o el micrófono.");
        if (!node.AvailablePeers.TryGetValue(peerId, out var peer) || !node.IsTrustedPeer(peer))
            throw new ArgumentException("Selecciona un contacto de confianza disponible.");
        var support = WindowsVirtualDevices.Support();
        if (!support.receiver) throw new ArgumentException("Solicita los dispositivos desde Windows.");
        if (camera && support.cameraError != null) throw new ArgumentException(support.cameraError);
        if (microphone && support.microphoneError != null) throw new ArgumentException(support.microphoneError);
        var s = new Session(peer, (byte)((camera ? Camera : 0) | (microphone ? Microphone : 0)), false, false) { UseDefault = microphone && useDefault };
        if (!Begin(s)) { s.Dispose(); throw new ArgumentException("Ya hay una solicitud en curso."); }
        _ = ConnectAsync(s);
    }

    private async Task ConnectAsync(Session s)
    {
        using (s)
        {
            string? message = null;
            try { await node.InitQuicConnection(ProtocolId, s.Peer, 0, s.Stop.Token).ConfigureAwait(false); }
            catch (Exception) when (s.Stop.IsCancellationRequested) { }
            catch (Exception) { message = "No se pudo conectar. Comprueba que ambos dispositivos tengan una versión compatible."; }
            finally { Finish(s, message); }
        }
    }

    internal void Respond(Guid id, string action)
    {
        lock (_gate)
        {
            var s = _current;
            if (s == null || s.Id != id) throw new ArgumentException("La sesión ha terminado.");
            if (action == "stop") { s.Stop.Cancel(); return; }
            if (!s.Incoming || s.Phase != "pending" || !Authorized(s) || action is not ("accept" or "deny") ||
                !s.Consent.TrySetResult(action == "accept")) throw new ArgumentException("Solicitud caducada.");
        }
    }

    public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
    {
        if (!node.IsTrustedPeer(peer)) return;
        if (connection.IsIncomingSession)
        {
            await ServeAsync(stream, peer, ct).ConfigureAwait(false);
            return;
        }
        Session? s;
        lock (_gate) s = _current;
        if (s == null || s.Incoming || s.Phase != "connecting" || s.Peer.Id != peer.Id ||
            !s.Hash.AsSpan().SequenceEqual(peer.CertHash) || !Authorized(s)) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Stop.Token);
        string? message = null;
        try
        {
            SetPhase(s, "waiting");
            await stream.WriteAsync(new byte[] { 1, s.Mask }, lifetime.Token);
            var heartbeat = HeartbeatAsync(stream, s, lifetime);
            try
            {
                byte[] reply = new byte[1];
                await stream.ReadExactlyAsync(reply, lifetime.Token);
                if (reply[0] != Ready)
                {
                    message = reply[0] switch
                    {
                        Denied => "El contacto rechazó la solicitud o no respondió a tiempo.",
                        Busy => "El otro dispositivo está ocupado.",
                        _ => "El contacto no pudo abrir los dispositivos. Comprueba sus permisos."
                    };
                    return;
                }
                SetPhase(s, "starting");
                await using var output = new WindowsVirtualDevices();
                output.Open(s.Video, s.Audio, lifetime);
                s.Output = output;
                try { await ReceiveAsync(stream, s, output, lifetime.Token); }
                finally { s.RestoreDefault(); }
            }
            finally
            {
                lifetime.Cancel();
                await heartbeat;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested || s.Stop.IsCancellationRequested) { }
        catch (Exception) { message = "Se interrumpió la transmisión. Comprueba la conexión y los dispositivos virtuales."; }
        finally { Finish(s, s.Defaults?.Restored == false ? "Revisa tu micrófono en Sonido de Windows." : message); }
    }

    private async Task HeartbeatAsync(Stream stream, Session s, CancellationTokenSource lifetime)
    {
        try
        {
            while (Authorized(s))
            {
                await Task.Delay(1000, lifetime.Token);
                if (s.Defaults?.Observe() == true)
                {
                    lock (_gate) if (_current == s && s.Phase == "active") Publish();
                }
                await stream.WriteAsync(new byte[] { 0 }, lifetime.Token);
            }
        }
        catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Virtual device heartbeat stopped", ex); }
        finally { lifetime.Cancel(); }
    }

    internal async Task ServeAsync(Stream stream, PeerInfo peer, CancellationToken ct)
    {
        byte[] request = new byte[2];
        using (var opening = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            opening.CancelAfter(TimeSpan.FromSeconds(5));
            await stream.ReadExactlyAsync(request, opening.Token);
        }
        if (request[0] != 1 || request[1] is < 1 or > 3 || !node.IsTrustedPeer(peer)) return;
        using var s = new Session(peer, request[1], true, node.PeerStore?.IsAdministrator(peer.CertHash) == true);
        if (!Begin(s)) { await stream.WriteAsync(new byte[] { Busy }, ct); return; }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Stop.Token);
        var monitor = MonitorAsync(stream, s, lifetime);
        string? message = null;
        try
        {
            if (!s.Admin)
            {
                bool accepted;
                try { accepted = await s.Consent.Task.WaitAsync(TimeSpan.FromSeconds(45), lifetime.Token); }
                catch (TimeoutException) { accepted = false; }
                if (!accepted) { await stream.WriteAsync(new byte[] { Denied }, lifetime.Token); return; }
                SetPhase(s, "starting");
            }
            lifetime.Token.ThrowIfCancellationRequested();
            await SendAsync(stream, s, lifetime);
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            message = "No se pudo compartir. Comprueba la cámara, el micrófono y sus permisos.";
            if (s.Phase == "starting")
                try { await stream.WriteAsync(new byte[] { Unavailable }, lifetime.Token); } catch { }
        }
        finally
        {
            lifetime.Cancel();
            await monitor;
            Finish(s, message);
        }
    }

    private async Task MonitorAsync(Stream stream, Session s, CancellationTokenSource lifetime)
    {
        try
        {
            byte[] beat = new byte[1];
            while (Authorized(s))
            {
                lifetime.CancelAfter(TimeSpan.FromSeconds(9));
                await stream.ReadExactlyAsync(beat, lifetime.Token);
                if (beat[0] != 0) break;
            }
        }
        catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Virtual device lease lost", ex); }
        finally { lifetime.Cancel(); }
    }

    private async Task SendAsync(Stream stream, Session s, CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        if (!Authorized(s)) return;
        if (PrepareCapture != null) await PrepareCapture(s.Audio, ct);
        if (!Authorized(s)) return;
        ct.ThrowIfCancellationRequested();
        using var mic = s.Audio ? CreateMicrophone() : null;
        using var codec = s.Audio ? new OpusVoiceCodec() : null;
        var audio = Channel.CreateBounded<short[]>(new BoundedChannelOptions(12) { FullMode = BoundedChannelFullMode.DropOldest });
        var video = Channel.CreateBounded<byte[]>(2);
        var capture = s.Video ? platform() : null;
        using var encoder = s.Video && capture == null ? new FfmpegScreenEncoder() : null;
        bool started = false;
        Task Frame(byte[] data) => video.Writer.WriteAsync(data, ct).AsTask();
        try
        {
            if (s.Video)
            {
                if (capture == null && !OperatingSystem.IsWindows()) throw new NotSupportedException();
                var cameras = capture?.Cameras() ?? await FfmpegScreenEncoder.CamerasAsync();
                var camera = cameras.FirstOrDefault(c => c.id.StartsWith("camera:", StringComparison.Ordinal)
                    && !c.name.Equals("OBS Virtual Camera", StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException();
                var options = new ScreenEncoderOptions { Source = camera.id, Width = 1280, Height = 720, Fps = 30,
                    Bitrate = 3_000_000, VirtualDeviceSession = s.Id };
                ct.ThrowIfCancellationRequested();
                if (!Authorized(s)) return;
                if (capture != null)
                {
                    await capture.StartAsync(options, Frame, _ => lifetime.Cancel(), () =>
                    {
                        if (VoiceCallHandler.IsLocalScreenSharing || !Authorized(s)) throw new InvalidOperationException();
                        return Task.CompletedTask;
                    }, _ => { }, null, ct);
                    started = true;
                    ct.ThrowIfCancellationRequested();
                    if (!Authorized(s)) return;
                    capture.Resume();
                }
                else
                {
                    encoder!.Failed += _ => lifetime.Cancel();
                    await encoder.StartAsync(options, _ => Task.FromResult(Authorized(s)), (_, data) => Frame(data), ct);
                }
            }
            ct.ThrowIfCancellationRequested();
            if (!Authorized(s)) return;
            if (mic != null && !mic.StartCapture(samples => audio.Writer.TryWrite(samples.ToArray()), inputDevice()))
                throw new InvalidOperationException();
            ct.ThrowIfCancellationRequested();
            SetPhase(s, "active");
            s.Stop.CancelAfter(Timeout.Infinite);
            await stream.WriteAsync(new byte[] { Ready }, ct);
            var header = new byte[5];
            async Task Write(byte kind, byte[] payload)
            {
                header[0] = kind;
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
                await stream.WriteAsync(header, ct);
                await stream.WriteAsync(payload, ct);
            }
            Task<bool>? sound = null, picture = null;
            while (!ct.IsCancellationRequested)
            {
                if (s.Audio) sound ??= audio.Reader.WaitToReadAsync(ct).AsTask();
                if (s.Video) picture ??= video.Reader.WaitToReadAsync(ct).AsTask();
                if (sound != null && picture != null) await Task.WhenAny(sound, picture);
                else await (sound ?? picture!);
                ct.ThrowIfCancellationRequested();
                if (!Authorized(s)) return;
                if (sound?.IsCompleted == true && audio.Reader.TryRead(out var samples))
                {
                    sound = null;
                    if (samples.Length != OpusVoiceCodec.DefaultFrameSize) throw new InvalidDataException();
                    await Write(Microphone, codec!.Encode(samples));
                }
                if (picture?.IsCompleted == true && video.Reader.TryRead(out var frame))
                {
                    picture = null;
                    await Write(Camera, frame);
                }
            }
        }
        finally
        {
            video.Writer.TryComplete();
            if (started) await capture!.StopAsync();
        }
    }

    internal static int FrameLength(byte mask, ReadOnlySpan<byte> header)
    {
        int length = BinaryPrimitives.ReadInt32BigEndian(header[1..]);
        if ((mask & header[0]) == 0 || header[0] switch
            {
                Camera => length is < 4 or > 2 * 1024 * 1024,
                Microphone => length is < 2 or > 1500,
                _ => true
            }) throw new InvalidDataException();
        return length;
    }

    private async Task ReceiveAsync(Stream stream, Session s, WindowsVirtualDevices output, CancellationToken ct)
    {
        byte[] header = new byte[5];
        long camera = Environment.TickCount64, microphone = camera;
        bool active = false, heard = false;
        while (!ct.IsCancellationRequested)
        {
            s.Stop.CancelAfter(TimeSpan.FromSeconds(12));
            await stream.ReadExactlyAsync(header, ct);
            byte[] payload = new byte[FrameLength(s.Mask, header)];
            await stream.ReadExactlyAsync(payload, ct);
            if (!Authorized(s)) return;
            if (header[0] == Camera) await output.VideoAsync(payload, ct);
            else { output.Audio(payload); heard = true; microphone = Environment.TickCount64; }
            if (output.LastPicture != 0) camera = output.LastPicture;
            if (s.Video && Environment.TickCount64 - camera > 10000 || s.Audio && Environment.TickCount64 - microphone > 10000)
                throw new IOException();
            if (!active && (!s.Video || output.LastPicture != 0) && (!s.Audio || heard))
            {
                ct.ThrowIfCancellationRequested();
                if (s.UseDefault && Authorized(s)) s.ApplyDefault();
                SetPhase(s, "active");
                active = true;
            }
        }
    }

    public void Dispose()
    {
        Session? closing;
        lock (_gate)
        {
            _disposed = true;
            closing = _current;
            closing?.Stop.Cancel();
        }
        // Shutdown can finish before the stream's asynchronous cleanup runs.
        closing?.RestoreDefault();
    }
}
