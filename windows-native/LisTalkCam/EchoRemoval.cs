namespace LisTalkCam;

// The twin of EchoCanceller.kt and EchoProcessor.kt, which take a phone's own loudspeaker out of its microphone.
// Here the same is done with the loudspeakers of the other phones in the room. Change one, change the other.

/// <summary>FFT of real signals; [size] is a power of two. Owns its scratch space, so one per thread.</summary>
internal sealed class RealFft
{
    private readonly int _half;
    private readonly float[] _twR, _twI, _unR, _unI, _zr, _zi;
    private readonly int[] _rev;

    public RealFft(int size)
    {
        _half = size / 2;
        _twR = new float[_half]; _twI = new float[_half]; _unR = new float[_half]; _unI = new float[_half];
        _zr = new float[_half]; _zi = new float[_half]; _rev = new int[_half];
        for (int i = 0; i < _half; i++)
        {
            _twR[i] = (float)Math.Cos(2 * Math.PI * i / _half); _twI[i] = -(float)Math.Sin(2 * Math.PI * i / _half);
            _unR[i] = (float)Math.Cos(2 * Math.PI * i / size); _unI[i] = (float)Math.Sin(2 * Math.PI * i / size);
            for (int bit = 1, r = _half >> 1; bit < _half; bit <<= 1, r >>= 1) if ((i & bit) != 0) _rev[i] |= r;
        }
    }

    private void Run()
    {
        float[] re = _zr, im = _zi; int n = _half;
        for (int i = 0; i < n; i += 2)
        {
            float ar = re[i], ai = im[i], br = re[i + 1], bi = im[i + 1];
            re[i] = ar + br; im[i] = ai + bi; re[i + 1] = ar - br; im[i + 1] = ai - bi;
        }
        for (int len = 4; len <= n; len <<= 1)
        {
            int h = len >> 1, step = n / len;
            for (int s = 0; s < n; s += len)
                for (int j = s, t = 0; j < s + h; j++, t += step)
                {
                    float wr = _twR[t], wi = _twI[t]; int k = j + h;
                    float xr = re[k] * wr - im[k] * wi, xi = re[k] * wi + im[k] * wr;
                    re[k] = re[j] - xr; im[k] = im[j] - xi;
                    re[j] += xr; im[j] += xi;
                }
        }
    }

    /// <summary>Bins 0..size/2 of [x] into [re], [im].</summary>
    public void Forward(float[] x, float[] re, float[] im)
    {
        for (int i = 0; i < _half; i++) { int r = _rev[i]; _zr[r] = x[2 * i]; _zi[r] = x[2 * i + 1]; }
        Run();
        re[0] = _zr[0] + _zi[0]; im[0] = 0;
        re[_half] = _zr[0] - _zi[0]; im[_half] = 0;
        for (int k = 1; k < _half; k++)
        {
            int m = _half - k;
            float er = 0.5f * (_zr[k] + _zr[m]), ei = 0.5f * (_zi[k] - _zi[m]);
            float or = 0.5f * (_zi[k] + _zi[m]), oi = 0.5f * (_zr[m] - _zr[k]);
            float c = _unR[k], s = _unI[k];
            re[k] = er + or * c + oi * s;
            im[k] = ei + oi * c - or * s;
        }
    }

    /// <summary>The exact inverse of Forward.</summary>
    public void Inverse(float[] re, float[] im, float[] x)
    {
        for (int k = 0; k < _half; k++)
        {
            int m = _half - k;
            float er = 0.5f * (re[k] + re[m]), ei = 0.5f * (im[k] - im[m]);
            float dr = 0.5f * (re[k] - re[m]), di = 0.5f * (im[k] + im[m]);
            float c = _unR[k], s = _unI[k];
            int r = _rev[k];
            _zr[r] = er - (dr * s + di * c);
            _zi[r] = -(ei + dr * c - di * s);
        }
        Run();
        float g = 1f / _half;
        for (int i = 0; i < _half; i++) { x[2 * i] = _zr[i] * g; x[2 * i + 1] = -_zi[i] * g; }
    }
}

/// <summary>The recent past of a sound, addressed by how many samples came before. Unknown samples read as 0.</summary>
internal sealed class Timeline(int capacity)
{
    private readonly float[] _ring = new float[capacity];
    private long _total;
    public long Total => Volatile.Read(ref _total);

    public void Push(float[] x, int n)
    {
        lock (_ring)
        {
            int p = (int)(_total % capacity);
            for (int i = 0; i < n; i++) { _ring[p] = x[i]; if (++p == capacity) p = 0; }
            _total += n;
        }
    }

    /// <summary>[n] samples up to (not including) [end] into [to] from [at].</summary>
    public void Read(long end, float[] to, int n, int at = 0)
    {
        lock (_ring)
        {
            long oldest = Math.Max(0, _total - capacity);
            for (int i = 0; i < n; i++)
            {
                long t = end - n + i;
                to[at + i] = t < oldest || t >= _total ? 0 : _ring[t % capacity];
            }
        }
    }
}

/// <summary>
/// Finds how long a sound takes from here to the other phone's loudspeaker, through the air and back
/// in this phone's microphone. Both streams are counted in samples, so the answer does not depend on when
/// a thread happened to run. It is the peak of the whitened cross-correlation at 8 kHz, averaged over about
/// half a second, and it goes on being checked: a buffer that ran dry moves it.
/// </summary>
internal sealed class EchoDelay
{
    private const int Step = PhoneSound.Rate / 8000, Size = 8192, Bins = Size / 2 + 1;
    private const int Span = 4096; // microphone samples compared at once, and the range of delays searched
    private const int Ahead = 320; // 40 ms: the loudspeaker may be ahead of the count
    private readonly Timeline _ref = new(1 << 15), _mic = new(1 << 14);
    private readonly RealFft _fft = new(Size);
    private readonly float[] _a = new float[Size], _b = new float[Size], _ar = new float[Bins], _ai = new float[Bins],
        _br = new float[Bins], _bi = new float[Bins], _sr = new float[Bins], _si = new float[Bins];
    private readonly float[] _refThin = new float[PhoneSound.Block / Step], _micThin = new float[PhoneSound.Block / Step];
    private long _base = long.MinValue, _candidate;
    private int _seen, _misses;

    /// <summary>A sample played as number n is heard as microphone sample n + Offset.</summary>
    public long Offset { get; private set; }
    public bool Known { get; private set; }
    /// <summary>Measured, not just assumed.</summary>
    public bool Sure { get; private set; }

    private static void Thin(float[] x, float[] to)
    {
        for (int i = 0; i < to.Length; i++) { float s = 0; for (int j = 0; j < Step; j++) s += x[i * Step + j]; to[i] = s / Step; }
    }
    public void Played(float[] x) { Thin(x, _refThin); _ref.Push(_refThin, _refThin.Length); }
    public void Heard(float[] x) { Thin(x, _micThin); _mic.Push(_micThin, _micThin.Length); }

    /// <summary>Until it is measured, take it to be this.</summary>
    public void Assume(long offset) { Offset = offset; Known = true; Sure = false; }
    /// <summary>Start over. The last answer stands until there is a better one.</summary>
    public void Forget() { Sure = false; _base = long.MinValue; Array.Clear(_sr); Array.Clear(_si); _seen = _misses = 0; }

    /// <summary>Look again. Returns by how much Offset moved, 0 if it did not.</summary>
    /// <param name="fit">How well the filter does with the present answer, in dB.</param>
    public long Update(float fit)
    {
        long now = _mic.Total - _ref.Total;
        if (_base == long.MinValue || Math.Abs(_base + Ahead - now) > 800) { Forget(); _base = now - Ahead; }
        _mic.Read(_mic.Total, _a, Span, Size - Span);
        Array.Clear(_a, 0, Size - Span);
        _ref.Read(_mic.Total - _base, _b, Size);
        float ea = 0, eb = 0;
        for (int i = Size - Span; i < Size; i++) ea += _a[i] * _a[i];
        for (int i = Size - Span - 1200; i < Size; i++) eb += _b[i] * _b[i];
        if (eb / Span < 1e-7f || ea / Span < 1e-9f) return 0; // -70 dBFS: nothing plays, or a dead microphone
        _fft.Forward(_a, _ar, _ai); _fft.Forward(_b, _br, _bi);
        for (int k = 200 * Size / 8000; k < 3600 * Size / 8000; k++)
        {
            float cr = _ar[k] * _br[k] + _ai[k] * _bi[k], ci = _ai[k] * _br[k] - _ar[k] * _bi[k];
            float g = 0.25f / (MathF.Sqrt(cr * cr + ci * ci) + 1e-9f);
            _sr[k] = 0.75f * _sr[k] + cr * g; _si[k] = 0.75f * _si[k] + ci * g;
        }
        _fft.Inverse(_sr, _si, _b);
        int best = 0; float top = 0, sum = 0;
        for (int i = 0; i < Span; i++) { float v = Math.Abs(_b[i]); sum += v * v; if (v > top) { top = v; best = i; } }
        float clarity = top / (MathF.Sqrt(sum / Span) + 1e-12f); // about 4 when there is nothing to find
        long found = (_base + best) * Step;
        const int near = 24 * Step; // 3 ms: the filter covers that much by itself
        if (clarity < (Sure ? 7.5f : 10f))
        {
            _seen = 0;
            if (++_misses > 50 && !Sure) Forget();
            return 0;
        }
        _misses = 0;
        if (Sure)
        {
            // Music repeats itself, so another peak alone proves nothing: the present one has to be gone.
            if (Math.Abs(found - Offset) <= near) { _seen = 0; return 0; }
            int at = (int)(Offset / Step - _base); float here = 0;
            for (int i = Math.Max(0, at - 24); i <= Math.Min(Span - 1, at + 24); i++) here = Math.Max(here, Math.Abs(_b[i]));
            if (top < here * (fit > 6 ? 2f : 1.5f)) { _seen = 0; return 0; }
        }
        if (Math.Abs(found - _candidate) <= 2 * Step) _seen++; else { _candidate = found; _seen = 1; }
        if (_seen < (!Sure ? 3 : fit > 6 ? 8 : 4)) return 0;
        long moved = Known ? found - Offset : 0;
        Offset = found; Known = Sure = true; _seen = 0;
        return moved;
    }
}

/// <summary>
/// The way from a loudspeaker to the microphone, room included, modelled by a filter of [partitions] blocks that
/// learns all the time (a frequency-domain Kalman filter: Enzner and Vary 2006). It keeps an uncertainty for every
/// frequency, and takes whatever it cannot explain for the voice in the room. So it learns quickly while only the
/// loudspeaker is heard, and holds still while someone speaks.
/// </summary>
internal sealed class EchoCanceller
{
    private const int Near = 4;
    private const float Keep = 0.9995f, Floor = 1e-6f;
    private readonly int _block, _partitions, _size, _bins;
    private readonly RealFft _fft;
    private readonly float[][] _xr, _xi, _wr, _wi, _doubt;
    private readonly float[] _prior, _t, _sr, _si, _power, _other, _near;
    private int _head, _tidy, _age, _bad;
    private long _last = long.MinValue;
    private float _micAvg, _errAvg;

    /// <summary>Echo the filter may have missed because it has not heard these frequencies long enough, power per bin.</summary>
    public readonly float[] Unsure;
    /// <summary>What the last blocks of the filter still contribute: the start of the reverberation it does not reach.</summary>
    public readonly float[] Late;
    /// <summary>How the reverberation fades from one block to the next (power).</summary>
    public float Fade { get; private set; } = 0.6f;
    /// <summary>How much of the echo the filter removes, in dB, measured while something plays.</summary>
    public float GainDb { get; private set; }

    public EchoCanceller(int block, int partitions)
    {
        _block = block; _partitions = partitions;
        _size = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(2 * block)); _bins = _size / 2 + 1;
        _fft = new RealFft(_size);
        float[][] Blocks() => Enumerable.Range(0, partitions).Select(_ => new float[_bins]).ToArray();
        _xr = Blocks(); _xi = Blocks(); _wr = Blocks(); _wi = Blocks(); _doubt = Blocks();
        // A room answers less and less, so the later blocks start with less to expect.
        _prior = Enumerable.Range(0, partitions).Select(p => (float)Math.Pow(10, -0.2 * p)).ToArray();
        for (int p = 0; p < partitions; p++) Array.Fill(_doubt[p], _prior[p]);
        _t = new float[_size];
        _sr = new float[_bins]; _si = new float[_bins]; _power = new float[_bins]; _other = new float[_bins]; _near = new float[_bins];
        Unsure = new float[_bins]; Late = new float[_bins];
    }

    /// <summary>The filter begins [by] samples later from now on, and what it has learned moves with it.</summary>
    public void Slide(int by)
    {
        var h = new float[_partitions * _block];
        for (int p = 0; p < _partitions; p++) { _fft.Inverse(_wr[p], _wi[p], _t); Array.Copy(_t, 0, h, p * _block, _block); }
        for (int p = 0; p < _partitions; p++)
        {
            Array.Clear(_t);
            for (int i = 0; i < _block; i++) { int k = p * _block + i + by; if (k >= 0 && k < h.Length) _t[i] = h[k]; }
            _fft.Forward(_t, _wr[p], _wi[p]);
        }
    }

    /// <summary>[mic] minus its echo goes to [to], the echo itself to [echo].</summary>
    /// <param name="end">The played sample that is heard, by the shortest way, right after this block.</param>
    public void Process(float[] mic, Timeline played, long end, float[] to, float[] echo)
    {
        if (end == _last + _block)
        {
            _head = (_head + _partitions - 1) % _partitions;
            played.Read(end, _t, _size); _fft.Forward(_t, _xr[_head], _xi[_head]);
        }
        else for (int p = 0; p < _partitions; p++) // the delay moved: line the past up again
        {
            played.Read(end - (long)p * _block, _t, _size);
            int s = (_head + p) % _partitions; _fft.Forward(_t, _xr[s], _xi[s]);
        }
        _last = end > played.Total ? long.MinValue : end; // the player is late: read that part again next time
        Array.Clear(_sr); Array.Clear(_si);
        for (int p = 0; p < _partitions; p++)
        {
            int s = (_head + p) % _partitions; float[] a = _xr[s], b = _xi[s], c = _wr[p], d = _wi[p];
            for (int k = 0; k < _bins; k++) { _sr[k] += a[k] * c[k] - b[k] * d[k]; _si[k] += a[k] * d[k] + b[k] * c[k]; }
        }
        _fft.Inverse(_sr, _si, _t);
        int skip = _size - _block;
        float em = 0, ee = 0, ey = 0;
        for (int i = 0; i < _block; i++)
        {
            float y = _t[skip + i], e = mic[i] - y;
            echo[i] = y; to[i] = e;
            em += mic[i] * mic[i]; ee += e * e; ey += y * y;
        }
        _micAvg += 0.05f * (em - _micAvg); _errAvg += 0.05f * (ee - _errAvg);
        if (ey > 0.1f * em && ey > 1e-7f * _block) GainDb += 0.02f * (Math.Clamp(10 * MathF.Log10((em + 1e-9f) / (ee + 1e-9f)), -10, 60) - GainDb);
        // It may only ever take sound away. Adding some means the way changed a lot.
        if (_errAvg > 1.5f * _micAvg && ey > 1e-7f * _block)
        {
            if (++_bad > 8)
            {
                for (int p = 0; p < _partitions; p++) { Array.Clear(_wr[p]); Array.Clear(_wi[p]); Array.Fill(_doubt[p], _prior[p]); }
                _bad = 0; _errAvg = _micAvg;
            }
        }
        else _bad = 0;
        if (ee > em) Array.Copy(mic, to, _block);

        Array.Clear(_t, 0, skip);
        for (int i = 0; i < _block; i++) _t[skip + i] = mic[i] - echo[i];
        _fft.Forward(_t, _sr, _si);
        Array.Clear(_power);
        for (int p = 0; p < _partitions; p++)
        {
            int s = (_head + p) % _partitions; float[] a = _xr[s], b = _xi[s], d = _doubt[p];
            for (int k = 0; k < _bins; k++) _power[k] += d[k] * (a[k] * a[k] + b[k] * b[k]);
        }
        float part = (float)_block / _size;
        for (int k = 0; k < _bins; k++) Unsure[k] = part * _power[k];
        Array.Clear(Late);
        for (int p = _partitions - 2; p < _partitions; p++)
        {
            int s = (_head + p) % _partitions; float[] a = _xr[s], b = _xi[s], c = _wr[p], d = _wi[p];
            for (int k = 0; k < _bins; k++) Late[k] += 0.5f * part * (a[k] * a[k] + b[k] * b[k]) * (c[k] * c[k] + d[k] * d[k]);
        }
        if (++_age % 50 == 0) MeasureFade();
        // What the filter did not explain, averaged over a few neighbouring frequencies.
        float run = 0;
        for (int k = 0; k < _bins + Near; k++)
        {
            if (k < _bins) run += _sr[k] * _sr[k] + _si[k] * _si[k];
            if (k > 2 * Near) { int o = k - 2 * Near - 1; run -= _sr[o] * _sr[o] + _si[o] * _si[o]; }
            if (k >= Near) _near[k - Near] = Math.Max(run, 0) / (2 * Near + 1);
        }
        for (int k = 0; k < _bins; k++)
        {
            float e = _near[k];
            _other[k] = e > _other[k] ? e : _other[k] + 0.3f * (e - _other[k]);
            float g = 1f / (part * _power[k] + _other[k] + Floor);
            _power[k] = g; _sr[k] *= g; _si[k] *= g;
        }
        for (int p = 0; p < _partitions; p++)
        {
            int s = (_head + p) % _partitions; float[] a = _xr[s], b = _xi[s], c = _wr[p], d = _wi[p], q = _doubt[p];
            for (int k = 0; k < _bins; k++)
            {
                float v = q[k];
                c[k] += v * (a[k] * _sr[k] + b[k] * _si[k]);
                d[k] += v * (a[k] * _si[k] - b[k] * _sr[k]);
                float known = 1 - part * v * _power[k] * (a[k] * a[k] + b[k] * b[k]);
                q[k] = Keep * Math.Max(known, 0) * v + (1 - Keep) * (c[k] * c[k] + d[k] * d[k]);
            }
        }
        // Each block of the filter is [block] long; what leaks beyond is cleared, a few blocks at a time.
        for (int n = 0; n < 4; n++)
        {
            float[] c = _wr[_tidy], d = _wi[_tidy];
            _fft.Inverse(c, d, _t); Array.Clear(_t, _block, _size - _block); _fft.Forward(_t, c, d);
            _tidy = (_tidy + 1) % _partitions;
        }
    }

    /// <summary>The later half of the filter fades like the room does.</summary>
    private void MeasureFade()
    {
        int n = 0; float sx = 0, sy = 0, sxx = 0, sxy = 0;
        int lo = 300 * _size / PhoneSound.Rate, hi = 4000 * _size / PhoneSound.Rate;
        for (int p = _partitions / 4; p < _partitions; p++)
        {
            float e = 1e-12f; float[] c = _wr[p], d = _wi[p];
            for (int k = lo; k < hi; k++) e += c[k] * c[k] + d[k] * d[k];
            float y = MathF.Log(e); n++; sx += p; sy += y; sxx += p * p; sxy += p * y;
        }
        float slope = (n * sxy - sx * sy) / (n * sxx - sx * sx);
        Fade += 0.2f * (Math.Clamp(MathF.Exp(slope), 0.4f, 0.9f) - Fade);
    }
}

/// <summary>
/// The second half of the echo removal. A filter cannot predict the distortion of a small loudspeaker, nor a
/// reverberation longer than itself, so what it leaves over is estimated here and taken away frequency by frequency:
/// a share of the echo in each band and one that grows with the cube of the loudness (both learned from how the
/// remainder rises and falls with the echo), the reverberation after the end of the filter, and whatever the filter
/// is not sure about yet. The gaps are filled with the room's own noise, so the line never sounds dead.
/// </summary>
internal sealed class EchoSuppressor
{
    private static readonly float[] Cos = Enumerable.Range(0, 1024).Select(i => (float)Math.Cos(2 * Math.PI * i / 1024)).ToArray();
    private static readonly int[] Edges = [0, 100, 200, 300, 400, 510, 630, 770, 920, 1080, 1270, 1480, 1720, 2000, 2320, 2700,
        3150, 3700, 4400, 5300, 6400, 7700, 9500, 12000, 15500];
    private readonly int _block, _size, _bins, _from, _to, _bands;
    private readonly RealFft _fft;
    private readonly int[] _edges;
    private readonly float[] _window, _x0, _y0, _t, _carry, _er, _ei, _e2, _yr, _yi, _y2;
    private readonly float[] _near, _tail, _left; // echo that remains at once, later as reverberation, and both
    private readonly float[] _before, _gain, _calm, _low, _noise; // _before: what was kept a block ago
    // Per band: means and (co)variances of the remainder, the echo and the cubed loudness.
    private readonly double[] _mE, _m1, _s11, _s12, _r1, _r2;
    private double _m2, _s22, _loudest = 1e-3;
    private bool _primed;
    private float _kept, _gone;
    private int _hold, _lowAge, _seed = 1;

    /// <summary>Someone in the room is heard, not only the loudspeaker.</summary>
    public bool Voice { get; private set; }

    public EchoSuppressor(int block)
    {
        _block = block; _size = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(2 * block)); _bins = _size / 2 + 1;
        _fft = new RealFft(_size);
        float hz = (float)PhoneSound.Rate / _size;
        _edges = [.. Edges.Select(e => (int)(e / hz)).Where(k => k < _bins - 1).Distinct(), _bins];
        _bands = _edges.Length - 1; _from = (int)(300 / hz); _to = Math.Min(_bins, (int)(5000 / hz));
        _window = Enumerable.Range(0, 2 * block).Select(i => (float)Math.Sin(Math.PI * (i + 0.5) / (2 * block))).ToArray();
        _x0 = new float[block]; _y0 = new float[block]; _carry = new float[block]; _t = new float[_size];
        float[] Bin() => new float[_bins]; double[] Band() => new double[_bands];
        _er = Bin(); _ei = Bin(); _e2 = Bin(); _yr = Bin(); _yi = Bin(); _y2 = Bin(); _near = Bin(); _tail = Bin(); _left = Bin();
        _before = Bin(); _gain = Bin(); _calm = Bin(); _low = Bin(); _noise = Bin(); Array.Fill(_low, 1f);
        _mE = Band(); _m1 = Band(); _s11 = Band(); _s12 = Band(); _r1 = Band(); _r2 = Band();
    }

    private void Load(float[] prev, float[] cur, float[] re, float[] im, float[] power)
    {
        for (int i = 0; i < _block; i++) { _t[i] = prev[i] * _window[i]; _t[_block + i] = cur[i] * _window[_block + i]; }
        Array.Clear(_t, 2 * _block, _size - 2 * _block);
        _fft.Forward(_t, re, im);
        for (int k = 0; k < _bins; k++) power[k] = re[k] * re[k] + im[k] * im[k];
        Array.Copy(cur, prev, _block);
    }

    /// <summary>[x], one block after the filter, becomes the cleaned sound one block (10 ms) late.</summary>
    /// <param name="echo">What the filter took out of it.</param>
    public void Process(float[] x, float[] echo, EchoCanceller? filter)
    {
        Load(_x0, x, _er, _ei, _e2); Load(_y0, echo, _yr, _yi, _y2);
        float y = 0; for (int k = _from; k < _to; k++) y += _y2[k];
        bool playing = filter is not null && y > 1e-6f;
        Learn(Math.Sqrt(y / (_to - _from)));
        float unsureBy = Voice ? 0.3f : 1, fade = filter?.Fade ?? 0;
        float e = 0, l = 0, q = 0;
        for (int k = 0; k < _bins; k++)
        {
            if (filter is not null)
            {
                _tail[k] = fade * (_tail[k] + filter.Late[k]);
                _left[k] = _near[k] + unsureBy * filter.Unsure[k] + _tail[k];
            }
            else _left[k] = 0;
            _calm[k] += 0.6f * (_e2[k] - _calm[k]);
            if (_calm[k] < _low[k]) _low[k] = _calm[k];
            if (k >= _from && k < _to) { e += _e2[k]; l += _left[k]; q += _noise[k]; }
        }
        // The quietest each frequency has been for a second or so is the room itself.
        if (++_lowAge >= 100)
        {
            for (int k = 0; k < _bins; k++)
            {
                _noise[k] = _noise[k] == 0 ? 2 * _low[k] : _noise[k] + 0.5f * (2 * _low[k] - _noise[k]);
                _low[k] = _calm[k];
            }
            _lowAge = 0;
        }
        _kept += 0.35f * (e - _kept); _gone += 0.35f * (l - _gone);
        _hold = _kept > 3 * _gone + 3 * q ? Math.Min(_hold + 2, 20) : Math.Max(_hold - 1, 0);
        Voice = _hold > 4;

        float over = Voice ? 1.5f : 6, floor = Voice ? 0.1f : 0.003f;
        for (int b = 0; b < _bands; b++)
        {
            float whole = 1;
            if (!Voice)
            {
                float a = 0, c = 0;
                for (int k = _edges[b]; k < _edges[b + 1]; k++) { a += _e2[k]; c += _left[k]; }
                whole = Math.Clamp(1 - over * c / (a + 1e-12f), 0, 1);
            }
            for (int k = _edges[b]; k < _edges[b + 1]; k++)
            {
                float bad = over * _left[k] + 1e-12f;
                float prio = (0.7f * _before[k] + 0.3f * Math.Max(_e2[k] - bad, 0)) / bad;
                float g = Math.Max(Math.Min(prio / (1 + prio), whole), _left[k] > 0.1f * _noise[k] ? floor : 1);
                _gain[k] = g; _before[k] = g * g * _e2[k];
            }
        }
        for (int k = 0; k < _bins; k++)
        {
            float g = 0.5f * _gain[k] + 0.25f * (_gain[Math.Max(k - 1, 0)] + _gain[Math.Min(k + 1, _bins - 1)]);
            _er[k] *= g; _ei[k] *= g;
            float gap = 1 - g * g;
            if (playing && gap > 0)
            {
                _seed = unchecked(_seed * 1664525 + 1013904223);
                int r = (int)((uint)_seed >> 22); float a = MathF.Sqrt(gap * _noise[k]);
                _er[k] += a * Cos[r]; _ei[k] += a * Cos[(r + 256) & 1023];
            }
        }
        _ei[0] = _ei[_bins - 1] = 0;
        _fft.Inverse(_er, _ei, _t);
        for (int i = 0; i < _block; i++) { x[i] = _carry[i] + _t[i] * _window[i]; _carry[i] = _t[_block + i] * _window[_block + i]; }
    }

    /// <summary>How much remains of an echo this loud, from how it went so far.</summary>
    private void Learn(double loud)
    {
        _loudest = Math.Max(loud, _loudest * 0.9995);
        double ratio = loud / _loudest, cube = _loudest * ratio * ratio * ratio;
        bool start = !_primed && loud > 0.03;
        _m2 += 0.02 * (cube - _m2); double d2 = cube - _m2;
        if (start) { _primed = true; _s22 = cube * cube; } else _s22 += 0.008 * (d2 * d2 - _s22);
        for (int b = 0; b < _bands; b++)
        {
            float a = 0, c = 0;
            for (int k = _edges[b]; k < _edges[b + 1]; k++) { a += _e2[k]; c += _y2[k]; }
            int n = _edges[b + 1] - _edges[b]; double e = Math.Sqrt(a / n), y = Math.Sqrt(c / n);
            _mE[b] += 0.02 * (e - _mE[b]); _m1[b] += 0.02 * (y - _m1[b]);
            double de = e - _mE[b], d1 = y - _m1[b];
            if (start) // until there is something to go by: half of it
            {
                double v = Math.Max(y, 0.1 * loud); _s11[b] = v * v; _s12[b] = 0; _r1[b] = 0.5 * _s11[b]; _r2[b] = 0.5 * _s22;
            }
            else
            {
                _s11[b] += 0.008 * (d1 * d1 - _s11[b]); _s12[b] += 0.008 * (d1 * d2 - _s12[b]);
                _r1[b] += 0.008 * (de * d1 - _r1[b]); _r2[b] += 0.008 * (de * d2 - _r2[b]);
            }
            double p = 0.5, w = 0;
            if (_s22 > 1e-7) // least squares with both shares at least zero
            {
                double det = _s11[b] * _s22 - _s12[b] * _s12[b];
                p = _r1[b] / (_s11[b] + 1e-9);
                if (det > 0.02 * _s11[b] * _s22 + 1e-15)
                {
                    double p2 = (_r1[b] * _s22 - _r2[b] * _s12[b]) / det, w2 = (_r2[b] * _s11[b] - _r1[b] * _s12[b]) / det;
                    if (w2 > 0) { p = p2; w = w2; if (p2 < 0) { p = 0; w = _r2[b] / _s22; } }
                }
            }
            float share = (float)Math.Clamp(p, 0.02, 5), rest = (float)(Math.Clamp(w, 0, 5) * cube);
            for (int k = _edges[b]; k < _edges[b + 1]; k++)
            {
                float v = share * MathF.Sqrt(_y2[k]) + rest;
                _near[k] = Math.Max(v * v, 0.6f * _near[k]);
            }
        }
    }
}

/// <summary>
/// Takes what other phones play out of what one phone's microphone hears. Played belongs to the thread that
/// records this PC's sound, Clean to the one that plays the microphone. Blocks of 10 ms; the result is 10 ms late.
/// </summary>
internal sealed class EchoRemoval
{
    private const int Rate = PhoneSound.Rate, Block = PhoneSound.Block, Lead = Rate / 125; // the filter starts 8 ms before the loudest arrival
    private readonly Timeline _played = new(Rate * 2);
    private readonly EchoDelay _delay = new();
    private readonly EchoCanceller _filter = new(Block, 16);
    private readonly EchoSuppressor _rest = new(Block);
    private readonly float[] _ref = new float[Block], _mic = new float[Block], _x = new float[Block], _echo = new float[Block];
    private long _heard, _micAt, _playedAt;
    private int _turn;
    private volatile bool _restarted; // the player had stopped: the counts no longer match
    private double _usual = double.NaN; // samples between "sent to the phone" and "heard here"

    /// <summary>Exactly what is sent to the other phones, in order.</summary>
    public void Played(short[] block, long nowMs)
    {
        for (int i = 0; i < Block; i++) _ref[i] = block[i] / 32768f;
        long last = Volatile.Read(ref _playedAt);
        if (last != 0 && nowMs - last > 250) _restarted = true;
        Volatile.Write(ref _playedAt, nowMs);
        _played.Push(_ref, Block); _delay.Played(_ref);
    }

    /// <summary>One block from the microphone, cleaned in place.</summary>
    public void Clean(short[] block, long nowMs)
    {
        for (int i = 0; i < Block; i++) _mic[i] = block[i] / 32768f;
        _heard += Block; _delay.Heard(_mic);
        if (_micAt != 0 && nowMs - _micAt > 400) _restarted = true;
        _micAt = nowMs;
        long played = Volatile.Read(ref _playedAt);
        bool sounding = played != 0 && nowMs - played < 1000;
        if (sounding) Align();
        if (sounding && _delay.Known) _filter.Process(_mic, _played, _heard - _delay.Offset + Lead, _x, _echo);
        else { Array.Copy(_mic, _x, Block); Array.Clear(_echo); }
        _rest.Process(_x, _echo, sounding && _delay.Known ? _filter : null);
        for (int i = 0; i < Block; i++) block[i] = (short)Math.Clamp((int)(_x[i] * 32768f), short.MinValue, short.MaxValue);
    }

    private void Align()
    {
        long behind = _heard - _played.Total;
        if (_restarted) // go on with the usual delay until the exact one is found again
        {
            _restarted = false; _turn = -8;
            _delay.Forget();
        }
        if (++_turn == 0 && !double.IsNaN(_usual)) _delay.Assume(behind + (long)_usual);
        if (_turn > 0 && _turn % (_delay.Sure ? 10 : 5) == 0)
        {
            float fit = _filter.GainDb; long moved = _delay.Update(fit);
            // Two clocks that drift apart: the filter has followed, so only its window moves.
            if (moved != 0 && Math.Abs(moved) < Rate / 50 && fit > 4) _filter.Slide((int)moved);
        }
        if (_delay.Sure)
        {
            double u = _delay.Offset - behind;
            _usual = double.IsNaN(_usual) ? u : _usual + 0.02 * (u - _usual);
        }
    }
}
