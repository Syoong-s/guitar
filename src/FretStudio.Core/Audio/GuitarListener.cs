namespace FretStudio.Audio;

/// <summary>
/// A causal 20 ms hop front end for following live guitar. Flux starts an
/// observation, then a short delay lets the attack settle. Compare to the
/// spectrum before the attack so ringing strings don't mask a quieter pluck.
/// Keeps 93 ms of audio and no recording. All scratch buffers are reused.
/// </summary>
internal sealed class GuitarListener
{
    public const int Rate = 22050;
    internal const int First = 40,
        Last = 88,
        Notes = Last - First + 1;
    const int Hop = 441,
        Window = 2048,
        Size = 4096,
        Bands = 760;
    const double Bin = (double)Rate / Size;
    static readonly float[] window = new float[Window];
    static readonly float[] sin = new float[Size / 2],
        cos = new float[Size / 2];
    static readonly int[] permutation = new int[Window];
    readonly float[] samples = new float[Window];
    readonly float[] re = new float[Size],
        im = new float[Size];
    readonly float[] mag = new float[Bands],
        before = new float[Bands],
        previous = new float[Bands];
    readonly float[] partial = new float[Notes + 25],
        strength = new float[Notes];
    readonly float threshold;
    int offset = Window - Hop;
    int pending,
        refractory;
    long clock;
    double attack,
        acceptFrom;
    float lastFlux;
    public double Time => (double)clock / Rate;
    public double LastSound { get; private set; } = -5;
    internal float Activity { get; private set; }
    public float Level { get; private set; }
    public double LastQuiet { get; private set; } = -5;
    public delegate void OnAttack(double time, ReadOnlySpan<float> strength);

    static GuitarListener()
    {
        for (int i = 0; i < Window; i++)
        {
            window[i] = (float)(.5 - .5 * Math.Cos(Math.Tau * i / (Window - 1)));
            int p = 0;
            for (int mask = 1; mask < Size; mask <<= 1)
                p = (p << 1) | ((i & mask) != 0 ? 1 : 0);
            permutation[i] = p;
        }
        for (int i = 0; i < Size / 2; i++)
        {
            cos[i] = (float)Math.Cos(Math.Tau * i / Size);
            sin[i] = -(float)Math.Sin(Math.Tau * i / Size);
        }
    }

    public GuitarListener(int sensitivity)
    {
        threshold = sensitivity switch
        {
            0 => .009f,
            2 => .00092f,
            _ => .0028f,
        };
    }

    // Keep the spectral baseline: clearing it would turn a sustained
    // string into another attack as soon as the user taps the score.
    public void CancelPending()
    {
        pending = 0;
        acceptFrom = Time;
    }

    public void Push(ReadOnlySpan<float> input, OnAttack onAttack)
    {
        while (!input.IsEmpty)
        {
            int size = Math.Min(Window - offset, input.Length);
            input[..size].CopyTo(samples.AsSpan(offset));
            offset += size;
            clock += size;
            input = input[size..];
            if (offset != Window)
                continue;
            Process(onAttack);
            samples.AsSpan(Hop).CopyTo(samples);
            offset -= Hop;
        }
    }

    void Process(OnAttack onAttack)
    {
        float power = 0;
        for (int i = Window - Hop; i < Window; i++)
            power += samples[i] * samples[i];
        float rms = MathF.Sqrt(power / Hop);
        Level = Math.Max(Level * .8f, Math.Clamp(rms * 8, 0, 1));
        if (Time - LastSound > .38)
            LastQuiet = Time;
        if (rms >= threshold)
            LastSound = Time;
        if (Time - LastSound > .1)
        {
            pending = refractory = 0;
            lastFlux = 0;
            Array.Clear(previous);
            return;
        }
        Spectrum();
        float rise = 0,
            energy = 0,
            max = 0;
        for (int i = 13; i < Bands; i++)
        {
            // A small pitch bend moves a peak between neighboring bins.
            // Compare against a local maximum so it need not count as a pick.
            float refMag = Math.Max(
                previous[i],
                .86f * Math.Max(previous[i - 1], previous[Math.Min(i + 1, Bands - 1)])
            );
            float d = Math.Max(0, mag[i] - refMag);
            rise += d * d;
            energy += mag[i] * mag[i];
            max = Math.Max(max, mag[i]);
        }
        float flux = MathF.Sqrt(rise / Math.Max(1e-12f, energy));
        bool possible = energy > threshold * threshold * Window * Window * .10f && max * max > energy * .018f;
        if (refractory > 0)
            refractory--;
        if (pending > 0)
        {
            Activity = Math.Max(Activity, MathF.Sqrt(rise));
            if (--pending == 0 && attack >= acceptFrom && possible && Describe())
                onAttack(attack, strength);
        }
        // A dense strum may begin in the same hop that confirms the
        // previous attack. Always consume the old baseline first.
        if (possible && refractory == 0 && flux > .182f && flux > lastFlux * 1.075f)
        {
            previous.CopyTo(before, 0);
            Activity = MathF.Sqrt(rise);
            pending = 3;
            refractory = 3;
            attack = Math.Max(0, Time - .032);
        }
        lastFlux = possible ? flux : 0;
        mag.CopyTo(previous, 0);
    }

    bool Describe()
    {
        Array.Clear(partial);
        float highest = 0;
        for (int i = 14; i < Bands - 1; i++)
        {
            float left = mag[i - 1],
                mid = mag[i],
                right = mag[i + 1];
            if (mid <= left || mid < right || mid <= 0)
                continue;
            double offset = .5 * (left - right) / (left + right - 2 * mid);
            double pitch = 69 + 12 * Math.Log2((i + offset) * Bin / 440.0) - First;
            int n = (int)Math.Round(pitch);
            if ((uint)n >= (uint)partial.Length)
                continue;
            float v = Math.Max(mid * .14f, mid - .93f * before[i]);
            float quality = 1 - .7f * Math.Abs(n - (float)pitch);
            partial[n] = Math.Max(partial[n], v * quality);
        }
        for (int i = 0; i < strength.Length; i++)
        {
            float h1 = partial[i];
            float h2 = partial[i + 12],
                h3 = partial[i + 19],
                h4 = partial[i + 24];
            float harmonics = h2 * .46f + h3 * .36f + h4 * .15f;
            float v = h1 + Math.Min(harmonics, h1 * 2.3f + Math.Min(h2, h3) * .75f);
            strength[i] = v;
            highest = Math.Max(v, highest);
        }
        if (highest < threshold * 45 || !float.IsFinite(highest))
            return false;
        for (int i = 0; i < strength.Length; i++)
            strength[i] = MathF.Sqrt(strength[i] / highest);
        return true;
    }

    void Spectrum()
    {
        // The upper half of the input is zero padding. After bit reversal
        // every odd entry would be zero, so the first FFT stage just copies
        // each even entry into its neighbour. Fuse it with windowing.
        Array.Clear(im);
        for (int i = 0; i < Window; i++)
        {
            int j = permutation[i];
            re[j] = re[j + 1] = samples[i] * window[i];
        }
        for (int half = 2; half < Size; half *= 2)
        {
            // Later stages only read the lowest Bands bins of each subtransform.
            int needed = Math.Min(half, Bands);
            int stride = Size / (half * 2);
            for (int i = 0; i < Size; i += half * 2)
            for (int j = i, k = 0; j < i + needed; j++, k += stride)
            {
                int t = j + half;
                float r = re[t] * cos[k] - im[t] * sin[k],
                    m = im[t] * cos[k] + re[t] * sin[k];
                re[t] = re[j] - r;
                im[t] = im[j] - m;
                re[j] += r;
                im[j] += m;
            }
        }
        for (int i = 0; i < Bands; i++)
            mag[i] = MathF.Sqrt(re[i] * re[i] + im[i] * im[i]);
    }
}
