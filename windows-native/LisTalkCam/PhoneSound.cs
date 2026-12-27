namespace LisTalkCam;

/// <summary>Between 48 kHz, at which this PC handles every sound, and the rate on one phone's link, which is
/// [factor] times lower on a poor network. The twin of RateStep.kt. One per direction: it remembers the end of
/// the last block, so blocks join without a click. Adds less than 1 ms.</summary>
public sealed class RateStep
{
    public int Factor { get; }
    private readonly float[] _h, _past;
    private float[] _line = [];

    public RateStep(int factor)
    {
        Factor = factor;
        int taps = 24 * factor + 1;
        _h = new float[taps]; _past = new float[taps - 1];
        double mid = (taps - 1) / 2.0, sum = 0;
        var w = new double[taps];
        for (int i = 0; i < taps; i++)
        {
            double x = (i - mid) / factor * 0.9, s = x == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
            sum += w[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (taps - 1)));
        }
        for (int i = 0; i < taps; i++) _h[i] = (float)(w[i] / sum);
    }

    /// <summary>The end of the last block, and room for [n] new samples after it.</summary>
    private Span<float> Join(int n)
    {
        if (_line.Length < _past.Length + n) _line = new float[_past.Length + n];
        _past.CopyTo(_line, 0);
        var fresh = _line.AsSpan(_past.Length, n);
        fresh.Clear();
        return fresh;
    }
    private void Remember(int n) => _line.AsSpan(n, _past.Length).CopyTo(_past);
    private static short Pcm(float v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);

    /// <summary>Every [factor] samples become one.</summary>
    public short[] Down(short[] x)
    {
        if (Factor == 1) return x;
        var fresh = Join(x.Length);
        for (int i = 0; i < x.Length; i++) fresh[i] = x[i];
        var y = new short[x.Length / Factor];
        for (int n = 0; n < y.Length; n++)
        {
            float s = 0;
            for (int i = 0, o = n * Factor + Factor - 1; i < _h.Length; i++) s += _h[i] * _line[o + i];
            y[n] = Pcm(s);
        }
        Remember(x.Length);
        return y;
    }

    /// <summary>Every sample becomes [factor].</summary>
    public short[] Up(short[] x)
    {
        if (Factor == 1) return x;
        var y = new short[x.Length * Factor];
        var fresh = Join(y.Length);
        for (int i = 0; i < x.Length; i++) fresh[i * Factor] = x[i] * Factor;
        for (int n = 0; n < y.Length; n++)
        {
            // Only one tap in [factor] meets a sample, the rest meet the zeros between them.
            float s = 0;
            for (int i = (Factor - n % Factor) % Factor; i < _h.Length; i += Factor) s += _h[i] * _line[n + i];
            y[n] = Pcm(s);
        }
        Remember(y.Length);
        return y;
    }
}

/// <summary>One phone's sound on its way through this PC, in blocks of 10 ms at 48 kHz.</summary>
public sealed class PhoneSound
{
    public const int Rate = 48000, Block = Rate / 100;

    private RateStep _up = new(1), _down = new(1);
    private volatile EchoRemoval? _echo;
    private readonly object _others = new();
    private object? _playedBy;
    private long _playedMs;

    /// <summary>The last block of its microphone, for the mix.</summary>
    internal readonly short[] Mic = new short[Block];
    internal bool Heard;
    internal float Power, Share;

    /// <summary>The next 10 ms of its microphone, or null when nothing has arrived. Returns how loud they are, 0 to 1.</summary>
    public double Receive(byte[]? pcm, long nowMs)
    {
        // The length tells the rate, so a change on the way needs no agreement about the moment.
        int factor = pcm?.Length switch { Block * 2 => 1, Block => 2, Block * 2 / 3 => 3, _ => 0 };
        Heard = factor != 0;
        if (Heard)
        {
            if (_up.Factor != factor) _up = new RateStep(factor);
            var x = new short[Block / factor];
            Buffer.BlockCopy(pcm!, 0, x, 0, pcm!.Length);
            _up.Up(x).CopyTo(Mic, 0);
        }
        else Array.Clear(Mic);
        // It counts samples, so the gaps have to go through it as well.
        if (_echo is { } echo) { echo.Clean(Mic, nowMs); Heard = true; }
        double sum = 0;
        foreach (short s in Mic) sum += (double)s * s;
        return Math.Sqrt(sum / Block) / 32768;
    }

    /// <summary>10 ms of this PC's sound the way this phone gets them.</summary>
    public byte[] ForPhone(short[] block, int rateHz)
    {
        int factor = Rate / rateHz;
        if (_down.Factor != factor) _down = new RateStep(factor);
        var x = _down.Down(block);
        var pcm = new byte[x.Length * 2];
        Buffer.BlockCopy(x, 0, pcm, 0, pcm.Length);
        return pcm;
    }

    /// <summary>Another phone plays this block, and this one may hear it. A phone removes only its own loudspeaker;
    /// the others are removed here. As long as no other phone plays, its sound passes this PC untouched.</summary>
    /// <param name="from">Where the block was recorded. Two different sounds at once cannot be told apart, so the first one counts.</param>
    public void OthersPlay(short[] block, object from, long nowMs)
    {
        lock (_others) // two devices record at the same time
        {
            if (!ReferenceEquals(_playedBy, from) && nowMs - _playedMs < 1000) return;
            _playedBy = from; _playedMs = nowMs;
            (_echo ??= new EchoRemoval()).Played(block, nowMs);
        }
    }
}

/// <summary>Several phones into one microphone. Phones in the same room hear the same voice, one a little later than
/// the other, and simply added up that sounds hollow. So each counts as much as its share of the loudness: whoever
/// is spoken to is heard, the others step back. A single phone passes unchanged.</summary>
public static class MicMix
{
    public static void Mix(IReadOnlyList<PhoneSound> phones, short[] mix)
    {
        const int n = PhoneSound.Block;
        float all = 0;
        foreach (var p in phones)
        {
            float e = 0;
            if (p.Heard) foreach (short s in p.Mic) e += (float)s * s;
            all += p.Power = Math.Max(e / n, p.Power * 0.85f); // quick to come, slower to go
        }
        Span<float> sum = stackalloc float[n];
        sum.Clear();
        foreach (var p in phones)
        {
            float from = p.Share, to = phones.Count == 1 ? 1 : all > 0 ? p.Power / all : from;
            p.Share = to;
            if (!p.Heard) continue;
            for (int i = 0; i < n; i++) sum[i] += p.Mic[i] * (from + (to - from) * (i + 1) / n);
        }
        for (int i = 0; i < n; i++) mix[i] = (short)Math.Clamp(MathF.Round(sum[i]), short.MinValue, short.MaxValue);
    }
}
