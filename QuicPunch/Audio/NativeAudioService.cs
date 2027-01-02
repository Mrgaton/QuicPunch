using System.Collections.Concurrent;
using QuicPunch.Helpers;

namespace QuicPunch.Audio;

public sealed partial class NativeAudioService : IDisposable
{
    private readonly INativeAudioBackend _backend;
    private readonly OpusVoiceCodec _opusCodec;
    private readonly ConcurrentDictionary<Guid, PeerAudioContext> _peerAudioContexts = new();
    private readonly ConcurrentDictionary<Guid, float> _peerVolumes = new();
    private readonly ConcurrentDictionary<Guid, bool> _peerMutes = new();

    private readonly object _stateLock = new();
    private CancellationTokenSource? _mixerCts;
    private Task? _mixerTask;

    private ushort _outgoingSeqNum;
    private readonly object _captureLock = new();
    private readonly short[] _captureFrame = new short[OpusVoiceCodec.DefaultFrameSize];
    private int _capturedSamples, _pausePackets;
    private long _captureTimestamp, _lastCaptureAt;
    private volatile bool _isMuted;
    private volatile bool _isDeafened;
    private volatile float _masterVolume = 1.0f;
    private volatile bool _isTestLoopback;
    private volatile string? _currentInputDeviceId;
    private volatile string? _currentOutputDeviceId;
    private int _disposed;
    private long _outputRevision;
    private long _captureRevision, _lifetimeRevision;

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            lock (_captureLock)
            {
                if (_isMuted == value) return;
                _isMuted = value;
                _capturedSamples = 0; _lastCaptureAt = 0;
            }
        }
    }

    public bool IsDeafened
    {
        get => _isDeafened;
        set => _isDeafened = value;
    }

    public float MasterVolume
    {
        get => _masterVolume;
        set => _masterVolume = Math.Clamp(value, 0.0f, 2.0f);
    }

    public bool IsTestLoopback
    {
        get => _isTestLoopback;
        set
        {
            lock (_captureLock)
            {
                if (_isTestLoopback == value) return;
                _capturedSamples = 0;
                _lastCaptureAt = 0;
                _isTestLoopback = value;
            }
        }
    }

    public string? CurrentInputDeviceId => _currentInputDeviceId;
    public string? CurrentOutputDeviceId => _currentOutputDeviceId;
    public string BackendName => _backend.Name;
    public bool IsCaptureRunning { get; private set; }
    public bool IsPlaybackRunning { get; private set; }
    private string? _captureError, _playbackError;
    public string? CaptureError => _backend.CaptureError ?? _captureError;
    public string? PlaybackError => _backend.PlaybackError ?? _playbackError;
    public event Action? OnDeviceStateChanged;

    private void StartInput(string? deviceId)
    {
        try
        {
            lock (_captureLock) { _capturedSamples = 0; _lastCaptureAt = 0; }
            long revision = Interlocked.Increment(ref _captureRevision);
            IsCaptureRunning = _backend.StartCapture(samples => OnMicrophoneCaptured(samples, revision), deviceId);
            _captureError = IsCaptureRunning ? null : _backend.CaptureError ?? "No se pudo abrir el micrófono. Comprueba los permisos y el dispositivo.";
        }
        catch (Exception ex) { IsCaptureRunning = false; _captureError = ex.Message; }
    }
    private void StartOutput(string? deviceId)
    {
        _outputRevision++;
        try
        {
            IsPlaybackRunning = _backend.StartPlayback(deviceId);
            _playbackError = IsPlaybackRunning ? null : _backend.PlaybackError ?? "No se pudo abrir la salida de audio.";
        }
        catch (Exception ex) { IsPlaybackRunning = false; _playbackError = ex.Message; }
    }

    /// <summary>The bitrate of the encoder that produces microphone packets.</summary>
    public int Bitrate
    {
        get => _opusCodec.Bitrate;
        set => _opusCodec.Bitrate = value;
    }

    /// <summary>The packet loss the voice encoder prepares for. Without losses, those bits go to quality.</summary>
    internal int ExpectedLossPercent { get => _opusCodec.ExpectedLossPercent; set => _opusCodec.ExpectedLossPercent = value; }

    /// <summary>Whether voice packets describe the speech before them, so that whoever receives them can rebuild losses.</summary>
    internal bool SpeechSummaries { get => _opusCodec.Summaries; set => _opusCodec.Summaries = value; }

    // The receiver learns about the pause from any of these. Then nothing is sent until someone speaks, apart from the
    // short update of the background noise that Opus produces every 400 ms.
    private const int PausePackets = 2;

    private volatile bool _echoCancellation = true;
    public bool EchoCancellation => _echoCancellation;

    /// <summary>Removes echo and noise in the system. An open microphone is reopened with the new choice.</summary>
    public void SetEchoCancellation(bool enabled)
    {
        lock (_stateLock)
        {
            if (_echoCancellation == enabled) return;
            _echoCancellation = _backend.EchoCancellation = enabled;
            if (_disposed == 0 && IsCaptureRunning) StartInput(_currentInputDeviceId);
        }
        OnDeviceStateChanged?.Invoke();
    }

    public event Action<byte[]>? OnAudioPacketReady;
    public event Action<Guid, float>? OnPeerAudioLevel;
    public event Action<float>? OnLocalAudioLevel;

    public NativeAudioService(INativeAudioBackend? backend = null)
    {
        _opusCodec = new OpusVoiceCodec { Pauses = true };

        if (backend != null)
        {
            _backend = backend;
            _backend.EchoCancellation = true;
            _backend.PlaybackChannels = 2;
            return;
        }

        if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
        {
            _backend = new PulseAudioBackend();
        }
        else if (OperatingSystem.IsWindows())
        {
            _backend = new WindowsWaveAudioBackend();
        }
        else
        {
            _backend = new NullAudioBackend();
        }
        _backend.EchoCancellation = true;
        _backend.PlaybackChannels = 2;
    }

    public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => _backend.GetInputDevices();
    public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => _backend.GetOutputDevices();

    public void SetPeerVolume(Guid peerId, float volume)
    {
        _peerVolumes[peerId] = Math.Clamp(volume, 0.0f, 2.0f);
    }

    public float GetPeerVolume(Guid peerId)
    {
        return _peerVolumes.TryGetValue(peerId, out float v) ? v : 1.0f;
    }

    public double GetPeerBufferedAudioMs(Guid peerId) =>
        _peerAudioContexts.TryGetValue(peerId, out var context)
            ? context.Statistics.BufferedMs
            : 0;

    public void SetPeerMuted(Guid peerId, bool muted)
    {
        _peerMutes[peerId] = muted;
    }

    public bool GetPeerMuted(Guid peerId)
    {
        return _peerMutes.TryGetValue(peerId, out bool m) && m;
    }

    public void Start(string? inputDeviceId = null, string? outputDeviceId = null) =>
        StartWhen(inputDeviceId, outputDeviceId, () => true);

    internal void StartWhen(string? inputDeviceId, string? outputDeviceId, Func<bool> requested)
    {
        lock (_stateLock)
        {
            if (_disposed != 0 || !requested()) return;
            Interlocked.Increment(ref _lifetimeRevision);
            Stop();
            if (!requested()) return;

            _currentInputDeviceId = inputDeviceId;
            _currentOutputDeviceId = outputDeviceId;

            StartOutput(outputDeviceId);
            if (!requested()) { Stop(); return; }
            StartInput(inputDeviceId);
            if (!requested()) { Stop(); return; }
            _mixerCts = new CancellationTokenSource();
            CancellationToken ct = _mixerCts.Token;
            _mixerTask = OperatingSystem.IsWindows()
                ? Task.Factory.StartNew(() => MixerLoop(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                : Task.Run(() => MixerLoop(ct), ct);

            QuicPunchLog.Info($"[NATIVE AUDIO] Native audio service started on {_backend.Name} (10ms frames, adaptive playout)");
        }
        OnDeviceStateChanged?.Invoke();
    }

    // Do not make hangup wait for a driver. A new call may already own the
    // service when a queued stop finally obtains the transition lock.
    internal Task StopIfIdleAsync(Func<bool> idle)
    {
        long revision = Interlocked.Read(ref _lifetimeRevision);
        return Task.Run(() =>
        {
            lock (_stateLock)
            {
                if (_disposed != 0 || revision != _lifetimeRevision || IsTestLoopback || !idle()) return;
                Stop();
            }
            OnDeviceStateChanged?.Invoke();
        });
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            Interlocked.Increment(ref _captureRevision);
            try { _mixerCts?.Cancel(); } catch { }
            try { _mixerTask?.Wait(500); } catch { }
            _mixerCts?.Dispose();
            _mixerCts = null;
            _mixerTask = null;

            _backend.StopCapture();
            _outputRevision++;
            _backend.StopPlayback();
            IsCaptureRunning = IsPlaybackRunning = false;
            foreach (var ctx in _peerAudioContexts.Values) ctx.Dispose();
            _peerAudioContexts.Clear();
            foreach (var sound in _sounds.Values) sound.Buffer.Reset();
        }
    }

    public string? SetInputDevice(string deviceId, bool open = true)
    {
        string? error;
        lock (_stateLock)
        {
            string? previous = _currentInputDeviceId;
            if (!open) { _currentInputDeviceId = deviceId; return null; }
            bool wasRunning = IsCaptureRunning && CaptureError == null;
            StartInput(deviceId);
            error = CaptureError;
            if (error == null) _currentInputDeviceId = deviceId;
            else if (wasRunning && previous != deviceId)
            {
                StartInput(previous);
                error += CaptureError == null ? " Se ha restaurado el micrófono anterior."
                    : " Tampoco se pudo restaurar el micrófono anterior. " + CaptureError;
            }
        }
        OnDeviceStateChanged?.Invoke();
        return error;
    }

    public async Task<string?> TestOutputAsync()
    {
        long revision;
        lock (_stateLock)
        {
            if (_disposed != 0 || _mixerCts != null || IsPlaybackRunning)
                return "Termina la llamada o la prueba del micrófono antes de probar la salida.";
            StartOutput(_currentOutputDeviceId);
            if (!IsPlaybackRunning) return PlaybackError ?? "No se pudo abrir la salida.";
            revision = _outputRevision;
        }
        try
        {
            // 10 ms frames. Keep the test local and never open the microphone.
            for (int frame = 0; frame < 36; frame++)
            {
                short[] samples = new short[480];
                for (int i = 0; i < samples.Length; i++)
                {
                    double t = (frame * 480 + i) / 48000d;
                    samples[i] = (short)(4200 * Math.Sin(Math.PI * t / .36) * Math.Sin(Math.Tau * 523.25 * t));
                }
                lock (_stateLock)
                {
                    if (_outputRevision != revision) return "La salida ha cambiado durante la prueba.";
                    PlayMono(samples);
                    if (PlaybackError != null) return PlaybackError;
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
            await Task.Delay(120).ConfigureAwait(false);
            return null;
        }
        finally
        {
            lock (_stateLock)
            {
                if (_outputRevision == revision)
                {
                    _backend.StopPlayback();
                    IsPlaybackRunning = false;
                }
            }
        }
    }

    public string? SetOutputDevice(string deviceId, bool open = true)
    {
        string? error;
        lock (_stateLock)
        {
            string? previous = _currentOutputDeviceId;
            if (!open) { _currentOutputDeviceId = deviceId; return null; }
            bool wasRunning = IsPlaybackRunning && PlaybackError == null;
            StartOutput(deviceId);
            error = PlaybackError;
            if (error == null) _currentOutputDeviceId = deviceId;
            else if (wasRunning && previous != deviceId)
            {
                StartOutput(previous);
                error += PlaybackError == null ? " Se ha restaurado la salida anterior."
                    : " Tampoco se pudo restaurar la salida anterior. " + PlaybackError;
            }
        }
        OnDeviceStateChanged?.Invoke();
        return error;
    }

    private void OnMicrophoneCaptured(short[] pcmSamples, long revision)
    {
        // Driver callbacks can be partial or batched. Packetize by sample count,
        // never truncate a callback to the first 10ms or encode an incomplete frame.
        lock (_captureLock)
        {
            if (revision != Interlocked.Read(ref _captureRevision)) return;
            long now = Environment.TickCount64;
            if (_lastCaptureAt == 0 || now - _lastCaptureAt > 100)
            {
                // What was said before a mute or a stalled capture must not travel inside later packets.
                _capturedSamples = 0; _pausePackets = 0; _captureTimestamp = now;
                _opusCodec.ResetEncoder();
            }
            _lastCaptureAt = now;
            int offset = 0;
            while (offset < pcmSamples.Length)
            {
                int count = Math.Min(pcmSamples.Length - offset, _captureFrame.Length - _capturedSamples);
                pcmSamples.AsSpan(offset, count).CopyTo(_captureFrame.AsSpan(_capturedSamples));
                offset += count; _capturedSamples += count;
                if (_capturedSamples == _captureFrame.Length)
                {
                    EncodeMicrophoneFrame(_captureFrame, unchecked((ushort)_captureTimestamp));
                    _captureTimestamp += OpusVoiceCodec.DefaultFrameDurationMs;
                    _capturedSamples = 0;
                }
            }
        }
    }

    private void EncodeMicrophoneFrame(short[] pcmSamples, ushort timestamp)
    {
        if (pcmSamples == null || pcmSamples.Length == 0) return;

        // Calculate RMS audio level for VAD / meter
        double sum = 0;
        for (int i = 0; i < pcmSamples.Length; i++)
        {
            sum += pcmSamples[i] * pcmSamples[i];
        }
        double rms = Math.Sqrt(sum / pcmSamples.Length) / 32768.0;
        float level = Math.Clamp((float)(rms * 3.5), 0.0f, 1.0f);
        OnLocalAudioLevel?.Invoke(level);

        if (_isTestLoopback)
        {
            // Local loopback for microphone testing
            PlayMono(pcmSamples);
            return;
        }

        if (_isMuted)
        {
            // Microphone is muted: do not transmit voice packets
            return;
        }

        short[] outputSamples = pcmSamples;

        try
        {
            // The sequence only counts packets that are sent: a pause is not a loss. The timestamp keeps running.
            ushort seq = unchecked((ushort)(_outgoingSeqNum + 1));
            byte[] opusPacket = _opusCodec.EncodeFramed(outputSamples, seq, timestamp, OpusVoiceCodec.DefaultFrameSize);
            _pausePackets = OpusVoiceCodec.IsPause(opusPacket) ? _pausePackets + 1 : 0;
            if (_pausePackets > PausePackets) return;
            _outgoingSeqNum = seq;
            OnAudioPacketReady?.Invoke(opusPacket);
        }
        catch (Exception ex)
        {
            QuicPunchLog.Info($"[NATIVE AUDIO] Opus encode error: {ex.Message}");
        }
    }

    public void EnqueueIncomingAudio(Guid peerId, byte[] audioData)
    {
        if (audioData == null || audioData.Length == 0) return;

        try
        {
            var ctx = _peerAudioContexts.GetOrAdd(peerId, _ => new PeerAudioContext());
            ctx.Enqueue(audioData);
        }
        catch (Exception ex)
        {
            QuicPunchLog.Info($"[NATIVE AUDIO] Decode error for peer {peerId}: {ex.Message}");
        }
    }

    public void RemovePeer(Guid peerId)
    {
        if (_peerAudioContexts.TryRemove(peerId, out var ctx))
        {
            ctx.Dispose();
        }
        RemoveSound(peerId);
        _peerVolumes.TryRemove(peerId, out _);
        _peerMutes.TryRemove(peerId, out _);
    }

    private void MixerLoop(CancellationToken ct)
    {
        const int frameSize = OpusVoiceCodec.DefaultFrameSize; // 480 samples = 10ms
        int channels = _backend.PlaybackChannels;
        int[] accumulator = new int[frameSize * channels];
        short[] mixedOutput = new short[frameSize * channels];
        short[] sound = new short[frameSize * 2];

        using var windowsClock = WindowsAudioClock.TryCreate(ct);
        using var timer = windowsClock == null ? new PeriodicTimer(TimeSpan.FromMilliseconds(OpusVoiceCodec.DefaultFrameDurationMs)) : null;
        QuicPunchLog.Info(windowsClock != null ? "[NATIVE AUDIO] Windows high-resolution mixer clock; 10ms frames, adaptive playout."
            : "[NATIVE AUDIO] Standard mixer clock.");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!(windowsClock?.WaitForNextTick() ?? timer!.WaitForNextTickAsync(ct).AsTask().GetAwaiter().GetResult()))
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }

            Array.Clear(accumulator);
            bool hasPeers = false;
            foreach (var pair in _peerAudioContexts)
            {
                hasPeers = true;
                // Drain muted/deafened peers too, so unmuting never replays old speech.
                short[] samples = pair.Value.ReadFrame();
                double sum = 0;
                foreach (short sample in samples) sum += (double)sample * sample;
                OnPeerAudioLevel?.Invoke(pair.Key, Math.Clamp((float)(Math.Sqrt(sum / samples.Length) / 32768 * 3.5), 0, 1));
                if (_isDeafened || GetPeerMuted(pair.Key)) continue;
                float volume = GetPeerVolume(pair.Key) * _masterVolume;
                for (int i = 0; i < accumulator.Length; i++) accumulator[i] += (int)(samples[i / channels] * volume);
            }
            hasPeers |= MixSounds(accumulator, channels, sound);
            // During a call write a continuous stream, including startup, PLC and
            // silence. Stopping writes on an empty network queue starves the device.
            if (hasPeers && !_isTestLoopback)
            {
                for (int i = 0; i < mixedOutput.Length; i++) mixedOutput[i] = (short)Math.Clamp(accumulator[i], short.MinValue, short.MaxValue);
                _backend.PlaySamples(mixedOutput);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        _backend.Dispose();
        _opusCodec.Dispose();
    }
}

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault, bool IsInput);

public interface INativeAudioBackend : IDisposable
{
    string Name { get; }
    bool IsSupported { get; }
    string? CaptureError => null;
    string? PlaybackError => null;
    /// <summary>Asks the system to remove echo and noise from the microphone. It applies from the next capture.</summary>
    bool EchoCancellation { get => false; set { } }
    /// <summary>Interleaved channels that <see cref="PlaySamples"/> takes: 1, or 2 where the output accepts stereo. It
    /// is chosen before the first playback and a backend that only plays mono keeps 1.</summary>
    int PlaybackChannels { get => 1; set { } }

    IReadOnlyList<AudioDeviceInfo> GetInputDevices();
    IReadOnlyList<AudioDeviceInfo> GetOutputDevices();

    bool StartCapture(Action<short[]> onPcmSamples, string? deviceId = null);
    void StopCapture();

    bool StartPlayback(string? deviceId = null);
    void PlaySamples(short[] pcmSamples);
    void StopPlayback();
}

internal sealed class NullAudioBackend : INativeAudioBackend
{
    public string Name => "Null Audio (Dummy/Disabled)";
    public bool IsSupported => true;

    public IReadOnlyList<AudioDeviceInfo> GetInputDevices() =>
        new[] { new AudioDeviceInfo("none", "No Audio Input Available", true, true) };

    public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() =>
        new[] { new AudioDeviceInfo("none", "No Audio Output Available", true, false) };

    public bool StartCapture(Action<short[]> onPcmSamples, string? deviceId = null) => false;
    public void StopCapture() { }

    public bool StartPlayback(string? deviceId = null) => false;
    public void PlaySamples(short[] pcmSamples) { }
    public void StopPlayback() { }

    public void Dispose() { }
}
