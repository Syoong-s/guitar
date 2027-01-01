using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    internal void PairedBends(List<Detection> notes, PluckMap? recovery, CancellationToken cancel)
    {
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 63) == 0)
                cancel.ThrowIfCancellationRequested();
            var a = notes[i];
            if (
                a.Strength < NoteFusion.Floor
                || a.Slide
                || Music.PlayedTone.Wide(a.Cents)
                || a.Duration is < .18 or > 5
                || a.Cents is not { Length: >= 4 }
                || !a.Cents.Any(c => Math.Abs((int)c) > 60)
            )
                continue;
            int first = Start(a),
                stop = first + Steps(a);
            for (int j = i + 1; j < notes.Count && Start(notes[j]) + 7 <= stop; j++)
            {
                var b = notes[j];
                if (
                    b.Strength < NoteFusion.Floor
                    || b.Slide
                    || Music.PlayedTone.Wide(b.Cents)
                    || b.Duration is < .16 or > 5
                    || a.Pitch == b.Pitch
                    || Math.Abs(a.Pitch - b.Pitch) > 4
                )
                    continue;
                int shift = (b.Pitch - a.Pitch) * 100;
                int t = Start(b),
                    last = Math.Min(stop, t + Steps(b)),
                    len = last - t;
                if (t - first < 3)
                    continue;
                int together = 0,
                    changing = 0,
                    consecutive = 0,
                    longest = 0;
                float min = 10000,
                    max = -10000;
                float old = 0,
                    oldMotion = 0,
                    fresh = 0,
                    newMotion = 0,
                    diff = 0;
                for (int k = t + 1; k < last; k++)
                {
                    float x = Position(a, k);
                    float error = Math.Abs(x - shift - Position(b, k));
                    min = Math.Min(min, x);
                    max = Math.Max(max, x);
                    if (error < 32)
                        together++;
                    if (error < 18)
                    {
                        longest = Math.Max(longest, ++consecutive);
                        changing += Math.Abs(Position(b, k)) > 18 ? 1 : 0;
                    }
                    else
                        consecutive = 0;
                    diff += error;
                    old += field.Read(k, a.Pitch, PitchField.Sustain);
                    oldMotion += field.Read(k, a.Pitch, PitchField.Motion);
                    fresh += field.Read(k, b.Pitch, PitchField.Sustain);
                    newMotion += field.Read(k, b.Pitch, PitchField.Motion);
                }
                if (together < (len - 1) * .72f || longest < 5)
                    continue;
                old /= len - 1;
                oldMotion /= len - 1;
                fresh /= len - 1;
                newMotion /= len - 1;
                diff /= len - 1;
                float pick = field.Peak(t, b.Pitch, PitchField.Attack, -2, 2);
                float secondary = recovery?.Peak(t, b.Pitch, -2, 2) ?? 0;
                var attack = MeasureAttack(t, b.Pitch);
                int below = 0;
                for (int k = t - 4; k < t; k++)
                    if (Math.Abs(Position(a, k)) < 42)
                        below++;
                // A decoder can follow the next lower note for seconds, even
                // when it heard that note separately. Keep both the bend and the
                // new attack, ending the first string at the transition. Preserve
                // the two sides of a simultaneously picked unison bend.
                if (
                    shift < 0
                    && below >= 3
                    && t - first >= 4
                    && diff < 20
                    && together >= (len - 1) * .83f
                    && longest >= 7
                    && fresh > .51f
                    && pick > .8f
                    && secondary > .70f
                    && (oldMotion < .31f || (longest >= 12 && diff < 8 && fresh > old + .16f))
                    && (attack.Rise > .23f || attack.Gap > .4f)
                    && (
                        stop <= t + Steps(b) + 2
                        || oldMotion < .18f && longest >= 16 && changing >= 8 && pick > .94f
                    )
                )
                {
                    notes[i] = Finish(a, t);
                    break;
                }
                if (longest >= 8 && together >= (len - 1) * .81f && diff < 17 && changing >= 5)
                {
                    if (
                        shift > 0
                        && max - min > 55
                        && old > .69f
                        && oldMotion > .68f
                        && newMotion < .35f
                        && fresh < .78f
                        && pick < .88f
                        && secondary < .79f
                        && !b.Repeated
                        && t + Steps(b) < stop + 11
                        && t + Steps(b) - first < 240
                    )
                    {
                        notes[i] = SustainTarget(a, b, shift);
                        notes[j] = b with { Strength = -1 };
                        break;
                    }
                    if (
                        pick > .89f
                        && secondary > .7f
                        && fresh > .63f
                        && newMotion > .52f
                        && oldMotion < .22f
                        && old < .74f
                        && below >= 3
                        && stop <= t + Steps(b) + 2
                        && attack.Rise > .39f
                    )
                    {
                        notes[i] = Finish(a, t);
                        break;
                    }
                }
            }
        }
        notes.RemoveAll(n => n.Strength < 0);
    }
}
