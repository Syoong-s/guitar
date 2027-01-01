using System.Numerics;
using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// Work on the original guitar sum. Varying separation gains can make a
// steady string look like several attacks in an isolated voice. Compare
// the complex amplitudes in both channels without folding stereo to mono.
internal sealed class UnisonMotion(GuitarPreview audio)
{
    const int Rate = Transcriber.SampleRate;
    const int Half = 1200,
        Hop = 225;
    static readonly float[] Window = Enumerable
        .Range(-Half, 2 * Half)
        .Select(x => (float)(.5 + .5 * Math.Cos(x * Math.PI / Half)) / Half)
        .ToArray();
    readonly float[] samples = new float[4 * Half];

    // (real L, imaginary L, real R, imaginary R)
    static Vector4 Turn(Vector4 z, float x, float y) => z * x + new Vector4(-z.Y, z.X, -z.W, z.Z) * y;

    // Demodulate at the written pitch (or one of its overtones). Phase
    // is relative to the first sample of the entire measurement. Reset
    // the oscillator at each hop to limit numerical drift.
    bool Measure(double time, float hz, Span<Vector4> envelope)
    {
        int at = (int)Math.Round(time * Rate) - Hop * (envelope.Length / 2) - Half;
        if (at < 0 || at + (envelope.Length - 1) * Hop + 2 * Half > audio.Samples)
            return false;
        var (s, c) = MathF.SinCos(-MathF.Tau * hz / Rate);
        for (int j = 0; j < envelope.Length; j++)
        {
            audio.ReadStereo(at + j * Hop, samples);
            var (y, x) = MathF.SinCos(-MathF.Tau * hz / Rate * (j * Hop));
            Vector4 value = default;
            for (int i = 0; i < 2 * Half; i++)
            {
                float l = samples[2 * i] * Window[i];
                float r = samples[2 * i + 1] * Window[i];
                value += new Vector4(x * l, y * l, x * r, y * r);
                (x, y) = (x * c - y * s, y * c + x * s);
            }
            envelope[j] = value;
        }
        return true;
    }

    // Find the strongest stationary sinusoid in this short envelope.
    // Limit the search to about 60 cents on either side of the note
    // and stay below the envelope's Nyquist frequency.
    static Vector4 Carrier(ReadOnlySpan<Vector4> envelope, float hz, out float selected)
    {
        float high = 0;
        Vector4 best = default;
        selected = 0;
        int width = (int)Math.Min(70, hz * .072f);
        for (int k = -width; k <= width; k++)
        {
            var (s, c) = MathF.SinCos(-MathF.PI * Hop / Rate * k);
            float x = 1,
                y = 0;
            Vector4 sum = default;
            foreach (Vector4 v in envelope)
            {
                sum += Turn(v, x, y);
                (x, y) = (x * c - y * s, y * c + x * s);
            }
            float power = sum.LengthSquared();
            if (power > high)
            {
                selected = .5f * k;
                high = power;
                best = sum / envelope.Length;
            }
        }
        return best;
    }

    static float Subtract(Span<Vector4> envelope, float hz, out float selected)
    {
        var best = Carrier(envelope, hz, out selected);
        var (a, b) = MathF.SinCos(MathF.Tau * Hop / Rate * selected);
        float level = 0;
        for (int j = 0; j < envelope.Length; j++)
        {
            envelope[j] -= best;
            level += envelope[j].LengthSquared();
            best = Turn(best, b, a);
        }
        return level;
    }

    // A phase reset in a single string can also fit a pair of tones.
    // When both outer windows are clean, extrapolate each to the actual
    // pick time. Preserve the pluck if the two phases disagree there.
    static bool PhaseReset(ReadOnlySpan<Vector4> envelope, float hz)
    {
        const int window = 15;
        static bool Predict(ReadOnlySpan<Vector4> data, int steps, float frequency, out Vector4 phase)
        {
            var value = Carrier(data, frequency, out var offset);
            float total = 0;
            foreach (var z in data)
                total += z.LengthSquared();
            var (s, c) = MathF.SinCos(MathF.Tau * Hop / Rate * offset * steps);
            phase = Turn(value, c, s);
            return total > 0 && value.LengthSquared() * window >= .97f * total;
        }
        int center = envelope.Length / 2;
        return Predict(envelope[..window], center, hz, out var left)
            && Predict(envelope[^window..], center - (envelope.Length - window), hz, out var right)
            && Vector4.Dot(left, right) < .75f * left.Length() * right.Length();
    }

    // Two slightly detuned sustained fundamentals beat against each
    // other. A short window can mistake each peak for a new pluck.
    internal bool Steady(Detection n, bool harmonicsContinue = false)
    {
        const int count = 37;
        Span<Vector4> envelope = stackalloc Vector4[count];
        float hz = Hertz(Bin(n.Pitch));
        if (!Measure(n.Time, hz, envelope))
            return false;
        float energy = 0,
            first = 0,
            last = 0;
        for (int j = 0; j < count; j++)
        {
            float power = envelope[j].LengthSquared();
            energy += power;
            if (j < count / 2 - 1)
                first += power;
            else if (j > count / 2 + 1)
                last += power;
        }
        if (energy < 1e-7f * count || first < .18f * energy || last < .18f * energy)
            return false;
        if (PhaseReset(envelope, hz))
            return false;
        if (harmonicsContinue)
            return true;
        float one = Subtract(envelope, hz, out float offset);
        if (one < .12f * energy)
            return true;
        if (one > .55f * energy)
            return false;
        float two = Subtract(envelope, hz, out float second);
        return two < .12f * energy && Math.Abs(offset - second) >= 2.5f;
    }

    // Reject an isolated shadow only when the whole harmonic family
    // remains coherent across it. A rising partial can be an independent
    // quiet pick, even if the louder string is already fading.
    internal bool RingingChord(Detection n)
    {
        const int half = 5;
        Span<Vector4> envelope = stackalloc Vector4[2 * half + 1];
        float energy = 0,
            residual = 0,
            before = 0,
            after = 0,
            rise = 0;
        for (int h = 1; h <= 5; h++)
        {
            float hz = Hertz(Bin(n.Pitch)) * h;
            if (hz > 5300)
                break;
            if (!Measure(n.Time, hz, envelope))
                return false;
            float early = 0,
                late = 0;
            for (int j = 0; j < envelope.Length; j++)
            {
                float power = envelope[j].LengthSquared();
                energy += power;
                if (j < half - 1)
                    early += power;
                else if (j > half + 1)
                    late += power;
            }
            before += early;
            after += late;
            float extra = Math.Max(0, MathF.Sqrt(late) - 1.4f * MathF.Sqrt(early));
            rise += extra * extra;
            residual += Subtract(envelope, hz, out _);
        }
        return energy > 1e-5f && residual < .10f * energy && rise < .02f * after && after < 1.6f * before;
    }
}
