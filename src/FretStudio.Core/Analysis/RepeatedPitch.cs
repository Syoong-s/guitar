using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // Compare adjacent attacks on an absolute clock. An octave in
    // the accompaniment can be mistaken for another pick on the
    // solo string as it passes through its starting pitch.
    internal void RepeatedPitch(
        List<Detection> notes,
        PartEvidence evidence,
        NotePath path,
        Intonation details,
        CancellationToken cancel,
        PluckMap? original = null
    )
    {
        Span<int> previous = stackalloc int[PluckMap.Pitches];
        previous.Fill(-1);
        int count = 0;
        bool shifted = false;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var b = notes[i];
            int k = b.Pitch - 40,
                j = previous[k];
            if (b.Strength >= NoteFusion.Floor)
            {
                if (
                    j >= 0
                    && !b.Repeated
                    && !b.Slide
                    && !Music.PlayedTone.Wide(b.Cents)
                    && b.Duration is >= .17 and <= 5
                )
                {
                    var a = notes[j];
                    double gap = b.Time - a.Time - a.Duration;
                    if (
                        !a.Slide
                        && !Music.PlayedTone.Wide(a.Cents)
                        && a.Duration is >= .13 and <= 5
                        && gap is >= -.028 and <= .065
                    )
                    {
                        if (DelayedPush(a, b, evidence, original))
                        {
                            notes[j] = SustainTarget(a, b, 0);
                            continue;
                        }
                        if (
                            k >= 12
                            && previous[k - 12] >= 0
                            && RingingOctave(notes[previous[k - 12]], a, b, evidence, details)
                        )
                            continue;
                        if (Modulated(a, b, evidence, details))
                        {
                            var joined = SustainTarget(a, b, 0);
                            notes[j] = joined with { Cents = path.Follow(joined, true) };
                            continue;
                        }
                        if (SameRelease(a, b, evidence))
                        {
                            notes[j] = SustainTarget(a, b, 0);
                            continue;
                        }
                        if (
                            (
                                b.Foreground
                                || a.Foreground
                                || field.Peak(Start(b), b.Pitch, PitchField.Motion, 0, 5) > .045f
                            ) && LatePick(a, b) is { } revised
                        )
                        {
                            b = revised;
                            shifted = true;
                        }
                    }
                }
                previous[k] = count;
            }
            notes[count++] = b;
        }
        notes.RemoveRange(count, notes.Count - count);
        if (shifted)
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }

    // An open string below a moving voice keeps sounding at this exact
    // pitch. A chord change can alter its upper partials without the
    // player picking the higher string again. Do not extend that string
    // either. Its original release is still the best estimate.
    bool RingingOctave(Detection bass, Detection a, Detection b, PartEvidence evidence, Intonation details)
    {
        int t = Start(b),
            p = b.Pitch;
        if (
            b.Foreground
            || b.PhaseReset
            || b.Strength > .83
            || b.Time - bass.Time < .16
            || bass.Time + bass.Duration < b.Time + .085
            || Math.Abs(Position(bass, t)) > 45
            || b.Cents?.Any(v => Math.Abs((int)v) > 50) == true
            || a.Cents?.Any(v => Math.Abs((int)v) > 50) == true
            || field.Peak(t, p, PitchField.Attack) > .9f
            || field.Peak(t, bass.Pitch, PitchField.Sustain, -2, 2) < .8f
            || evidence.Support is not { } support
            || support.Likelihood(t, p, radius: 2) > .55f
            || evidence.Recovery is not { } rec
            || rec.Peak(t, p, -2, 2) > .52f
            || rec.Peak(t, p, -2, 2, PluckMap.RecoveryPick) > .32f
            || rec.Peak(t, p, -2, 2, PluckMap.RecoveryWindow) > .42f
        )
            return false;
        for (int tick = t - 2; tick <= t + 2; tick++)
            if (field.Read(tick, p, PitchField.Sustain) < .72f)
                return false;
        // Locate a different, confident attack which explains the change.
        for (int other = 40; other <= 88; other++)
            if (
                Math.Abs(other - p) > 1
                && support.Likelihood(t, other, radius: 2) > .86f
                && evidence.Stage.Peak(t, other, PartHead.Attack) > .78f
            )
                return !details.Interrupted(p, b.Time) && details.Carries(a, b);
        return false;
    }

    // A chord in the other guitar can move the separator's gain right
    // as the soloist starts pushing a held fret. A new note in the solo
    // should also have a new attack in the bus or a break in its partials.
    bool DelayedPush(Detection a, Detection b, PartEvidence evidence, PluckMap? original)
    {
        int t = Start(b),
            p = b.Pitch;
        if (
            original == null
            || evidence.Recovery is not { } rec
            || t < 5
            || t + 6 >= signal.Frames
            || a.Duration < .22
            || b.Duration < .24
            || b.Time + b.Duration - a.Time > 5
            || a.Cents?.Any(v => Math.Abs((int)v) > 49) == true
            || b.Cents is not { Length: >= 3 } curve
            || Math.Abs((int)curve[0]) > 40
            || curve.Max() < 85
            || field.Peak(t, p, PitchField.Motion, 0, 6) < .77f
            || original.Peak(t, p, -3, 3) > .22f
            || rec.Peak(t, p, -2, 2, PluckMap.RecoveryPick) > .37f
            || b.PhaseReset
        )
            return false;
        for (int i = t - 2; i <= t + 2; i++)
            if (
                rec.Read(i, p, PluckMap.Ring) < .68f
                || field.Read(i, p, PitchField.Sustain) < .67f
                || i <= t && original.Read(i, p, PluckMap.Ring) < .74f
            )
                return false;
        int chord = 0;
        for (int k = 40; k <= 88; k++)
            if (Math.Abs(k - p) >= 2 && evidence.Stage.Peak(t, k, PartHead.Rhythm, -4, 3) > .8)
                chord++;
        if (chord < 2)
            return false;
        var stroke = MeasureAttack(t, p);
        return stroke.Body > .36
            && stroke.Gap < .22
            && stroke.Rise < .13
            && stroke.Before > .75
            && stroke.Broken < .37;
    }

    bool Modulated(Detection a, Detection b, PartEvidence evidence, Intonation details)
    {
        int t = Start(b),
            p = b.Pitch;
        if (
            t < 5
            || t + 6 >= signal.Frames
            || b.Time + b.Duration - a.Time > 5
            || field.Peak(t, p, PitchField.Motion, -6, -3) < .48f
            || field.Peak(t, p, PitchField.Motion, 3, 6) < .48f
            || evidence.Peak(t, p, PartHead.Lead) > .88f
            || field.Peak(t, p, PitchField.Attack, -2, 2) > .9f
            || evidence.Recovery?.Peak(t, p, -2, 2) > .8f
        )
            return false;
        return details.Connected(a, b);
    }

    bool SameRelease(Detection a, Detection b, PartEvidence evidence)
    {
        int t = Start(b),
            p = b.Pitch;
        if (
            p < 52
            || a.Duration < .24
            || b.Time + b.Duration - a.Time > 5
            || a.Cents?.Any(x => Math.Abs((int)x) > 70) != true
            || b.Cents?.Any(x => Math.Abs((int)x) > 70) != true
            || Math.Abs(Position(a, t - 1) - Position(b, t + 1)) > 28
            || field.Peak(t, p, PitchField.Motion, -6, -3) < .66f
            || field.Peak(t, p, PitchField.Motion, 3, 6) < .66f
            || evidence.Peak(t, p - 12, PartHead.Rhythm) < .78f
            || evidence.Peak(t, p, PartHead.Lead) > .77f
            || field.Peak(t, p, PitchField.Attack, -2, 2) > .88f
            || evidence.Recovery?.Peak(t, p, -2, 2) > .79f
        )
            return false;
        for (int u = t - 2; u <= t + 2; u++)
            if (field.Read(u, p, PitchField.Sustain) < .72f)
                return false;
        var stroke = MeasureAttack(t, p);
        return stroke.Power > .04f && stroke.Before > .48f && stroke.Broken < .20f && stroke.Gap < .36f;
    }

    // Some onset peaks land on the mute immediately preceding a
    // second pluck. Require a valley in this note's own partials
    // followed by a clear return. Preserve its absolute release time.
    Detection? LatePick(Detection a, Detection b)
    {
        int t = Start(b),
            p = b.Pitch;
        if (
            t < 5
            || t + 7 >= signal.Frames
            || Math.Abs(Position(a, t - 2)) > 30
            || Math.Abs(Position(b, t + 2)) > 45
            || field.Peak(t, p, PitchField.Motion, -4, -1) > .55f
            || field.Peak(t, p, PitchField.Attack, -2, 2) < .51f
        )
            return null;
        float pre = Math.Min(Power(t - 3, p, 0), Power(t - 2, p, 0));
        if (pre < .13f * signal.Reference)
            return null;
        float start = Power(t, p, 0),
            low = Power(t + 1, p, 0);
        if (start > .57f * pre || low > .42f * pre)
            return null;
        float post = Math.Min(Power(t + 5, p, 0), Power(t + 6, p, 0));
        if (post < .14f * signal.Reference || low > .35f * post || start > .62f * post)
            return null;
        int at = t + 2;
        while (at < t + 5 && Power(at, p, 0) < post * .52f)
            at++;
        double time = (at - .8) / (double)Hz;
        double duration = b.Time + b.Duration - time;
        if (duration < .11 || time - b.Time > .086 || Math.Abs(Position(b, at + 1)) > 43)
            return null;
        int steps = (int)Math.Round(duration * Hz);
        short[]? curve = null;
        if (b.Cents != null)
        {
            curve = new short[steps + 1];
            for (int j = 0; j <= steps; j++)
                curve[j] = (short)Math.Round(Position(b, (time + duration * j / steps) * Hz));
        }
        return b with { Time = time, Duration = duration, Cents = curve };
    }
}
