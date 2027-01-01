namespace FretStudio.Analysis;

// The packed HTDemucs model consumes both waveform and complex STFT inputs.
// All buffers are reused from block to block. Layout is planar, then frequency,
// then time. The network was trained without a Nyquist bin.
internal sealed class HybridBlock
{
    internal const int Rate = 44100,
        Length = 343980,
        Frames = 336,
        Bins = 2048;
    internal const int Drums = 0,
        Bass = 1,
        Other = 2,
        Voice = 3,
        Guitar = 4,
        Piano = 5,
        Stems = 6;
    const int N = Bins * 2,
        Hop = N / 4,
        Pad = 1536,
        Plane = Frames * Bins;
    static readonly Radix2 Fourier = new(N);
    static readonly int[] Reverse = Fourier.Reverse;
    static readonly float[] Window = new float[N];
    internal readonly float[] Mix = new float[2 * Length],
        Spectrum = new float[4 * Plane];
    internal readonly float[] Wave = new float[Stems * 2 * Length],
        Bands = new float[Stems * 4 * Plane];

    static HybridBlock()
    {
        for (int i = 0; i < N; i++)
            Window[i] = (float)((.5 - .5 * Math.Cos(Math.Tau * i / N)) / 64);
    }

    internal void Encode(CancellationToken cancel)
    {
        Span<float> re = stackalloc float[N],
            im = stackalloc float[N];
        for (int t = 0; t < Frames; t++)
        {
            cancel.ThrowIfCancellationRequested();
            for (int j = 0; j < N; j++)
            {
                int i = Math.Abs(t * Hop + j - Pad);
                if (i >= Length)
                    i = 2 * Length - 2 - i;
                re[Reverse[j]] = Mix[i] * Window[j];
                im[Reverse[j]] = Mix[i + Length] * Window[j];
            }
            Fourier.Transform(re, im);
            for (int k = 0, a = t; k < Bins; k++, a += Frames)
            {
                int mirror = (N - k) & (N - 1);
                Spectrum[a] = (re[k] + re[mirror]) * .5f;
                Spectrum[a + Plane] = (im[k] - im[mirror]) * .5f;
                Spectrum[a + 2 * Plane] = (im[k] + im[mirror]) * .5f;
                Spectrum[a + 3 * Plane] = (re[mirror] - re[k]) * .5f;
            }
        }
    }

    internal void Decode(CancellationToken cancel) =>
        Parallel.For(
            0,
            Stems,
            new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = 4 },
            stem => Synthesize(stem, cancel)
        );

    void Synthesize(int stem, CancellationToken cancel)
    {
        Span<float> re = stackalloc float[N],
            im = stackalloc float[N];
        int offset = 2 * stem * Length;
        for (int t = 0; t < Frames; t++)
        {
            cancel.ThrowIfCancellationRequested();
            int a = stem * 4 * Plane + t;
            re[0] = Bands[a];
            im[0] = -Bands[a + 2 * Plane];
            re[1] = im[1] = 0;
            for (int k = 1; k < Bins; k++)
            {
                a += Frames;
                float l = Bands[a],
                    li = Bands[a + Plane],
                    r = Bands[a + 2 * Plane],
                    ri = Bands[a + 3 * Plane];
                int b = Reverse[k],
                    c = Reverse[N - k];
                re[b] = l - ri;
                im[b] = -li - r;
                re[c] = l + ri;
                im[c] = li - r;
            }
            Fourier.Transform(re, im);
            // Periodic Hann at 75% overlap has constant squared sum 1.5.
            int start = t * Hop - Pad,
                end = Math.Min(N, Length - start);
            for (int j = Math.Max(0, -start); j < end; j++)
            {
                float w = Window[j] * (2f / 3);
                Wave[offset + start + j] += re[j] * w;
                Wave[offset + Length + start + j] -= im[j] * w;
            }
        }
    }

    internal bool Centered()
    {
        double energy = 0,
            difference = 0;
        for (int i = 0; i < Length; i++)
        {
            double l = Mix[i],
                r = Mix[i + Length];
            energy += l * l + r * r;
            difference += (l - r) * (l - r);
        }
        return energy > Length * 1e-7 && difference < .04 * energy;
    }

    // Check reconstruction and individual stem levels. A driver may return
    // finite but corrupt audio. Quiet blocks need an absolute noise floor.
    internal bool Consistent()
    {
        double error = 0,
            power = 0,
            separated = 0;
        for (int i = 0; i < Mix.Length; i++)
        {
            float sum = 0;
            for (int j = i; j < Wave.Length; j += 2 * Length)
            {
                float s = Wave[j];
                sum += s;
                separated += s * s;
            }
            double e = sum - Mix[i];
            error += e * e;
            power += Mix[i] * Mix[i];
        }
        return error < power * .45 + Mix.Length * 1e-6 && separated < 6 * power + Mix.Length * 1e-5;
    }
}
