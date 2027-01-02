// Stereo sound that is not a voice, such as what another computer is playing: its own buffer and volume, mixed with the
// voices in the same output.
using System.Collections.Concurrent;
using QuicPunch.Helpers;

namespace QuicPunch.Audio;

public sealed partial class NativeAudioService
{
    private sealed class Sound
    {
        public readonly StereoPlayoutBuffer Buffer = new();
        public volatile float Volume = 1;
        // Nothing has arrived yet, or it has ended: it must not keep the output busy.
        public volatile bool Playing;
    }

    private readonly ConcurrentDictionary<Guid, Sound> _sounds = new();

    /// <param name="pcm">Interleaved stereo PCM16 at 48 kHz.</param>
    internal void EnqueueSound(Guid source, ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length < 4) return;
        var sound = _sounds.GetOrAdd(source, static _ => new());
        sound.Buffer.Push(pcm);
        sound.Playing = true;
    }

    /// <summary>Forgets what is waiting and keeps the volume.</summary>
    internal void StopSound(Guid source)
    {
        if (!_sounds.TryGetValue(source, out var sound)) return;
        sound.Playing = false;
        sound.Buffer.Reset();
    }

    internal void RemoveSound(Guid source) => _sounds.TryRemove(source, out _);

    internal float GetSoundVolume(Guid source) => _sounds.TryGetValue(source, out var sound) ? sound.Volume : 1;
    internal void SetSoundVolume(Guid source, float volume) =>
        _sounds.GetOrAdd(source, static _ => new()).Volume = Math.Clamp(volume, 0f, 2f);

    private bool MixSounds(int[] accumulator, int channels, short[] frame)
    {
        bool any = false;
        foreach (var sound in _sounds.Values)
        {
            if (!sound.Playing) continue;
            any = true;
            // Read it also while deafened, so that it does not come back late.
            sound.Buffer.Read(frame);
            if (_isDeafened) continue;
            float volume = sound.Volume * _masterVolume;
            if (channels == 2)
                for (int i = 0; i < accumulator.Length; i++) accumulator[i] += (int)(frame[i] * volume);
            else
                for (int i = 0; i < accumulator.Length; i++) accumulator[i] += (int)((frame[i * 2] + frame[i * 2 + 1]) * volume / 2);
        }
        return any;
    }

    private void PlayMono(short[] samples)
    {
        if (_backend.PlaybackChannels == 1) { _backend.PlaySamples(samples); return; }
        var stereo = new short[samples.Length * 2];
        for (int i = 0; i < stereo.Length; i++) stereo[i] = samples[i / 2];
        _backend.PlaySamples(stereo);
    }
}
