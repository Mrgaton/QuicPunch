using System.Buffers.Binary;

namespace QuicNet.Notifications;

/// <summary>
/// The sounds of QuicNet: recordings of the Android project, one per kind of notice (see Sounds/NOTICE.txt).
/// Android's channels use the same files as resources.
/// </summary>
public static class NotificationAudio
{
    private const int Header = 44;

    public static int RingtoneDurationMs { get; } = DurationMs(Read("calls"));
    public static int OutgoingCallToneDurationMs { get; } = DurationMs(Read("outgoing"));

    public static byte[] OutgoingCallTone() => Read("outgoing");

    public static byte[] Ringtone(int volume) => WithVolume(Read("calls"), volume);

    /// <param name="tone">"soft" gives each kind of notice its own sound. The others use a single one for everything.</param>
    public static byte[] Wave(string tone, int volume, string category = "system") => WithVolume(Read(tone switch
    {
        "bell" => "rhea",
        "digital" => "carme",
        _ => category is "messages" or "files" or "screen" ? category : "system"
    }), volume);

    internal static int DurationMs(byte[] wave) =>
        (int)((wave.Length - Header) * 1000L / BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(28)));

    private static byte[] Read(string name)
    {
        using var stream = typeof(NotificationAudio).Assembly.GetManifestResourceStream($"QuicNet.Sounds.{name}.wav")
            ?? throw new InvalidOperationException("Missing sound: " + name);
        var wave = new byte[stream.Length];
        stream.ReadExactly(wave);
        return wave;
    }

    private static byte[] WithVolume(byte[] wave, int volume)
    {
        volume = Math.Clamp(volume, 0, 100);
        for (int at = Header; at + 1 < wave.Length; at += 2)
        {
            var sample = wave.AsSpan(at, 2);
            BinaryPrimitives.WriteInt16LittleEndian(sample, (short)(BinaryPrimitives.ReadInt16LittleEndian(sample) * volume / 100));
        }
        return wave;
    }
}
