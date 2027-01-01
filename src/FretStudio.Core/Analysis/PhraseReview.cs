using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// A quiet string of a strum can be missing while the rest of a riff
// repeats. Only use prior plucks to corroborate a local spectral event.
// The template is specific to this recording and this pitch.
internal sealed class PhraseReview
{
    const int Width = 16,
        Window = 80;

    readonly record struct Anchor(int At, int Pitch);

    readonly List<Anchor> attacks = [];
    readonly List<int>?[] examples = new List<int>[PluckMap.Pitches];
    readonly float[] levels = new float[PluckMap.Pitches * Width];
    readonly float[] changes = new float[PluckMap.Pitches * Width];
    readonly PartialSpectrum signal;
    readonly PluckMap pickup;

    internal PhraseReview(List<Detection> notes, PartialSpectrum signal, PluckMap pickup, CancellationToken cancel)
    {
        this.signal = signal;
        this.pickup = pickup;
        foreach (var n in notes)
        {
            if (n.Strength < NoteFusion.Floor)
                continue;
            if ((attacks.Count & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            int t = Start(n);
            attacks.Add(new(t, n.Pitch));
            if (n.Strength < .69 || n.Duration < .09 || n.Cents?.Any(v => Math.Abs((int)v) >= 65) == true)
                continue;
            int i = n.Pitch - 40;
            (examples[i] ??= []).Add(t);
            Measure(t, n.Pitch, levels.AsSpan(i * Width, Width), changes.AsSpan(i * Width, Width));
        }
    }

    void Measure(int t, int pitch, Span<float> tone, Span<float> attack)
    {
        float f = Hertz(Bin(pitch));
        for (int h = 1; h <= Width; h++)
        {
            float hz = f * h * (1 + .000012f * (h * h - 1));
            if (hz >= 9200)
                break;
            float w = Math.Min(.4f * f, 8f + .017f * hz);
            float before = 0,
                after = 0;
            for (int j = 1; j <= 5; j++)
            {
                before += signal.Find(t - j - 1, hz, w).Level;
                after += signal.Find(t + j, hz, w).Level;
            }
            tone[h - 1] += after;
            attack[h - 1] += Math.Max(0, after - before);
        }
    }

    static float Match(ReadOnlySpan<float> x, ReadOnlySpan<float> y)
    {
        // Compare harmonic profiles with 3/4 power compression.
        float dot = 0,
            left = 0,
            right = 0;
        for (int i = 0; i < Width; i++)
        {
            float a = x[i] * MathF.Sqrt(x[i]),
                b = y[i] * MathF.Sqrt(y[i]);
            dot += MathF.Sqrt(a * b);
            left += a;
            right += b;
        }
        return dot / Math.Max(1e-14f, MathF.Sqrt(left * right));
    }

    int First(int t)
    {
        int lo = 0,
            hi = attacks.Count;
        while (lo < hi)
        {
            int m = (lo + hi) / 2;
            if (attacks[m].At < t)
                lo = m + 1;
            else
                hi = m;
        }
        return lo;
    }

    // Compare the surrounding 1.6 s on either side. Bound both the
    // number of examples and the density examined for a long track.
    // The anchor itself is missing and cannot count towards agreement.
    float Agreement(int t, List<int> anchors)
    {
        int from = First(t - Window),
            end = First(t + Window + 1);
        if (end - from < 4 || end - from > 72)
            return 0;
        float best = 0;
        int center = anchors.BinarySearch(t);
        center = center < 0 ? ~center : center;
        int start = Math.Clamp(center - 32, 0, Math.Max(0, anchors.Count - 64));
        for (int k = start; k < Math.Min(anchors.Count, start + 64); k++)
        {
            int other = anchors[k],
                gap = other - t;
            if (Math.Abs(gap) < Window / 2)
                continue;
            int left = First(other - Window - 3),
                right = First(other + Window + 4);
            int j = left,
                common = 0;
            bool chord = false;
            for (int i = from; i < end; i++)
            {
                var a = attacks[i];
                int expected = a.At + gap;
                while (j < right && attacks[j].At < expected - 3)
                    j++;
                for (int r = j; r < right && attacks[r].At <= expected + 3; r++)
                    if (attacks[r].Pitch == a.Pitch)
                    {
                        if (Math.Abs(a.At - t) <= 4)
                            chord = true;
                        common++;
                        break;
                    }
            }
            if (chord && common >= 4)
                best = Math.Max(best, 2f * common / (end - from + Math.Max(common + 1, right - left)));
        }
        return best;
    }

    internal bool Confirm(
        int t,
        int pitch,
        float pick,
        float presence,
        float sound,
        float context,
        bool upper,
        bool lower
    )
    {
        int i = pitch - 40;
        if (examples[i] is not { Count: >= 2 } anchors)
            return false;
        float attack = pickup.Peak(t, pitch, -2, 2);
        float confidence = .9f * (pick + presence + sound + context) * .25f + .1f * attack;
        if (confidence <= .78f)
            return false;
        float repeat = Agreement(t, anchors);
        if (repeat <= .53f)
            return false;
        Span<float> body = stackalloc float[Width];
        Span<float> onset = stackalloc float[Width];
        body.Clear();
        onset.Clear();
        Measure(t, pitch, body, onset);
        float color = Match(body, levels.AsSpan(i * Width, Width));
        float rise = Match(onset, changes.AsSpan(i * Width, Width));
        float novel = 0,
            typical = 0;
        for (int h = 0; h < Width; h++)
        {
            novel += onset[h] * onset[h];
            typical += changes[i * Width + h] * changes[i * Width + h];
        }
        float gain = MathF.Sqrt(novel / (typical + 1e-10f)) * anchors.Count;
        // An octave or twelfth can be explained by an existing
        // string. Require the pickup network or a very close repeat.
        if ((upper || lower) && attack < .71f && repeat < .78f)
            return false;
        return color > (upper ? .975f : .95f)
            && rise > .60f
            && gain > .16f
            && (confidence + .35f * repeat + .65f * color) > (upper ? 1.78f : 1.635f);
    }
}
