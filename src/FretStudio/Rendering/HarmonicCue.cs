namespace FretStudio.Rendering;

// A ringing string can change register without a second attack. Describe
// the audible change in the fitted tone, not a particular playing technique.
internal sealed record HarmonicCue(int Partial, double Delay, double Offset)
{
    internal string Hint(int line)
    {
        string sound = Partial == 2 ? "八度泛音" : "三倍频泛音";
        return $"{line} 弦 · 泛音突出\n拟合音色中，约 {Delay:0.0} 秒后{sound}更明显。保持延音，无需重拨。";
    }

    internal static HarmonicCue? Find(PerformanceMap.Note note, PerformanceMap clock)
    {
        if (note.Slide || Detect(note.Harmonics, note.Expression, note.Seconds, note.PlayedFraction) is not { } cue)
            return null;

        // The harmonic controls use wall time. The same interval can span
        // tempo changes, and an individual string can start off the grid.
        double left = note.Start,
            right = note.End;
        for (int i = 0; i < 16; i++)
        {
            double mid = (left + right) * .5;
            if (clock.Elapsed(note.Start, mid) < cue.Delay)
                left = mid;
            else
                right = mid;
        }
        return new(cue.Partial, cue.Delay, (left + right) * .5 - note.Written);
    }

    // Evaluate only at layout time. Ignore short peaks, static bright
    // attacks, muted tails and controls beyond a stop on the same string.
    internal static (int Partial, double Delay)? Detect(
        byte[]? color,
        byte[]? expression,
        double seconds,
        double playedFraction
    )
    {
        const int stride = PlayedTone.Controls;
        if (
            color == null
            || seconds < .55
            || playedFraction is <= 0 or > 1
            || color.Length < 8 * stride
            || color.Length % stride != 0
        )
            return null;
        double end = (color.Length / stride - 1) * playedFraction;
        if (end < 7)
            return null;
        double dt = seconds / end;
        int root = 0,
            start = 0,
            family = 0;
        double weight = 0;
        for (int t = 0; t <= end; t++)
        {
            int next = 0;
            double strength = 0;
            if (
                expression is not { Length: > 0 }
                || expression[(int)Math.Round(t / end * (expression.Length - 1))] >= 26
            )
            {
                double total = 0,
                    even = 0,
                    thirds = 0;
                var row = color.AsSpan(t * stride, PlayedTone.Partials);
                for (int h = 1; h <= row.Length; h++)
                {
                    double energy = Power(row[h - 1]);
                    total += energy;
                    if (h % 2 == 0)
                        even += energy;
                    if (h % 3 == 0)
                        thirds += energy;
                }
                if (total > 1e9)
                {
                    if (Power(row[0]) >= .13 * total)
                        root++;
                    if (root >= 3 && root * dt >= .09 && Power(row[0]) < .04 * total)
                    {
                        if (even > .86 * total && even > thirds)
                            next = 2;
                        else if (thirds > .86 * total && thirds > even)
                            next = 3;
                        if (next != 0)
                            strength = Power(row[next - 1]) / total;
                    }
                }
            }
            if (family != next)
            {
                family = next;
                start = t;
                weight = 0;
            }
            if (family == 0)
                continue;
            weight += strength;
            if (t - start >= 5 && (t - start) * dt >= .34 && weight >= .14 * (t - start + 1))
                return (family, start * dt);
        }
        return null;

        // Each control stores a square-root compressed amplitude.
        static double Power(byte level)
        {
            double amplitude = level * level;
            return amplitude * amplitude;
        }
    }
}
