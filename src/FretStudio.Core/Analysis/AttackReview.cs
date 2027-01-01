using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // The isolated part can contain a weak copy of the other guitar.
    // A low-confidence attack on a fading string must be supported in
    // more than one analysis before it interrupts a held note.
    void ConfirmAttacks(List<Detection> notes, PartEvidence evidence, GuitarPart role, CancellationToken cancel)
    {
        if (evidence.Support is not { } support || evidence.Recovery is not { } map || role == GuitarPart.Mix)
            return;
        Span<int> earlier = stackalloc int[PluckMap.Pitches];
        earlier.Fill(-1);
        int count = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            int t = Start(n),
                p = n.Pitch,
                k = p - 40;
            if (n.Strength >= NoteFusion.Floor)
            {
                float pick = field.Peak(t, p, PitchField.Attack, -3, 3);
                if (
                    !n.Slide
                    && !n.Repeated
                    && n.Velocity < 84
                    && pick < .9f
                    && n.Cents?.Any(x => Math.Abs((int)x) >= 50) != true
                )
                {
                    float window = map.Peak(t, p, -3, 3, PluckMap.RecoveryWindow);
                    float stroke = map.Peak(t, p, -3, 3, PluckMap.RecoveryPick);
                    float near = support.Likelihood(t, p, radius: 3);
                    float total = .36f * near + .24f * window + .18f * stroke + .22f * pick;
                    if (
                        total < .63f
                        && (
                            role == GuitarPart.Lead
                                ? near < .56 && pick < .69 && n.Velocity < 54
                                : near < .74 && (pick < .83 || near < .49)
                        )
                    )
                    {
                        int h = earlier[k];
                        if (h >= 0)
                        {
                            var prior = notes[h];
                            if (
                                Math.Abs(n.Time - prior.Time - prior.Duration) < .045
                                && !prior.Slide
                                && prior.Cents == null
                                && n.Time + n.Duration - prior.Time < 5
                                && field.Peak(t, p, PitchField.Sustain, -4, -2) > .74
                            )
                                notes[h] = SustainTarget(prior, n, 0);
                        }
                        continue;
                    }
                }
                earlier[k] = count;
            }
            notes[count++] = n;
        }
        notes.RemoveRange(count, notes.Count - count);
    }
}
