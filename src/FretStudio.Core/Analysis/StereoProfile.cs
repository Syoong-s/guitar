namespace FretStudio.Analysis;

// Learn local panning statistics from the model's confident bins. The small
// 2x2 covariance matrices allow both parts to occupy a frequency at once.
// A centered recording falls back to a scalar mask (no stereo information).
internal sealed class StereoProfile
{
    internal const int Buckets = 61;
    static readonly float[] Smoothing = Enumerable
        .Range(0, 9)
        .Select(i => (float)Math.Exp(-.5 * i * i / 6.25) * .16f)
        .ToArray();

    internal struct Bucket
    {
        public double Lead,
            Rhythm,
            Left,
            Right,
            Cross;

        public void Add(in Bucket b, int sign)
        {
            Lead += sign * b.Lead;
            Rhythm += sign * b.Rhythm;
            Left += sign * b.Left;
            Right += sign * b.Right;
            Cross += sign * b.Cross;
        }
    }

    struct Covariance
    {
        public double Left,
            Right,
            Cross;

        public void Include(in Bucket b, double w)
        {
            Left += b.Left * w;
            Right += b.Right * w;
            Cross += b.Cross * w;
        }

        public readonly (float A, float B, float C) Normalized()
        {
            double energy = Math.Max(1e-10, Left + Right);
            if (energy < 1e-8)
                return (.5f, .5f, 0);
            return ((float)(Left / energy + .005), (float)(Right / energy + .005), (float)(Cross / energy));
        }
    }

    readonly Bucket[] sums = new Bucket[Buckets];
    readonly float[] gain = new float[Buckets];
    (float A, float B, float C) lead,
        rhythm;

    internal void Accumulate(Bucket[] values, int sign)
    {
        for (int i = 0; i < Buckets; i++)
            sums[i].Add(values[i], sign);
    }

    internal void Update((float Lead, float Rhythm, float Trust) scene)
    {
        double a = 0,
            b = 0;
        double correlation = 0,
            power = 0;
        foreach (var item in sums)
        {
            a += item.Lead;
            b += item.Rhythm;
            correlation += item.Cross;
            power += Math.Sqrt(Math.Max(0, item.Left * item.Right));
        }
        scene.Trust *= (float)Math.Clamp((correlation / Math.Max(1e-9, power) - .58) * 2.65, 0, 1);
        double prior = Math.Pow((b + .000001) / (a + .000001), .74);
        double noise = Math.Max(1e-9, .0004 * (a + b));
        Covariance main = default,
            backing = default;
        for (int i = 0; i < Buckets; i++)
        {
            double l = noise,
                r = noise;
            for (int j = Math.Max(0, i - 8); j <= Math.Min(Buckets - 1, i + 8); j++)
            {
                float w = Smoothing[Math.Abs(i - j)];
                l += w * sums[j].Lead;
                r += w * sums[j].Rhythm;
            }
            if (scene.Trust > 0)
            {
                float x = 2f * i / (Buckets - 1) - 1;
                double location = Math.Abs(x - scene.Rhythm) - Math.Abs(x - scene.Lead);
                double tilt = Math.Exp(scene.Trust * Math.Clamp(location * 3.8, -1.45, 1.45));
                l *= tilt;
                r /= tilt;
            }
            double ratio = Math.Clamp(prior * l / r, .019, 53);
            // Position, mask and covariance share observations. Counting
            // the full odds again starves the quieter voice at a crossing.
            gain[i] = (float)Math.Pow(ratio, .46);
            double part = l / (l + r);
            main.Include(sums[i], part * part * part);
            backing.Include(sums[i], (1 - part) * (1 - part) * (1 - part));
        }
        lead = Expected(main, scene.Lead, scene.Trust);
        rhythm = Expected(backing, scene.Rhythm, scene.Trust);
    }

    static (float A, float B, float C) Expected(Covariance measured, float location, float trust)
    {
        var (x, y, z) = measured.Normalized();
        float l = 1 - location,
            r = 1 + location;
        float part = .54f * trust;
        float scale = part / (l * l + r * r);
        return (
            x * (1 - part) + scale * l * l + .009f * part,
            y * (1 - part) + scale * r * r + .009f * part,
            z * (1 - part) + scale * l * r
        );
    }

    internal float Distance => Math.Abs(lead.A - rhythm.A);

    // Odds correction per panning bin, shared across all frequencies.
    float stable;
    readonly float[] ratios = new float[Buckets];

    internal void Correct(StageDirection.Pair scene)
    {
        stable = scene.Trust;
        if (stable <= 0)
            return;
        static (float, float, float) Turn((float A, float B, float C) before, float direction, float w)
        {
            float amp = 2 * direction / (1 + direction * direction);
            float a = .5f * (1 - amp),
                b = .5f * (1 + amp),
                c = MathF.Sqrt(Math.Max(0, a * b)) * .927f;
            return (before.A * (1 - w) + a * w, before.B * (1 - w) + b * w, before.C * (1 - w) + c * w);
        }
        lead = Turn(lead, scene.Lead, stable);
        rhythm = Turn(rhythm, scene.Rhythm, stable);
        float where = (scene.Lead + scene.Rhythm) * .5f;
        float slope = 8.8f * Math.Sign(scene.Lead - scene.Rhythm);
        for (int i = 0; i < Buckets; i++)
        {
            float offset = 2f * i / (Buckets - 1) - 1;
            float delta = 2 * offset / (1 + offset * offset) - 2 * where / (1 + where * where);
            ratios[i] = MathF.Exp(Math.Clamp(slope * delta, -6.4f, 6.4f));
        }
    }

    // Multichannel Wiener estimate R1 * inverse(R1 + R2). A small diagonal
    // loading above keeps the inverse well conditioned near mono.
    internal (float LL, float LR, float RL, float RR) Matrix(float mask, int bucket, float wide = 0)
    {
        float odds = mask * gain[bucket];
        float p = odds / (1 - mask + odds);
        // Keep uncertain bins soft where both guitars are active. A hard
        // split at the same frequency cuts moving notes into short bursts.
        p += .60f * p * (1 - p) * (1 - 2 * p);
        // When position already separates the sources, leave more room
        // for it to override an overconfident single-channel mask.
        if (wide > 0)
            p += wide * p * (1 - p) * (1 - 2 * p);
        if (stable > 0)
        {
            // Cap the influence of a confident mask in the wrong ear.
            float weighted = ratios[bucket] * MathF.Sqrt(mask);
            float post = weighted / (MathF.Sqrt(Math.Max(0, 1 - mask)) + weighted);
            p += stable * (post - p);
        }
        float q = 1 - p;
        var (a, d, b) = lead;
        float u = p * a + q * rhythm.A,
            v = p * d + q * rhythm.B,
            w = p * b + q * rhythm.C;
        float f = p / Math.Max(1e-6f, u * v - w * w);
        return (f * (a * v - b * w), f * (b * u - a * w), f * (b * v - d * w), f * (d * u - b * w));
    }
}
