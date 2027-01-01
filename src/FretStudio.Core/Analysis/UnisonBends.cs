using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // Both players can start on the same fret. The first indication of
    // two strings may be a bend several hundred milliseconds later, at
    // the time of another strum. Revisit the earlier pick on the solo
    // stem, not just the onset suggested by the chord transcription.
    internal Dictionary<(int Frame, int Pitch), float[]>? UnisonBends(
        List<Detection> lead,
        IReadOnlyList<Detection> chords,
        PartEvidence parts,
        NotePath path,
        PartialSpectrum backing,
        CancellationToken cancel
    )
    {
        Span<int> previous = stackalloc int[PluckMap.Pitches];
        previous.Fill(-1);
        Span<double> restoredEnd = stackalloc double[PluckMap.Pitches];
        restoredEnd.Fill(-1);
        int left = 0;
        int known = lead.Count;
        Dictionary<(int Frame, int Pitch), float[]>? shared = null;
        for (int i = 0; i < chords.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = chords[i];
            int p = n.Pitch,
                index = p - 40;
            int prior = previous[index];
            previous[index] = i;
            if (
                prior < 0
                || n.Slide
                || n.Strength < .7
                || n.Duration < .14
                || n.Cents?.Any(v => Math.Abs((int)v) >= 95) != true
            )
                continue;
            var a = chords[prior];
            double gap = n.Time - a.Time;
            if (
                gap is < .14 or > 1.15
                || gap - a.Duration > .06
                || restoredEnd[index] > a.Time - .06
                || a.Slide
                || a.Cents?.Any(v => Math.Abs((int)v) > 58) == true
            )
                continue;
            int first = Start(a),
                turn = Start(n);
            if (
                field.Peak(first, p, PitchField.Attack, -2, 2) < .76f
                || parts.Peak(turn, p, PartHead.LeadSound, -3, 6) < .70f
                || parts.Peak(turn, p, PartHead.RhythmSound, 1, 6) < .66f
                || field.Peak(turn, p, PitchField.Motion, 0, 7) < .82f
            )
                continue;
            // Keep long sustains in the window. A chord on a different
            // pitch may reach back as far as 1.15 s on the next pass.
            while (left < known && lead[left].Time + lead[left].Duration < n.Time - 1.21)
                left++;
            int limit = Math.Min(signal.Frames, first + 150);
            double deadline = (double)limit / Hz;
            for (int j = left; j < known && lead[j].Time < deadline; j++)
                if (lead[j].Pitch == p && lead[j].Time + lead[j].Duration > a.Time - .06)
                {
                    deadline = lead[j].Time;
                    limit = Start(lead[j]);
                    break;
                }
            if (limit <= turn + 9)
                continue;
            // Require a bridge of sustained pitch through the other
            // attack, with no mute just before it.
            int held = 0;
            for (int t = first + 2; t < turn + 3; t++)
                if (field.Read(t, p, PitchField.Sustain) > .62f && Power(t, p, 0) > .042f * signal.Reference)
                    held++;
            if (held < .64f * (turn - first) || field.Read(turn - 2, p, PitchField.Sustain) < .68f)
                continue;
            int end = turn,
                moving = 0,
                split = 0;
            short[] trace = new short[151];
            float last = 0;
            for (int t = turn; t < limit && t - end < 5; t++)
            {
                float shift = (field.Read(t, p, PitchField.Shift) - .5f) * 850;
                float confidence = field.Read(t, p, PitchField.Motion);
                float pitch = confidence > .6f ? shift : last;
                pitch = Math.Clamp(pitch, last - 65f, last + 65f);
                bool pitched = field.Read(t, p, PitchField.Sustain) > .55f || field.Sound(t, p, (int)pitch) > .55f;
                float power = Power(t, p, pitch);
                if (pitched && power > .052f * signal.Reference)
                {
                    end = t + 1;
                    if (Math.Abs(pitch) > 85 && confidence > .72f && power > 1.25f * Power(t, p, 0))
                    {
                        moving++;
                        if (t < turn + Steps(n) && Stationary(backing, t, p, pitch))
                            split++;
                    }
                }
                trace[t - first] = (short)Math.Round(pitch);
                last = pitch;
            }
            if (end <= turn + 9 || moving < 5 || split < 3)
                continue;
            double length = Math.Min(deadline - a.Time, (end - first) / (double)Hz);
            var solo = new Detection(a.Time, length, p, .86) { Cents = trace[..(end - first)], Restored = true };
            var curve = path.Follow(solo, true);
            if (curve?.Count(v => Math.Abs((int)v) > 83) >= 4)
            {
                var restored = Align(solo with { Cents = curve });
                lead.Add(restored);
                restoredEnd[index] = restored.Time + restored.Duration;
                if (SharedAttack(restored, turn, backing) is { } levels)
                    (shared ??= [])[(Start(restored), p)] = levels;
            }
        }
        if (lead.Count > known)
            lead.Sort((a, b) => a.Time.CompareTo(b.Time));
        return shared;
    }

    // During a unison the separator can assign almost the entire
    // attack to the backing track. Use the relative strength of that
    // attack only until the next strum. Limit the estimate both by the
    // moving string itself and by what was present in the other part.
    // Only an amplitude envelope crosses between the two players.
    internal float[]? SharedAttack(Detection n, int turn, PartialSpectrum backing)
    {
        int first = Start(n),
            stop = first + Steps(n);
        if (turn < first + 7 || turn >= stop)
            return null;
        float attack = 0,
            other = 0,
            body = 0;
        for (int t = first; t < Math.Min(first + 9, turn); t++)
        {
            attack = Math.Max(attack, Power(t, n.Pitch, 0));
            other = Math.Max(other, Power(backing, t, n.Pitch, 0));
        }
        for (int t = turn; t < stop; t++)
        {
            float shift = Position(n, t);
            if (Math.Abs(shift) >= 85)
                body = Math.Max(body, Power(t, n.Pitch, shift));
        }
        if (
            attack < .025f * signal.Reference
            || attack > .56f * body
            || other < attack * 2
            || other < .2f * backing.Reference
        )
            return null;
        float scale = Math.Min(.52f, 1.5f * body / other) / signal.Reference;
        var level = new float[turn - first];
        for (int t = first; t < turn; t++)
        {
            float fade = Math.Min(1, (turn - t - 1) / 5f);
            level[t - first] = Power(backing, t, n.Pitch, 0) * scale * fade;
        }
        return level;
    }

    // Follow the end of a bent note through a fade only if a measured
    // partial moves back to the fret with the pitch estimate. When a
    // string simply goes quiet, model offsets also regress to zero.
    internal Detection BendReturn(Detection n, int next)
    {
        if (
            n.Slide
            || n.Duration is < .26 or >= 5
            || n.Cents is not { Length: >= 5 } old
            || Math.Abs((int)old[^1]) < 105
            || Music.PlayedTone.Wide(old)
        )
            return n;
        int first = Start(n),
            stop = first + Steps(n);
        int last = Math.Min(Math.Min(signal.Frames, next), Math.Min(first + 250, stop + 15));
        if (last <= stop + 2)
            return n;
        int sign = Math.Sign(old[^1]),
            p = n.Pitch;
        float peak = sign * old[^1],
            root = Hertz(Bin(p));
        int begin = stop - 5,
            count = 0,
            release = -1;
        float before = sign * Position(n, begin);
        if (before < .7f * peak)
            return n;
        Span<short> tail = stackalloc short[20];
        for (int t = begin; t < last; t++)
        {
            float estimate = sign * (field.Read(t, p, PitchField.Shift) - .5f) * 850;
            if (
                estimate > before + 32
                || estimate < before - 60
                || estimate < -20
                || field.Read(t, p, PitchField.Attack) > .64f
                || field.Read(t, p, PitchField.Sustain) < .09f
            )
                break;
            tail[t - begin] = (short)Math.Round(estimate * sign);
            if (estimate <= 25)
            {
                if (release < 0)
                    release = t;
                if (t - release >= 3)
                    break;
            }
            else if (release >= 0)
                break;
            if (estimate < peak - 23 && estimate > 28 && field.Read(t, p, PitchField.Motion) > .22f)
            {
                float f = root * MathF.Pow(2, estimate * sign / 1200);
                var partial = signal.Find(t, f, Math.Max(5, f * .021f));
                if (partial.Level > Math.Max(.006f * signal.Reference, .05f * signal.Level(t)))
                {
                    float cents = 1731.23f * MathF.Log(partial.Hz / root) * sign;
                    if (cents > 22 && cents < peak - 18 && Math.Abs(cents - estimate) < 36)
                        count++;
                }
            }
            before = estimate;
        }
        if (count < 3 || release < stop)
            return n;
        int end = release;
        // Stop at the last audible frame. Do not fill the rest of the
        // beat with an extrapolated pitch or copy the backing guitar.
        while (
            end < Math.Min(last, release + 4)
            && field.Read(end, p, PitchField.Sustain) > .095f
            && Power(end, p, 0) > .013f * signal.Reference
            && field.Read(end, p, PitchField.Attack) < .62f
        )
            end++;
        if (end <= stop + 1)
            return n;
        var curve = new short[end - first + 1];
        for (int t = first; t <= end; t++)
            curve[t - first] = t < begin ? (short)Math.Round(Position(n, t)) : tail[Math.Min(t, release) - begin];
        return n with { Duration = (double)end / Hz - n.Time, Cents = curve };
    }

    // Test the fundamental and odd partials on the other stem at the
    // ORIGINAL pitch. A fading copy of the moving string is insufficient.
    static bool Stationary(PartialSpectrum stem, int t, int p, float shift)
    {
        float root = Hertz(Bin(p)),
            ratio = MathF.Pow(2, shift / 1200);
        float same = 0,
            bent = 0;
        for (int h = 1; h <= 5; h += 2)
        {
            float f = root * h * (1 + .000012f * (h * h - 1)),
                w = Math.Min(.32f * root, 4 + .013f * f);
            float a = stem.Find(t, f, w).Level;
            float b = stem.Find(t, f * ratio, w).Level;
            same += a * a;
            bent += b * b;
        }
        return same > .01f * stem.Reference * stem.Reference && same > 1.3f * bent;
    }

    // Never copy the end of a solo bend onto a chord which still has
    // a stationary pitch on its own track. In particular a short, dying
    // chord can be pulled towards the solo in the last two frames.
    internal void SteadyChords(List<Detection> chords, IReadOnlyList<Detection> lead, CancellationToken cancel)
    {
        int left = 0;
        for (int i = 0; i < chords.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = chords[i];
            if (n.Cents is not { } curve || n.Slide || !curve.Any(v => Math.Abs((int)v) >= 60))
                continue;
            while (left < lead.Count && lead[left].Time < n.Time - 5)
                left++;
            int first = Start(n),
                end = first + Steps(n);
            for (int j = left; j < lead.Count && lead[j].Time < n.Time + .08; j++)
            {
                var solo = lead[j];
                if (
                    n.Pitch != solo.Pitch
                    || solo.Time + solo.Duration < n.Time + .12
                    || solo.Slide
                    || solo.Cents?.Any(v => Math.Abs((int)v) >= 95) != true
                )
                    continue;
                int together = 0,
                    diverging = 0,
                    still = 0,
                    last = first;
                for (int t = first; t < Math.Min(end, Start(solo) + Steps(solo)); t++)
                {
                    float change = Position(solo, t);
                    if (Math.Abs(change) < 83)
                        continue;
                    together++;
                    float backing = Position(n, t);
                    if (Math.Abs(backing) > 54 && Math.Sign(backing) != Math.Sign(change))
                        diverging++;
                    if (Stationary(signal, t, n.Pitch, change) && Power(t, n.Pitch, 0) > Power(t, n.Pitch, change))
                    {
                        still++;
                        last = t;
                    }
                }
                if (diverging >= 2 || still < 4 || still < .55f * together || last < end - 6)
                    continue;
                // Retain the small deviations before the divergent turn.
                int onset = Array.FindIndex(curve, v => Math.Abs((int)v) > 38);
                if (onset < 0)
                    continue;
                var straight = (short[])curve.Clone();
                for (int t = onset; t < straight.Length; t++)
                    straight[t] = (short)(onset == 0 ? 0 : straight[onset - 1] * Math.Max(0, 3 + onset - t) / 4);
                n = n with { Cents = straight };
                int stop = last + 1;
                if (stop < end && field.Read(stop, n.Pitch, PitchField.Sustain) < .45f)
                    n = Until(n, stop - first);
                chords[i] = n;
                break;
            }
        }
    }
}
