using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using QuicNet.Protocols;
using QuicPunch.Audio;
using QuicPunch.Helpers;

namespace QuicNet.Video;

internal sealed class WindowsVirtualDevices : IAsyncDisposable
{
    private INativeAudioBackend? _cable;
    // The microphone goes through the same playback buffer as a call: it absorbs late packets, rebuilds lost ones and
    // never lets the delay grow behind the camera.
    private readonly object _audioGate = new();
    private PeerAudioContext? _incoming;
    private bool _framedAudio;
    private Task? _player;
    private readonly CancellationTokenSource _stopPlayer = new();
    private ObsCamera? _camera;
    private Process? _decoder;
    private Task? _pump;
    private long _lastPicture;
    private int _peak;
    private byte[]? _preview;
    private long _lastPreviewRead;
    private int _previewRequested;

    // Sample one pixel per 8x8 NV12 block. Only the local session owner
    // can read this thumbnail. Never retain a second full decoded frame.
    internal static byte[] Thumbnail(ReadOnlySpan<byte> frame)
    {
        if (frame.Length != ObsCamera.FrameBytes) throw new InvalidDataException();
        var pixels = new byte[160 * 90 * 4];
        int i = 0;
        static byte Channel(int value) => (byte)Math.Clamp((value + 128) >> 8, 0, 255);
        for (int y = 0; y < 720; y += 8)
        for (int x = 0; x < 1280; x += 8)
        {
            int luma = 298 * (frame[y * 1280 + x] - 16);
            int uv = 1280 * (720 + y / 2) + x;
            int u = frame[uv] - 128, v = frame[uv + 1] - 128;
            pixels[i++] = Channel(luma + 409 * v);
            pixels[i++] = Channel(luma - 100 * u - 208 * v);
            pixels[i++] = Channel(luma + 516 * u);
            pixels[i++] = 255;
        }
        return pixels;
    }

    internal byte[] Preview()
    {
        // The local view polls at 4 Hz. Discard samples from before a hidden
        // or suspended view resumed and request only one fresh thumbnail.
        long now = Environment.TickCount64;
        long previous = Interlocked.Exchange(ref _lastPreviewRead, now);
        var image = Interlocked.Exchange(ref _preview, null);
        int peak = Interlocked.Exchange(ref _peak, 0);
        Volatile.Write(ref _previewRequested, 1);
        if (previous == 0 || now - previous > 1000) return [0];
        var data = new byte[1 + (image?.Length ?? 0)];
        data[0] = (byte)peak;
        image?.CopyTo(data, 1);
        return data;
    }
    internal long LastPicture => Interlocked.Read(ref _lastPicture);

    internal static string? CableId(INativeAudioBackend backend, bool input = false)
    {
        var devices = input ? backend.GetInputDevices() : backend.GetOutputDevices();
        var prefix = input ? "CABLE Output (VB-Audio" : "CABLE Input (VB-Audio";
        var matches = devices.Where(d => !d.IsDefault && d.IsInput == input &&
            int.TryParse(d.Id, out int index) && index >= 0 &&
            d.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Id : null;
    }

    private const int SM_REMOTESESSION = 0x1000;
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    // WinMM adds a synthetic default entry even when there are no endpoints.
    internal static bool OnlyRemotePlayback(INativeAudioBackend audio, bool remoteSession) =>
        remoteSession && audio.GetOutputDevices().Count(d => !d.IsDefault && !d.IsInput) == 1 &&
        !audio.GetInputDevices().Any(d => !d.IsDefault && d.IsInput);

    internal static VirtualDeviceSupport Support()
    {
        if (!OperatingSystem.IsWindows()) return new(false, null, null);
        const string key = @"HKEY_CLASSES_ROOT\CLSID\{A3FCE0F5-3493-419F-958A-ABA1250EC20B}\InprocServer32";
        string? camera = null, cameraInstall = null;
        try
        {
            if (!File.Exists(Registry.GetValue(key, "", null) as string))
            {
                camera = "Falta la cámara virtual de OBS Studio.";
                cameraInstall = "obs";
            }
            else if (!File.Exists(FfmpegScreenEncoder.Executable))
            {
                camera = "Falta FFmpeg para recibir vídeo.";
                cameraInstall = "ffmpeg";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            camera = "No se pudo comprobar el acceso a OBS o FFmpeg.";
        }
        using var audio = new WindowsWaveAudioBackend();
        if (CableId(audio) != null && CableId(audio, input: true) != null) return new(true, camera, null, cameraInstall);
        if (CableId(audio) != null || CableId(audio, input: true) != null)
            return new(true, camera, "Comprueba que haya un solo par CABLE Input y CABLE Output habilitado en Sonido de Windows.", cameraInstall);
        // The vendor's installer offers removal when the driver is already present.
        try
        {
            using var driver = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\VBAudioVACMME");
            if (driver != null)
            {
                if (OnlyRemotePlayback(audio, GetSystemMetrics(SM_REMOTESESSION) != 0))
                    return new(true, camera, "RDP solo muestra una salida y ningún micrófono. Para conservar VB-CABLE, elige «Reproducir en el PC remoto» al conectar.",
                        cameraInstall, canTestRdpAudio: WindowsRdpAudioTrial.CanStart());
                return new(true, camera, "VB-CABLE está instalado. Comprueba que CABLE Input esté habilitado en Sonido de Windows y pulsa «Volver a detectar».", cameraInstall);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(true, camera, "No se pudo comprobar VB-CABLE. Revisa CABLE Input en Windows.", cameraInstall);
        }
        return new(true, camera, "Falta el controlador VB-CABLE.", cameraInstall, "vbcable");
    }

    internal void Open(bool video, bool audio, CancellationTokenSource lifetime, string cameraName = "OBSVirtualCamVideo")
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (audio)
        {
            _cable = new WindowsWaveAudioBackend();
            var id = CableId(_cable);
            var mic = CableId(_cable, input: true);
            if (id == null || mic == null || !_cable.StartPlayback(id) || CableId(_cable) != id || CableId(_cable, input: true) != mic) throw new IOException("VB-CABLE no disponible.");
            StartAudio(_cable, lifetime);
        }
        if (!video) return;
        _camera = new ObsCamera(cameraName);
        var info = new ProcessStartInfo(FfmpegScreenEncoder.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        foreach (var arg in new[] { "-nostdin", "-loglevel", "quiet", "-protocol_whitelist", "pipe", "-probesize", "32",
            "-analyzeduration", "0", "-threads", "2", "-flags", "low_delay", "-f", "h264", "-i", "pipe:0",
            "-an", "-vf", "scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2",
            "-fps_mode", "passthrough", "-pix_fmt", "nv12", "-f", "rawvideo", "pipe:1" })
            info.ArgumentList.Add(arg);
        _decoder = Process.Start(info) ?? throw new IOException("No se pudo abrir FFmpeg.");
        _pump = PumpAsync(_decoder.StandardOutput.BaseStream, _camera, lifetime);
    }

    /// <summary>Plays into an open cable, which this instance then owns.</summary>
    internal void StartAudio(INativeAudioBackend cable, CancellationTokenSource lifetime)
    {
        _cable = cable;
        _incoming = new PeerAudioContext();
        _player = Task.Factory.StartNew(() => PlayAudio(cable, lifetime), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private async Task PumpAsync(Stream frames, ObsCamera camera, CancellationTokenSource lifetime)
    {
        var frame = new byte[ObsCamera.FrameBytes];
        try
        {
            while (true)
            {
                await frames.ReadExactlyAsync(frame, lifetime.Token);
                camera.Publish(frame);
                if (Interlocked.Exchange(ref _previewRequested, 0) != 0)
                    Volatile.Write(ref _preview, Thumbnail(frame));
                Interlocked.Exchange(ref _lastPicture, Environment.TickCount64);
            }
        }
        catch (Exception) { lifetime.Cancel(); }
    }

    internal AudioBufferStatistics AudioStatistics { get { lock (_audioGate) return _incoming!.Statistics; } }

    internal void Audio(byte[] packet)
    {
        bool framed = OpusVoiceCodec.IsFramedOpusPacket(packet);
        if (packet.Length < 2 || !framed && packet[0] != OpusVoiceCodec.CodecOpus) throw new InvalidDataException();
        lock (_audioGate)
        {
            if (_incoming == null) throw new InvalidDataException();
            if (framed != _framedAudio)
            {
                // The sender moved from the stream to datagrams. What is still in the stream is older.
                if (!framed) return;
                _framedAudio = true;
                _incoming.Dispose();
                _incoming = new PeerAudioContext();
            }
            _incoming.Enqueue(packet);
        }
    }

    private void PlayAudio(INativeAudioBackend cable, CancellationTokenSource lifetime)
    {
        try
        {
            using var clock = WindowsAudioClock.TryCreate(_stopPlayer.Token);
            while (clock?.WaitForNextTick() ?? !_stopPlayer.Token.WaitHandle.WaitOne(OpusVoiceCodec.DefaultFrameDurationMs))
            {
                short[] samples;
                lock (_audioGate) samples = _incoming!.ReadFrame();
                int peak = 0;
                foreach (short sample in samples) peak = Math.Max(peak, Math.Abs((int)sample));
                int level = peak * 100 / 32768;
                if (level > Volatile.Read(ref _peak)) Interlocked.Exchange(ref _peak, level);
                cable.PlaySamples(samples);
                if (cable.PlaybackError != null) throw new IOException(cable.PlaybackError);
            }
        }
        catch (Exception error)
        {
            QuicPunch.QuicPunchLog.Recovered("Virtual microphone playback stopped", error);
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    internal async Task VideoAsync(byte[] packet, CancellationToken ct)
    {
        if (_decoder == null) throw new InvalidDataException();
        await _decoder.StandardInput.BaseStream.WriteAsync(AnnexB(packet), ct);
    }

    // Camera2 sends Annex B directly. Matroska carries an AVCDecoderConfigurationRecord
    // and length-prefixed NAL units. Supply SPS/PPS at every key frame in both cases.
    internal static byte[] AnnexB(byte[] packet)
    {
        var meta = NativeVideoRuntime.Parse(packet);
        if (!meta.Codec.StartsWith("avc1", StringComparison.Ordinal) || meta.Extra is not { Length: >= 5 } config)
            throw new InvalidDataException();
        var data = packet.AsSpan(meta.Offset);
        using var result = new MemoryStream(packet.Length + 128);
        if (config[0] != 1)
        {
            if (meta.Key) result.Write(config);
            result.Write(data);
        }
        else
        {
            if (config.Length < 7) throw new InvalidDataException();
            if (meta.Key)
            {
                var parameters = config.AsSpan(6);
                int count = config[5] & 31;
                for (int i = 0; i < count; i++) WriteNal(ref parameters, 2);
                if (parameters.IsEmpty) throw new InvalidDataException();
                count = parameters[0];
                parameters = parameters[1..];
                for (int i = 0; i < count; i++) WriteNal(ref parameters, 2);
            }
            while (!data.IsEmpty) WriteNal(ref data, (config[4] & 3) + 1);
        }
        return result.ToArray();

        void WriteNal(ref Span<byte> source, int prefix)
        {
            if (source.Length < prefix) throw new InvalidDataException();
            int size = 0;
            for (int i = 0; i < prefix; i++) size = (size << 8) | source[i];
            if (size <= 0 || size > source.Length - prefix) throw new InvalidDataException();
            result.Write([0, 0, 0, 1]);
            result.Write(source.Slice(prefix, size));
            source = source[(prefix + size)..];
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopPlayer.Cancel();
        if (_player != null) await _player;
        _cable?.Dispose();
        _incoming?.Dispose();
        _stopPlayer.Dispose();
        if (_decoder != null)
        {
            try { if (!_decoder.HasExited) _decoder.Kill(); } catch (InvalidOperationException) { }
            if (_pump != null) await _pump;
            _decoder.Dispose();
        }
        _camera?.Dispose();
    }
}

// OBS DirectShow shared-memory ABI (win-dshow/shared-memory-queue.c).
// Publish only complete NV12 frames. CreateNew deliberately refuses a second producer.
internal sealed class ObsCamera : IDisposable
{
    internal const int FrameBytes = 1280 * 720 * 3 / 2;
    private const int Header = 96, Slot = 32 + FrameBytes;
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private uint _sequence;

    internal ObsCamera(string name = "OBSVirtualCamVideo")
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        _map = MemoryMappedFile.CreateNew(name, Header + Slot * 3);
        _view = _map.CreateViewAccessor();
        _view.Write(8, 1);
        for (int i = 0; i < 3; i++) _view.Write(12 + i * 4, Header + i * Slot);
        _view.Write(28, 1280);
        _view.Write(32, 720);
        _view.Write(40, TimeSpan.TicksPerSecond / 30);
    }

    internal void Publish(byte[] frame)
    {
        if (frame.Length != FrameBytes) throw new InvalidDataException();
        uint index = ++_sequence;
        long offset = Header + index % 3 * Slot;
        _view.Write(0, index);
        _view.Write(offset, Stopwatch.GetElapsedTime(0).Ticks);
        _view.WriteArray(offset + 32, frame, 0, frame.Length);
        Thread.MemoryBarrier();
        _view.Write(4, index);
        _view.Write(8, 2);
    }

    public void Dispose()
    {
        _view.Write(8, 3);
        _view.Dispose();
        _map.Dispose();
    }
}
