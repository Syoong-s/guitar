namespace FretStudio.Analysis;

// Beat times relative to the first trusted attack. The path uses the same
// units as the score (four sixteenth notes per quarter even for 6/8).
internal sealed class BeatTrack(double[] times)
{
    const int Hz = 200;

    // A prominent backing track can have its own pulse. Only let that
    // pulse bend the score if the guitar attacks actually fit better on
    // the resulting bar grid. Compare in seconds and ignore lone outliers.
    internal bool Improves(Detection[] notes, int bpm, int size)
    {
        double[] starts = Bars(size);
        double grid = 15.0 / bpm,
            fixedLoss = 0,
            trackedLoss = 0,
            weight = 0;
        int i = 0;
        foreach (var note in notes)
        {
            double time = note.Time - notes[0].Time;
            while (i + 2 < starts.Length && time >= starts[i + 1])
                i++;
            double local = (starts[i + 1] - starts[i]) / size;
            double w = note.Strength * note.Strength;
            static double Distance(double time, double step) =>
                Math.Min(.060, Math.Abs(time - step * Math.Round(time / step)));
            fixedLoss += w * Distance(time, grid);
            trackedLoss += w * Distance(time - starts[i], local);
            weight += w;
        }
        return trackedLoss + .002 * weight < fixedLoss * .95;
    }

    internal static BeatTrack? Trace(
        Detection[] notes,
        IReadOnlyList<float> flux,
        int bpm,
        CancellationToken cancel
    )
    {
        if (notes.Length < 24)
            return null;
        double origin = notes[0].Time,
            duration = notes[^1].Time - origin;
        double period = 60.0 * Hz / bpm;
        if (duration * bpm / 60 < 28)
            return null;
        // If a rigid grid already fits, preserve it exactly. This is
        // important for metronome recordings and digitally rendered scores.
        int aligned = 0;
        foreach (var n in notes)
        {
            double step = (n.Time - origin) * bpm / 15;
            if (Math.Abs(step - Math.Round(step)) * 15 / bpm < .018)
                aligned++;
        }
        if (aligned >= notes.Length * .87)
            return null;

        int shortest = (int)Math.Floor(period * .88),
            longest = (int)Math.Ceiling(period * 1.12);
        int end = (int)Math.Ceiling(duration * Hz);
        var observations = new float[end + longest + 1];
        var drums = new float[observations.Length];
        float[] weight = new float[15];
        for (int i = 0; i < weight.Length; i++)
            weight[i] = (float)Math.Exp(-.5 * i * i / 20);
        void Mark(float[] envelope, double at, double strength)
        {
            int t = (int)Math.Round((at - origin) * Hz);
            for (int i = Math.Max(0, t - 14); i <= Math.Min(t + 14, envelope.Length - 1); i++)
                envelope[i] = Math.Max(envelope[i], weight[Math.Abs(i - t)] * (float)strength);
        }
        foreach (var n in notes)
            Mark(observations, n.Time, n.Strength * n.Strength);
        for (int i = 1; i + 1 < flux.Count; i++)
            if (flux[i] > .45 && flux[i] > flux[i - 1] && flux[i] >= flux[i + 1])
                Mark(drums, (i + 1) / 100.0, Math.Min(.7, flux[i] * .16));
        for (int i = 0; i < observations.Length; i++)
            observations[i] += drums[i];

        // Dynamic programming over quarter-note length and phase. A ring
        // retains scores for just one beat, plus a byte per backpointer.
        // The transition penalty discourages chasing individual strums.
        int lengths = longest - shortest + 1,
            ring = longest + 1;
        int flex = Math.Max(2, (int)Math.Round(period * .05));
        var best = new float[ring * lengths];
        Array.Fill(best, float.NegativeInfinity);
        var parent = new byte[observations.Length * lengths];
        var cost = new float[lengths];
        var change = new float[flex + 1];
        for (int i = 0; i < lengths; i++)
        {
            double delta = (i + shortest) / period - 1;
            cost[i] = (float)(6 * delta * delta);
            best[i] = -cost[i] * 2;
        }
        for (int j = 0; j <= flex; j++)
            change[j] = (float)(185 * j * j / (period * period));

        int last = 0,
            lag = 0;
        float high = float.NegativeInfinity;
        for (int t = 1; t < observations.Length; t++)
        {
            if (t % 256 == 0)
                cancel.ThrowIfCancellationRequested();
            int row = t % ring * lengths;
            for (int j = 0; j < lengths; j++)
            {
                int len = j + shortest,
                    prev = t - len;
                best[row + j] = float.NegativeInfinity;
                if (prev < 0)
                    continue;
                int start = prev % ring * lengths;
                float max = float.NegativeInfinity;
                int via = 0;
                for (int q = Math.Max(0, j - flex); q <= Math.Min(lengths - 1, j + flex); q++)
                {
                    float candidate = best[start + q] - change[Math.Abs(q - j)];
                    if (candidate > max)
                    {
                        max = candidate;
                        via = q;
                    }
                }
                float on =
                    observations[t]
                    + .62f * observations[prev + len / 2]
                    + .23f * (observations[prev + len / 4] + observations[t - len / 4]);
                float score = max + on - cost[j] - .20f;
                best[row + j] = score;
                parent[t * lengths + j] = (byte)via;
                if (t >= end && prev < end && score > high)
                {
                    high = score;
                    last = t;
                    lag = j;
                }
            }
        }
        if (last == 0)
            return null;
        var result = new List<double>();
        while (last > 0)
        {
            result.Add((double)last / Hz);
            int prior = parent[last * lengths + lag];
            last -= lag + shortest;
            lag = prior;
        }
        result.Add(0);
        result.Reverse();
        return new(result.ToArray());
    }

    double At(double beat)
    {
        int i = Math.Clamp((int)beat, 0, times.Length - 2);
        return times[i] + (beat - i) * (times[i + 1] - times[i]);
    }

    // Smooth over neighbouring downbeats. Preserve cumulative time instead
    // of rounding every local tempo independently to an integer BPM.
    internal double[] Bars(int size)
    {
        double beats = size / 4.0;
        int n = (int)Math.Ceiling(times.Length / beats) + 2;
        var starts = new double[n + 1];
        for (int i = 1; i < starts.Length; i++)
            starts[i] = (At((i - 1) * beats) + 6 * At(i * beats) + At((i + 1) * beats)) / 8;
        return starts;
    }
}
