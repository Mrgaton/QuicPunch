namespace QuicNet.Notifications;

public static class NotificationAudio
{
    public const int OutgoingCallToneDurationMs = 700;

    // A soft mallet with short, detuned partials and a fading resonant tail.
    private static double Note(double t, double hz, double duration)
    {
        if (t <= 0 || t >= duration) return 0;
        double phase = Math.Tau * hz * t;
        double envelope = Math.Min(1, t / .018) * Math.Min(1, (duration - t) / .07) * Math.Exp(-1.6 * t);
        return envelope * (Math.Sin(phase) + .28 * Math.Sin(phase * 2.003) * Math.Exp(-4 * t)
            + .12 * Math.Sin(phase * 3.97) * Math.Exp(-9 * t) + .15 * Math.Sin(phase * 1.005));
    }

    public static byte[] OutgoingCallTone()
    {
        const int rate = 22050, samples = rate * OutgoingCallToneDurationMs / 1000;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(36 + samples * 2); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate);
        writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(samples * 2);
        for (int i = 0; i < samples; i++)
        {
            double time = (double)i / rate;
            var sound = Note(time, 293.66, .55) + .72 * Note(time - .13, 440, .55) + .34 * Note(time - .26, 554.37, .42);
            writer.Write((short)(3900 * sound));
        }
        return stream.ToArray();
    }

    public static byte[] Ringtone(int volume)
    {
        const int rate = 22050, samples = rate * 13 / 10;
        using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(36 + samples * 2); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate);
        writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(samples * 2);
        for (int i = 0; i < samples; i++)
        {
            double time = (double)i / rate;
            double t = time < .68 ? time : time - .68;
            var chime = Note(t, 523.25, .48) + .7 * Note(t - .105, 659.25, .37)
                + .6 * Note(t - .21, time < .68 ? 783.99 : 880, .27);
            writer.Write((short)(Math.Tanh(chime * .88) * 19100 * Math.Clamp(volume, 0, 100) / 100));
        }
        return stream.ToArray();
    }

    public static byte[] Wave(string tone, int volume, string category = "system")
    {
        const int rate = 22050;
        int pulses = category is "messages" or "files" or "screen" ? 2 : 1;
        int samples = pulses == 2 ? rate * 3 / 5 : rate / 3;
        using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(36 + samples * 2); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate);
        writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(samples * 2);
        double frequency = tone == "bell" ? 880 : tone == "digital" ? 1100 : 660;
        for (int i = 0; i < samples; i++)
        {
            double time = (double)i / rate;
            bool second = pulses == 2 && time >= 0.28;
            double local = second ? time - 0.28 : time;
            double pitch = second ? category == "files" ? 1.5 : category == "screen" ? 0.75 : 1.25 : 1;
            double envelope = pulses == 2 && !second && time > 0.22 ? 0 : Math.Min(1, local * 100) * Math.Exp(-local * 12);
            writer.Write((short)(Math.Sin(2 * Math.PI * frequency * pitch * local) * envelope * 12000 * Math.Clamp(volume, 0, 100) / 100));
        }
        return stream.ToArray();
    }
}
