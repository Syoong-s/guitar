using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // A strong partial can survive the split yet have no new attack.
    // If it is assigned its own fret, it may even steal the string from
    // the note that produced it. Require a stable, already sounding lower
    // note on the same part and check the attack in the separated audio.
    internal void RingingPartials(List<Detection> notes, PartEvidence evidence, CancellationToken cancel)
    {
        if (evidence.Support is not { } support || evidence.Recovery is not { } recovery)
            return;
        int left = 0,
            write = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            int t = Start(n),
                p = n.Pitch;
            while (left < write && notes[left].Time + 5 < n.Time)
                left++;
            if (
                p >= 52
                && n.Strength >= NoteFusion.Floor
                && n.Duration >= .12
                && n.Velocity is > 0 and <= 36
                && !n.Foreground
                && !n.Slide
                && !n.PhaseReset
                && !n.Repeated
                && !n.IndependentFundamental
                && n.HoldFrom == null
                && n.Cents?.Any(c => Math.Abs((int)c) > 50) != true
                && support.Likelihood(t, p, GuitarPart.Mix, 3) < .15f
                && support.Likelihood(t, p, GuitarPart.Lead, 3) < .12f
                && recovery.Peak(t, p, -3, 3) < .17f
                && recovery.Peak(t, p, -3, 3, PluckMap.RecoveryPick) < .4f
                && evidence.Peak(t, p, PartHead.Lead) < .3f
                && !StartsHold(i, n)
                && RingingBelow(notes, left, write, n)
                && MeasureAttack(t, p) is { Rise: < .22f, Before: > .46f, Gap: < .7f }
            )
                continue;
            notes[write++] = n;
        }
        if (write < notes.Count)
            notes.RemoveRange(write, notes.Count - write);

        bool StartsHold(int i, Detection n)
        {
            int frame = Start(n);
            for (int k = i + 1; k < notes.Count && notes[k].Time <= n.Time + 5; k++)
            {
                if (notes[k].Pitch == n.Pitch && notes[k].Strength >= NoteFusion.Floor)
                    return notes[k].HoldFrom == frame;
            }
            return false;
        }
    }

    bool RingingBelow(List<Detection> notes, int from, int to, Detection n)
    {
        int t = Start(n);
        for (int j = to - 1; j >= from; j--)
        {
            var lower = notes[j];
            if (
                n.Pitch - lower.Pitch is not (12 or 19 or 24)
                || lower.Strength < .72
                || lower.Velocity < n.Velocity
                || lower.Slide
                || n.Time - lower.Time < .12
                || lower.Time + lower.Duration < n.Time + n.Duration * .8
                || lower.Cents?.Any(c => Math.Abs((int)c) > 50) == true
            )
                continue;
            if (field.Peak(t, lower.Pitch, PitchField.Sustain, -2, 4) >= .72f)
                return true;
        }
        return false;
    }

    // Distortion can make the 2nd and 4th harmonics louder than the
    // picked note. In a split mix these can even end up on different
    // parts. Check for the *odd* partials of a lower string before
    // charging a whole extra hand shift to an unconfirmed upper note.
    internal void UpperPartials(
        List<Detection> notes,
        GuitarPart part,
        GuitarPair? pair,
        IReadOnlyList<Detection>? melody,
        CancellationToken cancel
    )
    {
        if (notes.Count < 3)
            return;
        int first = 0,
            other = 0,
            removed = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            int p = n.Pitch;
            if (
                p < 64
                || n.Strength < NoteFusion.Floor
                || n.Repeated
                || n.Slide
                || n.Cents?.Any(c => Math.Abs((int)c) > 55) == true
            )
                continue;
            int t = Start(n),
                stop = Math.Min(9, Steps(n));
            float on = field.Peak(t, p, PitchField.Attack, -3, 3),
                held = field.Peak(t, p, PitchField.Sustain, 1, stop);
            if (on > .68f || held > .46f)
                continue;
            for (int j = t + 1; j <= t + stop; j++)
                held = Math.Max(held, field.Sound(j, p, (int)Position(n, j)));
            if (held > .46f)
                continue;
            bool lower =
                field.Peak(t, p - 12, PitchField.Attack, -3, 3) > .84f
                && field.Peak(t, p - 12, PitchField.Sustain, 1, stop) > .87f;
            bool faint = on < .20f && held < .16f;
            if (!lower && !faint)
                continue;
            while (first < notes.Count && notes[first].Time < n.Time - .55)
                first++;
            int close = -1;
            bool continuing = false,
                occupied = false;
            for (int j = first; j < notes.Count && notes[j].Time < n.Time + .06; j++)
            {
                var bass = notes[j];
                if (bass.Strength < .67 || i == j)
                    continue;
                double dt = n.Time - bass.Time;
                if (p - bass.Pitch == 12)
                {
                    if (dt < .060)
                        close = j;
                    else if (bass.Duration + .03 > dt)
                        occupied = true;
                }
                if (
                    faint
                    && dt > .08
                    && bass.Duration > dt + .07
                    && p - bass.Pitch is 12 or 19 or 24 or 28 or 31 or 34 or 36 or 38 or 40
                    && field.Peak(t, bass.Pitch, PitchField.Sustain, 0, stop) > .70f
                )
                    continuing = true;
            }
            if (n.Foreground && (pair == null || Matches(pair.Lead.Notes, n, p, ref other)))
                continue;
            bool duplicate = false;
            if (part == GuitarPart.Rhythm && faint && melody != null)
                duplicate = Matches(melody, n, p - 12, ref other);
            if (lower && (close >= 0 || part == GuitarPart.Lead) && Coherent(p - 12, t, stop))
            {
                if (close < 0)
                {
                    // The lower note may have been assigned to a different
                    // stem. Re-anchor a lone attack only with direct evidence.
                    if (occupied || field.Peak(t, p - 12, PitchField.Attack) < .95f || held > .26f || on > .52f)
                        continue;
                    notes[i] = n with { Pitch = p - 12 };
                    continue;
                }
                var voice = notes[close];
                notes[close] = voice with { Foreground = voice.Foreground || n.Foreground };
            }
            else if (!duplicate && !(faint && continuing && on < .105f && held < .10f && !n.Foreground))
                continue;
            if (notes.Count - removed <= 2)
                break;
            notes[i] = n with { Strength = .49 };
            removed++;
        }
        if (removed > 0 && part != GuitarPart.Mix)
            notes.RemoveAll(n => n.Strength < NoteFusion.Floor);
    }

    // A chord stroke landing inside a sustained bend can leak a quiet
    // octave into the lead. Check the actual sounding fret of the bend,
    // not its starting fret, before assigning another finger to it.
    internal static void BendHarmonics(
        List<Detection> notes,
        IReadOnlyList<Detection> chords,
        PartEvidence evidence,
        GuitarPart role,
        CancellationToken cancel
    )
    {
        if (evidence.Recovery is not { } recovery || evidence.Support is not { } support)
            return;
        int from = 0,
            other = 0;
        bool changed = false;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 63) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (
                n.Velocity > 36
                || n.Pitch < 60
                || n.Duration > .42
                || n.Slide
                || n.Repeated
                || n.PhaseReset
                || n.Cents?.Any(v => Math.Abs((int)v) > 52) == true
            )
                continue;
            int start = Start(n);
            if (recovery.Peak(start, n.Pitch, -3, 3) > .2f || support.Likelihood(start, n.Pitch, role, 2) > .62f)
                continue;
            while (from < i && notes[from].Time < n.Time - 5)
                from++;
            for (int j = from; j < i; j++)
            {
                var solo = notes[j];
                if (
                    solo.Strength < .72
                    || solo.Time > n.Time - .18
                    || solo.Time + solo.Duration < n.Time + .08
                    || solo.Pitch >= n.Pitch
                    || solo.Slide
                )
                    continue;
                float pitch = Position(solo, start);
                if (
                    Math.Abs(pitch) < 80
                    || (
                        Math.Abs(100 * (n.Pitch - 12 - solo.Pitch) - pitch) > 42
                        && !Matches(chords, n, n.Pitch - 12, ref other)
                    )
                )
                    continue;
                notes[i] = n with { Strength = .44 };
                changed = true;
                break;
            }
        }
        if (changed && role == GuitarPart.Lead)
            notes.RemoveAll(n => n.Strength < NoteFusion.Floor);
    }

    static bool Matches(IReadOnlyList<Detection> track, Detection n, int pitch, ref int start)
    {
        while (start < track.Count && track[start].Time < n.Time - .065)
            start++;
        for (int i = start; i < track.Count && track[i].Time < n.Time + .065; i++)
            if (track[i].Pitch == pitch && track[i].Strength >= NoteFusion.Floor)
                return true;
        return false;
    }

    bool Coherent(int pitch, int t, int stop)
    {
        float hz = Hertz(Bin(pitch));
        int verified = 0;
        double error = 0,
            energy = 0;
        for (int j = t + 1; j <= t + stop; j++)
        {
            float odd = 0,
                even = 0,
                low = 0,
                high = 0;
            for (int h = 1; h <= 6; h++)
            {
                float f = hz * h;
                var peak = signal.Find(j, f, Math.Min(.31f * hz, 3 + .0135f * f));
                if ((h & 1) == 0)
                {
                    if (peak.Level > even)
                    {
                        even = peak.Level;
                        high = peak.Hz / f;
                    }
                }
                else if (peak.Level > odd)
                {
                    odd = peak.Level;
                    low = peak.Hz / f;
                }
            }
            if (odd <= .081f * signal.Level(j) || odd <= .063f * even || even <= .12f * signal.Level(j))
                continue;
            verified++;
            error += odd * even * Math.Abs(high - low);
            energy += odd * even;
        }
        // Independent strings can have the same name but different
        // tuning or vibrato. Allow about ten cents of relative drift.
        return verified >= Math.Max(2, (stop + 1) / 2) && energy > 0 && error < .006 * energy;
    }
}
