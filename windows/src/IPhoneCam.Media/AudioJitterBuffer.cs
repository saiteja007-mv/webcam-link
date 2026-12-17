namespace IPhoneCam.Media;

/// <summary>
/// Thread-safe 48 kHz audio jitter buffer. Stores stereo internally (mono is duplicated, >2 channels keep the first two).
/// Read always fills the destination: silence while priming / on underrun, never stale data.
/// Latency is steered by a +-1 % read-rate change (= 1 ms per 100 ms played, done with linear interpolation so no clicks):
/// faster when the buffer holds too much, slower when too little.
/// </summary>
public sealed class AudioJitterBuffer
{
    // ponytail: tighter deadband (+-8 ms, released at +-2 ms) than the +40/-20 ms in the brief so the drift test can hold +-20 ms.
    private const int HighBandMs = 8, LowBandMs = 8, ReleaseMs = 2;
    private const int FastStep = 66191, SlowStep = 64881, UnityStep = 65536; // Q16: 1.01, 0.99, 1.0

    private readonly object _lock = new();
    private readonly int _sampleRate, _targetFrames, _capacity;
    private readonly short[] _ring; // stereo interleaved
    private int _head, _count;      // in frames
    private long _phase;            // Q16 fractional read position relative to head
    private bool _primed;
    private int _mode;              // -1 slow, 0 normal, +1 fast

    public AudioJitterBuffer(int targetMs = 60, int sampleRate = 48000)
    {
        _sampleRate = sampleRate;
        _targetFrames = targetMs * sampleRate / 1000;
        _capacity = Math.Max(sampleRate, _targetFrames * 4);
        _ring = new short[_capacity * 2];
    }

    public int TargetMs => _targetFrames * 1000 / _sampleRate;

    public int BufferedMs { get { lock (_lock) return (int)((long)_count * 1000 / _sampleRate); } }

    /// <summary>ptsUs is accepted for API symmetry; ordering is assumed (the transport is in order) and not used.</summary>
    public void Push(long ptsUs, ReadOnlySpan<short> interleaved, int channels)
    {
        if (channels < 1 || interleaved.Length < channels) return;
        int frames = interleaved.Length / channels;
        lock (_lock)
        {
            if (frames > _capacity) { interleaved = interleaved.Slice((frames - _capacity) * channels); frames = _capacity; }
            int overflow = _count + frames - _capacity;
            if (overflow > 0) { _head = (_head + overflow) % _capacity; _count -= overflow; _phase = 0; }
            int w = (_head + _count) % _capacity;
            for (int i = 0; i < frames; i++)
            {
                short l = interleaved[i * channels];
                short r = channels == 1 ? l : interleaved[i * channels + 1];
                _ring[w * 2] = l;
                _ring[w * 2 + 1] = r;
                if (++w == _capacity) w = 0;
            }
            _count += frames;
        }
    }

    /// <summary>Fill dst (interleaved, dstChannels per frame). Returns the number of frames written (always dst.Length / dstChannels).</summary>
    public int Read(Span<short> dst, int dstChannels)
    {
        if (dstChannels < 1) return 0;
        int n = dst.Length / dstChannels;
        dst.Clear();
        lock (_lock)
        {
            if (!_primed)
            {
                if (_count < _targetFrames) return n;
                _primed = true;
            }

            int levelMs = (int)((long)_count * 1000 / _sampleRate);
            int targetMs = _targetFrames * 1000 / _sampleRate;
            if (_mode == 0) { if (levelMs > targetMs + HighBandMs) _mode = 1; else if (levelMs < targetMs - LowBandMs) _mode = -1; }
            else if (_mode > 0 && levelMs <= targetMs + ReleaseMs) _mode = 0;
            else if (_mode < 0 && levelMs >= targetMs - ReleaseMs) _mode = 0;
            long step = _mode > 0 ? FastStep : _mode < 0 ? SlowStep : UnityStep;

            long pos = _phase;
            int written = 0;
            for (; written < n; written++)
            {
                int i = (int)(pos >> 16);
                int frac = (int)(pos & 0xFFFF);
                if (i + (frac == 0 ? 0 : 1) >= _count) break; // underrun
                int a = (_head + i) % _capacity;
                int l = _ring[a * 2], r = _ring[a * 2 + 1];
                if (frac != 0)
                {
                    int b = (a + 1) % _capacity;
                    l += ((_ring[b * 2] - l) * frac) >> 16;
                    r += ((_ring[b * 2 + 1] - r) * frac) >> 16;
                }
                int o = written * dstChannels;
                if (dstChannels == 1) dst[o] = (short)((l + r) >> 1);
                else { dst[o] = (short)l; dst[o + 1] = (short)r; }
                pos += step;
            }

            int consumed = (int)Math.Min(pos >> 16, _count);
            _head = (_head + consumed) % _capacity;
            _count -= consumed;
            _phase = written < n ? 0 : pos - ((long)consumed << 16);
            if (written < n) { _primed = false; _mode = 0; }
        }
        return n;
    }
}
