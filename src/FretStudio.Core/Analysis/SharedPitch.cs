using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // An earlier bend can occupy the model's start pitch long after
    // the string has gone quiet. Only split when both the actual pitch
    // and the original fret have disappeared, the partials attack again
    // and a second detector agrees about the new pluck.
    internal void Restart(
        List<Detection> notes,
        NotePath path,
        PartEvidence evidence,
        ReleaseMaps? maps,
        CancellationToken cancel
    )
    {
        int count = notes.Count;
        Span<int> next = stackalloc int[PluckMap.Pitches];
        next.Fill(field.Frames);
        for (int i = count - 1; i >= 0; i--)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (n.Strength < NoteFusion.Floor)
                continue;
            int p = n.Pitch,
                first = Start(n),
                end = Math.Min(next[p - 40], first + Steps(n));
            next[p - 40] = first;
            if (end - first < 24 || n.Duration > 5 || n.Slide || n.Cents?.Any(x => Math.Abs((int)x) > 64) != true)
                continue;
            int index = i;
            for (int t = first + 12; t + 7 < end; t++)
            {
                float pick = field.Read(t, p, PitchField.Attack);
                if (
                    pick < .8f
                    || pick < field.Peak(t, p, PitchField.Attack, -4, 4)
                    || pick <= field.Read(t - 1, p, PitchField.Attack)
                    || field.Peak(t, p, PitchField.Sustain, -9, -4) > .25f
                    || field.Peak(t, p, PitchField.Motion, -3, 5) > .34f
                    || Math.Max(evidence.Peak(t, p, PartHead.Attack), maps?.Pickup.Peak(t, p, -2, 2) ?? 0) < .81f
                )
                    continue;
                float old = 0,
                    fresh = 0,
                    held = 0,
                    heard = 0;
                for (int k = t - 9; k <= t - 4; k++)
                {
                    old += Power(k, p, 0);
                    heard += field.Sound(k, p);
                }
                for (int k = t + 1; k <= t + 6; k++)
                {
                    held += field.Read(k, p, PitchField.Sustain) + field.Sound(k, p);
                    fresh += Power(k, p, 0);
                }
                if (
                    heard > 1.1f
                    || held < 10.5f
                    || fresh < .41f * signal.Reference
                    || fresh < 2.7f * old
                    || SharedPick(notes, i + 1, count, t, p, pick, evidence)
                )
                    continue;
                int finish = t - 4;
                while (
                    finish > first + 4
                    && field.Read(finish, p, PitchField.Sustain) < .18f
                    && Power(finish, p, Position(n, finish)) < fresh * .047f
                )
                    finish--;
                notes[index] = Until(n, finish - first + 1);
                var hit = new Detection(t / (double)Hz, (end - t) / (double)Hz, p, .58 + .35 * pick)
                {
                    Foreground = n.Foreground,
                };
                n = Align(hit with { Cents = path.Follow(hit, true) });
                index = notes.Count;
                notes.Add(n);
                first = Start(n);
                t = first + 11;
            }
        }
        if (notes.Count != count)
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }

    // A neighbouring attack can claim the destination of a slide, or
    // attract the tail of a fading note onto the new pitch. Check both
    // paths on the same clock. Don't suppress a brief crossing of lines.
    internal void SharedPitch(
        List<Detection> notes,
        PartEvidence evidence,
        ReleaseMaps? maps,
        bool direct,
        CancellationToken cancel
    )
    {
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var a = notes[i];
            if (
                a.Strength < NoteFusion.Floor
                || a.Duration is < .18 or > 5
                || a.Cents is not { Length: >= 3 } trajectory
                || !trajectory.Any(x => Math.Abs((int)x) > 63)
            )
                continue;
            int first = Start(a),
                end = first + Steps(a);
            for (int j = i + 1; j < notes.Count && Start(notes[j]) + 5 < end; j++)
            {
                var b = notes[j];
                int t = Start(b);
                int delta = (b.Pitch - a.Pitch) * 100;
                if (
                    b.Strength < NoteFusion.Floor
                    || t < first + 4
                    || Math.Abs(delta) is 0 or > 400
                    || b.Duration < .10
                )
                    continue;
                int last = Math.Min(end, t + Steps(b));
                int count = Math.Min(11, last - t - 1);
                int same = 0;
                float diff = 0;
                for (int u = t + 1; u <= t + count; u++)
                {
                    float error = Math.Abs(Position(a, u) - delta - Position(b, u));
                    if (error <= 38)
                        same++;
                    diff += error;
                }
                bool aligned = same >= count * .82f && diff <= count * 28;
                if (count < 4 || !aligned && (count < 8 || same < count * .60f || diff > count * 48))
                    continue;

                float picked = field.Peak(t, b.Pitch, PitchField.Attack, -2, 2);
                float prior = evidence.Peak(t, b.Pitch, PartHead.Attack);
                float local = maps?.Pickup.Peak(t, b.Pitch, -2, 2) ?? 0;
                float context = maps?.Context?.Peak(t, b.Pitch, -2, 2) ?? 0;
                if (
                    aligned
                    && direct
                    && maps != null
                    && b.Strength < .86
                    && !b.Repeated
                    && b.Time + b.Duration <= a.Time + a.Duration + .06
                    && local < .40f
                    && context < .48f
                    && Continuous(a, t, delta)
                )
                {
                    notes[j] = b with { Strength = .49 };
                    continue;
                }

                if (picked < .77f || Math.Max(prior, Math.Max(local, context)) < .65f)
                    continue;
                // A real pluck should take over only when the original
                // picked string no longer has independent support.
                float newPitch = 0,
                    oldPitch = 0,
                    oldSound = 0,
                    oldMotion = 0;
                int samples = Math.Min(10, count);
                for (int k = t + 1; k <= t + samples; k++)
                {
                    oldPitch += field.Read(k, a.Pitch, PitchField.Sustain);
                    oldSound += field.Sound(k, a.Pitch);
                    oldMotion += field.Read(k, a.Pitch, PitchField.Motion);
                    newPitch += field.Read(k, b.Pitch, PitchField.Sustain);
                }
                if (newPitch < .68f * samples)
                    continue;
                if (
                    aligned
                    && oldPitch < .48f * samples
                    && oldSound < .42f * samples
                    && (oldMotion < .50f * samples || oldPitch < .20f * samples)
                    && !Returns(a, t + samples + 1, end)
                )
                {
                    notes[i] = Finish(a, t);
                    break;
                }
                if (
                    oldPitch > .58f * samples
                    && oldSound > .63f * samples
                    && oldMotion < .2f * samples
                    && KeepStraight(a, t, end) is { } straight
                )
                {
                    notes[i] = straight;
                    break;
                }
            }
        }
    }

    bool Returns(Detection n, int t, int end)
    {
        int distinct = 0;
        for (; t < end; t++)
        {
            float held = field.Read(t, n.Pitch, PitchField.Sustain);
            if (
                held > .56f
                && (
                    field.Read(t, n.Pitch, PitchField.Motion) > .52f
                    || held > .80f && field.Sound(t, n.Pitch) > .76f
                )
            )
                distinct++;
            else
                distinct = 0;
            if (distinct >= 4)
                return true;
        }
        return false;
    }

    // The original string is still present alongside a newly plucked
    // neighbour. Follow its own sustain rather than that other string.
    Detection? KeepStraight(Detection a, int t, int end)
    {
        int first = Start(a),
            start = t - first;
        while (start > 2 && Math.Abs(Position(a, first + start - 1)) > 35)
            start--;
        if (start < 4 || t - first - start > 6)
            return null;
        int last = t - 1;
        float step = Position(a, first + start - 1);
        var curve = new short[end - first + 1];
        for (int i = 0; i < start; i++)
            curve[i] = (short)Math.Round(Position(a, first + i));
        for (int k = first + start; k < end; k++)
        {
            float held = field.Read(k, a.Pitch, PitchField.Sustain);
            float motion = field.Read(k, a.Pitch, PitchField.Motion);
            float shift = 850 * (field.Read(k, a.Pitch, PitchField.Shift) - .5f);
            if (held > .52f && motion > .61f && Math.Abs(shift) > 54)
                return null;
            if (held > .38f && field.Sound(k, a.Pitch) > .5f && Power(k, a.Pitch, 0) > .084f * signal.Level(k))
            {
                step = .68f * step + .32f * Math.Clamp(shift, -33f, 33f);
                last = k;
            }
            if (k - last > 5)
                break;
            curve[k - first] = (short)Math.Round(step);
        }
        if (last < t + 3)
            return null;
        int count = last - first + 1;
        curve[count] = curve[count - 1];
        return a with { Cents = curve[..(count + 1)], Duration = count / (double)Hz };
    }

    // The first note must travel into the second continuously, with
    // no quiet dip or new attack on the way. A chord can hide a real
    // pick, so only use this exception on a clearly exposed movement.
    bool Continuous(Detection a, int t, int delta)
    {
        if (
            Math.Abs(delta) < 150
            || Math.Abs(Position(a, t - 3)) > 55
            || Math.Abs(Position(a, t + 3) - delta) > 34
            || field.Peak(t, a.Pitch, PitchField.Motion, -4, 1) < .69f
        )
            return false;
        float min = float.MaxValue,
            max = 0,
            first = 0,
            last = 0;
        int connected = 0;
        for (int k = t - 4; k <= t + 4; k++)
        {
            float value = signal.Level(k);
            if (k < t - 1)
                first += value;
            if (k > t + 1)
                last += value;
            max = Math.Max(value, max);
            min = Math.Min(value, min);
            if (Power(k, a.Pitch, Position(a, k)) > .66f * value)
                connected++;
        }
        return min > .38f * max && last < 1.32f * first && connected >= 7;
    }

    static Detection Finish(Detection n, int next)
    {
        int first = Start(n);
        var cut = Until(n, next - first);
        if (cut.Cents is { } c)
        {
            // Do not write a last-frame bend pulled toward the new pick.
            int i = c.Length - 1;
            while (i > 0 && Math.Abs((int)c[i]) > 34)
                i--;
            if (i >= c.Length - 4 && i >= 2 && !c.Take(i + 1).Any(x => Math.Abs((int)x) >= 62))
                Array.Fill(c, c[i], i + 1, c.Length - 1 - i);
        }
        return cut;
    }
}
