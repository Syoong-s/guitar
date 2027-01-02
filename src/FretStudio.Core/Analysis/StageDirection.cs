namespace FretStudio.Analysis;

// Estimate two stable directions over several phrases. This pass has no
// persistent PCM buffers. Only the weighted histogram survives a block.
internal sealed class StageDirection
{
    internal const int Block = PluckMap.Hz / 2;
    const int Radius = 24,
        Bins = StereoProfile.Buckets;

    internal readonly record struct Pair(float Lead, float Rhythm, float Trust);

    readonly Pair[] axes,
        focused;

    internal Pair Focus(int t) => At(focused, t);

    internal bool Separates(int t) => Focus(t).Trust >= .60f;

    internal bool HasFocus => focused.Any(a => a.Trust >= .60f);

    internal StageDirection(int frames)
    {
        axes = new Pair[(frames + Block - 1) / Block];
        focused = new Pair[axes.Length];
    }

    static float Clamp(double x) => (float)Math.Clamp(x, 0, 1);

    static Pair Measure(StereoProfile.Bucket[] histogram)
    {
        double left = 0,
            right = 0,
            cross = 0,
            both = 0,
            lead = 0,
            rhythm = 0,
            total = 0;
        for (int i = 0; i < Bins; i++)
        {
            ref var b = ref histogram[i];
            float a = 2f * i / (Bins - 1) - 1;
            left += a * b.Lead;
            right += a * b.Rhythm;
            cross += b.Cross;
            both += Math.Sqrt(Math.Max(0, b.Left * b.Right));
            lead += b.Lead;
            rhythm += b.Rhythm;
            total += b.Left + b.Right;
        }
        if (total < .01 || both < .001 || Math.Min(lead, rhythm) < .038 * total || cross < .88 * both)
            return default;
        // Let the masks label the two sides. Determine their actual locations
        // from signal energy, independent of whichever part is louder.
        double x = left / lead,
            y = right / rhythm,
            delta = x - y;
        if (Math.Abs(delta) < .014)
            return default;
        double mid = (x + y) * .5,
            lo = 0,
            hi = 0;
        double lower = 0,
            upper = 0;
        for (int j = 0; j < 4; j++)
        {
            lower = upper = lo = hi = 0;
            for (int i = 0; i < Bins; i++)
            {
                float a = 2f * i / (Bins - 1) - 1;
                double weight = histogram[i].Left + histogram[i].Right;
                if (a <= mid)
                {
                    lo += a * weight;
                    lower += weight;
                }
                else
                {
                    hi += a * weight;
                    upper += weight;
                }
            }
            if (Math.Min(lower, upper) < .15 * total)
                return default;
            lo /= lower;
            hi /= upper;
            mid = .5 * (lo + hi);
        }
        double width = hi - lo;
        if (width < .114)
            return default;
        double deviates = 0;
        for (int i = 0; i < Bins; i++)
        {
            float a = 2f * i / (Bins - 1) - 1;
            double d = a <= mid ? a - lo : a - hi;
            deviates += (histogram[i].Left + histogram[i].Right) * d * d;
        }
        double scatter = Math.Sqrt(Math.Max(0, deviates / total));
        // Require two compact, well populated clusters on opposite sides.
        // Preserve the short-term estimate for diffuse effects, mono, or
        // masks already separating the two directions without ambiguity.
        float trust =
            Clamp((cross / both - .884) * 16)
            * Clamp((Math.Min(lower, upper) / total - .16) * 11)
            * Clamp((Math.Abs(delta) - .014) * 54)
            * Clamp((width - .120) * 19)
            * Clamp((.190 - scatter) * 33)
            * Clamp((.68 - scatter / width) * 6);
        trust *= Clamp((Math.Min(hi, -lo) / width - .272) * 10);
        trust *= Clamp((.735 - Math.Abs(delta) / width) * 4);
        trust *= .24f + .76f * Clamp((width - .201) * 8);
        return delta > 0 ? new((float)hi, (float)lo, trust) : new((float)lo, (float)hi, trust);
    }

    internal void Analyze(Action<int, StereoProfile.Bucket[], StereoFocus> analyze, CancellationToken cancel)
    {
        var window = new StereoProfile.Bucket[Bins];
        var history = new StereoProfile.Bucket[2 * Radius + 1][];
        // Half-second blocks, 12 s of context on each side. Retain only
        // one window of histograms and two direction estimates per block.
        var scans = new StereoFocus[history.Length];
        var focus = new StereoFocus();
        for (int i = 0; i < axes.Length + Radius; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var block = history[i % history.Length] ??= new StereoProfile.Bucket[Bins];
            var scan = scans[i % scans.Length] ??= new StereoFocus();
            if (i >= history.Length)
            {
                for (int t = 0; t < Bins; t++)
                    window[t].Add(block[t], -1);
                focus.Accumulate(scan, -1);
                Array.Clear(block);
            }
            if (i < axes.Length)
            {
                analyze(i * Block, block, scan);
                focus.Accumulate(scan, 1);
                for (int t = 0; t < Bins; t++)
                    window[t].Add(block[t], 1);
            }
            if (i >= Radius)
            {
                axes[i - Radius] = Measure(window);
                focused[i - Radius] = focus.Direction(scans);
            }
        }
    }

    internal Pair At(int t) => At(axes, t);

    // Reuse the ordinary block crossfade. The lower-confidence role
    // network alone may have sent both pitches to the same player.
    internal void Align(ReadOnlySpan<Pair> intervals)
    {
        for (int i = 0; i < Math.Min(intervals.Length, axes.Length); i++)
        {
            var p = intervals[i];
            if (p.Trust <= 0)
                continue;
            axes[i] = p;
            if (focused[i].Trust < p.Trust || (focused[i].Lead - focused[i].Rhythm) * (p.Lead - p.Rhythm) < 0)
                focused[i] = p;
        }
    }

    static Pair At(Pair[] axes, int t)
    {
        if (axes.Length == 0)
            return default;
        t = Math.Clamp(t, 0, axes.Length * Block - 1);
        var a = axes[t / Block];
        var b = axes[Math.Min(axes.Length - 1, t / Block + 1)];
        float l = 1f - (t % Block) / (float)Block;
        // When two players swap sides, fade back to the local filter.
        // Interpolating opposite answers produces a fictitious central guitar.
        if ((a.Lead - a.Rhythm) * (b.Lead - b.Rhythm) < 0 && a.Trust > 0 && b.Trust > 0)
            return l > .5f ? a with { Trust = a.Trust * (2 * l - 1) } : b with { Trust = b.Trust * (1 - 2 * l) };
        float u = a.Trust * l,
            v = b.Trust * (1 - l);
        if (u + v < .001f)
            return default;
        float p = u / (u + v);
        return new(a.Lead * p + b.Lead * (1 - p), a.Rhythm * p + b.Rhythm * (1 - p), u + v);
    }
}
