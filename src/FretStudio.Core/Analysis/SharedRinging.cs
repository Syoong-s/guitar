using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    enum UnisonPick
    {
        Separate,
        Continue,
        ChordOnly,
    }

    // When the accompaniment is already holding the same pitch, ask
    // whether the disputed lead attack is present before the split.
    // Keep the two voices separate even when their attacks coincide.
    internal void SharedRinging(
        List<Detection> notes,
        IReadOnlyList<Detection> rhythm,
        Intonation detail,
        PartialSpectrum backing,
        PartEvidence evidence,
        GuitarPreview audio,
        CancellationToken cancel
    )
    {
        if (evidence.Support is not { } support || evidence.Recovery is not { } map || rhythm.Count == 0)
            return;
        UnisonMotion? motion = null;
        Span<int> held = stackalloc int[PluckMap.Pitches];
        Span<int> previous = stackalloc int[PluckMap.Pitches];
        held.Fill(-1);
        previous.Fill(-1);
        int pos = 0,
            count = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            while (pos < rhythm.Count && rhythm[pos].Time <= n.Time + .06)
            {
                var r = rhythm[pos];
                if (r.Strength >= NoteFusion.Floor)
                    held[r.Pitch - 40] = pos;
                pos++;
            }
            int k = n.Pitch - 40;
            if (n.Strength >= NoteFusion.Floor)
            {
                int j = previous[k];
                if (held[k] >= 0 && !n.Slide && !n.Foreground && !n.PhaseReset && !n.Repeated && n.Duration >= .095)
                {
                    var prior = j < 0 ? default : notes[j];
                    switch (Review(n, prior, rhythm[held[k]]))
                    {
                        case UnisonPick.ChordOnly:
                            continue;
                        case UnisonPick.Continue:
                            n = n with { HoldFrom = Start(prior) };
                            break;
                    }
                }
                previous[k] = count;
            }
            notes[count++] = n;
        }
        notes.RemoveRange(count, notes.Count - count);

        UnisonPick Review(Detection n, Detection a, Detection other)
        {
            int p = n.Pitch,
                t = Start(n);
            double delay = n.Time - other.Time;
            if (
                delay < .105
                || other.Time + other.Duration < n.Time + .06
                || other.Slide
                || Math.Abs(Position(other, t)) >= 55
                || n.Cents?.Any(c => Math.Abs((int)c) >= 65) == true
            )
                return UnisonPick.Separate;
            float picked = support.Likelihood(t, p, GuitarPart.Lead, 2);
            float mixed = support.Likelihood(t, p, GuitarPart.Mix, 2);
            float lead = Math.Max(support.Peak(t, p, PartHead.Lead), evidence.Peak(t, p, PartHead.Lead));
            float exact = map.Peak(t, p, -2, 2, PluckMap.RecoveryPick);
            float prior = field.Peak(t, p, PitchField.Sustain, -4, -2);
            if (
                picked >= .20f
                || mixed >= .50f
                || lead >= .50f
                || exact >= .40f
                || prior <= .43f
                || map.Peak(t, p, -2, 2, PluckMap.RecoveryWindow) >= .54f
                || detail.MutedBetween(p, n.Time)
            )
                return UnisonPick.Separate;

            if (a.Pitch != 0 && Math.Abs(n.Time - a.Time - a.Duration) < .042)
            {
                // Retain both events until the final fingering is known.
                if (
                    !a.Slide
                    && a.Duration >= .115
                    && n.Time + n.Duration - a.Time < 5
                    && a.Cents?.Any(c => Math.Abs((int)c) >= 65) != true
                    && prior > .92f
                    && (motion ??= new(audio)).Steady(n, detail.Carries(a, n))
                )
                    return UnisonPick.Continue;
                return UnisonPick.Separate;
            }

            // A brief copy after a much stronger chord can have an
            // apparent onset on the separated lead. Require agreement
            // from both roles before treating it as leakage.
            if (
                n.Restored
                || delay >= .52
                || n.Duration >= .7
                || picked >= .12f
                || mixed >= .32f
                || exact >= .13f
                || lead >= .30f
                || evidence.Peak(t, p, PartHead.Rhythm) >= .25f
            )
                return UnisonPick.Separate;
            float main = 0,
                chord = 0;
            for (int frame = t - 2; frame <= t + 5; frame++)
            {
                main += Power(signal, frame, p, 0);
                chord += Power(backing, frame, p, 0);
            }
            return chord > 2.5f * main && (motion ??= new(audio)).RingingChord(n)
                ? UnisonPick.ChordOnly
                : UnisonPick.Separate;
        }
    }
}
