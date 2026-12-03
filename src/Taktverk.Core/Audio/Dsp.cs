namespace Taktverk.Core.Audio;

internal readonly record struct Biquad(double B0, double B1, double B2, double A1, double A2)
{
    public static Biquad LowPass(double hz, double sampleRate, double q)
    {
        var w = 2 * Math.PI * hz / sampleRate;
        double cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * q), a0 = 1 + alpha;
        return new((1 - cos) / 2 / a0, (1 - cos) / a0, (1 - cos) / 2 / a0, -2 * cos / a0, (1 - alpha) / a0);
    }

    public static Biquad HighPass(double hz, double sampleRate, double q)
    {
        var w = 2 * Math.PI * hz / sampleRate;
        double cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * q), a0 = 1 + alpha;
        return new((1 + cos) / 2 / a0, -(1 + cos) / a0, (1 + cos) / 2 / a0, -2 * cos / a0, (1 - alpha) / a0);
    }

    public void Run(double[] x)
    {
        double z1 = 0, z2 = 0;
        for (var i = 0; i < x.Length; i++)
        {
            var input = x[i];
            var y = B0 * input + z1;
            z1 = B1 * input - A1 * y + z2;
            z2 = B2 * input - A2 * y;
            x[i] = y;
        }
    }
}

internal static class Dsp
{
    public const double FloorDb = -120;

    // Section Qs of an 8th-order Butterworth filter.
    private static readonly double[] SectionQ = [0.5097955791041592, 0.6013448869350453, 0.8999762231364156, 2.5629154477415055];

    public static double PowerDb(double meanSquare) => meanSquare <= 1e-12 ? FloorDb : Math.Max(FloorDb, 10 * Math.Log10(meanSquare));
    public static double AmplitudeDb(double amplitude) => amplitude <= 1e-6 ? FloorDb : Math.Max(FloorDb, 20 * Math.Log10(amplitude));

    /// <summary>Zero-phase band-pass: an 8th-order Butterworth high-pass and low-pass run forwards and
    /// backwards. Edges are -6 dB with 96 dB/octave slopes and no time shift.</summary>
    public static double[] BandPass(float[] input, double lowHz, double highHz, int sampleRate)
    {
        var x = new double[input.Length];
        for (var i = 0; i < x.Length; i++) x[i] = input[i];
        var filters = new List<Biquad>();
        if (lowHz > 0)
        {
            foreach (var q in SectionQ) filters.Add(Biquad.HighPass(lowHz, sampleRate, q));
        }
        if (highHz < 0.45 * sampleRate)
        {
            foreach (var q in SectionQ) filters.Add(Biquad.LowPass(highHz, sampleRate, q));
        }
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var f in filters) f.Run(x);
            Array.Reverse(x);
        }
        return x;
    }

    /// <summary>Integrated loudness after ITU-R BS.1770-4 (K-weighting, 400 ms blocks with 75 % overlap,
    /// -70 LUFS absolute and -10 LU relative gate). Every channel has weight 1.0. Null when the passage
    /// is shorter than one block or everything is gated out.</summary>
    public static double? IntegratedLufs(float[][] channels, int sampleRate)
    {
        int frames = channels[0].Length, block = (int)Math.Round(0.4 * sampleRate), step = (int)Math.Round(0.1 * sampleRate);
        if (frames < block) return null;

        var kShelf = Math.Tan(Math.PI * 1681.974450955533 / sampleRate);
        double vh = Math.Pow(10, 3.999843853973347 / 20), vb = Math.Pow(vh, 0.4996667741545416), q = 0.7071752369554196;
        var a0 = 1 + kShelf / q + kShelf * kShelf;
        var shelf = new Biquad((vh + vb * kShelf / q + kShelf * kShelf) / a0, 2 * (kShelf * kShelf - vh) / a0,
            (vh - vb * kShelf / q + kShelf * kShelf) / a0, 2 * (kShelf * kShelf - 1) / a0, (1 - kShelf / q + kShelf * kShelf) / a0);
        var kHigh = Math.Tan(Math.PI * 38.13547087602444 / sampleRate);
        const double qHigh = 0.5003270373238773;
        var h0 = 1 + kHigh / qHigh + kHigh * kHigh;
        var high = new Biquad(1, -2, 1, 2 * (kHigh * kHigh - 1) / h0, (1 - kHigh / qHigh + kHigh * kHigh) / h0);

        var cumulative = new double[frames + 1];
        var work = new double[frames];
        foreach (var channel in channels)
        {
            for (var i = 0; i < frames; i++) work[i] = channel[i];
            shelf.Run(work);
            high.Run(work);
            double sum = 0;
            for (var i = 0; i < frames; i++)
            {
                sum += work[i] * work[i];
                cumulative[i + 1] += sum;
            }
        }

        var blocks = new List<double>();
        for (var start = 0; start + block <= frames; start += step)
            blocks.Add((cumulative[start + block] - cumulative[start]) / block);
        static double Loudness(double z) => -0.691 + 10 * Math.Log10(z);
        var absolute = blocks.Where(z => z > 0 && Loudness(z) > -70).ToList();
        if (absolute.Count == 0) return null;
        var relativeGate = Loudness(absolute.Average()) - 10;
        var gated = absolute.Where(z => Loudness(z) > relativeGate).ToList();
        return gated.Count == 0 ? null : Loudness(gated.Average());
    }

    private static readonly double[][] TruePeakPhases = BuildTruePeakPhases();

    private static double[][] BuildTruePeakPhases()
    {
        const int factor = 4, tapsPerPhase = 12, centre = factor * tapsPerPhase / 2;
        const double beta = 8.0;
        static double Bessel(double x)
        {
            double sum = 1, term = 1;
            for (var k = 1; k < 30; k++) { term *= x / (2 * k) * (x / (2 * k)); sum += term; }
            return sum;
        }
        var phases = new double[factor][];
        for (var p = 0; p < factor; p++)
        {
            phases[p] = new double[tapsPerPhase + 1];
            double total = 0;
            for (var k = 0; k <= tapsPerPhase; k++)
            {
                var n = factor * k + p;
                if (n > 2 * centre) continue;
                var t = (n - centre) / (double)factor;
                var sinc = t == 0 ? 1 : Math.Sin(Math.PI * t) / (Math.PI * t);
                var r = (n - centre) / (double)centre;
                phases[p][k] = sinc * Bessel(beta * Math.Sqrt(Math.Max(0, 1 - r * r))) / Bessel(beta);
                total += phases[p][k];
            }
            for (var k = 0; k <= tapsPerPhase; k++) phases[p][k] /= total;
        }
        return phases;
    }

    /// <summary>Largest absolute value after 4x oversampling with a 49-tap Kaiser-windowed sinc
    /// (the inter-sample peak estimate behind dBTP).</summary>
    public static double TruePeak(float[][] channels)
    {
        double peak = 0;
        foreach (var x in channels)
            for (var m = 0; m < x.Length + 12; m++)
                foreach (var phase in TruePeakPhases)
                {
                    double y = 0;
                    for (var k = 0; k < phase.Length; k++)
                    {
                        var index = m - k;
                        if (index >= 0 && index < x.Length) y += x[index] * phase[k];
                    }
                    peak = Math.Max(peak, Math.Abs(y));
                }
        return peak;
    }

    public static void Fft(double[] re, double[] im, bool inverse)
    {
        var n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (var len = 2; len <= n; len <<= 1)
        {
            var angle = 2 * Math.PI / len * (inverse ? 1 : -1);
            double wr = Math.Cos(angle), wi = Math.Sin(angle);
            for (var i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (var k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti;
                    re[a] += tr; im[a] += ti;
                    (cr, ci) = (cr * wr - ci * wi, cr * wi + ci * wr);
                }
            }
        }
        if (inverse)
            for (var i = 0; i < n; i++) { re[i] /= n; im[i] /= n; }
    }

    /// <summary>Lag of b relative to a by cross-correlation: positive means b is late. Correlation is the
    /// normalised peak (1 = identical after the shift); negative polarity is reported separately.</summary>
    public static (int LagSamples, double Correlation, bool Inverted) Lag(double[] a, double[] b, int maxLag)
    {
        var n = Math.Min(a.Length, b.Length);
        var size = 1;
        while (size < n + maxLag + 1) size <<= 1;
        double[] ar = new double[size], ai = new double[size], br = new double[size], bi = new double[size];
        double ea = 0, eb = 0;
        for (var i = 0; i < n; i++)
        {
            ar[i] = a[i]; br[i] = b[i];
            ea += a[i] * a[i]; eb += b[i] * b[i];
        }
        if (ea <= 1e-12 || eb <= 1e-12) return (0, 0, false);
        Fft(ar, ai, false);
        Fft(br, bi, false);
        for (var i = 0; i < size; i++)
        {
            double re = ar[i] * br[i] + ai[i] * bi[i], im = ar[i] * bi[i] - ai[i] * br[i];
            ar[i] = re; ai[i] = im;
        }
        Fft(ar, ai, true);
        // Search outwards from zero so that the smallest shift wins when periodic material gives equal peaks.
        var best = 0;
        var bestValue = ar[0];
        for (var distance = 1; distance <= maxLag; distance++)
            foreach (var lag in (int[])[distance, -distance])
            {
                var value = ar[(lag + size) % size];
                if (Math.Abs(value) > Math.Abs(bestValue) * (1 + 1e-6))
                {
                    best = lag; bestValue = value;
                }
            }
        return (best, Math.Abs(bestValue) / Math.Sqrt(ea * eb), bestValue < 0);
    }

    public static double[] Mono(float[][] channels)
    {
        var mono = new double[channels[0].Length];
        foreach (var c in channels)
            for (var i = 0; i < mono.Length; i++) mono[i] += c[i];
        if (channels.Length > 1)
            for (var i = 0; i < mono.Length; i++) mono[i] /= channels.Length;
        return mono;
    }
}
