using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // A fast vibrato can have two or three peaks above the pitch of the
    // fret without looking like one lasting bend. Retain the timing of
    // the measured excursions after sub-frame alignment of the attack.
    internal Detection Vibrato(Detection n)
    {
        if (
            n.Strength < NoteFusion.Floor
            || n.Slide
            || n.Pitch < 49
            || n.Duration is < .15 or > 4.96
            || n.Cents?.Any(c => Math.Abs((int)c) > 398) == true
        )
            return n;
        int p = n.Pitch;
        int start = (int)Math.Floor(n.Time * Hz);
        int length = Math.Min(
            251,
            Math.Min(signal.Frames - start, (int)Math.Ceiling((n.Time + n.Duration) * Hz) - start + 1)
        );
        if (start < 0 || length < 7)
            return n;
        Span<float> tuned = stackalloc float[252];
        Span<float> confidence = stackalloc float[252];
        int support = 0,
            large = 0,
            peaks = 0;
        float strongest = 0;
        for (int i = 0; i < length; i++)
        {
            int t = start + i;
            float original = Position(n, t);
            tuned[i] = original;
            confidence[i] = 0;
            if (i < 2 || t >= signal.Frames)
                continue;
            float motion = field.Read(t, p, PitchField.Motion);
            float held = field.Read(t, p, PitchField.Sustain);
            if (motion < .67f || held < .72f)
                continue;
            float amount = (field.Read(t, p, PitchField.Shift) - .5f) * 850;
            if (Math.Abs(amount - original) > 122 || field.Sound(t, p, (int)amount) < .53f)
                continue;
            float level = signal.Level(t);
            if (level < .053f * signal.Reference)
                continue;
            float f = Hertz(Bin(p)) * MathF.Pow(2, amount / 1200);
            float power = 0,
                odd = 0,
                sum = 0,
                weights = 0,
                high = 0;
            for (int h = 1; h <= 9; h++)
            {
                float center = f * h * (1 + .000012f * (h * h - 1));
                if (center > 9000)
                    break;
                float width = Math.Min(.39f * f, 3.4f + .022f * center);
                var peak = signal.Find(t, center, width);
                if (peak.Level < level * .045f)
                    continue;
                float error = 1731.23f * (peak.Hz - center) / center;
                if (Math.Abs(error) > 43)
                    continue;
                float e = peak.Level * peak.Level;
                power += e;
                if ((h & 1) > 0)
                    odd += e;
                high = Math.Max(high, e);
                float w = e * Math.Min(1, center * .0037f);
                weights += w;
                sum += w * error;
            }
            if (high < .16f * level * level || odd < .022f * power || weights <= 0)
                continue;
            float measured = amount + sum / weights;
            if (Math.Abs(measured - original) > 119)
                continue;
            if (Math.Abs(measured) > 58)
                large++;
            strongest = Math.Max(strongest, Math.Abs(measured));
            if (i > 2 && Math.Abs(measured) > 48 && Math.Abs(tuned[i - 1]) <= 48 && motion > .8f)
                peaks++;
            support++;
            confidence[i] = Math.Clamp(1.26f * high / (level * level), .24f, .94f) * motion * held;
            tuned[i] = measured;
        }
        if (support < 5)
            return n;
        int originalPeak = n.Cents?.Max(c => Math.Abs((int)c)) ?? 0;
        bool rapid = peaks >= 2 && strongest >= 71;
        if (originalPeak < 60 && !rapid)
            return n;
        int size = Math.Max(n.Cents?.Length ?? 2, length);
        var result = new short[size];
        for (int j = 0; j < size; j++)
        {
            double t = (n.Time + j * n.Duration / (size - 1)) * Hz;
            double frame = Math.Clamp(t - start, 0, length - 1.00001);
            int i = (int)frame;
            float u = (float)(frame - i);
            float value = Position(n, t);
            float d0 = confidence[i] * (tuned[i] - Position(n, start + i));
            float d1 = confidence[i + 1] * (tuned[i + 1] - Position(n, start + i + 1));
            float correction = d0 + u * (d1 - d0);
            value += correction * (rapid || Math.Abs(correction) < 33 ? 1f : .52f);
            int limit = large < 3 && originalPeak < 60 ? 59 : 400;
            result[j] = (short)Math.Clamp((int)MathF.Round(value), -limit, limit);
        }
        return n with { Cents = result };
    }
}
