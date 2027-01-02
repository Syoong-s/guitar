using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // The loudest partial of a low string may keep the contour tracker
    // locked to a previous high note. Look for several lower notes whose
    // moving overtones describe the apparent bend, and require the
    // independent sustain estimate to have fallen before trimming it.
    internal void OvertoneTails(List<Detection> notes, CancellationToken cancel)
    {
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (
                n.Slide
                || n.Duration is < .45 or > 5
                || n.Strength < NoteFusion.Floor
                || n.Cents is not { Length: >= 5 } c
                || c.Max() - c.Min() < 130
            )
                continue;
            int end = Start(n) + Steps(n),
                matched = 0,
                previous = -12;
            int min = 1000,
                max = -1000,
                voices = 0;
            double cut = 0;
            for (int j = i + 1; j < notes.Count && Start(notes[j]) < end - 2; j++)
            {
                var other = notes[j];
                int t = Start(other);
                if (other.Strength < .56 || other.Time - n.Time < .1)
                    continue;
                if (cut == 0 && other.Time - n.Time < .65)
                {
                    int quiet = 0;
                    for (int k = 2; k <= 9; k++)
                        if (field.Read(t + k, n.Pitch, PitchField.Sustain) < .50)
                            quiet++;
                    if (quiet >= 4)
                        cut = other.Time - n.Time;
                }
                int interval = n.Pitch - other.Pitch;
                if (interval is < 6 or > 24 || t - previous < 5)
                    continue;
                int seen = 0,
                    low = 1000,
                    high = -1000;
                for (int k = t; k < Math.Min(end, t + Steps(other)); k++)
                {
                    int a = (int)Math.Round(Position(n, k));
                    float gap = interval * 100 + a - Position(other, k);
                    if (Math.Abs(gap - 1200) > 46 && Math.Abs(gap - 1902) > 46)
                        continue;
                    seen++;
                    low = Math.Min(low, a);
                    high = Math.Max(high, a);
                }
                if (seen < 4)
                    continue;
                min = Math.Min(min, low);
                max = Math.Max(max, high);
                matched += seen;
                previous = t;
                voices++;
            }
            if (cut > 0 && voices >= 2 && matched >= Math.Max(10, .22 * Steps(n)) && max - min >= 100)
                notes[i] = TrimAt(n, cut);
        }
    }

    internal static Detection TrimAt(Detection n, double length)
    {
        var voice = new Music.PlayedTone(1, 0, n.Duration, n.Velocity, n.Cents, n.Expression)
        {
            Harmonics = n.Harmonics,
        };
        var trim = HeldStrings.Cut(voice, length, length / n.Duration);
        return n with
        {
            Duration = length,
            Cents = trim.Curve,
            Expression = trim.Expression,
            Harmonics = trim.Harmonics,
        };
    }
}
