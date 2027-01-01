using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// The partials of an open chord overlap. A B string can share most
// of its peaks with the low E. For an isolated mix, require an actual
// recurring phrase plus a transient matching this guitar as well.
internal sealed partial class StringReview
{
    internal void ChordTones(
        List<Detection> notes,
        NotePath path,
        PartEvidence evidence,
        CancellationToken cancel,
        PhraseReview? phrase = null,
        StageDirection? rhythm = null
    )
    {
        int count = notes.Count,
            from = 0;
        float minimumPick =
            phrase != null ? .68f
            : rhythm != null ? .86f
            : .91f;
        Span<int> end = stackalloc int[PluckMap.Pitches];
        end.Fill(-10);
        Span<int> added = stackalloc int[PluckMap.Pitches];
        added.Fill(-10);
        for (int t = 0; t + 7 < signal.Frames; t++)
        {
            if ((t & 31) == 0)
                cancel.ThrowIfCancellationRequested();
            while (from < count && Start(notes[from]) < t - 4)
            {
                var prior = notes[from++];
                int index = prior.Pitch - 40;
                if (prior.Strength >= NoteFusion.Floor)
                    end[index] = Math.Max(end[index], Start(prior) + Steps(prior));
            }
            if (rhythm != null && !rhythm.Separates(t))
                continue;
            for (int p = 40; p < 40 + PluckMap.Pitches; p++)
            {
                float pick = field.Read(t, p, PitchField.Attack);
                if (
                    pick < minimumPick
                    || pick < field.Peak(t, p, PitchField.Attack)
                    || pick <= field.Read(t - 1, p, PitchField.Attack)
                    || end[p - 40] > t - 2 && phrase == null && rhythm == null
                    || phrase != null
                        && (added[p - 40] > t - 6 || field.Peak(t, p, PitchField.Motion, -2, 4) > .69f)
                )
                    continue;
                int match = -1,
                    sounding = 0,
                    chord = 0;
                bool upper = false,
                    lower = false;
                for (int j = from; j < count && Start(notes[j]) <= t + 4; j++)
                {
                    if (notes[j].Pitch == p)
                    {
                        if (match < 0 || notes[j].Strength > notes[match].Strength)
                            match = j;
                        if (notes[j].Strength >= NoteFusion.Floor)
                            sounding++;
                    }
                    else if (notes[j].Strength >= NoteFusion.Floor)
                    {
                        chord++;
                        upper |= p - notes[j].Pitch is 12 or 19 or 24 or 28 or 31;
                        lower |= notes[j].Pitch - p is 12 or 19 or 24;
                    }
                }
                if (chord >= 6 || sounding > 1)
                    continue;
                if (sounding == 1)
                {
                    // Very short echoes of the solo can be reported just
                    // before a louder strum. Re-anchor that ghost instead
                    // of cutting the chord or adding two adjacent attacks.
                    if (rhythm == null || chord < 2 || pick < .96f || !WeakEcho(notes[match], t, p, evidence))
                        continue;
                }
                // Stereo effects on the rhythm side may copy the lead
                // guitar. Check the other strings of an actual strum and
                // the rhythm-specific onset before accepting a unison.
                if (
                    rhythm != null
                    && (chord == 0 || evidence.Peak(t, p, PartHead.Rhythm) < .72f || !Fresh(t, p, pick))
                )
                    continue;
                // A rhythm strum can touch the tail of the same chord.
                // A lone lingering pitch must still clear the old note.
                if (
                    rhythm != null
                    && end[p - 40] > t - 2
                    && (
                        end[p - 40] > t + 1
                        || chord < 2
                        || pick < .96f
                        || evidence.Peak(t, p, PartHead.Rhythm) < .82f
                    )
                )
                    continue;
                bool returning =
                    rhythm != null
                    && upper
                    && chord >= 2
                    && pick < .97f
                    && evidence.Peak(t, p, PartHead.Rhythm) >= .91f
                    && ReturnsWithChord(notes, from, count, t, p, evidence);
                if (rhythm != null && pick < .91f && !returning)
                    continue;
                float hold = 0,
                    tone = 0,
                    energy = 0,
                    heard = 0;
                int samples = Math.Min(10, signal.Frames - 1 - t);
                for (int i = t + 1; i <= t + samples; i++)
                {
                    hold += field.Read(i, p, PitchField.Sustain);
                    tone += field.Sound(i, p);
                    energy += signal.Level(i);
                    heard += Power(i, p, 0);
                }
                float minimumHold =
                    phrase != null ? .69f
                    : returning ? .73f
                    : .89f;
                float minimumTone =
                    phrase != null ? .73f
                    : returning ? .85f
                    : .90f;
                if (
                    hold < minimumHold * samples
                    || tone < minimumTone * samples
                    || energy < .032f * samples * signal.Reference
                    || heard < .053f * energy
                )
                    continue;
                float context = evidence.Peak(t, p, PartHead.Attack);
                if (phrase != null)
                {
                    if (
                        chord == 0
                        || !phrase.Confirm(t, p, pick, hold / samples, tone / samples, context, upper, lower)
                    )
                        continue;
                }
                else
                {
                    bool fresh = rhythm != null || Fresh(t, p, pick);
                    if (
                        upper
                        && !(returning && heard >= .4f * energy)
                        && (pick < .97f || hold < .941f * samples || !fresh && context < .46f)
                    )
                        continue;
                    // Require appreciable energy from a newly proposed upper
                    // partial in a crowded chord. Do not prune notes already
                    // accepted by the other transcription passes.
                    if (upper && chord >= 3 && heard < .24f * energy)
                        continue;
                    if (
                        chord == 0
                        && (
                            pick < .935f
                            || hold < .934f * samples
                            || heard < .103f * energy
                            || !fresh && context < .41f
                            || energy < .083f * samples * signal.Reference
                        )
                    )
                        continue;
                }
                int last = 0;
                for (int i = 1; i <= 180 && t + i < signal.Frames; i++)
                {
                    int at = t + i;
                    if (
                        i >= 5
                        && field.Read(at, p, PitchField.Attack) > .87f
                        && field.Peak(at, p, PitchField.Attack) == field.Read(at, p, PitchField.Attack)
                    )
                        break;
                    if (field.Read(at, p, PitchField.Sustain) > .53f && field.Sound(at, p) > .48f)
                        last = i;
                    if (i - last > 2)
                        break;
                }
                if (last < 6)
                    continue;
                var restored = new Detection(t / (double)Hz, (last + 1) / (double)Hz, p, .81);
                restored = restored with { Cents = path.Follow(restored, true) };
                if (match < 0)
                    notes.Add(restored);
                else
                {
                    // The next search relies on the original count entries
                    // remaining sorted, including a retimed weak echo.
                    while (match + 1 < count && Start(notes[match + 1]) < t)
                    {
                        notes[match] = notes[match + 1];
                        match++;
                    }
                    while (match > from && Start(notes[match - 1]) > t)
                    {
                        notes[match] = notes[match - 1];
                        match--;
                    }
                    notes[match] = restored;
                }
                end[p - 40] = t + last + 1;
                added[p - 40] = t;
            }
        }
        notes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }

    bool WeakEcho(Detection earlier, int t, int p, PartEvidence evidence)
    {
        int a = Start(earlier);
        return a <= t - 3
            && a + Steps(earlier) <= t
            && !earlier.Repeated
            && !earlier.Slide
            && evidence.Peak(a, p, PartHead.Rhythm, -1, 0) < .50f
            && evidence.Peak(a, p, PartHead.Lead, -1, 0) > .64f
            && evidence.Peak(t, p, PartHead.Rhythm) >= .90f
            && signal.Level(a + 1) < .35f * signal.Level(t + 1)
            && Power(a + 1, p, 0) < .42f * Power(t + 1, p, 0);
    }

    static ulong OtherTones(List<Detection> notes, int from, int count, int t, int p)
    {
        ulong mask = 0;
        for (int i = from; i < count && Start(notes[i]) <= t + 3; i++)
        {
            var n = notes[i];
            if (n.Pitch != p && n.Strength >= NoteFusion.Floor && Start(n) >= t - 3)
                mask |= 1UL << (n.Pitch - 40);
        }
        return mask;
    }

    // When a pick nearly matches the old phase, the two nearby phase
    // measurements alone can miss it. Require both other strings of the
    // grip to return, and a dip plus a break in this pitch's own partials.
    bool ReturnsInStrum(List<Detection> notes, int i, int count, int t, int p, PartEvidence evidence)
    {
        if (
            evidence.Support is not { } support
            || support.Likelihood(t, p, GuitarPart.Rhythm, 2) < .7f
            || evidence.Peak(t, p, PartHead.Rhythm) < .85f
        )
            return false;
        if (!RepeatedGrip(notes, i, count, t, p, false))
            return false;

        var attack = MeasureAttack(t, p);
        return attack is { Gap: > .4f, Broken: > .5f, Clear: > .85f, Body: > .5f };
    }

    // For an extra pick, two corroborating pitches suffice. To remove
    // one, require an unchanged grip, with no intervening chord, and a
    // lower string capable of sounding the very same partial.
    static bool RepeatedGrip(List<Detection> notes, int i, int count, int t, int p, bool top)
    {
        int first = Start(notes[i]);
        if (t - first < 7 || t - first > 75)
            return false;
        while (i > 0 && Start(notes[i - 1]) >= first - 3)
            i--;
        ulong early = OtherTones(notes, i, count, first, p);
        ulong later = OtherTones(notes, i, count, t, p);
        if (System.Numerics.BitOperations.PopCount(early & later) < 2)
            return false;
        if (!top)
            return true;
        if (early != later || (early >> (p - 40)) != 0)
            return false;
        for (int k = i; k < count && Start(notes[k]) < t - 3; k++)
            if (Start(notes[k]) > first + 3 && notes[k].Strength >= NoteFusion.Floor)
                return false;
        foreach (int offset in (ReadOnlySpan<int>)[12, 19, 24, 28, 31])
        {
            int bit = p - 40 - offset;
            if (bit >= 0 && ((early >> bit) & 1) != 0)
                return true;
        }
        return false;
    }

    // When the soloist holds the top note of a repeated chord, both the
    // solo and a lower string's octave can suggest a second pick. Demand
    // continuity in the rhythm recording itself and leave the actual join
    // to the final fingering pass.
    internal void RingingTop(
        List<Detection> notes,
        IReadOnlyList<Detection> lead,
        Intonation detail,
        CancellationToken cancel
    )
    {
        Span<int> prev = stackalloc int[PluckMap.Pitches];
        prev.Fill(-1);
        int left = 0;
        for (int j = 0; j < notes.Count; j++)
        {
            if ((j & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var b = notes[j];
            if (b.Strength < NoteFusion.Floor)
                continue;
            int p = b.Pitch,
                i = prev[p - 40],
                t = Start(b);
            prev[p - 40] = j;
            if (i < 0 || p < 52 || b.Slide || b.PhaseReset || b.Repeated || b.Duration < .1)
                continue;
            var a = notes[i];
            double gap = b.Time - a.Time - a.Duration;
            if (
                a.Slide
                || a.Duration < .125
                || gap is < -.08 or > .06
                || b.Time + b.Duration - a.Time > 5
                || a.Cents?.Any(x => Math.Abs((int)x) >= 65) == true
                || b.Cents?.Any(x => Math.Abs((int)x) >= 65) == true
                || field.Peak(t, p, PitchField.Attack, -2, 3) >= .98f
                || !RepeatedGrip(notes, i, notes.Count, t, p, true)
            )
                continue;
            int first = Start(a);
            while (left < lead.Count && Start(lead[left]) < t - 80)
                left++;
            for (int k = left; k < lead.Count && Start(lead[k]) <= first + 4; k++)
            {
                var s = lead[k];
                if (
                    s.Pitch != p
                    || s.Strength < NoteFusion.Floor
                    || Start(s) < first - 4
                    || Start(s) + Steps(s) < t - 4
                )
                    continue;
                if (detail.HeldAcross(p, b.Time))
                {
                    if (gap > 0)
                        notes[i] = a with { Duration = b.Time - a.Time };
                    notes[j] = b with { HoldFrom = first };
                }
                break;
            }
        }
    }

    // A repeated strum is independent evidence for a weak octave
    // only when both onsets are audible on the rhythm part and
    // the two grips have at least two *other* pitches in common.
    bool ReturnsWithChord(List<Detection> notes, int from, int count, int t, int p, PartEvidence evidence)
    {
        ulong other = OtherTones(notes, from, count, t, p);
        for (int i = from; i < count; i++)
        {
            var next = notes[i];
            int at = Start(next);
            if (at > t + 42)
                break;
            if (
                at < t + 6
                || next.Pitch != p
                || next.Strength < .69
                || evidence.Peak(at, p, PartHead.Rhythm) < .85f
                || field.Peak(at, p, PitchField.Attack) < .91f
            )
                continue;
            if (System.Numerics.BitOperations.PopCount(other & OtherTones(notes, from, count, at, p)) >= 2)
                return true;
        }
        return false;
    }

    // Suppress an octave/fifth alias only when an audible lower string
    // explains the attack and neither the onset nor the sounding-pitch
    // head supports it. Keep soft notes with a consistent pitch trace.
    internal void Aliases(List<Detection> notes, bool direct, GuitarPart part)
    {
        int count = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            int t = Start(n),
                p = n.Pitch;
            if (
                !n.Repeated
                && n.Strength >= NoteFusion.Floor
                && !n.Foreground
                && field.Peak(t, p, PitchField.Attack, -3, 3) < (direct ? .45f : .28f)
                && field.Peak(t, p, PitchField.Sustain, 1, Math.Min(Steps(n), 9)) < .47f
            )
            {
                float pitch = 0;
                for (int j = t + 1; j < t + Math.Min(Steps(n), 9); j++)
                    pitch = Math.Max(pitch, field.Sound(j, p, (int)Position(n, j)));
                if (pitch < .53f)
                {
                    bool alias = false;
                    for (int k = i; k >= 0 && t - Start(notes[k]) < 5; k--)
                        if (notes[k].Strength >= .68 && p - notes[k].Pitch is 12 or 19 or 24 or 28 or 31)
                            alias = true;
                    for (int k = i + 1; k < notes.Count && Start(notes[k]) - t < 5; k++)
                        if (notes[k].Strength >= .68 && p - notes[k].Pitch is 12 or 19 or 24 or 28 or 31)
                            alias = true;
                    if (alias && (direct || n.Strength < .86))
                    {
                        notes[i] = n with { Strength = .49 };
                        count++;
                    }
                }
            }
        }
        if (count > 0 && part != GuitarPart.Mix && notes.Count - count >= 3)
            notes.RemoveAll(n => n.Strength < NoteFusion.Floor);
    }

    // When two notes a semitone apart ring together their fundamentals
    // often share an FFT peak. A louder new string can pull the tail of
    // the earlier note onto itself. Check the original harmonics AND
    // independent network estimates before writing a fictitious pre-bend.
    internal void NeighborTails(List<Detection> notes, CancellationToken cancel)
    {
        for (int i = 0; i < notes.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (
                n.Strength < NoteFusion.Floor
                || n.Cents is not { } c
                || n.Duration < .20
                || n.Duration > 5
                || Music.PlayedTone.Wide(c)
            )
                continue;
            int start = Start(n),
                end = start + Steps(n);
            int turn = start;
            while (turn < end && Math.Abs(Position(n, turn)) < 63)
                turn++;
            if (turn < start + 6 || turn == end)
                continue;
            int target = n.Pitch + (int)Math.Round(Position(n, Math.Min(turn + 2, end - 1)) / 100);
            if (target == n.Pitch)
                continue;
            int other = -1;
            for (int j = i + 1; j < notes.Count && Start(notes[j]) <= turn + 2; j++)
            {
                var picked = notes[j];
                int at = Start(picked);
                if (
                    picked.Pitch == target
                    && picked.Strength >= NoteFusion.Floor
                    && at >= turn - 16
                    && at + Steps(picked) > turn
                    && field.Peak(at, target, PitchField.Attack) > .75f
                )
                    other = at;
            }
            if (other < 0)
                continue;
            int from = Math.Max(start, turn - 4),
                to = Math.Min(end, turn + 5);
            int distinct = 0;
            float still = 0,
                moving = 0,
                shift = 0,
                taken = 0;
            for (int t = from; t < to; t++)
            {
                moving += field.Read(t, n.Pitch, PitchField.Motion);
                still += field.Read(t, n.Pitch, PitchField.Sustain);
                shift += Math.Abs(field.Read(t, n.Pitch, PitchField.Shift) - .5f);
                if (t >= Math.Max(turn, other))
                    taken += field.Read(t, target, PitchField.Sustain);
                if (t < other || field.Sound(t, n.Pitch) < .46f)
                    continue;
                float own = Power(t, n.Pitch, 0);
                if (own > .08f * signal.Reference && own > .13f * signal.Level(t))
                    distinct++;
            }
            int frames = to - from;
            if (
                still < .53f * frames
                || moving > .24f * frames
                || shift > .045f * frames
                || distinct < 2
                || taken <= .54f * (to - Math.Max(turn, other))
            )
                continue;
            // Keep the portion which is still supported by the original
            // string. A real later release or re-bend vetoes the correction.
            int last = turn - 1;
            bool motion = false;
            for (int t = turn; t < end; t++)
            {
                float ringing = field.Read(t, n.Pitch, PitchField.Sustain);
                if (
                    ringing > .54f
                    && field.Read(t, n.Pitch, PitchField.Motion) > .64f
                    && Math.Abs(field.Read(t, n.Pitch, PitchField.Shift) - .5f) > .058f
                )
                {
                    motion = true;
                    break;
                }
                if (
                    ringing > .39f
                    && (field.Sound(t, n.Pitch) > .46f || Power(t, n.Pitch, 0) > .08f * signal.Reference)
                )
                    last = t;
                if (t - last > 5)
                    break;
            }
            if (motion)
                continue;
            int length = end - last <= 3 ? end - start : last + 1 - start;
            var curve = new short[length + 1];
            int pivot = turn - start;
            while (pivot > 1 && Math.Abs(Position(n, start + pivot - 1)) > 33)
                pivot--;
            for (int k = 0; k < length; k++)
                curve[k] = k < pivot ? (short)Math.Round(Position(n, start + k)) : curve[pivot - 1];
            curve[length] = curve[length - 1];
            notes[i] = n with
            {
                Cents = curve,
                Duration = length == end - start ? n.Duration : length / (double)Hz,
            };
        }
    }

    // Changing chords can make the harmonics of one pitch appear to
    // bend into the next. Trim only an initially stable string when the
    // target is attacked with a chord and the prior pitch tracker does
    // not hear the corresponding movement on the original string.
    internal void Changes(List<Detection> notes, CancellationToken cancel)
    {
        for (int index = 0; index < notes.Count; index++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[index];
            if (
                n.Foreground
                || n.Duration < .22
                || n.Strength < NoteFusion.Floor
                || n.Cents is not { } curve
                || Music.PlayedTone.Wide(curve)
            )
                continue;
            int begin = Start(n),
                total = Steps(n);
            int turn = 0;
            for (int i = 1; i < total; i++)
                if (Math.Abs(Position(n, begin + i)) >= 63)
                {
                    turn = i;
                    break;
                }
            if (turn < 7)
                continue;
            int around = begin + turn;
            int target = n.Pitch + (int)Math.Round(Position(n, Math.Min(around + 3, begin + total - 1)) / 100);
            if (target == n.Pitch)
                continue;
            int first = -1,
                count = 0;
            for (int j = index + 1; j < notes.Count && Start(notes[j]) <= around + 6; j++)
            {
                var fresh = notes[j];
                if (fresh.Strength < NoteFusion.Floor || Math.Abs(Start(fresh) - around) > 6)
                    continue;
                if (fresh.Pitch == target && field.Peak(Start(fresh), target, PitchField.Attack) > .88f)
                    first = Start(fresh);
                count++;
            }
            if (count < 3 || first < 0 || first - begin < 7)
                continue;
            int motion = 0;
            for (int t = around - 2; t < Math.Min(around + 5, begin + total); t++)
                if (
                    field.Read(t, n.Pitch, PitchField.Motion) > .60f
                    && Math.Abs(field.Read(t, n.Pitch, PitchField.Shift) - .5f) > .062f
                )
                    motion++;
            if (motion >= 2)
                continue;
            int length = Math.Min(first - begin, turn);
            while (length > 5 && Math.Abs(Position(n, begin + length - 1)) > 41)
                length--;
            short[] prefix = new short[length + 1];
            for (int i = 0; i < length; i++)
                prefix[i] = (short)Math.Round(Position(n, begin + i));
            prefix[^1] = prefix[length - 1];
            notes[index] = n with { Duration = length / (double)Hz, Cents = prefix };
        }
    }
}
