namespace FretStudio.Analysis;

// Two guitars playing in parallel can look like a single sequence of
// double stops to both role classifiers. Check whether the two pitches
// keep arriving from separate directions as they change. A single pan,
// an octave doubling, or a repeated chord cannot establish two players.
internal sealed partial class PartPan
{
    readonly record struct Interval(int Frame, int High, int Low, int First, int Second);

    internal StageDirection.Pair[]? Intervals { get; private set; }

    int ClearAttack(int frame, int pitch)
    {
        if ((uint)(pitch - 40) >= Pitches || (uint)frame >= frames)
            return -1;
        int best = -1,
            quality = 115;
        for (int i = -2; i <= 2; i++)
        {
            int k = (frame + i) * Pitches + pitch - 40;
            if ((uint)k >= precision.Length || precision[k] <= quality)
                continue;
            quality = precision[k];
            best = angle[k];
        }
        return best;
    }

    // Restrict this evidence to existing picks, including a single attack
    // when the partner rests. Never infer the second note from the beat.
    internal int Player(int t, int pitch, bool checkingEcho = false)
    {
        if (Intervals == null || t < 0 || t >= frames)
            return 0;
        var pair = Intervals[t / StageDirection.Block];
        if (pair.Trust <= 0)
            return 0;
        int pos = ClearAttack(t, pitch);
        if (pos < 0)
            return 0;
        float pan = pos / (float)Half - 1;
        float radius = Math.Clamp(.34f * Math.Abs(pair.Lead - pair.Rhythm), 1f / Half, checkingEcho ? .24f : .17f);
        return Math.Abs(pan - pair.Lead) <= radius ? 1
            : Math.Abs(pan - pair.Rhythm) <= radius ? -1
            : 0;
    }

    // The independent recheck can find a much quieter copy on the
    // opposite stem. Keep a genuine unison, a different articulation,
    // and any pick not accounted for in the better-positioned part.
    internal void RemoveEchoes(List<Detection> line, List<Detection> chords, CancellationToken cancel)
    {
        if (Intervals == null)
            return;
        void Trim(List<Detection> voice, List<Detection> other, int expected)
        {
            int first = 0,
                write = 0;
            for (int i = 0; i < voice.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var n = voice[i];
                while (first < other.Count && other[first].Time < n.Time - .045)
                    first++;
                bool echo = false;
                if (
                    n.Velocity is > 0 and <= 49
                    && !n.Slide
                    && !n.Repeated
                    && !n.PhaseReset
                    && n.Cents?.Any(c => Math.Abs((int)c) >= 60) != true
                    && Player((int)Math.Round(n.Time * PluckMap.Hz), n.Pitch, true) == -expected
                )
                    for (int j = first; j < other.Count && other[j].Time <= n.Time + .045; j++)
                    {
                        var source = other[j];
                        if (
                            source.Pitch == n.Pitch
                            && source.Velocity >= n.Velocity * (n.Velocity <= 33 ? 1.65 : 2.2)
                            && source.Duration >= n.Duration * .6
                            && !source.Slide
                            && source.Cents?.Any(c => Math.Abs((int)c) >= 60) != true
                        )
                        {
                            echo = true;
                            break;
                        }
                    }
                if (!echo)
                    voice[write++] = n;
            }
            if (write > 0 && write < voice.Count)
                voice.RemoveRange(write, voice.Count - write);
        }
        Trim(line, chords, 1);
        Trim(chords, line, -1);
    }

    // Several overdubs can share the backing track. Give its moving
    // upper string priority over a low chord when a single hand cannot
    // reach both. A missing attack is admitted only if it was present
    // on the bus, on its own side and in both neural observations.
    internal void KeepPartner(
        IReadOnlyList<Detection> mixed,
        IReadOnlyList<Detection> line,
        List<Detection> chords,
        PartEvidence parts,
        CancellationToken cancel
    )
    {
        if (Intervals == null || parts.Isolated == null)
            return;
        int first = 0,
            index = 0;
        List<Detection>? extra = null;
        foreach (var top in line)
        {
            cancel.ThrowIfCancellationRequested();
            if (Player((int)Math.Round(top.Time * PluckMap.Hz), top.Pitch) != 1)
                continue;
            while (first < mixed.Count && mixed[first].Time < top.Time - .046)
                first++;
            Detection? partner = null;
            for (int j = first; j < mixed.Count && mixed[j].Time <= top.Time + .046; j++)
            {
                var n = mixed[j];
                int t = (int)Math.Round(n.Time * PluckMap.Hz);
                if (
                    top.Pitch - n.Pitch is < 2 or > 9
                    || n.Strength < NoteFusion.Floor
                    || n.Duration < .075
                    || Player(t, n.Pitch) != -1
                    || parts.Stage.Peak(t, n.Pitch, PartHead.Attack) < .73f
                    || parts.Isolated.Peak(t, n.Pitch, PartHead.Attack) < .62f
                )
                    continue;
                if (partner == null || n.Pitch > partner.Value.Pitch)
                    partner = n;
            }
            if (partner is not { } low)
                continue;
            while (index < chords.Count && chords[index].Time < low.Time - .08)
                index++;
            bool present = false;
            for (int i = index; i < chords.Count && chords[i].Time <= low.Time + .08; i++)
                if (chords[i].Pitch == low.Pitch)
                {
                    chords[i] = chords[i] with { Foreground = true };
                    present = true;
                    break;
                }
            if (!present && (extra == null || extra[^1].Time < low.Time - .045))
                (extra ??= []).Add(low with { Foreground = true, Restored = false });
        }
        if (extra != null)
        {
            chords.AddRange(extra);
            chords.Sort((a, b) => a.Time.CompareTo(b.Time));
        }
    }

    internal bool FindIntervals(IReadOnlyList<Detection> notes, PartEvidence parts, CancellationToken cancel)
    {
        Intervals = null;
        if (parts.Isolated == null || notes.Count < 16)
            return false;
        List<Interval> pairs = [];
        int first = -4,
            high = 0,
            low = 0,
            a = -1,
            b = -1;
        void Finish()
        {
            if (low > 0 && high - low is >= 2 and <= 9 && Math.Abs(a - b) >= 3)
                pairs.Add(new(first, high, low, a, b));
        }
        foreach (var note in notes)
        {
            cancel.ThrowIfCancellationRequested();
            if (note.Strength < NoteFusion.Floor || note.Duration < .075)
                continue;
            int t = (int)Math.Round(note.Time * PluckMap.Hz),
                p = note.Pitch;
            int direction = ClearAttack(t, p);
            if (
                direction < 0
                || parts.Stage.Peak(t, p, PartHead.Attack) < .67f
                || parts.Isolated.Peak(t, p, PartHead.Attack) < .49f
                || parts.Stage.Peak(t, p, PartHead.Sound, 1, 5) < .59f
            )
                continue;
            if (t > first + 2)
            {
                Finish();
                first = t;
                high = low = 0;
            }
            if (p > high)
                (high, low, a, b) = (p, high, direction, a);
            else if (p < high && p > low)
                (low, b) = (p, direction);
        }
        Finish();
        if (pairs.Count < 8)
            return false;
        const int block = StageDirection.Block;
        int start = 0,
            end = 0;
        var upper = new int[Count];
        var lower = new int[Count];
        for (int center = 0; center < frames; center += block)
        {
            cancel.ThrowIfCancellationRequested();
            while (end < pairs.Count && pairs[end].Frame <= center + 6 * block)
                end++;
            while (start < end && pairs[start].Frame < center - 6 * block)
                start++;
            int n = end - start;
            if (n < 8 || pairs[start].Frame > center + block || pairs[end - 1].Frame < center - block)
                continue;
            Array.Clear(upper);
            Array.Clear(lower);
            for (int j = start; j < end; j++)
            {
                upper[pairs[j].First]++;
                lower[pairs[j].Second]++;
            }
            int u = Array.IndexOf(upper, upper.Max()),
                l = Array.IndexOf(lower, lower.Max());
            int width = Math.Abs(u - l);
            bool narrow = width < 8;
            if (width < 3 || narrow && (u - Half) * (l - Half) >= 0)
                continue;
            int margin = narrow ? 1 : 2;
            int stable = 0,
                moving = 0,
                close = 0;
            ulong up = 0,
                down = 0;
            Interval last = default;
            for (int j = start; j < end; j++)
            {
                var p = pairs[j];
                if (Math.Abs(p.First - u) > margin || Math.Abs(p.Second - l) > margin)
                    continue;
                if (stable > 0 && (p.High - last.High) * (p.Low - last.Low) > 0)
                    moving++;
                if (Math.Abs(p.Frame - center) <= 2 * block)
                    close++;
                last = p;
                stable++;
                up |= 1UL << (p.High - 40);
                down |= 1UL << (p.Low - 40);
            }
            // With little stereo width a chorus or frequency-dependent
            // delay can mimic different directions. At least one pitch
            // must actually occur on both sides at different times.
            if (
                stable < 7
                || stable * 4 < n * 3
                || moving * 2 < stable
                || close < 2
                || narrow && (stable < 8 || stable * 5 < n * 4 || (up & down) == 0)
                || System.Numerics.BitOperations.PopCount(up) < 3
                || System.Numerics.BitOperations.PopCount(down) < 3
            )
                continue;
            Intervals ??= new StageDirection.Pair[(frames + block - 1) / block];
            Intervals[center / block] = new(u / (float)Half - 1, l / (float)Half - 1, narrow ? .67f : .94f);
        }
        if (Intervals == null)
            return false;
        // A phrase can begin before its first full analysis window.
        // Cover the first and final attacks only if the same two
        // directions are already visible on those specific attacks.
        // Read from the original anchors so that an isolated pair cannot
        // extend an extension indefinitely into a different passage.
        var anchors = Intervals.AsSpan().ToArray();
        foreach (var p in pairs)
        {
            cancel.ThrowIfCancellationRequested();
            int k = p.Frame / block;
            if ((uint)k >= Intervals.Length || Intervals[k].Trust > 0)
                continue;
            for (int j = Math.Max(0, k - 2); j <= Math.Min(Intervals.Length - 1, k + 2); j++)
            {
                var nearby = anchors[j];
                if (
                    nearby.Trust > 0
                    && Math.Abs(p.First - Half - nearby.Lead * Half) <= 1
                    && Math.Abs(p.Second - Half - nearby.Rhythm * Half) <= 1
                )
                {
                    Intervals[k] = nearby;
                    break;
                }
            }
        }
        return true;
    }
}
