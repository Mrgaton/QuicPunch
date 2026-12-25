using System.Threading.Channels;
using Android.Media;
using Android.Media.Projection;

namespace QuicNet.AndroidApp;

internal static class AndroidScreenAudioCapture
{
    private static readonly System.Diagnostics.Metrics.Meter AudioMeter = new("QuicPunch.ScreenAudio");
    private static readonly System.Diagnostics.Metrics.Counter<long> QueueDrops = AudioMeter.CreateCounter<long>("quicpunch.screen_audio.queue_drops");
    // The screen encoder takes interleaved stereo PCM16, 48 kHz, in 20 ms packets.
    private const int SampleRate = 48_000;
    private const int FrameSamples = SampleRate / 50 * 2;
    private const int FrameBytes = FrameSamples * sizeof(short);
    private const int ReadNonBlocking = 1; // AudioRecord.READ_NON_BLOCKING

    internal static async Task RunAsync(MediaProjection projection, int ownUid, Func<byte[], Task> send, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int minimum = AudioRecord.GetMinBufferSize(SampleRate, ChannelIn.Stereo, Encoding.Pcm16bit);
        if (minimum <= 0) throw new InvalidOperationException("Android no admite el formato de audio de la pantalla.");

        using var captureBuilder = new AudioPlaybackCaptureConfiguration.Builder(projection);
        // Exclude playback from QuicNet, including shared audio received in its WebView.
        using var capture = captureBuilder.AddMatchingUsage(AudioUsageKind.Media)!.AddMatchingUsage(AudioUsageKind.Game)!
            .AddMatchingUsage(AudioUsageKind.Unknown)!.ExcludeUid(ownUid)!.Build()!;
        using var formatBuilder = new AudioFormat.Builder();
        // The binding takes ChannelOut, while AudioRecord needs the input channel mask.
        using var format = formatBuilder.SetSampleRate(SampleRate)!.SetChannelMask((ChannelOut)ChannelIn.Stereo)!.SetEncoding(Encoding.Pcm16bit)!.Build()!;
        using var recordBuilder = new AudioRecord.Builder();
        using var recorder = recordBuilder.SetAudioPlaybackCaptureConfig(capture)!.SetAudioFormat(format)!
            .SetBufferSizeInBytes(Math.Max(minimum, FrameBytes * 4))!.Build()
            ?? throw new InvalidOperationException("Android no pudo crear la captura de audio.");
        try
        {
            if (recorder.State != State.Initialized) throw new InvalidOperationException("Android no pudo preparar la captura de audio.");
            recorder.StartRecording();
            if (recorder.RecordingState != RecordState.Recording) throw new InvalidOperationException("Android no pudo iniciar la captura de audio.");

            using var senderStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
            {
                SingleWriter = true, SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
            }, static _ => QueueDrops.Add(1));
            var sender = SendAsync(packets.Reader, send, senderStop.Token);
            var frame = new short[FrameSamples];
            int filled = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (sender.IsFaulted) await sender.ConfigureAwait(false);
                    int count = recorder.Read(frame, filled, frame.Length - filled, ReadNonBlocking);
                    if (count < 0) throw new IOException($"Android dejó de entregar audio ({count}).");
                    if (count == 0) { await Task.Delay(5, ct).ConfigureAwait(false); continue; }
                    filled += count;
                    if (filled != frame.Length) continue;
                    var packet = new byte[FrameBytes];
                    Buffer.BlockCopy(frame, 0, packet, 0, packet.Length);
                    packets.Writer.TryWrite(packet);
                    filled = 0;
                }
            }
            finally
            {
                senderStop.Cancel();
                packets.Writer.TryComplete();
                await sender.ConfigureAwait(false);
            }
        }
        finally
        {
            try { if (recorder.RecordingState == RecordState.Recording) recorder.Stop(); }
            finally { recorder.Release(); }
        }
    }

    private static async Task SendAsync(ChannelReader<byte[]> packets, Func<byte[], Task> send, CancellationToken ct)
    {
        try
        {
            await foreach (byte[] packet in packets.ReadAllAsync(ct).ConfigureAwait(false))
                await send(packet).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
