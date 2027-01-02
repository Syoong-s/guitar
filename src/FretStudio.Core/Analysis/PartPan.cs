namespace FretStudio.Analysis;

// Learn *where* each instrument currently sits in the stereo image.
// A lead crossing below an arpeggio can stay at the same microphone.
// Absolute left/right has no preferred role. Mono and diffuse stages
// return a zero score and leave the other detectors alone.
internal sealed partial class PartPan(int frames)
{
    const int Half = 32,
        Count = 2 * Half + 1,
        Step = 10,
        Range = 348;
    const int Bins = PickupFeatures.Bins,
        Pitches = PluckMap.Pitches;
    static ReadOnlySpan<int> Harmonics => [0, 36, 57, 72, 84, 93, 101, 108];
    readonly byte[] angle = new byte[checked(frames * Pitches)];
    readonly byte[] precision = new byte[checked(frames * Pitches)];
    readonly Scene[] scene = new Scene[(frames + Step - 1) / Step];

    // Use attacks with independent harmonic support to estimate a local
    // median position. Overlapping or unstable positions lower trust.
    readonly record struct Scene(float Lead, float Rhythm, float Trust);

    readonly record struct Observation(int Frame, int Pan, int Weight, bool Lead);

    internal void Append(int first, PartMap stage, ReadOnlySpan<float> spectrum)
    {
        int n = Math.Min(PickupFeatures.Valid, frames - first);
        Span<float> bins = stackalloc float[Count];
        for (int i = 0; i < n; i++)
        for (int k = 0; k < Pitches; k++)
        {
            int t = first + i;
            float onset = stage.Read(t, 40 + k, PartHead.Attack);
            if (
                onset < .16
                || i > 0 && stage.Read(t - 1, 40 + k, PartHead.Attack) >= onset
                || i + 1 < n && stage.Read(t + 1, 40 + k, PartHead.Attack) > onset
            )
                continue;
            bins.Clear();
            float total = 0;
            for (int view = 0; view < 2; view++)
            {
                int center = (view * PickupFeatures.Frames + PickupFeatures.Context + i) * Bins + (40 - 28 + k) * 3;
                foreach (int shift in Harmonics)
                {
                    if ((40 - 28 + k) * 3 + shift >= Bins - 1)
                        break;
                    float before = 0;
                    int at = center + shift;
                    for (int s = -5; s <= 6; s++)
                    {
                        if (s is -1 or 0)
                            continue;
                        int index = at + s * Bins;
                        int j = spectrum[index - 1] > spectrum[index] ? index - 1 : index;
                        if (spectrum[index + 1] > spectrum[j])
                            j = index + 1;
                        float level = MathF.Exp(2 * (spectrum[j] + 1)) - 1;
                        if (s < 0)
                        {
                            before += .22f * level;
                            continue;
                        }
                        if (level <= before + .2f)
                            continue;
                        float w = MathF.Sqrt(level - before);
                        float pos = spectrum[j + 2 * PickupFeatures.Frames * Bins];
                        int p = (int)Math.Clamp(MathF.Round(Half * (pos + 1)), 0, Count - 1);
                        bins[p] += w;
                        total += w;
                    }
                }
            }
            if (total < 8)
                continue;
            int median = 0;
            float sum = bins[0];
            while (median < Count - 1 && sum < total * .5f)
                sum += bins[++median];
            float spread = 0;
            for (int j = 0; j < Count; j++)
                spread += bins[j] * Math.Abs(j - median);
            int slot = t * Pitches + k;
            angle[slot] = (byte)median;
            precision[slot] = (byte)Math.Clamp(255 - 22 * spread / total, 8, 255);
        }
    }

    int Find(int t, int pitch)
    {
        for (int d = 0; d <= 2; d++)
        {
            int j = (t - d) * Pitches + pitch - 40;
            if ((uint)j < precision.Length && precision[j] > 0)
                return j;
            j = (t + d) * Pitches + pitch - 40;
            if ((uint)j < precision.Length && precision[j] > 0)
                return j;
        }
        return -1;
    }

    static (float Position, float Trust) Center(int[] weights)
    {
        int total = 0;
        foreach (int w in weights)
            total += w;
        if (total < 420)
            return default;
        int mid = 0,
            sum = weights[0];
        while (mid < Count - 1 && 2 * sum < total)
            sum += weights[++mid];
        double certain = 0;
        for (int j = 0; j < Count; j++)
            certain += weights[j] * Math.Clamp((8 - Math.Abs(j - mid)) / 6.0, 0, 1);
        return (mid, Math.Clamp((float)(certain / total - .45) * 2.6f, 0, 1) * Math.Min(1, total / 1180f));
    }

    internal void Learn(IReadOnlyList<Detection> notes, PartEvidence parts)
    {
        List<Observation> anchors = [];
        foreach (var note in notes)
        {
            if (note.Strength < NoteFusion.Floor)
                continue;
            int t = (int)Math.Round(note.Time * PluckMap.Hz);
            int slot = Find(t, note.Pitch);
            if (slot < 0)
                continue;
            var (a, b) = parts.Voices(t, note.Pitch);
            if (Math.Abs(a - b) < .46)
                continue;
            anchors.Add(new(t, angle[slot], (int)(Math.Abs(a - b) * precision[slot]), a > b));
        }
        var lead = new int[Count];
        var rhythm = new int[Count];
        void Add(Observation x, int sign) => (x.Lead ? lead : rhythm)[x.Pan] += x.Weight * sign;
        int head = 0,
            last = 0;
        for (int i = 0; i < scene.Length; i++)
        {
            while (last < anchors.Count && anchors[last].Frame <= i * Step + Range)
                Add(anchors[last++], 1);
            while (head < last && anchors[head].Frame < i * Step - Range)
                Add(anchors[head++], -1);
            var (a, p) = Center(lead);
            var (b, q) = Center(rhythm);
            scene[i] = new(a, b, Math.Min(p, q) * Math.Clamp((Math.Abs(a - b) - 3) / 6f, 0, 1));
        }
    }

    internal float Location(int t, int pitch)
    {
        var (a, b, trust) = scene[t / Step];
        if (trust <= 0)
            return 0;
        int slot = Find(t, pitch);
        if (slot < 0)
            return 0;
        float da = Math.Abs(angle[slot] - a),
            db = Math.Abs(angle[slot] - b);
        float side = (db - da) / Math.Abs(a - b);
        float sharp = Math.Min(1, precision[slot] / 161f);
        return side * trust * sharp * Math.Clamp((10 - Math.Min(da, db)) / 6f, 0, 1);
    }

    internal (float Lead, float Rhythm, float Trust) Direction(int frame)
    {
        int i = Math.Clamp(frame / Step, 0, scene.Length - 1);
        var a = scene[i];
        var b = scene[Math.Min(scene.Length - 1, i + 1)];
        float x = Math.Max(0, frame % Step) / (float)Step;
        float trust = (1 - x) * a.Trust + x * b.Trust;
        if (trust < .001)
            return default;
        float w = x * b.Trust / trust;
        return (((1 - w) * a.Lead + w * b.Lead) / Half - 1, ((1 - w) * a.Rhythm + w * b.Rhythm) / Half - 1, trust);
    }
}
