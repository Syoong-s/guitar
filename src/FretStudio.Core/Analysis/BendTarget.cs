using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // Once the string is held at its target pitch, the note tracker may
    // report the fret of that target as a new note. Check the actual phase
    // of the partials across this boundary. Preserve another player's
    // unison attack and the two notes of a brief voice crossing.
    internal void BendTarget(List<Detection> notes, PluckMap? recovery, CancellationToken cancel)
    {
        int count = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 63) == 0)
                cancel.ThrowIfCancellationRequested();
            var b = notes[i];
            bool joined = false;
            if (
                b.Strength >= NoteFusion.Floor
                && !b.Repeated
                && !b.Slide
                && b.Duration >= .11
                && b.Cents?.Any(x => Math.Abs((int)x) > 53) != true
            )
            {
                for (int j = count - 1; j >= 0 && b.Time - notes[j].Time < 5; j--)
                {
                    var a = notes[j];
                    int d = (b.Pitch - a.Pitch) * 100;
                    if (
                        a.Strength < NoteFusion.Floor
                        || a.Slide
                        || a.Cents == null
                        || d is < 100 or > 300
                        || b.Time - a.Time < .18
                        || b.Time - a.Time > a.Duration + .04
                        || b.Time + b.Duration - a.Time > 5
                        || Math.Abs(Position(a, Start(b)) - d) > 35
                    )
                        continue;
                    if (!Lands(a, b, d, recovery))
                        continue;
                    notes[j] = SustainTarget(a, b, d);
                    joined = true;
                    break;
                }
            }
            if (!joined)
                notes[count++] = b;
        }
        notes.RemoveRange(count, notes.Count - count);
    }

    bool Lands(Detection a, Detection b, int delta, PluckMap? recovery)
    {
        int t = Start(b);
        for (int i = t - 3; i < Start(a) + Steps(a); i++)
            if (Math.Abs(Position(a, i) - delta) > 36)
                return false;
        float attack = field.Peak(t, b.Pitch, PitchField.Attack, -2, 2);
        if (attack > .89f || recovery?.Peak(t, b.Pitch, -2, 2) > .80f)
            return false;
        float f = Hertz(Bin(b.Pitch));
        float power = 0,
            linked = 0,
            rising = 0,
            odd = 0;
        int held = 0;
        for (int h = 1; h <= 12; h++)
        {
            float mid = f * h * (1 + .000012f * (h * h - 1));
            if (mid > 9000)
                break;
            float width = Math.Min(.32f * f, 4 + .016f * mid);
            var prev = signal.Find(t - 4, mid, width);
            float before = prev.Level,
                after = 0,
                low = prev.Level,
                slip = 0,
                turn = 0;
            for (int k = -3; k <= 4; k++)
            {
                var v = signal.Find(t + k, mid, width);
                float step = Advance(prev, v);
                slip = Math.Max(slip, step);
                turn += step;
                if (k <= -2)
                    before = Math.Max(before, v.Level);
                if (k >= 2)
                    after = Math.Max(after, v.Level);
                low = Math.Min(low, v.Level);
                prev = v;
            }
            if (after < .045f * signal.Level(t + 1))
                continue;
            power += after * after;
            float onset = Math.Max(0, after - before);
            rising += onset * onset;
            if (slip > .04f || turn > .105f || low < .23f * Math.Max(before, after))
                continue;
            linked += after * after;
            if ((h & 1) != 0)
                odd += after * after;
            if (after > .103f * signal.Level(t + 1))
                held++;
        }
        return held >= 2
            && power > .01f * signal.Reference * signal.Reference
            && linked > .54f * power
            && (odd > .028f * power || linked > .84f * power)
            && rising < .115f * power;
    }

    static Detection SustainTarget(Detection a, Detection b, int delta)
    {
        double duration = b.Time + b.Duration - a.Time;
        if (duration <= a.Duration)
            return a;
        int length = (int)Math.Ceiling(duration * Hz);
        var cents = new short[length + 1];
        for (int k = 0; k <= length; k++)
        {
            double time = a.Time + k * duration / length;
            float u = (float)Math.Clamp((time - a.Time - a.Duration + .02) / .04, 0, 1);
            double frame = time * Hz;
            float v = Position(a, frame) * (1 - u) + (delta + Position(b, frame)) * u;
            cents[k] = (short)Math.Clamp(Math.Round(v), -400, 400);
        }
        return a with { Duration = duration, Cents = cents, Foreground = a.Foreground || b.Foreground };
    }
}
