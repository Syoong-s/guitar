namespace FretStudio.Analysis;

// Many home recordings contain two mono signals panned to two
// fixed positions. For such a mix a stable stereo image can distinguish
// two simultaneous strings even at exactly the same frequency.
internal sealed class StereoFocus
{
    const int Center = 100;

    struct Bin
    {
        internal double Mass,
            Position,
            Lead;

        internal void Add(in Bin other, int sign)
        {
            Mass += sign * other.Mass;
            Position += sign * other.Position;
            Lead += sign * other.Lead;
        }
    }

    readonly Bin[] bins = new Bin[2 * Center + 1];
    double total;
    double leftPower,
        rightPower,
        shared;

    internal void Include(float a, float b, float dot, float chance)
    {
        float sum = a + b;
        if (sum <= 1e-7f)
            return;
        float mass = sum * MathF.Sqrt(sum);
        total += mass;
        leftPower += (double)a * a;
        rightPower += (double)b * b;
        shared += dot;
        if (dot < .985f * a * b)
            return;
        float location = (b - a) / sum;
        ref var bin = ref bins[Center + (int)MathF.Round(Center * location)];
        bin.Mass += mass;
        bin.Position += mass * location;
        bin.Lead += mass * chance;
    }

    internal void Accumulate(StereoFocus frame, int sign)
    {
        total += frame.total * sign;
        leftPower += frame.leftPower * sign;
        rightPower += frame.rightPower * sign;
        shared += frame.shared * sign;
        for (int i = 0; i < bins.Length; i++)
            bins[i].Add(frame.bins[i], sign);
        if (sign < 0)
        {
            Array.Clear(frame.bins);
            frame.total = 0;
            frame.leftPower = frame.rightPower = frame.shared = 0;
        }
    }

    // Ignore neighbours of the first peak when finding the second.
    // The bins cover (R - L) / (R + L) in steps of 0.01.
    int Strongest(int except)
    {
        int peak = -1;
        double best = 0;
        for (int i = 0; i < bins.Length; i++)
        {
            if (Math.Abs(i - except) <= 7)
                continue;
            double value = bins[i].Mass;
            if (i > 0)
                value += .48 * bins[i - 1].Mass;
            if (i + 1 < bins.Length)
                value += .48 * bins[i + 1].Mass;
            if (value > best)
            {
                peak = i;
                best = value;
            }
        }
        return peak;
    }

    Bin Around(int peak)
    {
        Bin sum = default;
        for (int j = Math.Max(0, peak - 2); j <= Math.Min(bins.Length - 1, peak + 2); j++)
            sum.Add(bins[j], 1);
        return sum;
    }

    // Predict the energy after undoing the pan with the candidate
    // mixing matrix. Room reflections can form two stable peaks but
    // the inverse makes two loud copies that largely cancel on summing.
    double Expansion(double x, double y)
    {
        double Output(double pan, double other)
        {
            double a = 1 - other,
                b = 1 + other;
            return (1 + pan * pan) * (a * a * rightPower + b * b * leftPower - 2 * a * b * shared);
        }
        return (Output(x, y) + Output(y, x)) / Math.Max(1e-18, 2 * (x - y) * (x - y) * (leftPower + rightPower));
    }

    internal StageDirection.Pair Direction(StereoFocus?[] history)
    {
        if (total < .01)
            return default;
        int p = Strongest(-bins.Length);
        if (p < 0)
            return default;
        int q = Strongest(p);
        if (q < 0)
            return default;
        var a = Around(p);
        var b = Around(q);
        double minor = Math.Min(a.Mass, b.Mass) / total;
        if (minor < .09)
            return default;
        float x = (float)(a.Position / a.Mass);
        float y = (float)(b.Position / b.Mass);
        double lead = a.Lead / a.Mass - b.Lead / b.Mass;
        double both = (a.Mass + b.Mass) / total;
        double width = Math.Abs(x - y);
        if (both <= .48 || width < .066 || Math.Abs(lead) < .09)
            return default;
        // A single guitarist can change sides between phrases. Require
        // both positions to be populated within the same short blocks.
        double together = 0,
            stable = 0;
        int repeated = 0;
        foreach (var block in history)
        {
            if (block == null || block.total <= 0)
                continue;
            var u = block.Around(p);
            var v = block.Around(q);
            if (u.Mass <= .07 * block.total || v.Mass <= .07 * block.total)
                continue;
            together += block.total;
            if (
                width < .108
                && Math.Abs(u.Position / u.Mass - x) < .008
                && Math.Abs(v.Position / v.Mass - y) < .008
            )
            {
                repeated++;
                stable += block.total;
            }
        }
        static float Scale(double v) => (float)Math.Clamp(v, 0, 1);
        float distance = Scale((width - .085) * 44);
        // Separating closely spaced signals amplifies any error in either axis.
        // Trust a narrow pair only when both peaks stay at the same two
        // locations across several shared blocks and the model can tell
        // their roles apart. Broad reverb or a single moving source
        // should keep the ordinary mask.
        if (repeated >= 5)
            distance = Math.Max(
                distance,
                Scale((width - .066) * 68)
                    * Scale((both - .64) * 7)
                    * Scale((minor - .14) * 12)
                    * Scale((Math.Abs(lead) - .22) * 5)
                    * Scale((stable / total - .16) * 6)
                    * Scale((1.34 - Expansion(x, y)) * 5)
            );
        float trust =
            Scale((minor - .09) * 12)
            * Scale((Math.Abs(lead) - .09) * 6)
            * distance
            * Scale((both - .48) * 6.3)
            * Scale((together / total - .09) * 6);
        if (trust < .025f)
            return default;
        return lead > 0 ? new(x, y, trust) : new(y, x, trust);
    }

    internal readonly struct Projection(StageDirection.Pair axes)
    {
        readonly float scale = axes.Trust > 0 ? .5f / (axes.Lead - axes.Rhythm) : 0;

        internal void Apply(
            float l,
            float li,
            float r,
            float ri,
            ref float u,
            ref float ui,
            ref float v,
            ref float vi
        )
        {
            // L=(1-a)A+(1-b)B, R=(1+a)A+(1+b)B. Bound output in
            // diffuse or cancellation bins to avoid magnifying noise.
            float a = ((1 - axes.Rhythm) * r - (1 + axes.Rhythm) * l) * scale;
            float b = ((1 - axes.Rhythm) * ri - (1 + axes.Rhythm) * li) * scale;
            float energy = 2 * (1 + axes.Lead * axes.Lead) * (a * a + b * b);
            float available = l * l + li * li + r * r + ri * ri;
            float w = axes.Trust;
            if (energy > available * 2)
                w *= Math.Max(0, 1.5f - energy / Math.Max(1e-12f, 4 * available));
            u += w * ((1 - axes.Lead) * a - u);
            ui += w * ((1 - axes.Lead) * b - ui);
            v += w * ((1 + axes.Lead) * a - v);
            vi += w * ((1 + axes.Lead) * b - vi);
        }
    }
}
