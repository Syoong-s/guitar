using FretStudio.Music;

namespace FretStudio.Analysis;

// A stationary backing string can mask the first two partials of a
// quarter-tone bend. The displacement is easier to measure on the higher
// harmonics. Search only near an already verified moving fundamental.
internal static class SmallBend
{
    internal static bool Refine(PartialSpectrum signal, int first, int pitch, short[] path)
    {
        if (
            path.Length is < 12 or > 85
            || Math.Abs((int)path[0]) > 27
            || path.Max() is < 27 or >= 65
            || path.Min() < -25
            || path[^1] < 15
        )
            return false;
        int limit = path.Length - 1;
        int start = Math.Max(0, limit - 19);
        Span<short> rising = stackalloc short[20];
        float f = (float)Guitar.Hertz(pitch);
        for (int j = start; j <= limit; j++)
        {
            float best = 0;
            int selected = -1;
            for (int cents = Math.Max(0, (path[j] - 30) / 5 * 5); cents <= Math.Min(80, path[j] + 42); cents += 5)
            {
                float hz = f * MathF.Pow(2, cents / 1200f);
                int hits = 0,
                    odd = 0;
                float power = 0;
                for (int h = 3; h <= 11; h++)
                {
                    float partial = hz * h * (1 + .000012f * (h * h - 1));
                    if (partial > 8000)
                        break;
                    var peak = signal.Find(first + j, partial, .00925f * partial);
                    float w = Math.Min(1.5f, peak.Level / (.20f * signal.Reference));
                    power += w;
                    if (w > .26f)
                    {
                        hits++;
                        odd += h & 1;
                    }
                }
                if (hits >= 3 && odd > 0 && power > Math.Max(2.05f, best))
                {
                    best = power;
                    selected = cents;
                }
            }
            rising[j - start] = (short)selected;
        }
        // A single spurious peak, a constant tuning offset, or one
        // oscillation of vibrato is insufficient. Require a gradual rise
        // through the middle of the interval and a supported destination.
        int last = limit - start;
        if (rising[last] < 48)
            last--;
        if (rising[last] < 48 || rising[last - 1] < 45 || rising[last - 2] < 40)
            return false;
        int begin = last,
            middle = 0,
            stable = 0;
        while (begin > 0)
        {
            int previous = rising[begin - 1],
                change = rising[begin] - previous;
            if (previous < 0 || change is < -5 or > 15)
                break;
            if (previous is >= 24 and <= 42)
                middle++;
            if (previous <= 24)
                stable++;
            begin--;
        }
        if (last - begin < 8 || stable < 2 || middle < 3 || rising[last] - rising[begin] < 35)
            return false;
        for (int j = begin; j <= last; j++)
            path[start + j] = rising[j];
        if (start + last < limit)
            path[limit] = rising[last];
        return true;
    }
}
