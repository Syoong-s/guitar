using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // The onset detector may release as soon as the note leaves the fret.
    // On an exposed melody the network can follow that pitch even through
    // a quick return, where a fixed-frequency extension would go silent.
    internal Detection MovingRelease(Detection n, int next, NotePath path)
    {
        int first = Start(n),
            length = Steps(n);
        int end = Math.Min(length + 24, Math.Min(250, Math.Min(next, signal.Frames) - first));
        if (
            n.Duration > 5
            || n.Slide
            || length < 4
            || end - length < 3
            || n.Pitch <= 40
            || field.Peak(first + length, n.Pitch, PitchField.Motion, -3, 0) < .72f
            || field.Peak(first + length, n.Pitch, PitchField.Sustain, -3, -1) < .82f
        )
            return n;
        Span<short> extra = stackalloc short[24];
        float prior = Position(n, first + length - 1);
        int stop = length;
        for (int j = length; j < end; j++)
        {
            int t = first + j;
            float cents = (field.Read(t, n.Pitch, PitchField.Shift) - .5f) * 850;
            float power = Power(t, n.Pitch, cents);
            if (
                Math.Abs(cents - prior) > 114
                || Math.Abs(cents) > 396
                || field.Read(t, n.Pitch, PitchField.Sustain) < .74f
                || field.Read(t, n.Pitch, PitchField.Motion) < .51f
                || field.Read(t, n.Pitch, PitchField.Attack) > .91f
                || field.Sound(t, n.Pitch, (int)cents) < .48f
                || power < signal.Reference * .045f
                || power < .26f * signal.Level(t)
            )
                break;
            extra[j - length] = (short)Math.Round(cents);
            prior = cents;
            stop = j + 1;
        }
        if (stop - length < 3)
            return n;
        var curve = new short[stop + 1];
        for (int k = 0; k < length; k++)
            curve[k] = (short)Math.Round(Position(n, first + k));
        extra[..(stop - length)].CopyTo(curve.AsSpan(length));
        curve[stop] = curve[stop - 1];
        var candidate = n with { Duration = stop / (double)Hz, Cents = curve };
        var refined = path.Follow(candidate, true);
        if (refined != null)
        {
            int keep = Math.Max(0, length - 1);
            for (int k = 0; k < keep; k++)
                refined[k] = curve[k];
            curve = refined;
        }
        return candidate with { Cents = curve };
    }
}
