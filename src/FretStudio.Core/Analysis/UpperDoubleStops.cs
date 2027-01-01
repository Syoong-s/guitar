using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // A second string one or two octaves (or a twelfth) above a held
    // note shares the lower string's spectrum. Check both independent
    // passes over the isolated solo. Restrict this to a single stationary
    // lower note, with no conflicting fingering already in progress.
    internal void UpperDoubleStops(
        List<Detection> notes,
        IReadOnlyList<Detection> chords,
        PartEvidence evidence,
        VoiceChecks checks,
        NotePath path,
        CancellationToken cancel
    )
    {
        if (evidence.Recovery is not { } recovery || evidence.Support is not { } support)
            return;
        const int any = -1;
        int count = notes.Count,
            left = 0,
            back = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 63) == 0)
                cancel.ThrowIfCancellationRequested();
            var low = notes[i];
            if (
                low.Strength < .70
                || low.Slide
                || low.Duration is < .28 or > 5
                || low.Cents?.Any(x => Math.Abs((int)x) >= 60) == true
            )
                continue;
            int first = Start(low),
                finish = Math.Min(signal.Frames, first + Steps(low));
            while (left < i && notes[left].Time + 5 < low.Time)
                left++;
            while (back < chords.Count && chords[back].Time + 5 < low.Time)
                back++;
            Detection? best = null;
            foreach (int interval in (ReadOnlySpan<int>)[12, 19, 24])
            {
                int p = low.Pitch + interval;
                if (p > 88)
                    break;
                for (int t = first + 7; t <= finish - 6; t++)
                {
                    float pick = field.Read(t, p, PitchField.Attack);
                    if (
                        pick < .68f
                        || pick < field.Peak(t, p, PitchField.Attack, -3, 3)
                        || pick <= field.Read(t - 1, p, PitchField.Attack)
                        || field.Peak(t, p, PitchField.Motion, -1, 6) > .46f
                        || field.Sound(t + 2, p) < .18f
                        || field.Peak(t, low.Pitch, PitchField.Sustain, -2, 4) < .68f
                        || checks.Rhythm.Peak(t, p, -2, 3) >= .25f
                        || Busy(notes, left, count, t, any, i)
                        || Busy(chords, back, chords.Count, t, p)
                    )
                        continue;
                    var candidate = PickAbove(t, p, pick, finish);
                    if (candidate.HasValue && (best == null || candidate.Value.Strength > best.Value.Strength))
                        best = candidate;
                }
            }
            if (best is { } high)
            {
                var curve = path.Follow(high, true);
                if (curve?.Any(x => Math.Abs((int)x) > 60) != true)
                    notes.Add(high with { Cents = curve });
            }
        }
        if (notes.Count > count)
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));

        Detection? PickAbove(int t, int p, float pick, int finish)
        {
            float voice = checks.Lead.Peak(t, p, -2, 3);
            float ring = checks.Lead.Peak(t, p, 0, 6, PluckMap.Ring);
            float before = field.Peak(t, p, PitchField.Sustain, -8, -3);
            float after = field.Peak(t, p, PitchField.Sustain, 1, 6);
            if (voice < .68f || ring < .50f || after < .40f || after - before < .28f)
                return null;

            // A clear new onset on both separated analyses can be quiet
            // in the mix. If this pitch was already partly sounding, ask
            // for stronger evidence of a pluck before writing it twice.
            float onset = recovery.Peak(t, p, -3, 3);
            bool confirmed = onset >= .78f && support.Likelihood(t, p, GuitarPart.Mix, 3) >= .55f;
            bool emerging = before < .13f && voice > .78f && ring > .56f;
            if (before > (confirmed ? .68f : .42f))
                return null;
            if (!emerging && !confirmed && (after < .68f || pick < .84f || voice < .72f))
                return null;
            var attack = MeasureAttack(t, p);
            bool fresh = attack.Rise >= .055f || attack.Broken > .35f && onset > .5f;
            if (attack.Body < .12f || !fresh && !confirmed && !(emerging && voice >= .89f && after > .69f))
                return null;

            int end = t;
            for (int at = t + 1; at < finish && at - end <= 3; at++)
            {
                if (at > t + 4 && field.Read(at, p, PitchField.Attack) > .7f)
                    break;
                if (checks.Lead.Read(at, p, PluckMap.Ring) > .43f)
                    end = at;
            }
            if (end < t + 6)
                return null;
            return Align(
                new Detection(t / (double)Hz, (end - t + 1) / (double)Hz, p, .62 + .19 * pick)
                {
                    IndependentFundamental = true,
                }
            );
        }

        static bool Busy(IReadOnlyList<Detection> voice, int start, int limit, int t, int pitch, int except = -1)
        {
            for (int j = start; j < limit; j++)
            {
                var n = voice[j];
                int at = Start(n);
                if (at > t + 6)
                    break;
                if (
                    j != except
                    && n.Strength >= NoteFusion.Floor
                    && (pitch == any || n.Pitch == pitch)
                    && at + Steps(n) >= t - 3
                )
                    return true;
            }
            return false;
        }
    }
}
