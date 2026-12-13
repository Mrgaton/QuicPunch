using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32;
using QuicNet.Protocols;
using QuicPunch.Audio;
using QuicPunch.Helpers;

namespace QuicNet.Video;

internal sealed class WindowsVirtualDevices : IAsyncDisposable
{
    private INativeAudioBackend? _cable;
    private OpusVoiceCodec? _opus;
    private ObsCamera? _camera;
    private Process? _decoder;
    private Task? _pump;
    private long _lastPicture;
    internal long LastPicture => Interlocked.Read(ref _lastPicture);

    internal static string? CableId(INativeAudioBackend backend) =>
        backend.GetOutputDevices().FirstOrDefault(d => !d.IsDefault && !d.IsInput &&
            int.TryParse(d.Id, out int id) && id >= 0 &&
            d.Name.StartsWith("CABLE Input (VB-Audio", StringComparison.OrdinalIgnoreCase))?.Id;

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
        if (CableId(audio) != null) return new(true, camera, null, cameraInstall);
        // The vendor's installer offers removal when the driver is already present.
        try
        {
            using var driver = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\VBAudioVACMME");
            if (driver != null)
                return new(true, camera, "Reinicia Windows y comprueba que CABLE Input esté habilitado.", cameraInstall);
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
            if (id == null || !_cable.StartPlayback(id) || CableId(_cable) != id) throw new IOException("VB-CABLE no disponible.");
            _opus = new OpusVoiceCodec();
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

    private async Task PumpAsync(Stream frames, ObsCamera camera, CancellationTokenSource lifetime)
    {
        var frame = new byte[ObsCamera.FrameBytes];
        try
        {
            while (true)
            {
                await frames.ReadExactlyAsync(frame, lifetime.Token);
                camera.Publish(frame);
                Interlocked.Exchange(ref _lastPicture, Environment.TickCount64);
            }
        }
        catch (Exception) { lifetime.Cancel(); }
    }

    internal void Audio(byte[] packet)
    {
        if (_opus == null || _cable == null || packet.Length < 2 || packet[0] != OpusVoiceCodec.CodecOpus)
            throw new InvalidDataException();
        var samples = _opus.Decode(packet);
        if (samples.Length != OpusVoiceCodec.DefaultFrameSize) throw new InvalidDataException();
        _cable.PlaySamples(samples);
        if (_cable.PlaybackError != null) throw new IOException(_cable.PlaybackError);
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
        _cable?.Dispose();
        _opus?.Dispose();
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
