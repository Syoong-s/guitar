using System.Numerics;

namespace FretStudio.Analysis;

// The pluck model sees 2.56 s at a time, including 320 ms on either side
// of each retained block. Never normalize with information from other songs.
internal sealed class PickupFeatures
{
    internal const int Frames = 128,
        Context = 16,
        Valid = Frames - 2 * Context,
        Bins = 288;
    const int Transform = 2048,
        Hop = 320,
        Samples = Frames * Hop;
    const int Radius = 14,
        Width = 2 * Radius + 1;
    static readonly Radix2 Plan = new(Transform);
    static readonly float[] Short = Hann(640, 2.4f),
        Long = Hann(Transform, 1);
    static readonly float[] Grid = Enumerable
        .Range(0, Bins)
        .Select(i => (float)Math.Min(1023.999, 440 * Math.Pow(2, (28 + i / 3.0 - 69) / 12) * Transform / 16000))
        .ToArray();
    static readonly float[] Kernel = ResamplingKernel();
    readonly float[] input = new float[Frames * 441 + 2 * Radius];
    float[]? stereo;
    readonly float[] wave = new float[Samples + Transform];
    readonly float[] real = new float[Transform],
        imag = new float[Transform];
    readonly float[] fast = new float[1025],
        slow = new float[1025];
    internal readonly float[] Spectrum = new float[2 * Bins * Frames];

    static float[] Hann(int n, float gain)
    {
        float[] w = new float[Transform];
        for (int i = 0; i < n; i++)
            w[(Transform - n) / 2 + i] = (float)(.5 - .5 * Math.Cos(Math.Tau * i / n)) * gain;
        return w;
    }

    static float[] ResamplingKernel()
    {
        // Linear-phase polyphase FIR, 22050 -> 16000. A symmetric Kaiser
        // window with 10 zero crossings rejects folded upper harmonics.
        static double Bessel(double x)
        {
            double sum = 1,
                v = 1;
            for (int i = 1; i <= 16; i++)
                sum += v *= x * x / (4 * i * i);
            return sum;
        }
        var kernel = new float[Hop * Width];
        for (int phase = 0; phase < Hop; phase++)
        for (int j = -Radius; j <= Radius; j++)
        {
            double u = (j * Hop - phase) / 441.0;
            if (Math.Abs(u) > 10)
                continue;
            double sinc = u == 0 ? 1 : Math.Sin(Math.PI * u) / (Math.PI * u);
            kernel[phase * Width + j + Radius] = (float)(
                sinc * Hop / 441.0 * Bessel(5 * Math.Sqrt(1 - u * u / 100)) / Bessel(5)
            );
        }
        return kernel;
    }

    // A ringing partial advances continuously. A new pick can restart
    // the phase even if it changes neither the pitch nor the loudness.
    // Accumulate cross-power in the output planes, using a single earlier
    // frame. The stereo pair must be summed before normalization.
    sealed class Advance
    {
        const int Plane = Frames * Bins;
        static readonly int[] Nearest = Grid.Select(k => (int)(k + .5f)).ToArray();
        static readonly Vector2[] UndoHop = Nearest
            .Select(k =>
            {
                var (s, c) = Math.SinCos(-Math.Tau * k * Hop / Transform);
                return new Vector2((float)c, (float)s);
            })
            .ToArray();
        readonly float[] power = new float[2 * Plane];
        readonly Vector2[] previous = new Vector2[2 * Bins];

        internal void Clear(Span<float> target)
        {
            target.Clear();
            Array.Clear(power, 0, target.Length / 2);
        }

        internal void Add(int t, float[] re, float[] im, Span<float> target)
        {
            int width = target.Length / 2;
            for (int b = 0; b < Bins; b++)
            {
                // A complex FFT holds two real windows. A phase
                // difference must use the same FFT bin on both frames.
                int j = Nearest[b],
                    k = (Transform - j) & (Transform - 1);
                var fast = .5f * new Vector2(im[j] + im[k], re[k] - re[j]);
                int pos = t * Bins + b;
                if (width == Plane)
                    Accumulate(t, b, pos, fast, target);
                else
                {
                    var slow = .5f * new Vector2(re[j] + re[k], im[j] - im[k]);
                    Accumulate(t, b, pos, slow, target);
                    Accumulate(t, b + Bins, pos + Plane, fast, target);
                }
            }
        }

        void Accumulate(int t, int slot, int pos, Vector2 z, Span<float> target)
        {
            if (t > 0)
            {
                var before = previous[slot];
                target[pos] += Vector2.Dot(z, before);
                target[pos + target.Length / 2] += z.Y * before.X - z.X * before.Y;
            }
            power[pos] += z.LengthSquared();
            previous[slot] = z;
        }

        internal void Normalize(Span<float> target, int channels)
        {
            int width = target.Length / 2;
            float high = 0;
            for (int j = 0; j < width; j++)
                high = Math.Max(high, power[j]);
            float floor = high * .000016f + channels * 1e-11f;
            for (int k = 0; k < width; k += Plane)
            for (int t = 1; t < Frames; t++)
            for (int b = 0; b < Bins; b++)
            {
                int j = k + t * Bins + b;
                float scale = 2 / (power[j] + power[j - Bins] + floor);
                var rotation = UndoHop[b];
                float real = target[j],
                    imag = target[j + width];
                target[j] = scale * (real * rotation.X - imag * rotation.Y);
                target[j + width] = scale * (imag * rotation.X + real * rotation.Y);
            }
        }
    }

    Advance? advance;
    internal const int StageChannels = 16;

    // The same transforms already supply the ten magnitude/pan
    // channels. Only the professional, layered case uses phase.
    internal bool PrepareStage(GuitarStems audio, int start, Span<float> tensor, CancellationToken cancel)
    {
        const int view = Frames * Bins;
        var pair = tensor.Slice(10 * view, 4 * view);
        advance ??= new();
        advance.Clear(pair);
        if (
            !PrepareStereo(
                audio,
                PitchView.StageLeft,
                PitchView.StageRight,
                start,
                tensor[..(4 * view)],
                cancel,
                pair
            )
        )
            return false;
        advance.Normalize(pair, 2);
        var mix = tensor.Slice(14 * view, 2 * view);
        advance.Clear(mix);
        var spectrum = tensor.Slice(8 * view, 2 * view);
        if (Prepare(audio, PitchView.Original, start, cancel, phase: mix))
        {
            Spectrum.CopyTo(spectrum);
            advance.Normalize(mix, 1);
        }
        else
            spectrum.Fill(-1);
        return true;
    }

    // Preserve the relative channel levels until both windows have been
    // transformed. Independent channel normalization would erase the pan.
    internal bool PrepareStereo(
        GuitarStems audio,
        PitchView left,
        PitchView right,
        int first,
        Span<float> inputPair,
        CancellationToken cancel,
        Span<float> phase = default
    )
    {
        int size = Spectrum.Length;
        bool hasLeft = Prepare(audio, left, first, cancel, true, phase: phase);
        if (hasLeft)
            Spectrum.CopyTo(inputPair);
        else
            inputPair[..size].Clear();
        if (!Prepare(audio, right, first, cancel, true, phase: phase))
        {
            if (!hasLeft)
                return false;
            Array.Clear(Spectrum);
        }
        float high = 0;
        for (int i = 0; i < size; i++)
            high = Math.Max(high, .5f * (inputPair[i] + Spectrum[i]));
        float gain = 500 / (high + 1e-5f);
        for (int i = 0; i < size; i++)
        {
            float a = inputPair[i],
                b = Spectrum[i];
            float power = 1 + .5f * (a + b) * gain;
            inputPair[i] = .5f * MathF.Log(power) - 1;
            inputPair[size + i] = (b - a) * gain / (2 * power);
        }
        return true;
    }

    static ReadOnlySpan<PitchView> RecoveryViews =>
        [PitchView.Center, PitchView.Combined, PitchView.Effects, PitchView.Original];

    internal const int RecoveryChannels = 8;
    float rawPeak;

    // A note that vanishes in the separator can remain audible in the
    // full mix. Preserve level differences for the quietest channels.
    internal bool PrepareRecovery(GuitarStems audio, int first, Span<float> destination, CancellationToken cancel)
    {
        Span<float> maxima = stackalloc float[RecoveryChannels / 2];
        float highest = 0;
        for (int i = 0; i < maxima.Length; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var channel = destination.Slice(i * Spectrum.Length, Spectrum.Length);
            if (Prepare(audio, RecoveryViews[i], first, cancel, raw: true))
            {
                Spectrum.CopyTo(channel);
                maxima[i] = rawPeak;
                highest = Math.Max(highest, rawPeak);
            }
            else
            {
                channel.Clear();
                maxima[i] = 0;
            }
        }
        if (highest == 0)
            return false;
        for (int i = 0; i < maxima.Length; i++)
        {
            float gain = 500 / (maxima[i] + .08f * highest + 1e-5f);
            var channel = destination.Slice(i * Spectrum.Length, Spectrum.Length);
            for (int j = 0; j < channel.Length; j++)
                channel[j] = .5f * MathF.Log(1 + gain * channel[j]) - 1;
        }
        return true;
    }

    internal bool Prepare(
        GuitarStems audio,
        PitchView view,
        int first,
        CancellationToken cancel,
        bool raw = false,
        GuitarPreview? part = null,
        Span<float> phase = default
    )
    {
        int start = (first - Context) * 441 - Radius;
        int missing = Math.Max(0, -start);
        Array.Clear(input);
        if (part == null)
            audio.Read(view, Math.Max(0, start), input.AsSpan(missing));
        else
        {
            stereo ??= new float[2 * input.Length];
            int n = part.ReadStereo(Math.Max(0, start), stereo.AsSpan(0, 2 * (input.Length - missing)));
            for (int j = 0; j < n; j++)
                input[missing + j] = .5f * (stereo[2 * j] + stereo[2 * j + 1]);
        }
        float peak = 0;
        var samples = wave.AsSpan(Transform / 2, Samples);
        for (int j = 0; j < Samples; j++)
        {
            int m = j * 441;
            int pos = m / Hop;
            float v = 0;
            if (start + pos + Radius >= 0 && start + pos + Radius < audio.Preview.Samples)
                v = TensorDot(input.AsSpan(pos, Width), Kernel.AsSpan(m % Hop * Width, Width));
            samples[j] = v;
            peak = Math.Max(peak, Math.Abs(v));
        }
        if (peak < .0001f)
            return false;
        int plane = Bins * Frames;
        float high = 0;
        for (int t = 0; t < Frames; t++)
        {
            if ((t & 15) == 0)
                cancel.ThrowIfCancellationRequested();
            for (int j = 0; j < Transform; j++)
            {
                int i = Plan.Reverse[j];
                float value = wave[t * Hop + j];
                real[i] = value * Long[j];
                imag[i] = value * Short[j];
            }
            Plan.Transform(real, imag);
            if (!phase.IsEmpty)
                advance!.Add(t, real, imag, phase);
            for (int i = 0; i <= Transform / 2; i++)
            {
                int k = (Transform - i) & (Transform - 1);
                float a = real[i] + real[k],
                    b = imag[i] - imag[k];
                float c = real[i] - real[k],
                    d = imag[i] + imag[k];
                slow[i] = .5f * MathF.Sqrt(a * a + b * b);
                fast[i] = .5f * MathF.Sqrt(c * c + d * d);
            }
            for (int j = 0; j < Bins; j++)
            {
                int k = (int)Grid[j],
                    dst = t * Bins + j;
                float w = Grid[j] - k;
                float a = slow[k] + (slow[k + 1] - slow[k]) * w;
                float b = fast[k] + (fast[k + 1] - fast[k]) * w;
                Spectrum[dst] = a;
                Spectrum[dst + plane] = b;
                high = Math.Max(high, Math.Max(a, b));
            }
        }
        if (raw)
        {
            rawPeak = high;
            return true;
        }
        float gain = 500 / (high + 1e-5f);
        for (int i = 0; i < Spectrum.Length; i++)
            Spectrum[i] = .5f * MathF.Log(1 + gain * Spectrum[i]) - 1;
        return true;
    }

    static float TensorDot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int width = Vector<float>.Count,
            j = 0;
        Vector<float> sum = default;
        for (; j + width <= a.Length; j += width)
            sum += new Vector<float>(a[j..]) * new Vector<float>(b[j..]);
        float result = Vector.Sum(sum);
        for (; j < a.Length; j++)
            result += a[j] * b[j];
        return result;
    }
}
