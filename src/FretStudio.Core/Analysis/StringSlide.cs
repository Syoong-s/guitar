using FretStudio.Music;
using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// A bent string raises the pitch above its fret. A sustained fall or
// the same displacement across a power chord suggests a change of fret.
// Keep a separate flag so a two-semitone slide is not shown as a bend.
internal static class StringSlide
{
    // A long steady attack followed by a short, one-way descent
    // is generally easier to play on its original fret. A release
    // immediately after the attack can still be a pre-bent string.
    static bool LateDescent(Detection n, short[] curve)
    {
        if (n.Duration < .56 || curve[^1] > -50 || curve.Max() > 53)
            return false;
        int start = Array.FindIndex(curve, x => x < -56);
        double time = n.Duration * start / (curve.Length - 1);
        if (time < .42 || time < n.Duration * .54 || n.Duration - time > .44)
            return false;
        int low = 0;
        for (int j = start; j < curve.Length; j++)
        {
            if (curve[j] - low > 72 || low <= -84 && curve[j] > -58)
            {
                // The damper or an underlying chord can pull the last
                // analysis window away from a clearly landed slide.
                // Keep the measured audio curve. Ignore only a very short
                // rebound after a stable fret, never a sustained return.
                double frame = n.Duration / (curve.Length - 1);
                if (low > -84 || (curve.Length - j) * frame > .025)
                    return false;
                int destination = (int)Math.Round(low / 100d) * 100;
                int required = Math.Max(3, (int)Math.Round(.05 / frame));
                int confirmed = 0;
                for (int k = Math.Max(start, j - required - 2); k < j; k++)
                    if (Math.Abs(curve[k] - destination) < 40)
                        confirmed++;
                return confirmed >= required;
            }
            low = Math.Min(low, (int)curve[j]);
        }
        return low <= -84;
    }

    // On the wound strings a sustained rise of several frets is
    // usually much easier as a shift. Preserve a bend that releases,
    // a pre-bend and large singing bends in the upper register.
    static bool RisingShift(Detection note, short[] path)
    {
        if (note.Pitch is <= 40 or > 65 || note.Duration < .12 || Math.Abs((int)path[0]) > 47)
            return false;
        int peak = path.Max();
        if (peak < (note.Pitch <= 57 ? 252 : 358) || path[^1] < peak - 76)
            return false;
        int first = Array.FindIndex(path, p => p > 54);
        int top = Array.FindIndex(path, p => p >= peak - 48);
        if (first < 1 || top < first + 2 || note.Duration * (top - first) > .48 * (path.Length - 1))
            return false;
        int highest = 0;
        for (int i = first; i < path.Length; i++)
        {
            if (highest - path[i] > 82)
                return false;
            highest = Math.Max(highest, (int)path[i]);
        }
        return true;
    }

    // The exact curve can be played as a shift if a wide bend
    // would require pulling a wound string several semitones.
    // Wait for the fingering decision. A plain string at the same
    // pitch may still permit the original bend.
    internal static bool ShiftOnString(Tone note, short[]? curve)
    {
        if (
            curve is not { Length: >= 3 }
            || Math.Abs((int)curve[0]) > 48
            || note.Fret <= 0
            || note.String < 4 && note.Fret >= 5
        )
            return false;
        int up = curve.Max();
        if (up < (note.String >= 4 ? 241 : 346))
            return false;
        return note.Fret + Math.Round(curve.Min() / 100d) >= 1 && note.Fret + Math.Round(up / 100d) <= 24;
    }

    readonly record struct Move(int Index, int Turn, int Delta);

    // The network reports the *sounding* attack. A held, smooth release
    // in a solo can be played by pre-bending a lower fretted note.
    // Move the fret and the curve together so every pitch is preserved.
    // Never collapse an actual double stop onto a single written pitch.
    internal static Detection Release(IReadOnlyList<Detection> notes, int index, ref bool slide)
    {
        var n = notes[index];
        // An observed movement along the string has a known starting
        // fret. Rebasing it as a pre-bend would reverse the gesture.
        if (n.Slide || n.Cents is { Length: >= 2 } measured && LateDescent(n, measured))
        {
            slide = true;
            return n;
        }
        if (n.Cents is not { Length: >= 2 } curve || curve.Min() > -65)
            return n;
        int steps = (int)Math.Round(-curve.Min() / 100d);
        int start = n.Pitch - steps;
        if (start <= 40)
            return n; // a pull-off to open E
        int up = 100 * steps;
        bool possible =
            steps <= 2
            && n.Pitch >= 59
            && n.Duration >= .115
            && n.Strength >= NoteFusion.Floor
            && Math.Abs((int)curve[0]) < 35
            && curve.Max() + up <= (start <= 57 ? 236 : 296)
            && curve.Min() + up >= -44;
        if (possible)
        {
            // Avoid interpreting a narrow symmetrical vibrato or one
            // spurious low frame as a whole pre-bend.
            int settled = 0,
                longest = 0;
            foreach (int value in curve)
            {
                settled = Math.Abs(value + up) <= 40 ? settled + 1 : 0;
                longest = Math.Max(longest, settled);
            }
            possible = longest >= 2 && longest * n.Duration / (curve.Length - 1) >= .038;
        }
        bool Clear(int direction)
        {
            for (int j = index + direction; (uint)j < notes.Count; j += direction)
            {
                var other = notes[j];
                if (Math.Abs(n.Time - other.Time) > .19)
                    break;
                if (other.Pitch == start)
                    return false;
                if (Math.Abs(n.Time - other.Time) > .085 || other.Cents is not { Length: >= 2 } b)
                    continue;
                if (
                    Math.Abs(other.Pitch - n.Pitch) is 5 or 7 or 12
                    && Math.Abs(b.Min() + up) < 45
                    && Math.Min(other.Pitch, n.Pitch) <= 57
                )
                    return false;
            }
            return true;
        }
        if (possible && Clear(-1) && Clear(1))
        {
            slide = false;
            return n with { Pitch = start, Cents = Array.ConvertAll(curve, x => (short)(x + up)) };
        }
        if (steps >= 2 || curve.Max() < 55 || curve.Min() <= -100)
            slide = true;
        return n;
    }

    internal static HashSet<int> Identify(IReadOnlyList<Detection> notes, CancellationToken cancel)
    {
        HashSet<int> slides = [];
        List<Move> recent = [];
        for (int i = 0; i < notes.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (n.Cents is not { Length: >= 2 } curve)
                continue;
            if (PlayedTone.Wide(curve) || RisingShift(n, curve))
            {
                slides.Add(i);
                continue;
            }
            if (
                n.Strength < NoteFusion.Floor
                || n.Duration < .14
                || n.Pitch <= 40
                || n.Pitch + Math.Round(curve.Min() / 100d) < 41
            )
                continue;
            // The player cannot lower the pitch of a fretted string
            // by pushing harder. A dip in vibrato is not a position change.
            if (curve.Max() < 56 && curve.Min() <= -140)
            {
                int below = 0;
                foreach (int cents in curve)
                {
                    below = cents < -114 ? below + 1 : 0;
                    if (below * n.Duration / (curve.Length - 1) >= .082)
                    {
                        slides.Add(i);
                        break;
                    }
                }
            }
            if (n.Pitch > 67)
                continue;
            int start = Start(n),
                end = start + Steps(n);
            int turn = start;
            while (turn < end && Math.Abs(Position(n, turn)) < 77)
                turn++;
            if (turn < start + 3 || turn + 3 >= end)
                continue;
            int delta = (int)Math.Round(Position(n, turn + 3) / 100);
            if (Math.Abs(delta) < 2 || Math.Abs(Position(n, turn + 4) - 100 * delta) > 47)
                continue;
            for (int j = recent.Count - 1; j >= 0; j--)
            {
                var change = recent[j];
                var other = notes[change.Index];
                if (n.Time - other.Time > .082)
                {
                    recent.RemoveRange(0, j + 1);
                    break;
                }
                if (
                    change.Delta != delta
                    || Math.Abs(change.Turn - turn) > 2
                    || Math.Abs(other.Pitch - n.Pitch) is not (5 or 7 or 12)
                    || Math.Min(n.Pitch, other.Pitch) > 55
                )
                    continue;
                int first = Math.Min(turn, change.Turn);
                int limit = Math.Min(Math.Min(end, Start(other) + Steps(other)), first + 9);
                int agree = 0;
                for (int t = first - 2; t < limit; t++)
                    if (Math.Abs(Position(n, t) - Position(other, t)) < 49)
                        agree++;
                if (agree < (limit - first + 2) * .72)
                    continue;
                slides.Add(change.Index);
                slides.Add(i);
            }
            recent.Add(new(i, turn, delta));
        }
        return slides;
    }
}
