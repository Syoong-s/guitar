namespace FretStudio.Analysis;

// Recover a single continuous contour relative to the ATTACKED pitch. This
// also represents releasing an already bent string without guessing a fret.
internal sealed class BendTracker(PartEvidence parts)
{
    const int Radius = 16,
        Width = Radius * 2 + 1;
    readonly sbyte[] path = new sbyte[256 * Width];

    // On a separated solo, the oscillation of a held note is often
    // shallower than a quarter tone. The bend classifier deliberately
    // ignores such motion. Measure it from the harmonic ridge only if
    // several consecutive cycles agree in both period and phase.
    internal static short[]? Vibrato(StringTrace trace, int first, int pitch, int length, short[]? initial)
    {
        if (length < 20 || length > 256 || initial?.Any(c => Math.Abs((int)c) >= 60) == true)
            return initial;
        Span<double> cents = stackalloc double[256];
        cents[0] = 0;
        int top = 0;
        for (int i = 1; i < length; i++)
        {
            int best = 0,
                high = trace.Ridge(first + i, pitch, 0);
            for (int k = -2; k <= 2; k++)
            {
                int at = trace.Ridge(first + i, pitch, k);
                if (at > high)
                {
                    high = at;
                    best = k;
                }
            }
            top = Math.Max(top, high);
            int a = trace.Ridge(first + i, pitch, best - 1),
                b = trace.Ridge(first + i, pitch, best + 1);
            double fraction = Math.Clamp(.5 * (b - a) / Math.Max(1, 2 * high - a - b), -.5, .5);
            double shift = (best + fraction) * 25;
            if (high < Math.Max(top - 51, 54) || b > high + 2 || a > high + 2)
                shift = .66 * cents[i - 1];
            cents[i] = shift;
        }
        Span<double> local = stackalloc double[256];
        double power = 0;
        for (int i = 1; i < length; i++)
        {
            double average = 0;
            int low = Math.Max(1, i - 6),
                end = Math.Min(i + 6, length - 1);
            for (int j = low; j <= end; j++)
                average += cents[j];
            local[i] = cents[i] - average / (end - low + 1);
            power += local[i] * local[i];
        }
        if (power < length * 94)
            return initial;
        double bestCycle = 0;
        for (int d = 6; d <= Math.Min(17, length / 3); d++)
        {
            double full = 0,
                half = 0,
                scale = 0;
            for (int i = d + 1; i < length; i++)
            {
                full += local[i] * local[i - d];
                half += local[i] * local[i - d / 2];
                scale += .5 * (local[i] * local[i] + local[i - d] * local[i - d]);
            }
            bestCycle = Math.Max(bestCycle, (full - half) / Math.Max(1, scale));
        }
        if (bestCycle < .97)
            return initial;
        var curve = new short[Math.Min(256, length + 1)];
        for (int i = 1; i < length; i++)
        {
            double value = .57 * cents[i] + .46 * local[i];
            curve[i] = (short)Math.Clamp(Math.Round(value), -58, 58);
        }
        curve[^1] = curve[length - 1];
        return curve;
    }

    // When a window begins mid-bend the sustained pitch may be labelled
    // relative to a different fret. Follow the ridge across that boundary
    // while a second observation still hears the string. Never extend over
    // a separately confirmed attack on the same string.
    internal int Sustain(
        StringTrace trace,
        int first,
        int pitch,
        int length,
        int limit,
        PluckMap? check,
        PluckMap? other
    )
    {
        limit = Math.Min(Math.Min(limit, first + 250), parts.Stage.Frames);
        if (
            length < 8
            || first + length >= limit
            || parts.Peak(first, pitch, PartHead.Moving, 1, length - 1) < .56
                && !(check?.Peak(first, pitch, 1, length - 1, PluckMap.Bend) > .78)
        )
            return length;
        int last = first + length - 1;
        int peak = 0,
            ridge = 0;
        int start = Math.Max(first + 1, last - 10);
        for (int j = start; j < limit; j++)
        {
            var (target, trust) = Anchor(j, pitch, check);
            double best = double.NegativeInfinity;
            int next = ridge;
            int radius = j == start ? Radius : 4;
            for (int k = Math.Max(-Radius, ridge - radius); k <= Math.Min(Radius, ridge + radius); k++)
            {
                var local = trace.Ridge(j, pitch, k);
                double score =
                    local - .94 * Math.Abs(k - ridge) - Math.Min(8, trust * Math.Abs(k - target / 25) * 1.35);
                if (score > best)
                {
                    best = score;
                    next = k;
                }
            }
            ridge = next;
            int power = trace.Ridge(j, pitch, ridge);
            if (j < first + length)
            {
                peak = Math.Max(peak, power);
                continue;
            }
            double sound = parts.Peak(j, pitch, PartHead.Sound, 0, 1);
            double verify = check?.Read(j, pitch, PluckMap.Ring) ?? 0;
            double backup = other?.Read(j, pitch, PluckMap.Ring) ?? 0;
            if (
                j > first + length
                && parts.Peak(j, pitch, PartHead.Attack, 0, 1) > .86
                && trace.Attack(j, pitch).Rise > 4
            )
                break;
            bool same = power >= Math.Max(43, peak - 64);
            double alternate = 0;
            if (same && power >= peak - 42 && j < first + length + 52)
                for (int d = -4; d <= 4; d++)
                {
                    if (d == 0)
                        continue;
                    var (shift, weight) = Motion(parts.Stage, j, pitch + d);
                    double distance = Math.Abs(100 * d + shift - ridge * 25);
                    if (distance > 85 || parts.Stage.Peak(j, pitch + d, PartHead.Lead, -5, 0) > .7)
                        continue;
                    alternate = Math.Max(alternate, weight);
                }
            if (
                sound > .74 && (same || verify > .48)
                || same && (verify > .57 || backup > .71 || trust > .22 || sound > .37)
                || verify > .8 && Math.Max(backup, sound) > .48
                || alternate > .18
            )
                last = j;
            // A masked tail may disappear from the audio for a fraction
            // of a second. Permit a wider search only while the original
            // observation still tracks movement. Silence alone never adds
            // duration: the tail must reappear before the limit.
            int gap =
                parts.Stage.Read(j, pitch, PartHead.Moving) > .41
                && parts.Stage.Read(j, pitch, PartHead.Sound) > .38
                    ? 18
                    : 8;
            if (j - last > gap)
                break;
        }
        return last - first + 1;
    }

    static (double Value, double Weight) Motion(PartMap map, int t, int pitch)
    {
        double active = map.Read(t, pitch, PartHead.Sound);
        double moving = map.Read(t, pitch, PartHead.Moving);
        double confidence = active * (.22 + .78 * moving);
        return (850 * (map.Read(t, pitch, PartHead.Shift) - .5), confidence * confidence);
    }

    (double Cents, double Trust) Anchor(int t, int pitch, PluckMap? technique)
    {
        var (x, p) = Motion(parts.Stage, t, pitch);
        double y = x * p;
        if (parts.Isolated != null)
        {
            var (z, q) = Motion(parts.Isolated, t, pitch);
            y += .77 * q * z;
            p += .77 * q;
        }
        if (technique != null)
        {
            double active = technique.Read(t, pitch, PluckMap.Ring);
            double w = active * technique.Read(t, pitch, PluckMap.Bend);
            w *= w * .45;
            double center = 600 * (technique.Read(t, pitch, PluckMap.Displacement) - .5);
            if (Math.Abs(center) > 245)
                w *= .3;
            y += w * center;
            p += w;
        }
        return (y / Math.Max(p, .001), Math.Min(1, p));
    }

    internal short[]? Follow(
        StringTrace trace,
        int first,
        int pitch,
        int length,
        PluckMap? technique,
        short[]? initial
    )
    {
        length = Math.Min(Math.Min(length, 256), parts.Stage.Frames - first);
        if (length < 7)
            return initial;
        double certainty = parts.Peak(first, pitch, PartHead.Moving, 1, length - 1);
        bool prior = initial?.Any(c => Math.Abs((int)c) >= 64) == true;
        if (certainty < .5 && !prior)
            return initial;
        Span<double> costs = stackalloc double[Width];
        Span<double> next = stackalloc double[Width];
        costs.Fill(1e6);
        costs[Radius] = 0;
        int support = 0;
        // Dynamic programming over quarter-semitones, anchored by the
        // technique and stereo estimates. Permit a reversal anywhere.
        for (int i = 1; i < length; i++)
        {
            int t = first + i;
            var (target, weight) = Anchor(t, pitch, technique);
            if (Math.Abs(target) > 58 && weight > .27)
                support++;
            if (initial != null && weight < .16 && i < initial.Length)
            {
                target = initial[i];
                weight = .16;
            }
            int high = 0;
            for (int k = 0; k < Width; k++)
                high = Math.Max(high, trace.Ridge(t, pitch, k - Radius));
            double audibility = Math.Clamp((high - 26) / 48d, .1, 1);
            for (int k = 0; k < Width; k++)
            {
                int shift = k - Radius;
                double distance = Math.Abs(shift - target / 25);
                double evidence = Math.Min(8, (high - trace.Ridge(t, pitch, shift)) * .5);
                double penalty =
                    weight * Math.Min(6, .39 * distance + .032 * distance * distance)
                    + .23 * evidence * audibility
                    + .018 * Math.Abs(shift);
                double best = double.MaxValue;
                int via = k;
                for (int j = Math.Max(0, k - 4); j <= Math.Min(Width - 1, k + 4); j++)
                {
                    int diff = Math.Abs(j - k);
                    double cost = costs[j] + diff * (.09 + .075 * diff);
                    if (cost < best)
                    {
                        best = cost;
                        via = j;
                    }
                }
                next[k] = best + penalty;
                path[i * Width + k] = (sbyte)via;
            }
            next.CopyTo(costs);
        }
        if (!prior && support < 3)
            return initial;
        int at = 0;
        for (int j = 1; j < Width; j++)
            if (costs[j] < costs[at])
                at = j;
        // Playback interpolates from the start to the end of the note.
        // N frame intervals require N+1 values to keep the measured
        // attacks, bends and releases on their original 20 ms clock.
        var result = new short[Math.Min(length + 1, 256)];
        int raised = 0;
        for (int i = length - 1; i >= 1; i--)
        {
            int shift = at - Radius;
            int t = first + i;
            int lo = trace.Ridge(t, pitch, shift - 1),
                center = trace.Ridge(t, pitch, shift),
                hi = trace.Ridge(t, pitch, shift + 1);
            double fine = Math.Clamp(.5 * (hi - lo) / Math.Max(1, 2 * center - lo - hi), -.5, .5);
            double cents = (shift + fine) * 25;
            var (target, trust) = Anchor(t, pitch, technique);
            cents += Math.Clamp(target - cents, -48, 48) * trust * .33;
            result[i] = (short)Math.Clamp(Math.Round(cents), -400, 400);
            if (Math.Abs((int)result[i]) >= 61)
                raised++;
            at = path[i * Width + at];
        }
        if (raised < 3)
            return initial;
        for (int i = 1; i < length - 1; i++)
            result[i] = (short)Math.Round(.18 * result[i - 1] + .64 * result[i] + .18 * result[i + 1]);
        result[^1] = result[length - 1];
        return result;
    }
}
