namespace FretStudio.Analysis;

// The initial analysis has full spectra. The score review needs only
// the most prominent partials to balance strings that remain playable.
internal interface IStringSpectrum
{
    const int Capacity = 48;
    float Reference { get; }
    int Frames { get; }
    ReadOnlySpan<byte> Noise(int frame);
    ReadOnlySpan<PartialSpectrum.Peak> Read(int frame, Span<PartialSpectrum.Peak> buffer);
}

// Ratios are relative to all peaks in the current voice and frame.
// Keep absolute upper-partial energy for onset comparisons across time.
internal readonly record struct PartialPower(
    double Root,
    double Second,
    double Odd,
    double Family,
    double Overtones
)
{
    internal static PartialPower Read(IStringSpectrum signal, int frame, double hz)
    {
        Span<PartialSpectrum.Peak> buffer = stackalloc PartialSpectrum.Peak[IStringSpectrum.Capacity];
        double all = 0,
            root = 0,
            second = 0,
            odd = 0,
            family = 0;
        foreach (var peak in signal.Read(frame, buffer))
        {
            double power = peak.Level * peak.Level;
            all += power;
            int k = (int)Math.Round(peak.Hz / hz);
            if (k is < 1 or > 10 || Math.Abs(peak.Hz - k * hz) > .025 * k * hz)
                continue;
            family += power;
            if (k == 1)
                root += power;
            if (k == 2)
                second += power;
            if ((k & 1) != 0)
                odd += power;
        }
        return all < .0001
            ? default
            : new(root / all, second / all, odd / all, family / all, Math.Max(0, family - root));
    }
}

/// <summary>Short-time peaks of the exact signal sent to the review player.
/// A single complex FFT holds the left and right channels. Preserve levels
/// for attacks even when the two channels would cancel in a mono mix.</summary>
internal sealed partial class PartialSpectrum : IStringSpectrum
{
    const int Size = 2048,
        Length = 1536,
        Capacity = 48;
    const float Bin = Transcriber.SampleRate / (float)Size;
    static readonly Radix2 Plan = new(Size);
    static readonly float[] Window = Enumerable
        .Range(0, Length)
        .Select(j => (float)(2.0 / Length * (1 - Math.Cos(Math.Tau * j / Length))))
        .ToArray();

    internal readonly record struct Peak(
        float Hz,
        float Level,
        sbyte Pan = 0,
        byte Side = 0,
        byte LeftAngle = 0,
        byte RightAngle = 0
    );

    static byte Angle(float real, float imaginary, int bin)
    {
        int phase = (int)MathF.Round(MathF.Atan2(imaginary, real) * (256 / MathF.Tau));
        // The time origin of the FFT is half the non-padded window before
        // the measurement. Align it with the centre of each frame.
        return unchecked((byte)(phase + bin * (128 * Length / Size)));
    }

    readonly Peak[] peaks;
    readonly byte[] counts;
    readonly float[] levels;
    readonly byte[] noise;
    static readonly int[] Crossovers = [14, 33, 65, 130, 260, 506, 900];

    public ReadOnlySpan<byte> Noise(int frame) => noise.AsSpan(Math.Clamp(frame, 0, Frames - 1) * 6, 6);

    public int Frames => counts.Length;
    public float Reference { get; }

    ReadOnlySpan<Peak> IStringSpectrum.Read(int frame, Span<Peak> buffer) => At(frame);

    internal float Level(int frame) => (uint)frame < Frames ? levels[frame] : 0;

    internal ReadOnlySpan<Peak> At(int frame) =>
        (uint)frame < Frames ? peaks.AsSpan(Capacity * frame, counts[frame]) : [];

    internal PartialSpectrum(GuitarPreview source, CancellationToken cancel)
        : this(source, cancel, 0, (source.Samples + 440) / 441) { }

    PartialSpectrum(GuitarPreview source, CancellationToken cancel, int first, int frames)
    {
        peaks = new Peak[Capacity * frames];
        counts = new byte[frames];
        levels = new float[frames];
        noise = new byte[6 * frames];
        var w = new float[2 * Length];
        var re = new float[Size];
        var im = new float[Size];
        var power = new float[Size / 2 + 1];
        var candidates = new Peak[Size / 2];
        for (int f = 0; f < frames; f++)
        {
            if ((f & 31) == 0)
                cancel.ThrowIfCancellationRequested();
            int start = (first + f) * 441 - Length / 2;
            Array.Clear(w);
            source.ReadStereo(Math.Max(0, start), w.AsSpan(2 * Math.Max(-start, 0)));
            Array.Clear(re);
            Array.Clear(im);
            for (int j = 0; j < Length; j++)
            {
                int i = Plan.Reverse[j];
                re[i] = w[2 * j] * Window[j];
                im[i] = w[2 * j + 1] * Window[j];
            }
            Plan.Transform(re, im);
            float top = 0;
            for (int j = 1; j <= Size / 2; j++)
            {
                int m = Size - j;
                float value = .25f * (re[j] * re[j] + im[j] * im[j] + re[m] * re[m] + im[m] * im[m]);
                power[j] = value;
                if (j >= 6)
                    top = Math.Max(top, value);
            }
            Texture(power, noise.AsSpan(f * 6, 6));
            int n = 0;
            float floor = Math.Max(1e-12f, top * .000038f);
            for (int j = 6; j < Size / 2; j++)
            {
                float p = power[j];
                if (p < floor || p < power[j - 1] || p <= power[j + 1])
                    continue;
                // Interpolate the local log parabola, including the level
                // between bins. Keep the strongest peaks in frequency order.
                float a = MathF.Log(Math.Max(1e-9f, power[j - 1] / p));
                float b = MathF.Log(Math.Max(1e-9f, power[j + 1] / p));
                float u = .5f * (b - a) / Math.Max(.0001f, -a - b);
                // Unpack the two real FFTs from the conjugate pair.
                // Keep two quantized phase angles for local continuity checks.
                int m = Size - j;
                float lr = re[j] + re[m],
                    li = im[j] - im[m];
                float rr = im[j] + im[m],
                    ri = re[m] - re[j];
                float sum = lr * lr + li * li + rr * rr + ri * ri;
                float balance = (rr * rr + ri * ri - lr * lr - li * li) / sum;
                float side = ((lr - rr) * (lr - rr) + (li - ri) * (li - ri)) / (2 * sum);
                candidates[n++] = new(
                    (j + u) * Bin,
                    MathF.Sqrt(p) * MathF.Exp(.125f * (b - a) * u),
                    (sbyte)MathF.Round(100 * Math.Clamp(balance, -1, 1)),
                    (byte)MathF.Round(255 * Math.Clamp(side, 0, 1)),
                    Angle(lr, li, j),
                    Angle(rr, ri, j)
                );
            }
            levels[f] = MathF.Sqrt(top);
            var dst = peaks.AsSpan(f * Capacity, Capacity);
            if (n > Capacity)
            {
                // Most frames already have fewer than 48 prominent peaks.
                // Sorting only the crowded frames keeps work bounded.
                Array.Sort(candidates, 0, n, ByLevel.Instance);
                n = Capacity;
                Array.Sort(candidates, 0, n, ByFrequency.Instance);
            }
            candidates.AsSpan(0, n).CopyTo(dst);
            counts[f] = (byte)n;
        }
        var sorted = (float[])levels.Clone();
        Array.Sort(sorted);
        Reference = sorted.Length > 0 ? Math.Max(1e-6f, sorted[sorted.Length * 93 / 100]) : 1;
    }

    // The local lower envelope rejects sharp tonal peaks. Only the
    // relative energy in broad bands is retained for the noise generator.
    static void Texture(ReadOnlySpan<float> power, Span<byte> result)
    {
        Span<float> residual = stackalloc float[6];
        float total = 0;
        for (int k = 0; k < 6; k++)
        {
            float energy = 0;
            for (int j = Crossovers[k]; j < Crossovers[k + 1]; j++)
            {
                total += power[j];
                energy += Math.Min(power[j], Math.Min(power[j - 3], power[j + 3]));
            }
            residual[k] = energy;
        }
        for (int k = 0; k < 6; k++)
        {
            float gain = MathF.Sqrt(residual[k] / (total + 1e-12f));
            result[k] = (byte)Math.Min(255, MathF.Round(255 * MathF.Sqrt(2 * gain)));
        }
    }

    sealed class ByLevel : IComparer<Peak>
    {
        internal static readonly ByLevel Instance = new();

        public int Compare(Peak a, Peak b) => b.Level.CompareTo(a.Level);
    }

    sealed class ByFrequency : IComparer<Peak>
    {
        internal static readonly ByFrequency Instance = new();

        public int Compare(Peak a, Peak b) => a.Hz.CompareTo(b.Hz);
    }

    // Return the frequency and strength of the closest prominent partial.
    internal Peak Find(int frame, float hz, float width)
    {
        var span = At(frame);
        int lo = 0,
            hi = span.Length;
        while (lo < hi)
        {
            int j = (lo + hi) / 2;
            if (span[j].Hz < hz - width)
                lo = j + 1;
            else
                hi = j;
        }
        Peak best = default;
        for (int k = lo; k < span.Length && span[k].Hz <= hz + width; k++)
        {
            var p = span[k];
            float d = (p.Hz - hz) / width;
            float v = p.Level * (1 - d * d);
            if (v > best.Level)
                best = p with { Level = v };
        }
        return best;
    }
}
