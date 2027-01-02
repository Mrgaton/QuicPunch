using System.Runtime.InteropServices;
using System.Diagnostics;
using QuicPunch.Helpers;

namespace QuicPunch.Audio;

internal sealed class WindowsWaveAudioBackend : INativeAudioBackend
{
    internal static Func<int?, int>? ResolveLocalMicrophone;

    private const string Winmm = "winmm.dll";

    private const int MMSYSERR_NOERROR = 0;
    private const int MMSYSERR_ALLOCATED = 4;
    internal bool PlaybackBusy { get; private set; }
    private const int WAVE_MAPPER = -1;
    private const int CALLBACK_FUNCTION = 0x00030000;
    private const int WIM_DATA = 0x3C0;
    private const int WOM_DONE = 0x3BD;
    private const int WHDR_INQUEUE = 0x00000010;

    private const int SampleRate = OpusVoiceCodec.DefaultSampleRate; // 48000
    private const int Channels = OpusVoiceCodec.DefaultChannels;     // 1 (mono)
    private const int FrameSize = OpusVoiceCodec.DefaultFrameSize;   // 480 samples (10 ms)
    private const int FrameBytes = FrameSize * sizeof(short);
    private const int BufferCount = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct WaveInCaps
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct WaveOutCaps
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
        public uint dwSupport;
    }

    private delegate void WaveInProc(IntPtr hwi, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);
    private delegate void WaveOutProc(IntPtr hwo, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [DllImport(Winmm, EntryPoint = "waveInGetNumDevs")]
    private static extern int WaveInGetNumDevs();

    [DllImport(Winmm, EntryPoint = "waveInGetDevCaps", CharSet = CharSet.Auto)]
    private static extern int WaveInGetDevCaps(IntPtr uDeviceID, out WaveInCaps pwic, uint cbwic);

    [DllImport(Winmm, EntryPoint = "waveOutGetNumDevs")]
    private static extern int WaveOutGetNumDevs();

    [DllImport(Winmm, EntryPoint = "waveOutGetDevCaps", CharSet = CharSet.Auto)]
    private static extern int WaveOutGetDevCaps(IntPtr uDeviceID, out WaveOutCaps pwoc, uint cbwoc);

    [DllImport(Winmm, EntryPoint = "waveInOpen")]
    private static extern int WaveInOpen(out IntPtr phwi, int uDeviceID, ref WaveFormatEx pwfx, WaveInProc dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport(Winmm, EntryPoint = "waveInPrepareHeader")]
    private static extern int WaveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport(Winmm, EntryPoint = "waveInUnprepareHeader")]
    private static extern int WaveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport(Winmm, EntryPoint = "waveInAddBuffer")]
    private static extern int WaveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport(Winmm, EntryPoint = "waveInStart")]
    private static extern int WaveInStart(IntPtr hwi);

    [DllImport(Winmm, EntryPoint = "waveInReset")]
    private static extern int WaveInReset(IntPtr hwi);

    [DllImport(Winmm, EntryPoint = "waveInClose")]
    private static extern int WaveInClose(IntPtr hwi);

    [DllImport(Winmm, EntryPoint = "waveOutOpen")]
    private static extern int WaveOutOpen(out IntPtr phwo, int uDeviceID, ref WaveFormatEx pwfx, WaveOutProc dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport(Winmm, EntryPoint = "waveOutPrepareHeader")]
    private static extern int WaveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport(Winmm, EntryPoint = "waveOutUnprepareHeader")]
    private static extern int WaveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport(Winmm, EntryPoint = "waveOutWrite")]
    private static extern int WaveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport(Winmm, EntryPoint = "waveOutReset")]
    private static extern int WaveOutReset(IntPtr hwo);

    [DllImport(Winmm, EntryPoint = "waveOutClose")]
    private static extern int WaveOutClose(IntPtr hwo);

    public string? PlaybackError { get; private set; }
    private string? _captureError;
    public string? CaptureError { get => _callCapture?.Error ?? _captureError; private set => _captureError = value; }
    private long _submittedPlaybackFrames, _completedPlaybackFrames;
    private long _playbackRefills, _droppedPlaybackFrames;
    private int _peakPlaybackBuffers, _failedPlaybackWrites;
    private long _lastPlaybackDelivery, _longestPlaybackInterval;
    private short[] _playbackLead = new short[FrameSize];
    private int _playbackChannels = 1;
    public int PlaybackChannels
    {
        get => _playbackChannels;
        set { _playbackChannels = value; _playbackLead = new short[FrameSize * value]; }
    }
    internal long SubmittedPlaybackFrames => Interlocked.Read(ref _submittedPlaybackFrames);
    internal long CompletedPlaybackFrames => Interlocked.Read(ref _completedPlaybackFrames);
    internal long PlaybackRefills => Interlocked.Read(ref _playbackRefills);
    internal long DroppedPlaybackFrames => Interlocked.Read(ref _droppedPlaybackFrames);
    internal int PeakPlaybackBuffers => _peakPlaybackBuffers;
    internal int FailedPlaybackWrites => _failedPlaybackWrites;
    internal double LongestPlaybackIntervalMs => TimeSpan.FromSeconds((double)_longestPlaybackInterval / Stopwatch.Frequency).TotalMilliseconds;

    public string Name => "Windows Multimedia (waveIn/waveOut)";
    public bool EchoCancellation { get; set; }
    private WindowsCallCapture? _callCapture;
    public bool IsSupported => OperatingSystem.IsWindows();

    private IntPtr _waveInHandle = IntPtr.Zero;
    private WaveInProc? _waveInProc;
    private readonly IntPtr[] _inHeaders = new IntPtr[BufferCount];
    private readonly IntPtr[] _inBuffers = new IntPtr[BufferCount];
    private readonly object _captureBuffers = new();
    private System.Threading.Channels.Channel<IntPtr>? _captureChannel;
    private CancellationTokenSource? _captureCts;
    private Task? _captureWorkerTask;

    private IntPtr _waveOutHandle = IntPtr.Zero;
    private WaveOutProc? _waveOutProc;
    // Provide headroom when a driver returns completed buffers in batches.
    // Only the startup/refill guard adds a frame of silence to normal playback.
    private const int PlaybackBufferCount = 16;
    private const int MaxPlaybackFrameBytes = 5760 * 2; // Headroom for up to 60ms stereo / 120ms mono frames
    private readonly IntPtr[] _outHeaders = new IntPtr[PlaybackBufferCount];
    private readonly IntPtr[] _outBuffers = new IntPtr[PlaybackBufferCount];
    private int _nextOutIndex;
    private readonly object _outLock = new();
    private int _disposed;
    private GCHandle _pendingInput, _pendingOutput;

    // A failed close can leave native code holding both the callback and its
    // buffers. Keep them alive and retry on the next stop before opening again.
    private static bool CloseWave(IntPtr handle, IntPtr[] headers, IntPtr[] buffers, bool capture)
    {
        if (handle == IntPtr.Zero) return true;
        if (capture) WaveInReset(handle); else WaveOutReset(handle);
        uint size = (uint)Marshal.SizeOf<WaveHdr>();
        foreach (var header in headers)
        {
            if (header == IntPtr.Zero) continue;
            if (capture) WaveInUnprepareHeader(handle, header, size);
            else WaveOutUnprepareHeader(handle, header, size);
        }
        if ((capture ? WaveInClose(handle) : WaveOutClose(handle)) != MMSYSERR_NOERROR) return false;
        for (int i = 0; i < headers.Length; i++)
        {
            Marshal.FreeHGlobal(headers[i]);
            Marshal.FreeHGlobal(buffers[i]);
            headers[i] = buffers[i] = IntPtr.Zero;
        }
        return true;
    }

    public IReadOnlyList<AudioDeviceInfo> GetInputDevices()
    {
        var list = new List<AudioDeviceInfo>
        {
            new("default", "Default Microphone (System Default)", true, true)
        };

        if (!IsSupported) return list;

        try
        {
            int numDevs = WaveInGetNumDevs();
            for (int i = 0; i < numDevs; i++)
            {
                if (WaveInGetDevCaps((IntPtr)i, out var caps, (uint)Marshal.SizeOf<WaveInCaps>()) == MMSYSERR_NOERROR)
                {
                    list.Add(new AudioDeviceInfo(i.ToString(), caps.szPname, false, true));
                }
            }
        }
        catch { }

        return list;
    }

    public IReadOnlyList<AudioDeviceInfo> GetOutputDevices()
    {
        var list = new List<AudioDeviceInfo>
        {
            new("default", "Default Speakers (System Default)", true, false)
        };

        if (!IsSupported) return list;

        try
        {
            int numDevs = WaveOutGetNumDevs();
            for (int i = 0; i < numDevs; i++)
            {
                if (WaveOutGetDevCaps((IntPtr)i, out var caps, (uint)Marshal.SizeOf<WaveOutCaps>()) == MMSYSERR_NOERROR)
                {
                    list.Add(new AudioDeviceInfo(i.ToString(), caps.szPname, false, false));
                }
            }
        }
        catch { }

        return list;
    }

    public bool StartCapture(Action<short[]> onPcmSamples, string? deviceId = null)
    {
        if (!IsSupported) return false;
        StopCapture();
        if (_pendingInput.IsAllocated || _disposed != 0) return false;
        CaptureError = null;
        int? requested = null;
        if (deviceId is not (null or "" or "default"))
        {
            if (!int.TryParse(deviceId, out int index) || index < 0) return false;
            requested = index;
        }
        int devIndex = requested ?? WAVE_MAPPER;
        if (Volatile.Read(ref ResolveLocalMicrophone) is { } resolve)
        {
            devIndex = resolve(requested);
            if (devIndex < 0)
            {
                CaptureError = "Elige un micrófono local para evitar devolver el audio recibido.";
                return false;
            }
        }
        // Without an endpoint ID for the chosen device, never open a different one: keep WinMM.
        string? endpoint = devIndex == WAVE_MAPPER ? null : WindowsCallCapture.EndpointId(1, devIndex);
        if (EchoCancellation && (devIndex == WAVE_MAPPER || endpoint != null) &&
            (_callCapture = WindowsCallCapture.TryStart(endpoint, onPcmSamples)) != null) return true;

        var wfx = new WaveFormatEx
        {
            wFormatTag = 1, // PCM
            nChannels = Channels,
            nSamplesPerSec = SampleRate,
            nAvgBytesPerSec = SampleRate * Channels * sizeof(short),
            nBlockAlign = Channels * sizeof(short),
            wBitsPerSample = 16,
            cbSize = 0
        };

        _waveInProc = OnWaveInMessage;
        int res = WaveInOpen(out _waveInHandle, devIndex, ref wfx, _waveInProc, IntPtr.Zero, CALLBACK_FUNCTION);
        if (res != MMSYSERR_NOERROR)
        {
            QuicPunchLog.Info($"[AUDIO-WIN] WaveInOpen failed (error {res})");
            return false;
        }

        for (int i = 0; i < BufferCount; i++)
        {
            _inBuffers[i] = Marshal.AllocHGlobal(FrameBytes);
            var hdr = new WaveHdr
            {
                lpData = _inBuffers[i],
                dwBufferLength = FrameBytes
            };
            _inHeaders[i] = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHdr>());
            Marshal.StructureToPtr(hdr, _inHeaders[i], false);
            uint size = (uint)Marshal.SizeOf<WaveHdr>();
            if (WaveInPrepareHeader(_waveInHandle, _inHeaders[i], size) != MMSYSERR_NOERROR ||
                WaveInAddBuffer(_waveInHandle, _inHeaders[i], size) != MMSYSERR_NOERROR)
            {
                StopCapture();
                return false;
            }
        }

        // WinMM can deadlock on reset/close if a callback re-enters waveInAddBuffer.
        // Each header is outstanding exactly once. Never drop a returned header.
        var queue = System.Threading.Channels.Channel.CreateBounded<IntPtr>(BufferCount);
        _captureChannel = queue;
        _captureCts = new();
        var ct = _captureCts.Token;
        _captureWorkerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var pointer in queue.Reader.ReadAllAsync(ct))
                {
                    short[] samples;
                    lock (_captureBuffers)
                    {
                        if (ct.IsCancellationRequested || queue != _captureChannel) return;
                        var hdr = Marshal.PtrToStructure<WaveHdr>(pointer);
                        samples = new short[Math.Min(hdr.dwBytesRecorded, hdr.dwBufferLength) / sizeof(short)];
                        Marshal.Copy(hdr.lpData, samples, 0, samples.Length);
                        if (WaveInAddBuffer(_waveInHandle, pointer, (uint)Marshal.SizeOf<WaveHdr>()) != MMSYSERR_NOERROR)
                        {
                            CaptureError = "Se interrumpió el micrófono. Vuelve a conectarlo o elige otro.";
                            QuicPunchLog.Info("[AUDIO-WIN] No se pudo reanudar la captura.");
                            return;
                        }
                    }
                    if (samples.Length != 0 && !ct.IsCancellationRequested)
                    {
                        try { onPcmSamples(samples); } catch (Exception ex) { QuicPunchLog.Info($"[AUDIO-WIN] {ex.Message}"); }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        });
        if (WaveInStart(_waveInHandle) != MMSYSERR_NOERROR) { StopCapture(); return false; }
        return true;
    }

    private void OnWaveInMessage(IntPtr hwi, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2)
    {
        if (uMsg == WIM_DATA && hwi == _waveInHandle && dwParam1 != IntPtr.Zero)
            Volatile.Read(ref _captureChannel)?.Writer.TryWrite(dwParam1);
    }

    public void StopCapture()
    {
        Interlocked.Exchange(ref _callCapture, null)?.Dispose();
        lock (_captureBuffers) Interlocked.Exchange(ref _captureChannel, null)?.Writer.TryComplete();
        try { _captureCts?.Cancel(); } catch { }
        try { _captureWorkerTask?.Wait(250); } catch { }
        try { _captureCts?.Dispose(); } catch { }
        _captureCts = null;
        _captureWorkerTask = null;


        if (!CloseWave(_waveInHandle, _inHeaders, _inBuffers, capture: true))
        {
            if (!_pendingInput.IsAllocated) _pendingInput = GCHandle.Alloc(this);
            CaptureError = "Windows todavía está cerrando el micrófono. Vuelve a intentarlo.";
            return;
        }
        if (_pendingInput.IsAllocated) _pendingInput.Free();
        _waveInHandle = IntPtr.Zero;
    }

    public bool StartPlayback(string? deviceId = null)
    {
        if (!IsSupported) return false;
        lock (_outLock)
        {
            PlaybackBusy = false;
            StopPlayback();
            if (_pendingOutput.IsAllocated || _disposed != 0) return false;

            int devIndex = WAVE_MAPPER;
            if (!string.IsNullOrWhiteSpace(deviceId) && int.TryParse(deviceId, out int parsed))
                devIndex = parsed;

            var wfx = new WaveFormatEx
            {
                wFormatTag = 1, // PCM
                nChannels = (ushort)_playbackChannels,
                nSamplesPerSec = SampleRate,
                nAvgBytesPerSec = (uint)(SampleRate * _playbackChannels * sizeof(short)),
                nBlockAlign = (ushort)(_playbackChannels * sizeof(short)),
                wBitsPerSample = 16,
                cbSize = 0
            };

            PlaybackError = null;
            Interlocked.Exchange(ref _submittedPlaybackFrames, 0);
            Interlocked.Exchange(ref _completedPlaybackFrames, 0);
            Interlocked.Exchange(ref _playbackRefills, 0);
            Interlocked.Exchange(ref _droppedPlaybackFrames, 0);
            _peakPlaybackBuffers = 0;
            _failedPlaybackWrites = 0;
            _lastPlaybackDelivery = 0;
            _longestPlaybackInterval = 0;
            _waveOutProc = OnWaveOutMessage;
            if (EchoCancellation)
                WindowsCallCapture.KeepOwnVolume(devIndex == WAVE_MAPPER ? null : WindowsCallCapture.EndpointId(0, devIndex));
            int res;
            // Some drivers expose several endpoints of one device and briefly
            // report it as allocated immediately after a successful close.
            for (int attempt = 0; ; attempt++)
            {
                res = WaveOutOpen(out _waveOutHandle, devIndex, ref wfx, _waveOutProc, IntPtr.Zero, CALLBACK_FUNCTION);
                if (res != MMSYSERR_ALLOCATED || attempt >= 2) break;
                Thread.Sleep(100 * (attempt + 1));
            }
            if (res != MMSYSERR_NOERROR)
            {
                _waveOutHandle = IntPtr.Zero;
                PlaybackBusy = res == MMSYSERR_ALLOCATED;
                PlaybackError = PlaybackBusy
                    ? "La salida está ocupada. Cierra la aplicación que la utiliza o elige otra salida (Windows: 4)."
                    : $"No se pudo abrir la salida de audio (Windows: {res}).";
                QuicPunchLog.Info($"[AUDIO-WIN] {PlaybackError}");
                return false;
            }

            // Pre-allocate playback ring buffers
            for (int i = 0; i < PlaybackBufferCount; i++)
            {
                _outBuffers[i] = Marshal.AllocHGlobal(MaxPlaybackFrameBytes);
                var hdr = new WaveHdr
                {
                    lpData = _outBuffers[i],
                    dwBufferLength = (uint)MaxPlaybackFrameBytes,
                    dwFlags = 0 // The driver owns PREPARED / INQUEUE / DONE flags.
                };
                _outHeaders[i] = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHdr>());
                Marshal.StructureToPtr(hdr, _outHeaders[i], false);
                res = WaveOutPrepareHeader(_waveOutHandle, _outHeaders[i], (uint)Marshal.SizeOf<WaveHdr>());
                if (res != MMSYSERR_NOERROR)
                {
                    PlaybackError = $"No se pudo preparar la salida de audio (Windows: {res}).";
                    QuicPunchLog.Info($"[AUDIO-WIN] {PlaybackError}");
                    StopPlayback();
                    return false;
                }
            }
            _nextOutIndex = 0;

            QuicPunchLog.Info("[AUDIO-WIN] WaveOut playback stream opened with pre-allocated ring buffer.");
            return true;
        }
    }

    private void OnWaveOutMessage(IntPtr hwo, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2)
    {
        // Do not call waveOut APIs from its callback. The driver clears INQUEUE.
        if (uMsg == WOM_DONE && hwo == _waveOutHandle)
            Interlocked.Increment(ref _completedPlaybackFrames);
    }

    public void PlaySamples(short[] pcmSamples)
    {
        if (!IsSupported || pcmSamples == null || pcmSamples.Length == 0) return;
        lock (_outLock)
        {
            if (_waveOutHandle == IntPtr.Zero || _pendingOutput.IsAllocated) return;
            long now = Stopwatch.GetTimestamp();
            if (_lastPlaybackDelivery != 0) _longestPlaybackInterval = Math.Max(_longestPlaybackInterval, now - _lastPlaybackDelivery);
            _lastPlaybackDelivery = now;
            // Keep one 10ms scheduling guard in the device. Network buffering
            // cannot protect waveOut from a late mixer tick. Refill only if drained.
            if (SubmittedPlaybackFrames == CompletedPlaybackFrames)
            {
                if (SubmittedPlaybackFrames > 0) Interlocked.Increment(ref _playbackRefills);
                SubmitSamples(_playbackLead);
            }
            SubmitSamples(pcmSamples);
        }
    }

    private void SubmitSamples(short[] pcmSamples)
    {
        if (!IsSupported || pcmSamples == null || pcmSamples.Length == 0) return;
        lock (_outLock)
        {
            if (_waveOutHandle == IntPtr.Zero || _pendingOutput.IsAllocated) return;

            int byteCount = pcmSamples.Length * sizeof(short);
            if (byteCount > MaxPlaybackFrameBytes) return;

            // A prepared buffer is writable until queued, including before its first write.
            int chosenIndex = -1;
            for (int i = 0; i < PlaybackBufferCount; i++)
            {
                int idx = (_nextOutIndex + i) % PlaybackBufferCount;
                if (_outHeaders[idx] != IntPtr.Zero)
                {
                    var currentHdr = Marshal.PtrToStructure<WaveHdr>(_outHeaders[idx]);
                    if ((currentHdr.dwFlags & WHDR_INQUEUE) == 0)
                    {
                        chosenIndex = idx;
                        break;
                    }
                }
            }

            // An in-flight WinMM buffer must never be overwritten.
            if (chosenIndex == -1)
            {
                _peakPlaybackBuffers = PlaybackBufferCount;
                long dropped = Interlocked.Increment(ref _droppedPlaybackFrames);
                if (dropped == 1)
                    QuicPunchLog.Info($"[AUDIO-WIN] Playback ring full ({PlaybackBufferCount} buffers); max delivery interval {LongestPlaybackIntervalMs:F1} ms.");
                return;
            }
            _nextOutIndex = (chosenIndex + 1) % PlaybackBufferCount;

            IntPtr pHdr = _outHeaders[chosenIndex];
            IntPtr pData = _outBuffers[chosenIndex];
            if (pHdr == IntPtr.Zero || pData == IntPtr.Zero) return;

            try
            {
                Marshal.Copy(pcmSamples, 0, pData, pcmSamples.Length);
                // Keep the header prepared at its maximum capacity. Changing its
                // length is allowed; replacing flags/reserved driver state is not.
                Marshal.WriteInt32(pHdr, (int)Marshal.OffsetOf<WaveHdr>(nameof(WaveHdr.dwBufferLength)), byteCount);
                int res = WaveOutWrite(_waveOutHandle, pHdr, (uint)Marshal.SizeOf<WaveHdr>());
                if (res != MMSYSERR_NOERROR)
                {
                    _failedPlaybackWrites++;
                    PlaybackError = $"No se pudo enviar audio a la salida (Windows: {res}).";
                    QuicPunchLog.Info($"[AUDIO-WIN] {PlaybackError}");
                    return;
                }
                PlaybackError = null;
                Interlocked.Increment(ref _submittedPlaybackFrames);
                int queued = 0;
                foreach (IntPtr header in _outHeaders)
                    if ((Marshal.PtrToStructure<WaveHdr>(header).dwFlags & WHDR_INQUEUE) != 0) queued++;
                _peakPlaybackBuffers = Math.Max(_peakPlaybackBuffers, queued);
            }
            catch (Exception ex) { _failedPlaybackWrites++; PlaybackError = ex.Message; QuicPunchLog.Info($"[AUDIO-WIN] Playback failed: {ex.Message}"); }
        }
    }

    public void StopPlayback()
    {
        lock (_outLock)
        {
            if (!CloseWave(_waveOutHandle, _outHeaders, _outBuffers, capture: false))
            {
                if (!_pendingOutput.IsAllocated) _pendingOutput = GCHandle.Alloc(this);
                PlaybackError = "Windows todavía está cerrando la salida. Vuelve a intentarlo.";
                return;
            }
            if (_pendingOutput.IsAllocated) _pendingOutput.Free();
            _waveOutHandle = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        StopCapture();
        StopPlayback();
    }
}
