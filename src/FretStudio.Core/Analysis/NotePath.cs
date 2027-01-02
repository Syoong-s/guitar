using FretStudio.Music;

namespace FretStudio.Analysis;

// Keep the fret where the player picked separate from the pitch that
// is audible now. The learned contour is a prior. A path must also explain
// the sequence of measured harmonics on this particular isolated track.
internal sealed class NotePath(PartialSpectrum signal, PitchField field)
{
    const int Radius = 20,
        Width = 2 * Radius + 1;
    const int Hz = PluckMap.Hz;
    internal const int InitialFrames = 5 * Hz;
    readonly byte[] back = new byte[Width * 256];
    readonly float[] fine = new float[Width * 256];
    static readonly float[] Table = Enumerable
        .Range(0, PitchField.Positions + 2 * Radius)
        .Select(j => (float)(Guitar.Hertz(40) * Math.Pow(2, (j - 2 - Radius) / 60.0)))
        .ToArray();

    internal static int Start(Detection n) => (int)Math.Round(Hz * n.Time);

    internal static int Steps(Detection n) => Math.Clamp((int)Math.Round(Hz * n.Duration), 2, InitialFrames);

    internal static int Bin(int pitch) => (pitch - 40) * 5 + 2;

    internal static float Hertz(int bin) => Table[bin + Radius];

    internal static float Position(Detection n, double frame)
    {
        if (n.Cents is not { Length: >= 2 } c)
            return 0;
        double p = Math.Clamp((frame / Hz - n.Time) / n.Duration, 0, 1) * (c.Length - 1);
        int j = Math.Min((int)p, c.Length - 2);
        return c[j] + (float)(p - j) * (c[j + 1] - c[j]);
    }

    // Narrower peaks in the high harmonics provide a more accurate pitch
    // than rounding the fundamental to the center of its FFT bin.
    float Evidence(int t, int bin, out float correction)
    {
        float f = Hertz(bin);
        float power = 0,
            sum = 0,
            den = 0,
            first = 0,
            odd = 0;
        for (int h = 1; h <= 10; h++)
        {
            float hz = f * h * (1 + .000012f * (h * h - 1));
            if (hz > 9400)
                break;
            float width = Math.Min(.42f * f, 4.6f + .018f * hz);
            var p = signal.Find(t, hz, width);
            if (p.Level == 0)
                continue;
            float v = p.Level * p.Level;
            if (h == 1)
                first = v;
            if ((h & 1) != 0)
                odd += v;
            power += v / (.88f + .12f * h);
            float w = v * Math.Min(1, hz * .002f);
            sum += w * ((p.Hz - hz) / hz);
            den += w;
        }
        correction = Math.Clamp(1731.23f * sum / Math.Max(1e-16f, den), -16, 16);
        float a = MathF.Sqrt(power) + .22f * MathF.Sqrt(first) + .19f * MathF.Sqrt(odd);
        return Math.Min(1.9f, a / (signal.Level(t) + .016f * signal.Reference));
    }

    // A new chord can pull a fading partial onto a different fret.
    // Validate the first-pass bend before it becomes a strong path prior.
    // A displaced peak alone could be a different string being picked.
    bool Supported(Detection n, int first, int length)
    {
        int pitch = n.Pitch,
            slot = Bin(pitch);
        int displaced = 0,
            tracked = 0,
            aligned = 0,
            heard = 0,
            acoustic = 0;
        bool connected = false,
            picked = false;
        for (int t = first + 1; t < first + length; t++)
        {
            float delta = Position(n, t);
            if (Math.Abs(delta) < 58)
                continue;
            displaced++;
            float motion = field.Read(t, pitch, PitchField.Motion);
            float sustain = field.Read(t, pitch, PitchField.Sustain);
            float shift = (field.Read(t, pitch, PitchField.Shift) - .5f) * 850;
            float error = Math.Abs(shift - delta);
            if (motion > .33f && sustain > .23f && error < 70 && Math.Sign(delta) == Math.Sign(shift))
                tracked++;
            // A quiet solo may have low posterior probability but retain
            // a consistent contour over the whole movement.
            if (error < 38 && Math.Abs(shift) > 55)
                aligned++;
            float at = field.Sound(t, pitch, (int)delta);
            float root = field.Sound(t, pitch);
            bool distinct = at > .48f && at > root + .22f;
            if (distinct)
                heard++;
            int offset = Math.Clamp((int)Math.Round(delta * .05f), -Radius, Radius);
            float fit = Evidence(t, slot + offset, out _);
            bool ridge = fit > .72f && fit > Evidence(t, slot, out _) + .25f;
            if (ridge && at + .38f > root)
                acoustic++;
            if (displaced <= 3)
            {
                int neighbor = pitch + (int)Math.Round(delta / 100);
                picked |= field.Peak(t, neighbor, PitchField.Attack, -4, 3) > .72f;
                connected |= distinct || ridge;
            }
        }
        if (
            displaced == 0
            || tracked >= Math.Clamp((displaced + 5) / 6, 2, 5)
            || aligned >= Math.Max(3, (displaced + 1) / 2)
        )
            return true;
        // A well-supported harmonic trajectory may bridge a false
        // onset even when the note detector reports a second pluck.
        return connected
            && (
                acoustic >= Math.Max(picked && displaced * 3 < length ? 5 : 3, (displaced + 2) / 3)
                || !picked && heard >= Math.Max(2, (displaced + 1) / 2)
            );
    }

    internal short[]? Follow(Detection n, bool recovered)
    {
        int first = Start(n),
            pitch = n.Pitch,
            origin = Bin(pitch);
        int length = Steps(n);
        bool bend = n.Cents?.Any(c => Math.Abs((int)c) >= 60) == true;
        if (bend && !recovered && !Supported(n, first, length))
        {
            n = n with { Cents = null };
            bend = false;
        }
        bool moving = bend;
        int strong = 0;
        for (int i = 1; i < length; i++)
        {
            int t = first + i;
            if (
                field.Read(t, pitch, PitchField.Motion) > .69f
                && field.Read(t, pitch, PitchField.Sustain) > .64f
                && Math.Abs(field.Read(t, pitch, PitchField.Shift) - .5f) > .086f
            )
                strong++;
        }
        moving |= strong >= 3;
        int limit = moving ? Radius : 2;
        Span<float> prev = stackalloc float[Width];
        Span<float> next = stackalloc float[Width];
        prev.Fill(float.NegativeInfinity);
        prev[Radius] = 0;
        float last = 0;
        for (int i = 0; i < length; i++)
        {
            int t = first + i;
            float prior = Position(n, t);
            float motion = field.Read(t, pitch, PitchField.Motion);
            float held = field.Read(t, pitch, PitchField.Sustain);
            float amount = (field.Read(t, pitch, PitchField.Shift) - .5f) * 850;
            float trust = Math.Clamp((held - .32f) * 1.8f, 0, 1) * (.2f + .8f * motion);
            next.Fill(float.NegativeInfinity);
            for (int k = -limit; k <= limit; k++)
            {
                int j = k + Radius;
                float cents = k * 20;
                if (i == 0 && Math.Abs(k) > 3)
                    continue;
                // Do not borrow a moving partial from another string simply
                // because it is louder. At least one contour must approach it.
                if (Math.Abs(cents - prior) > 76 && (trust < .18f || Math.Abs(cents - amount) > 89))
                    continue;
                float best = float.NegativeInfinity;
                int at = Radius;
                for (int p = Math.Max(0, j - 6); p <= Math.Min(Width - 1, j + 6); p++)
                {
                    float delta = Math.Abs(j - p);
                    float change = bend ? Math.Min(delta, Math.Abs((j - p) - (prior - last) * .05f)) : delta;
                    float score = prev[p] - .088f * change - .019f * delta * delta;
                    if (score > best)
                    {
                        best = score;
                        at = p;
                    }
                }
                if (float.IsNegativeInfinity(best))
                    continue;
                int z = i * Width + j;
                back[z] = (byte)at;
                float sound = field.At(t, origin + k);
                float power = Evidence(t, origin + k, out fine[z]);
                float cost =
                    (
                        bend ? .0088f
                        : recovered ? .0027f
                        : .0046f
                    ) * Math.Min(190, Math.Abs(cents - prior));
                cost += .0036f * trust * Math.Min(180, Math.Abs(cents - amount));
                if (i < 2)
                    cost += Math.Abs(cents - prior) * .008f;
                next[j] = best + 1.27f * power + .48f * sound - cost;
            }
            last = prior;
            next.CopyTo(prev);
        }
        int bin = Radius;
        for (int j = 0; j < Width; j++)
            if (prev[j] > prev[bin])
                bin = j;
        if (float.IsNegativeInfinity(prev[bin]))
            return n.Cents;
        Span<float> offset = stackalloc float[256];
        for (int i = length - 1; i >= 0; i--)
        {
            int z = i * Width + bin;
            float measured = (bin - Radius) * 20 + fine[z];
            float reference = Position(n, first + i);
            if (bend && Math.Abs(reference - measured) < 40)
                measured = .50f * reference + .50f * measured;
            offset[i] = measured;
            bin = back[z];
        }
        var result = new short[length + 1];
        int excursions = 0,
            maximum = 0;
        for (int i = 0; i < length; i++)
        {
            float value =
                .18f * offset[Math.Max(0, i - 1)] + .64f * offset[i] + .18f * offset[Math.Min(i + 1, length - 1)];
            if (i == 0 && bend)
                value = Position(n, first);
            result[i] = (short)Math.Clamp(Math.Round(value), -400, 400);
            int a = Math.Abs((int)result[i]);
            if (a >= 60)
                excursions++;
            maximum = Math.Max(maximum, a);
        }
        result[length] = result[length - 1];
        if (maximum < 5 || !bend && maximum >= 60 && excursions < 3)
            return n.Cents;
        return result;
    }
}
