using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// A loud upper note also explains every even partial of a putative note
// an octave below. Test whether the lower string has a voice of its own.
// Use only examples of the same pitch in this recording, including those
// on either side of a change of pickup, amp or playing position.
internal sealed class OctaveReview(PartialSpectrum signal, PartSupport support, PluckMap pickup)
{
    const int Width = 6;

    readonly record struct Example(double Time, float[] Tone);

    readonly List<Example>?[] examples = new List<Example>[PluckMap.Pitches];

    // Measure the energy in all twelve bands before sharing their power
    // between pitches. For comparison use the first six, with light
    // compression and unit length so a soft pluck can match a loud one.
    float Shape(Detection n, Span<float> profile)
    {
        int t = Start(n);
        float root = Hertz(Bin(n.Pitch)),
            total = 0,
            odd = 0,
            norm = 0;
        for (int h = 1; h <= 2 * Width; h++)
        {
            float hz = h * root * (1 + .000012f * (h * h - 1));
            float width = Math.Min(.41f * root, 6.5f + .021f * hz);
            float energy = 0;
            for (int j = 1; j <= 6; j++)
            {
                float v = signal.Find(t + j, hz, width).Level;
                energy += v * v;
            }
            total += energy;
            if ((h & 1) != 0)
                odd += energy;
            if (h <= Width)
            {
                float v = MathF.Pow(energy, .4f);
                profile[h - 1] = v;
                norm += v * v;
            }
        }
        if (norm < 1e-12f)
            return 1;
        float scale = 1 / MathF.Sqrt(norm);
        for (int k = 0; k < Width; k++)
            profile[k] *= scale;
        return odd / total;
    }

    bool Familiar(Detection n)
    {
        Span<float> profile = stackalloc float[Width];
        if (Shape(n, profile) >= .43f)
            return true;
        var bank = examples[n.Pitch - 40];
        if (bank == null)
            return false;
        // Limit comparisons even in a long run of repeated bass notes.
        int left = 0,
            right = bank.Count;
        while (left < right)
        {
            int mid = (left + right) / 2;
            if (bank[mid].Time < n.Time)
                left = mid + 1;
            else
                right = mid;
        }
        int from = Math.Clamp(left - 32, 0, Math.Max(0, bank.Count - 64));
        for (int i = from; i < Math.Min(bank.Count, from + 64); i++)
        {
            var e = bank[i];
            if (Math.Abs(n.Time - e.Time) < .16)
                continue;
            float similarity = 0;
            for (int k = 0; k < Width; k++)
                similarity += profile[k] * e.Tone[k];
            if (similarity >= .97f)
                return true;
        }
        return false;
    }

    bool Upper(IReadOnlyList<Detection> notes, int i, float low, float attack)
    {
        var n = notes[i];
        int j = i;
        const double together = .022;
        while (j > 0 && notes[j - 1].Time >= n.Time - together)
            j--;
        for (; j < notes.Count && notes[j].Time <= n.Time + together; j++)
        {
            var other = notes[j];
            if (other.Pitch != n.Pitch + 12 || other.Strength < NoteFusion.Floor || other.Slide)
                continue;
            int t = Start(other);
            if (
                pickup.Peak(t, other.Pitch, -3, 3) > Math.Max(.94f, attack + .03f)
                && support.Likelihood(t, other.Pitch, GuitarPart.Mix, 2) > Math.Max(.68f, low + .02f)
            )
                return true;
        }
        return false;
    }

    internal void Check(List<Detection> notes, PluckMap context, CancellationToken cancel)
    {
        List<int> candidates = [];
        Span<bool> wanted = stackalloc bool[PluckMap.Pitches];
        wanted.Clear();
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 63) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (
                // The long-window check has already isolated the low
                // string from its simultaneous upper octave.
                n.IndependentFundamental
                || n.Pitch > 76
                || n.Strength < NoteFusion.Floor
                || n.Foreground
                || n.Repeated
                || n.PhaseReset
                || n.Slide
                || n.Velocity < 9
                || n.Cents?.Any(c => Math.Abs((int)c) >= 55) == true
            )
                continue;
            int t = Start(n);
            float low = support.Likelihood(t, n.Pitch, GuitarPart.Mix, 2);
            if (
                low >= .86f
                || context.Peak(t, n.Pitch, -3, 3) >= .97f
                || !Upper(notes, i, low, pickup.Peak(t, n.Pitch, -3, 3))
            )
                continue;
            candidates.Add(i);
            wanted[n.Pitch - 40] = true;
        }
        if (candidates.Count == 0)
            return;
        foreach (var n in notes)
        {
            if (!wanted[n.Pitch - 40] || n.Velocity < 13 || n.Strength < .9)
                continue;
            cancel.ThrowIfCancellationRequested();
            int t = Start(n);
            if (support.Likelihood(t, n.Pitch, GuitarPart.Mix, 2) < .85f || pickup.Peak(t, n.Pitch, -3, 3) < .9f)
                continue;
            var tone = new float[Width];
            Shape(n, tone);
            (examples[n.Pitch - 40] ??= []).Add(new(n.Time, tone));
        }
        foreach (int i in candidates)
        {
            cancel.ThrowIfCancellationRequested();
            // Keep an uncertain lower octave available in 完整和声.
            if (!Familiar(notes[i]))
                notes[i] = notes[i] with { Strength = .44 };
        }
    }
}
