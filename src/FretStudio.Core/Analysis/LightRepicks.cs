using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // A quiet upstroke following a strong pick can *decrease* the
    // energy of the string. In a run of evenly spaced notes, check
    // the gap against both the isolated guitar and the stage model.
    // Timing is only a proposal. A continuous string must not split.
    internal void LightRepicks(
        List<Detection> notes,
        PartEvidence evidence,
        Intonation detail,
        CancellationToken cancel
    )
    {
        int count = notes.Count;
        int Adjacent(int pos, int step)
        {
            for (int i = pos + step; (uint)i < count; i += step)
                if (notes[i].Strength >= NoteFusion.Floor)
                    return i;
            return -1;
        }
        int Run(int i, int step, double period)
        {
            int matches = 0;
            while (matches < 4)
            {
                int j = Adjacent(i, step);
                if (j < 0)
                    break;
                double gap = (notes[j].Time - notes[i].Time) * step;
                if (Math.Abs(gap - period) > Math.Max(.024, .17 * period))
                    break;
                matches++;
                i = j;
            }
            return matches;
        }
        for (int i = 0; i < count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (
                n.Strength < NoteFusion.Floor
                || n.Duration is < .085 or > .68
                || n.Slide
                || n.Cents?.Any(c => Math.Abs((int)c) > 45) == true
            )
                continue;
            int next = Adjacent(i, 1);
            if (next < 0)
                break;
            double period = (notes[next].Time - n.Time) * .5;
            if (
                period is < .106 or > .30
                || n.Duration < period - .035
                || n.Duration > 2 * period + .066
                || Run(i, -1, period) + Run(next, 1, period) < 2
            )
                continue;
            int prev = Adjacent(i, -1),
                after = Adjacent(next, 1);
            if (
                prev >= 0 && n.Time - notes[prev].Time < .06
                || after >= 0 && notes[after].Time - notes[next].Time < .06
            )
                continue;
            int t = (int)Math.Round((n.Time + period) * Hz),
                p = n.Pitch;
            if (t < 5 || t + 5 >= signal.Frames || field.Peak(t, p, PitchField.Motion, -3, 3) > .29f)
                continue;
            float attack = field.Peak(t, p, PitchField.Attack, -1, 1);
            float stage = evidence.Stage.Peak(t, p, PartHead.Lead, -1, 1);
            float support = evidence.Support?.Likelihood(t, p, GuitarPart.Lead, 1) ?? 0;
            if (
                attack < .23f && stage < .47f
                || Math.Max(stage, support) < .20f
                    && (attack < .84f || evidence.Peak(t, p, PartHead.Attack, -1, 1) < .35f)
                || attack + Math.Max(stage, support) < .50f
            )
                continue;

            float before = 0,
                now = 0,
                level = 0,
                heard = 0;
            for (int k = 1; k <= 3; k++)
            {
                before += Power(t - k - 1, p, 0);
                now += Power(t + k, p, 0);
                level += signal.Level(t + k);
                heard += field.Sound(t + k, p);
            }
            if (
                before < .48f * signal.Reference
                || now < .23f * signal.Reference
                || now < level * .68f
                || now < .10f * before
                || now > .84f * before
                || heard < .45f
            )
                continue;
            double time = n.Time + period;
            if (!detail.Interrupted(p, time))
            {
                // A faint upstroke can leave the strongest partial in
                // phase. Require an abrupt reduction in level, a measured
                // interruption on other partials and two role votes.
                if (
                    stage < .70f
                    || support < .60f
                    || heard < 2.1f
                    || now > .48f * before
                    || before < 1.4f * signal.Reference
                    || evidence.Stage.Peak(t, p, PartHead.Rhythm) > .26f
                )
                    continue;
                var stroke = MeasureAttack(t, p);
                if (stroke.Odd < .16f || stroke.Broken < .13f || stroke.Body < .56f)
                    continue;
            }
            var picked = new Detection(time, period, p, .63 + .22 * Math.Max(attack, stage))
            {
                Repeated = true,
                PhaseReset = true,
                Foreground = n.Foreground,
                Velocity = (int)Math.Clamp(n.Velocity * now / before, 18, 90),
            };
            picked = Align(picked);
            notes[i] = n with { Duration = Math.Min(n.Duration, picked.Time - n.Time), Cents = null };
            notes.Add(picked);
        }
        if (notes.Count != count)
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }

    // A quieter pickup at the end of a rest can peak slightly later
    // than the accompanying strum. Search from the separated transient,
    // not the loudest instant in the mix. Never interrupt another note.
    internal void LeadPickups(List<Detection> notes, PartEvidence evidence, NotePath path, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (
            evidence.Support is not { } votes
            || evidence.Isolated is not { } isolated
            || evidence.Recovery is not { } recovery
        )
            return;
        int count = notes.Count,
            until = 0;
        for (int i = 1; i < count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            until = Math.Max(until, Start(notes[i - 1]) + Steps(notes[i - 1]));
            int end = Start(notes[i]);
            if (end - until < 13)
                continue;
            Detection? best = null;
            for (int t = Math.Max(until + 4, end - 25); t <= end - 6; t++)
            for (int p = Math.Max(40, notes[i].Pitch - 10); p <= Math.Min(88, notes[i].Pitch + 10); p++)
            {
                float pick = field.Read(t, p, PitchField.Attack);
                if (
                    pick < .42f
                    || pick < field.Peak(t, p, PitchField.Attack)
                    || isolated.Peak(t, p, PartHead.Attack) < .4f
                    || recovery.Peak(t, p, -3, 2) < .57f
                    || evidence.Stage.Peak(t, p, PartHead.Lead, -3, 2) < .60f
                    || evidence.Stage.Peak(t, p, PartHead.Rhythm, -4, 3) > .28f
                    || votes.Likelihood(t, p, GuitarPart.Lead, 2) < .65f
                    || votes.Likelihood(t, p, GuitarPart.Rhythm, 2) > .19f
                )
                    continue;
                var stroke = MeasureAttack(t, p);
                if (
                    stroke.Power < .045f
                    || stroke.Body < .34f
                    || stroke.Odd < .12f
                    || stroke.Rise < .20f && stroke.Broken < .45f
                )
                    continue;
                float score = (pick + votes.Likelihood(t, p, GuitarPart.Lead, 2)) * .5f;
                if (
                    Recover(t, p, recovery, score, path) is not { } attack
                    || Start(attack) + Steps(attack) > end + 2
                    || best.HasValue && attack.Strength <= best.Value.Strength
                )
                    continue;
                best = attack with { Velocity = (int)Math.Clamp(stroke.Power * 85, 22, 84), Foreground = true };
            }
            if (best.HasValue)
                notes.Add(Align(best.Value));
        }
        if (notes.Count != count)
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }
}
