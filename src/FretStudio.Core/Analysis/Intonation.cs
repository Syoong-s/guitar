using System.Numerics;
using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// Instantaneous frequency from the ratio of a differentiated Hann
// window to the original short-time Fourier coefficient. The oscillator
// is at the predicted pitch, so both estimates are local to one string.
internal sealed class Intonation(GuitarPreview clip, PartialSpectrum signal)
{
    const int Max = 640,
        Rate = Transcriber.SampleRate,
        Hz = PluckMap.Hz;
    readonly float[] input = new float[4 * Max];

    sealed class Window(int half)
    {
        internal readonly float[] Hann = Enumerable
            .Range(-half, half * 2)
            .Select(k => (float)(.5 + .5 * Math.Cos(k * Math.PI / half)))
            .ToArray();
        internal readonly float[] Delta = Enumerable
            .Range(-half, half * 2)
            .Select(k => (float)(-.5 * Math.Sin(k * Math.PI / half)))
            .ToArray();
    }

    static readonly Window[] Windows = Enumerable.Range(1, Max / 64).Select(i => new Window(i * 64)).ToArray();

    (float Level, float Cents) Partial(float hz, int half, out Coefficient details)
    {
        var window = Windows[half / 64 - 1];
        var (s, c) = MathF.SinCos(MathF.Tau * hz / Rate);
        float x = 1,
            y = 0;
        float l = 0,
            m = 0,
            r = 0,
            n = 0,
            dl = 0,
            dm = 0,
            dr = 0,
            dn = 0;
        int pos = (Max - half) * 2;
        for (int j = 0; j < 2 * half; j++)
        {
            float u = input[pos++],
                v = input[pos++],
                w = window.Hann[j],
                g = window.Delta[j];
            float a = x * u,
                b = y * u,
                e = x * v,
                f = y * v;
            l += a * w;
            m += b * w;
            r += e * w;
            n += f * w;
            dl += a * g;
            dm += b * g;
            dr += e * g;
            dn += f * g;
            (x, y) = (c * x - s * y, s * x + c * y);
        }
        float power = l * l + m * m + r * r + n * n;
        if (power < 1e-10f)
        {
            details = default;
            return (0, 0);
        }
        float instantaneous = (l * dm - m * dl + r * dn - n * dr) * (Rate * .5f / half) / power;
        float error = 1200 * MathF.Log2(Math.Max(.5f, 1 + instantaneous / hz));
        float level = MathF.Sqrt(2 * power) / half;
        details = new(level, hz + instantaneous, hz, l, m, r, n);
        return (level, error);
    }

    (float Shift, float Confidence) At(int p, double frame, float cents)
    {
        int center = (int)Math.Round(frame * Rate / Hz);
        if (center < Max || center + Max >= clip.Samples)
            return default;
        float level = signal.Level((int)Math.Round(frame));
        if (level < .04f * signal.Reference)
            return default;
        clip.ReadStereo(center - Max, input);
        float hz = Hertz(Bin(p)) * MathF.Pow(2, cents / 1200);
        int length = Math.Clamp((int)MathF.Round(5 * Rate / hz / 64), 3, Max / 64) * 64;
        Span<float> delta = stackalloc float[6];
        Span<float> w = stackalloc float[6];
        float high = 0f,
            total = 0;
        int strongest = 0;
        for (int i = 0; i < w.Length; i++)
        {
            float f = hz * (i + 1) * (1 + .000012f * i * (i + 2));
            int half = Math.Max(128, Math.Min(length, 64 * (int)(Rate * 15 / f / 64 + .5f)));
            var (a, b) = Partial(f, half, out _);
            delta[i] = b;
            w[i] = a < .04f * level || Math.Abs(b) > 89 ? 0 : a * a / (1 + .12f * i);
            if (w[i] > high)
            {
                strongest = i;
                high = w[i];
            }
            total += w[i];
        }
        if (high < .11f * level * level)
            return default;
        float weight = 0,
            odd = 0,
            v = 0;
        for (int i = 0; i < w.Length; i++)
        {
            float d = (delta[i] - delta[strongest]) / 21;
            if (Math.Abs(d) >= 1)
                continue;
            float mass = w[i] * (1 - d * d);
            if ((i & 1) == 0)
                odd += mass;
            weight += mass;
            v += mass * delta[i];
        }
        if (weight < .64f * total || odd < .028f * weight)
            return default;
        float value = v / weight;
        if (Math.Abs(value) > 30 && high > .97f * weight && strongest > 0)
            return default;
        float conf = Math.Clamp(weight / (.84f * level * level), .24f, 1) * Math.Min(1, weight / total * 1.08f);
        return (value, conf);
    }

    readonly record struct Coefficient(float Level, float Hz, float Axis, float Lx, float Ly, float Rx, float Ry)
    {
        internal float Error(Coefficient before, int elapsed, int half)
        {
            float dot = Lx * before.Lx + Ly * before.Ly + Rx * before.Rx + Ry * before.Ry;
            float cross = Ly * before.Lx - Lx * before.Ly + Ry * before.Rx - Rx * before.Ry;
            float phase =
                ((Axis - before.Axis) * half - (Hz + before.Hz) * .5f * elapsed) / Rate
                - MathF.Atan2(cross, dot) / MathF.Tau;
            return Math.Abs(phase - MathF.Round(phase));
        }
    }

    Coefficient Peak(float hz, int half)
    {
        float gap = Rate * .31f / half;
        int size = Math.Clamp((int)MathF.Round(hz * .045f / gap), 1, 7);
        Coefficient loudest = default;
        for (int k = -size; k <= size; k++)
        {
            Partial(hz + k * gap, half, out var bin);
            if (bin.Level > loudest.Level)
                loudest = bin;
        }
        if (Math.Abs(loudest.Hz - hz) > hz * .08f)
            return default;
        Partial(loudest.Hz, half, out var result);
        return result;
    }

    // The new pick can land very close to the phase of the old note.
    // Look for a short mute in the isolated waveform between two
    // sounding sections. Integrate at least two periods of this pitch
    // so that a zero crossing cannot supply the dip.
    internal bool MutedBetween(int pitch, double time)
    {
        int center = (int)Math.Round(time * Rate);
        int span = (int)Math.Ceiling(2 * Rate / Hertz(Bin(pitch)));
        if (span > 200 || center < 2 * Max || center + 2 * Max >= clip.Samples)
            return false;
        clip.ReadStereo(center - 2 * Max, input);
        double before = Energy(Max, Max);
        clip.ReadStereo(center, input);
        double after = Energy(Max, Max);
        double threshold = Math.Min(before, after) * .09 * span / Max;
        if (threshold <= 1e-9)
            return false;
        clip.ReadStereo(center - Max, input);
        int limit = Max + Rate / Hz;
        for (int i = Max - Rate / Hz; i + span <= limit; i += span / 4)
            if (Energy(i, span) < threshold)
                return true;
        return false;

        double Energy(int offset, int length)
        {
            double power = 0;
            for (int j = 2 * offset; j < 2 * (offset + length); j++)
                power += input[j] * input[j];
            return power;
        }
    }

    // Estimate power on this pitch alone, about every 5 ms. Use
    // short windows to catch the mute before a second pick even
    // when the whole chord gets louder. A silent string is not proof.
    internal bool HeldAcross(int pitch, double time)
    {
        const int hop = 110;
        int center = (int)Math.Round(time * Rate);
        if (center < Max + 16 * hop || center + Max + 16 * hop >= clip.Samples)
            return false;
        float fundamental = Hertz(Bin(pitch));
        int partials = Math.Min(7, (int)(9250f / fundamental));
        float before = 0,
            after = 0,
            low = float.PositiveInfinity;
        for (int i = -16; i <= 16; i++)
        {
            if (i is > -12 and < -8 or >= 8 and < 12)
                continue;
            clip.ReadStereo(center + i * hop - Max, input);
            float energy = 0;
            for (int h = 1; h <= partials; h++)
            {
                float level = Partial(h * fundamental, 256, out _).Level;
                energy += level * level;
            }
            if (i <= -12)
                before += energy;
            else if (i >= 12)
                after += energy;
            else
                low = Math.Min(energy, low);
        }
        before *= .2f;
        after *= .2f;
        return low > signal.Reference * signal.Reference * .0001f
            && low > .10f * before
            && low > .06f * after
            // A coherent, large phase reversal at two resolutions is
            // more persuasive than the dip when the string was not muted.
            && Discontinuity(center, fundamental, 320, 256) + Discontinuity(center, fundamental, 512, 384) < 2.9f;
    }

    // Compare four equidistant windows on the same string. With a held
    // pitch the middle phase advance should match the one before and
    // the one after, even with detuning or a sudden change of gain.
    // Disagreement between the outside windows reduces their vote.
    internal bool Interrupted(int pitch, double time)
    {
        int center = (int)Math.Round(time * Rate);
        if (center < 3 * 512 + Max || center + 3 * 512 + Max >= clip.Samples)
            return false;
        float fundamental = Hertz(Bin(pitch));
        return Discontinuity(center, fundamental, 320, 256) + Discontinuity(center, fundamental, 512, 384) > 1.0f;
    }

    static Vector2 Rotation(Coefficient a, Coefficient b)
    {
        var z = new Vector2(
            a.Lx * b.Lx + a.Ly * b.Ly + a.Rx * b.Rx + a.Ry * b.Ry,
            a.Lx * b.Ly - a.Ly * b.Lx + a.Rx * b.Ry - a.Ry * b.Rx
        );
        return z / Math.Max(1e-12f, z.Length());
    }

    float Discontinuity(int center, float fundamental, int gap, int half)
    {
        int count = Math.Min(7, (int)(7900 / fundamental));
        Span<Coefficient> points = stackalloc Coefficient[4 * 7];
        for (int i = 0; i < 4; i++)
        {
            clip.ReadStereo(center + (2 * i - 3) * gap - Max, input);
            for (int h = 1; h <= count; h++)
                Partial(fundamental * h * (1 + .000012f * (h * h - 1)), half, out points[(h - 1) * 4 + i]);
        }
        float total = 0,
            slip = 0;
        for (int j = 0; j < 4 * count; j += 4)
        {
            var a = points[j + 1];
            var b = points[j + 2];
            float w = a.Level * b.Level;
            var predicted = (Rotation(points[j], a) + Rotation(b, points[j + 3])) * .5f;
            var across = Rotation(a, b);
            total += w;
            slip += w * (predicted.Length() - Vector2.Dot(across, predicted));
        }
        return total > 1e-10f ? slip / total : 0;
    }

    // Recheck disputed attacks every 10 ms. A new pluck disturbs
    // amplitude and phase together. A held vibrato can move through
    // the starting pitch without interrupting all of its partials.
    internal bool Connected(Detection a, Detection b)
    {
        float hz = Hertz(Bin(a.Pitch));
        int t = Start(b);
        float loudest = 0,
            continuous = 0;
        Span<float> trajectory = stackalloc float[17];
        for (int h = 1; h <= 3; h++)
        {
            float f = hz * h;
            int half = f < 350 ? 448 : 320;
            float low = float.MaxValue,
                high = 0,
                largest = 0,
                slip = 0,
                rotation = 0,
                agreement = 0;
            int aligned = 0,
                supported = 0,
                was = 0;
            Coefficient prior = default;
            for (int i = -8; i <= 8; i++)
            {
                double frame = t + .5 * i;
                int j = (int)Math.Round(frame * Rate / Hz);
                if (j < Max || j + Max >= clip.Samples)
                    return false;
                clip.ReadStereo(j - Max, input);
                float expected = Position(i < 0 ? a : b, frame);
                var point = Peak(f * MathF.Pow(2, expected / 1200), half);
                if (point.Level <= 0)
                {
                    low = 0;
                    break;
                }
                trajectory[i + 8] = point.Hz;
                float cents = 1200 * MathF.Log2(point.Hz / f);
                if (Math.Abs(cents - expected) < 42)
                    aligned++;
                largest = Math.Max(largest, Math.Abs(cents));
                low = Math.Min(low, point.Level);
                high = Math.Max(high, point.Level);
                float ratio = point.Level / Math.Max(1e-6f, signal.Level((int)Math.Round(frame)));
                if (ratio > .48f)
                    supported++;
                agreement += Math.Abs(cents - expected);
                if (i > -8)
                {
                    float d = point.Error(prior, j - was, half);
                    rotation += d;
                    slip = Math.Max(slip, d);
                }
                prior = point;
                was = j;
            }
            loudest = Math.Max(loudest, high);
            if (
                supported >= 11
                && low > .32f * high
                && high > .18f * signal.Reference
                && aligned >= 10
                && largest > 40
                && slip < .068f
                && rotation < .43f
                && agreement < 17 * 40
                && Smooth(trajectory, half)
            )
                continuous = Math.Max(continuous, high);
        }
        // A fresh attack can reset the fundamental by half a cycle
        // while leaving the second partial almost exactly in phase.
        return continuous > .8f * loudest;
    }

    // On opposite sides of a disputed pluck the pitch tracker starts
    // each note at its base fret. Measure the *incoming* frequency even
    // when the new estimate has been reset to zero for a frame or two.
    internal bool Carries(Detection a, Detection b)
    {
        int t = Start(b);
        float before = Position(a, t - 1);
        float after = Position(b, t + 2);
        float center = .5f * (before + after);
        if (Math.Abs(after - before) > 110)
            return false;
        float frequency = Hertz(Bin(a.Pitch)) * MathF.Pow(2, center / 1200);
        int stable = 0;
        bool clear = false,
            odd = false;
        for (int h = 1; h <= 4; h++)
        {
            float f = frequency * h * (1 + .000012f * (h * h - 1));
            int half = f < 350 ? 448 : 320;
            float high = 0,
                low = float.MaxValue,
                slip = 0,
                drift = 0,
                miss = 0;
            int close = 0,
                supported = 0;
            Coefficient last = default;
            int was = 0;
            for (int i = -4; i <= 4; i++)
            {
                int at = (int)Math.Round((t + .5 * i) * Rate / Hz);
                if (at < Max || at + Max >= clip.Samples)
                    return false;
                clip.ReadStereo(at - Max, input);
                var (level, offset) = Partial(f, half, out var point);
                if (level <= 0)
                {
                    low = 0;
                    break;
                }
                if (level > .2f * signal.Level((int)Math.Round(t + .5 * i)))
                    supported++;
                if (Math.Abs(offset) < 55)
                    close++;
                miss += Math.Abs(offset);
                high = Math.Max(high, level);
                low = Math.Min(low, level);
                if (i > -4)
                {
                    float error = point.Error(last, at - was, half);
                    slip = Math.Max(slip, error);
                    drift += error;
                }
                last = point;
                was = at;
            }
            if (
                supported >= 6
                && close >= 7
                && high > .06f * signal.Reference
                && low > .05f * high
                && slip < .055f
                && drift < .18f
                && miss < 9 * 36
            )
            {
                stable++;
                clear |= low > .18f * high;
                odd |= (h & 1) != 0;
            }
        }
        return stable >= 2 && clear && odd;
    }

    static bool Smooth(Span<float> pitch, int half)
    {
        // A phase step spread across a Hann window looks like a short
        // frequency spike. Remove the smooth slope and curvature of
        // vibrato, then compare the spike with the local noise floor.
        int count = pitch.Length - 3;
        for (int i = 0; i < count; i++)
            pitch[i] = Math.Abs(pitch[i + 3] - 3 * pitch[i + 2] + 3 * pitch[i + 1] - pitch[i]);
        var changes = pitch[..count];
        changes.Sort();
        float median = .5f * (changes[count / 2 - 1] + changes[count / 2]);
        return changes[^1] <= 4 * median + 4 * 320f / half;
    }

    // Use twice the normal time resolution where vibrato is audible.
    // Stay with the original path for wide bends and slides, and never
    // turn ordinary intonation drift into a written half-step bend.
    internal Detection Refine(Detection n)
    {
        if (
            n.Slide
            || n.Strength < NoteFusion.Floor
            || n.Duration is < .14 or > 5
            || n.Cents is not { Length: >= 4 } old
            || Music.PlayedTone.Wide(old)
            || !old.Any(c => Math.Abs((int)c) > 31)
        )
            return n;
        int size = Math.Clamp((int)Math.Round(n.Duration * 100), 12, 255);
        int max = 0;
        foreach (short shift in old)
            max = Math.Max(max, Math.Abs((int)shift));
        if (max > 394)
            return n;
        Span<float> values = stackalloc float[256],
            weights = stackalloc float[256];
        values.Clear();
        weights.Clear();
        float limit = max < 60 ? 59 : 400;
        int samples = 0;
        for (int k = 2; k < size - 1; k++)
        {
            double frame = (n.Time + n.Duration * k / size) * Hz;
            float expected = Position(n, frame);
            var (shift, strength) = At(n.Pitch, frame, expected);
            values[k] = shift;
            weights[k] = strength;
            if (strength > 0)
                samples++;
        }
        if (samples < 5 || samples < size * .18)
            return n;
        var curve = new short[size + 1];
        for (int j = 0; j <= size; j++)
        {
            float d = values[j],
                w = weights[j];
            if (w > 0)
            {
                float original = Position(n, (n.Time + n.Duration * j / size) * Hz);
                float near = Position(n, (n.Time + n.Duration * Math.Max(0, j - 3) / size) * Hz);
                float next = Position(n, (n.Time + n.Duration * Math.Min(size, j + 3) / size) * Hz);
                bool modulation = Math.Abs(original - next) > 10 || Math.Abs(original - near) > 10;
                w *= modulation ? 1 : .36f;
                if (Math.Abs(d) > 21 && Math.Abs(near - next) > 55)
                    w *= .28f;
            }
            if (w > 0)
            {
                float a = weights[j - 1],
                    b = weights[j + 1];
                float left = values[j - 1],
                    right = values[j + 1];
                if (
                    Math.Abs(d) > 13
                    && (a < .15f || Math.Abs(left - d) > 24)
                    && (b < .15f || Math.Abs(right - d) > 24)
                )
                    w *= .1f;
                else if (
                    Math.Abs(d) > 25
                    && (a < .25f || Math.Abs(left - d) > 35 || b < .25f || Math.Abs(right - d) > 35)
                )
                    w *= .52f;
            }
            double time = (n.Time + n.Duration * j / size) * Hz;
            curve[j] = (short)Math.Clamp(MathF.Round(Position(n, time) + w * d * .91f), -limit, limit);
        }
        return n with { Cents = curve };
    }
}
