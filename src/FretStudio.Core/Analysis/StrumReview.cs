using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // A softly struck string can fall below the main pitch tracker's
    // threshold in the middle of an otherwise clear strum. Look only in
    // that attack, never extend a shape into an unplayed beat. Neither an
    // octave of a lower string nor a second copy of the lead qualifies.
    internal void QuietStrings(
        List<Detection> notes,
        IReadOnlyList<Detection> lead,
        PartEvidence evidence,
        NotePath path,
        CancellationToken cancel
    )
    {
        cancel.ThrowIfCancellationRequested();
        if (
            evidence.Isolated is not { } isolated
            || evidence.Support is not { } votes
            || evidence.Recovery is not { } recovery
            || notes.Count < 2
        )
            return;
        var stage = evidence.Stage;
        int count = notes.Count,
            strum = 0,
            solo = 0,
            last = -10;
        Span<int> occupied = stackalloc int[PluckMap.Pitches];
        occupied.Fill(-10);
        for (int t = 3; t + 6 < signal.Frames; t++)
        {
            if ((t & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            while (solo < lead.Count && Start(lead[solo]) <= t + 4)
            {
                var n = lead[solo++];
                occupied[n.Pitch - 40] = Math.Max(occupied[n.Pitch - 40], Start(n) + Steps(n));
            }
            while (strum < count && Start(notes[strum]) < t - 3)
            {
                var n = notes[strum++];
                occupied[n.Pitch - 40] = Math.Max(occupied[n.Pitch - 40], Start(n) + Steps(n));
            }
            if (t - last <= 6 || strum + 1 >= count || Start(notes[strum + 1]) > t + 3)
                continue;
            int end = strum;
            while (end < count && Start(notes[end]) <= t + 3)
                end++;
            if (end - strum > 4)
                continue;
            Detection? best = null;
            for (int p = 40; p <= 88; p++)
            {
                if (occupied[p - 40] >= t - 2)
                    continue;
                float pick = stage.Read(t, p, PartHead.Attack);
                if (
                    pick < .72f
                    || pick <= stage.Peak(t, p, PartHead.Attack, -2, -1)
                    || pick < stage.Peak(t, p, PartHead.Attack, 1, 2)
                    || stage.Peak(t, p, PartHead.Rhythm) < .72f
                    || stage.Peak(t, p, PartHead.Lead) > .14f
                    || field.Peak(t, p, PitchField.Attack) < .70f
                    || isolated.Peak(t, p, PartHead.Attack) < .60f
                    || votes.Likelihood(t, p, GuitarPart.Rhythm, 2) < .40f
                    || votes.Likelihood(t, p, GuitarPart.Lead, 2) > .08f
                )
                    continue;
                int clear = 0;
                bool duplicate = false;
                for (int j = strum; j < count && Start(notes[j]) <= t + 5; j++)
                {
                    var n = notes[j];
                    if (p - n.Pitch is 0 or 12 or 19 or 24 or 28 or 31 || j < end && n.Slide)
                        duplicate = true;
                    if (
                        j < end
                        && n.Strength >= NoteFusion.Floor
                        && stage.Peak(Start(n), n.Pitch, PartHead.Rhythm) > .72f
                    )
                        clear++;
                }
                if (duplicate || clear < 2)
                    continue;
                float sustain = 0,
                    role = 0;
                for (int j = 1; j <= 5; j++)
                {
                    sustain += field.Read(t + j, p, PitchField.Sustain);
                    role += stage.Read(t + j, p, PartHead.RhythmSound);
                }
                if (sustain < 2.1f || role < 2.3f)
                    continue;
                var strike = MeasureAttack(t, p);
                if (
                    strike.Power < .045f
                    || strike.Body < .17f
                    || strike.Odd < .11f
                    || strike.Rise < .18f && strike.Broken < .42f
                )
                    continue;
                float certainty = .5f * (pick + field.Peak(t, p, PitchField.Attack));
                if (
                    Recover(t, p, recovery, certainty, path) is not { } found
                    || found.Duration > .92
                    || found.Cents?.Any(v => Math.Abs((int)v) >= 60) == true
                    || best.HasValue && found.Strength <= best.Value.Strength
                )
                    continue;
                best = found;
            }
            if (best is not { } added)
                continue;
            last = t;
            notes.Add(Align(added));
            occupied[added.Pitch - 40] = t + Steps(added);
        }
    }
}
