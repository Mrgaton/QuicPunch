using QuicNet.Video;
using QuicNet.Protocols;
using QuicNet.WebUi;
using QuicNet.WebUi.Modules;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;

namespace QuicPunchTests.Tests;

public static class ScreenAudioTests
{
    public static async Task RunAsync()
    {
        if (WindowsSystemAudioCapture.IsSupported)
        {
            // Verify real COM activation, process exclusion and PCM initialization.
            // Probe never starts the audio client or reads any system samples.
            await WindowsSystemAudioCapture.ProbeAsync();
            await WindowsSystemAudioCapture.ProbeAsync();
            Console.WriteLine("PASS Windows process-loopback exclusion: activation, 48 kHz PCM initialization, clean release and reopen; no audio captured.");
        }
        else Console.WriteLine("SKIP native process loopback: platform does not support it.");
        VerifyOpusCodec();
        if (VoiceCallHandler.IsLocalScreenSharing) throw new Exception("Unexpected real sharing session in isolated test.");
        await VerifyAudioSessionGuardsAsync();
    }

    internal static byte[] Tone(int samples, int start = 0)
    {
        // 440 Hz on the left, 660 Hz on the right.
        var pcm = new byte[samples * 2 * sizeof(short)];
        for (int i = 0; i < samples * 2; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2),
                (short)(12_000 * Math.Sin(2 * Math.PI * (i % 2 == 0 ? 440 : 660) * (start + i / 2) / 48_000d)));
        return pcm;
    }

    private static void VerifyOpusCodec()
    {
        var encoder = new ScreenAudioEncoder();
        var decoder = new ScreenAudioDecoder();

        // Capture block sizes differ per platform; packets are always 20 ms.
        var packets = new List<byte[]>();
        for (int offset = 0; offset < 48_000; offset += 1024)
            packets.AddRange(encoder.Encode(Tone(Math.Min(1024, 48_000 - offset), offset)));
        if (packets.Count != 50) throw new Exception($"Expected 50 packets per second, got {packets.Count}.");
        int bytes = packets.Sum(p => p.Length);
        if (bytes > 128_000 / 8 * 1.3) throw new Exception($"128 kbps audio used {bytes * 8} bits in one second.");

        var decoded = packets.SelectMany(p => decoder.Decode(p)).ToArray();
        if (decoded.Length != 48_000 * 4) throw new Exception("Decoded duration differs from the captured one.");
        CheckStereo(decoded, packets);
        double power = 0;
        for (int i = 9600; i < decoded.Length; i += 2)
        {
            double sample = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(i));
            power += sample * sample;
        }
        double rms = Math.Sqrt(power / ((decoded.Length - 9600) / 2));
        if (Math.Abs(rms - 12_000 / Math.Sqrt(2)) > 900) throw new Exception($"Decoded tone level is wrong: {rms:F0}.");

        // Lost packets are concealed; a long gap restarts instead of inventing seconds of sound.
        var later = Enumerable.Range(0, 12).Select(i => encoder.Encode(Tone(960, 48_000 + i * 960)).Single()).ToArray();
        if (decoder.Decode(later[2]).Length != 3 * ScreenAudioFormat.FrameBytes) throw new Exception("Two missing packets were not concealed.");
        if (decoder.Decode(later[11]).Length != ScreenAudioFormat.FrameBytes) throw new Exception("A long gap should not be filled.");

        encoder.Bitrate = 32_000; encoder.Reset();
        int small = encoder.Encode(Tone(48_000)).Sum(p => p.Length);
        if (encoder.Bitrate != 32_000 || small > 32_000 / 8 * 1.5) throw new Exception("The selected bitrate was not applied.");
        encoder.Bitrate = 9_000_000;
        if (encoder.Bitrate != ScreenAudioFormat.DefaultBitrate) throw new Exception("An out of range bitrate was accepted.");

        if (decoder.Decode([]).Length != 0 || decoder.Decode([2, 0, 0, 0, 0]).Length != 0 || decoder.Decode(Tone(960)).Length != 0)
            throw new Exception("An invalid packet produced sound.");
        Console.WriteLine($"PASS screen audio Opus: 50 packets/s, {bytes * 8 / 1000} kbps at the 128 kbps default, {small * 8 / 1000} kbps at 32, concealment and invalid input.");
    }

    private static void CheckStereo(byte[] decoded, List<byte[]> packets)
    {
        static int Crossings(ReadOnlySpan<short> samples, int channel, int channels)
        {
            int count = 0;
            for (int i = 4800 * channels + channel; i < samples.Length; i += channels) if (samples[i - channels] < 0 && samples[i] >= 0) count++;
            return count;
        }
        var pcm = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(decoded);
        int left = Crossings(pcm, 0, 2), right = Crossings(pcm, 1, 2);
        if (Math.Abs(left - 396) > 3 || Math.Abs(right - 594) > 3) throw new Exception($"The channels were mixed: {left} and {right} cycles.");
        // Previous versions: their mono decoder mixes our stereo down, and their mono packets play on both sides here.
        var older = Concentus.OpusCodecFactory.CreateDecoder(48_000, 1);
        var mono = new short[960];
        foreach (var packet in packets.Take(10))
            if (older.Decode(packet.AsSpan(5), mono, 960, false) != 960) throw new Exception("An older version cannot play stereo.");
        if (mono.Max() < 6000) throw new Exception("The older version lost the sound.");
        var olderEncoder = Concentus.OpusCodecFactory.CreateEncoder(48_000, 1, Concentus.Enums.OpusApplication.OPUS_APPLICATION_AUDIO);
        var decoder = new ScreenAudioDecoder();
        var output = Array.Empty<byte>();
        for (ushort i = 0; i < 5; i++)
        {
            var packet = new byte[1500];
            packet[0] = 2; System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(1), i);
            int length = olderEncoder.Encode(Enumerable.Range(i * 960, 960).Select(n => (short)(9000 * Math.Sin(n * 0.05))).ToArray(), 960, packet.AsSpan(5), 1400);
            output = decoder.Decode(packet.AsSpan(0, 5 + length));
        }
        var both = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(output);
        if (both.Length != 1920 || both.ToArray().Max() < 6000) throw new Exception("Sound from an older version was lost.");
        for (int i = 0; i < both.Length; i += 2) if (both[i] != both[i + 1]) throw new Exception("Mono sound was not centred.");
        if (!ScreenAudioFormat.FromMono([1, 2, 3, 4]).SequenceEqual(new byte[] { 1, 2, 1, 2, 3, 4, 3, 4 })) throw new Exception("Raw mono sound was not repeated on both sides.");
    }

    private static async Task VerifyAudioSessionGuardsAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "QuicNet-ScreenAudio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var node = new QuicPunch.QuicPunch(appDataPath: directory, listeningPort: 0) { PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var handler = new VoiceCallHandler(node);
            handler.SystemAudioShareId = "current";
            await handler.StopSystemAudioAsync("previous");
            if (handler.SystemAudioShareId != "current") throw new Exception("A stale stop invalidated the current share's audio grant.");
            await handler.StopSystemAudioAsync("current");
            if (handler.SystemAudioShareId != null) throw new Exception("Stopping did not invalidate the audio grant.");

            using var cancellation = new CancellationTokenSource();
            await using var hub = new WebUiWebSocketHub(cancellation);
            var module = new VoiceApiModule(handler, hub);
            using var listener = new HttpListener();
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            const string path = "/api/voice/screen-share/system-audio/start";
            var accepting = listener.GetContextAsync();
            var sending = http.PostAsJsonAsync($"http://127.0.0.1:{port}" + path, new { audioSessionId = Guid.NewGuid() });
            var context = await accepting.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                if (!await module.HandleRequestAsync(path, context.Request, context.Response)) throw new Exception("System audio route was not handled.");
            }
            finally { context.Response.Close(); }
            using var response = await sending;
            if (response.StatusCode != HttpStatusCode.Conflict) throw new Exception("Audio capture was allowed without an active share and matching session grant.");
            Console.WriteLine("PASS system audio HTTP guard: no capture without an active sharing session; stale stop isolation and grant revocation.");
        }
        finally
        {
            string temporaryRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(directory).StartsWith(temporaryRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Test directory escaped the temporary folder.");
            Directory.Delete(directory, recursive: true);
        }
    }
}
