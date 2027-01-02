// Continuous playout of stereo sound that arrives in packets. It is the same method as the page uses for the sound of a
// screen (wwwroot/screen-audio-buffer.js): a short reserve, tiny speed corrections and fades where the sound is cut.
using System.Buffers.Binary;

namespace QuicPunch.Audio;

internal sealed class StereoPlayoutBuffer
{
    private const int SamplesPerMs = 48, FadeFrames = 5 * SamplesPerMs;
    private const int TargetFrames = 80 * SamplesPerMs, MaximumFrames = TargetFrames + 160 * SamplesPerMs, Capacity = MaximumFrames * 2;
    private readonly object _gate = new();
    private readonly short[] _samples = new short[Capacity * 2];
    private double _read, _drift;
    private long _write;
    private bool _playing;
    private int _tail, _transition;
    private float _lastLeft, _lastRight, _fromLeft, _fromRight;

    internal double BufferedMs { get { lock (_gate) return Buffered / SamplesPerMs; } }
    private double Buffered => Math.Max(0, _write - _read);

    internal void Push(ReadOnlySpan<byte> pcm)
    {
        lock (_gate)
        {
            int frames = pcm.Length / 4, skipped = Math.Max(0, frames - MaximumFrames);
            for (int i = skipped; i < frames; i++)
            {
                int to = (int)(_write++ % Capacity) * 2;
                _samples[to] = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 4)..]);
                _samples[to + 1] = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 4 + 2)..]);
            }
            if (skipped == 0 && Buffered <= MaximumFrames) return;
            // Sound that waited too long is skipped instead of being heard late from then on.
            _read = _write - TargetFrames;
            FadeFromLast();
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _read = _write = 0; _drift = 0;
            End();
        }
    }

    /// <summary>Fills interleaved stereo; silence while there is nothing to play.</summary>
    internal void Read(short[] output)
    {
        lock (_gate)
        {
            if (!_playing && Buffered >= TargetFrames) { _playing = true; _tail = 0; FadeFromLast(); }
            // Two clocks never run at the same speed. Below 0.2 % the correction cannot be heard.
            double correction = Math.Clamp((Buffered - TargetFrames) / 48_000 * .02, -.002, .002);
            _drift += (correction - _drift) * .005;
            double step = 1 + _drift;
            for (int i = 0; i + 1 < output.Length; i += 2)
            {
                if (_playing && Buffered < 2) { _read = _write; End(); }
                if (_playing)
                {
                    long index = (long)_read;
                    float fraction = (float)(_read - index), mix = _transition > 0 ? 1 - _transition-- / (float)FadeFrames : 1;
                    int from = (int)(index % Capacity) * 2, to = (int)((index + 1) % Capacity) * 2;
                    float left = _samples[from] + (_samples[to] - _samples[from]) * fraction;
                    float right = _samples[from + 1] + (_samples[to + 1] - _samples[from + 1]) * fraction;
                    _lastLeft = _fromLeft * (1 - mix) + left * mix;
                    _lastRight = _fromRight * (1 - mix) + right * mix;
                    _read += step;
                }
                else
                {
                    float level = _tail > 0 ? --_tail / (float)FadeFrames : 0;
                    _lastLeft = _fromLeft * level; _lastRight = _fromRight * level;
                }
                output[i] = (short)_lastLeft; output[i + 1] = (short)_lastRight;
            }
        }
    }

    private void FadeFromLast() { _fromLeft = _lastLeft; _fromRight = _lastRight; _transition = FadeFrames; }
    private void End() { _playing = false; _fromLeft = _lastLeft; _fromRight = _lastRight; _tail = FadeFrames; _transition = 0; }
}
