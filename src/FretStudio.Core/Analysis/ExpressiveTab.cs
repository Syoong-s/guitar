using FretStudio.Music;

namespace FretStudio.Analysis;

internal static class ExpressiveTab
{
    // The lowest open E has no fretted equivalent. A weak overtone of
    // the next chord can pull it part-way to a neighbouring semitone.
    // Keep the measured tuning before the interference, not a bend that
    // would require pressing a fret behind the nut. Preserve legato and
    // any common bridge movement. Never edit shared model predictions.
    static short[]? OpenTuning(Detection note)
    {
        var curve = note.Cents;
        if (
            curve == null
            || note.TremoloBar
            || note.Slide
            || !StringGesture.NeedsFinger(curve, note.Duration)
            || StringGesture.LegatoStep(curve, note.Duration) != 0
            || PlayedTone.Wide(curve)
        )
            return curve;
        short[] tuning = new short[curve.Length];
        short stable = 0;
        for (int i = 0; i < curve.Length; i++)
        {
            if (Math.Abs((int)curve[i]) < 40)
                stable = curve[i];
            tuning[i] = stable;
        }
        return tuning;
    }

    // Keep a single attack on the written grid. A note's sounding length
    // can exceed the next grid hit without adding another pluck or TAB digit.
    internal static void Attach(
        Score score,
        Dictionary<(int Step, int Pitch), Detection> events,
        double origin,
        double grid,
        CancellationToken cancel,
        double[]? bars = null,
        bool playable = false
    )
    {
        int size = score.BarSize;
        int last = score.Bars.Count - 1;
        if (last < 0)
            return;
        // A final sustain may extend beyond the last written pick into
        // a bar with a different tempo. Use the original clock there too.
        double[] seconds;
        if (bars != null && bars.Length > score.Bars.Count)
            seconds = bars;
        else
        {
            seconds = new double[score.Bars.Count + 1];
            for (int i = 0; i <= last; i++)
                seconds[i + 1] = seconds[i] + grid * size / (score.Bars[i].TempoRatio ?? 1);
        }
        double tail = 0;
        Span<double> ends = stackalloc double[7];
        ends.Clear();
        for (int bar = 0; bar <= last; bar++)
        {
            cancel.ThrowIfCancellationRequested();
            double unit = (seconds[bar + 1] - seconds[bar]) / size;
            var hits = score.Bars[bar].Hits;
            for (int j = 0; j < hits.Count; j++)
            {
                var h = hits[j];
                var notes = new PlayedTone[h.Notes.Length];
                for (int i = 0; i < notes.Length; i++)
                {
                    var tone = h.Notes[i];
                    var d = events[(bar * size + h.Step, tone.Pitch())];
                    double delay = Math.Clamp((d.Time - origin - seconds[bar]) / unit - h.Step, -.49, .49);
                    double end = d.Time - origin + d.Duration;
                    int b = bar;
                    while (b + 2 < seconds.Length && end > seconds[b + 1])
                        b++;
                    double stop = b * size + (end - seconds[b]) * size / (seconds[b + 1] - seconds[b]);
                    double length = Math.Clamp(stop - (bar * size + h.Step + delay), .1, 128);
                    var curve = playable && tone.Fret == 0 ? OpenTuning(d) : d.Cents;
                    notes[i] = new PlayedTone(
                        tone.String,
                        Math.Round(delay, 4),
                        Math.Round(length, 4),
                        d.Velocity > 0 ? d.Velocity : h.Velocity,
                        null,
                        d.Expression
                    )
                    {
                        Harmonics = d.Harmonics,
                        Pan = d.Pan,
                        Spread = d.Spread,
                        TremoloBar = d.TremoloBar,
                    }.WithCurve(curve, d.Slide || playable && StringSlide.ShiftOnString(tone, curve));
                    ends[tone.String] = bar * size + h.Step + delay + length;
                }
                hits[j] = h with { Performance = notes };
            }
        }
        if (playable)
        {
            HeldStrings.Apply(score, seconds, cancel, revoice: true);
            PrepareShift.Apply(score, seconds, cancel);
            RetainTails(score, seconds, events, origin, cancel);
            ends.Clear();
            for (int b = 0; b <= last; b++)
                foreach (var hit in score.Bars[b].Hits)
                foreach (var n in hit.Performance!)
                    ends[n.String] = b * size + hit.Step + n.Offset + n.Length;
        }
        // Only the final sounding note on each string can outlive the
        // written score. Ignore sub-frame rounding near the last bar line.
        foreach (double end in ends)
            tail = Math.Max(tail, end);
        while (tail > score.TotalSteps + .2 && score.Bars.Count < Score.MaxBars)
        {
            int i = score.Bars.Count;
            double? tempo =
                i + 1 < seconds.Length ? grid * size / (seconds[i + 1] - seconds[i]) : score.Bars[^1].TempoRatio;
            score.Bars.Add(new Bar { TempoRatio = tempo });
        }
        if (playable && events.Values.Any(d => d.HoldFrom != null))
            JoinHeld(score, seconds, events, cancel);
    }

    // Only join an inferred continuation after the hand has been placed.
    // Another chord can force the same pitch onto a different string, or
    // stop the previous note before the new one. In either case both picks
    // are needed. Work backwards so a chain is joined without changing the
    // indices of the hits that are still to be visited.
    internal static void JoinHeld(
        Score score,
        double[] seconds,
        Dictionary<(int Step, int Pitch), Detection> events,
        CancellationToken cancel
    )
    {
        int size = score.BarSize;
        Span<(int Bar, int Step, int? From)> next = stackalloc (int, int, int?)[7];
        next.Clear();
        for (int bar = score.Bars.Count - 1; bar >= 0; bar--)
        {
            cancel.ThrowIfCancellationRequested();
            var hits = score.Bars[bar].Hits;
            for (int index = hits.Count - 1; index >= 0; index--)
            {
                var h = hits[index];
                foreach (var tone in h.Notes)
                {
                    int s = tone.String;
                    var source = events[(bar * size + h.Step, tone.Pitch())];
                    var (b, step, from) = next[s];
                    next[s] = (bar, h.Step, source.HoldFrom);
                    if (from != NotePath.Start(source))
                        continue;
                    int i = score.Bars[b].Hits.FindIndex(x => x.Step == step);
                    if (i < 0)
                        continue;
                    var second = score.Bars[b].Hits[i];
                    if (!second.Notes.Contains(tone))
                        continue;
                    var a = h.Performance!.First(p => p.String == s);
                    var z = second.Performance!.First(p => p.String == s);
                    double start = Math.Max(0, bar * size + h.Step + a.Offset);
                    double onset = b * size + step + z.Offset;
                    if (
                        a.Slide != null
                        || z.Slide != null
                        || a.Cents?.Any(c => Math.Abs((int)c) >= 65) == true
                        || z.Cents?.Any(c => Math.Abs((int)c) >= 65) == true
                        || Math.Abs(score.TimeAt(start + a.Length) - score.TimeAt(onset)) > .009
                        || onset + z.Length > start + 128
                        || score.TimeAt(onset + z.Length) - score.TimeAt(start) > 5
                    )
                        continue;
                    if (
                        SustainEdit.Plan(score, bar, h, tone) is { } join
                        && join.OtherBar == b
                        && join.Second.Step == step
                        && !join.Second.Notes.Contains(tone)
                    )
                    {
                        score.Bars[b].Set(join.Second, size);
                        hits[index] = join.First;
                        var merged = join.First.Performance!.First(p => p.String == s);
                        if (HeldStrings.CanKeep(score, seconds, bar * size + h.Step, merged, cancel))
                            h = join.First;
                        else
                        {
                            hits[index] = h;
                            score.Bars[b].Set(second, size);
                        }
                    }
                }
            }
        }
    }

    // Test the longer release against the final six-string voicing.
    // It is optional and must not steal a pick or change the fingering.
    static void RetainTails(
        Score score,
        double[] seconds,
        Dictionary<(int Step, int Pitch), Detection> events,
        double origin,
        CancellationToken cancel
    )
    {
        for (int b = 0; b < score.Bars.Count; b++)
            foreach (var hit in score.Bars[b].Hits)
            {
                int step = b * score.BarSize + hit.Step;
                for (int i = 0; i < hit.Notes.Length; i++)
                {
                    var source = events[(step, hit.Notes[i].Pitch())];
                    if (source.Ring is not { } ring)
                        continue;
                    var tones = hit.Performance!;
                    var old = tones[i];
                    double start = Math.Max(0, step + old.Offset);
                    if (Math.Abs(origin + score.TimeAt(start + old.Length) - source.Time - source.Duration) > .009)
                        continue;
                    // Round down to the stored precision. Rounding up
                    // across the next pick would shorten its neighbour.
                    double length = Math.Floor((score.StepAt(ring.End - origin) - start) * 10000) / 10000;
                    if (length > 128 || length < old.Length + .25)
                        continue;
                    double duration = score.TimeAt(start + length) - score.TimeAt(start);
                    var longer = old.WithCurve(ChordSustain.ExtendString(source, duration, ring.Offset).Cents) with
                    {
                        Length = length,
                    };
                    tones[i] = longer;
                    if (!HeldStrings.CanKeep(score, seconds, step, longer, cancel))
                        tones[i] = old;
                }
            }
    }

    // During a unison bend the second player may pick the destination
    // pitch. Let a single guitarist hold the moving string instead of
    // immediately re-fretting it when both notes cannot be reached.
    internal static Attack[] Solo(Attack[] input, Dictionary<(int Step, int Pitch), Detection> events)
    {
        var result = new Attack[input.Length];
        List<Detection> bends = [];
        for (int i = 0; i < input.Length; i++)
        {
            var a = input[i];
            var n = events[(a.Step, a.Pitch)];
            bool front = n.Foreground;
            if (front)
            {
                for (int j = bends.Count - 1; j >= 0; j--)
                {
                    var held = bends[j];
                    double overlap = Math.Min(held.Time + held.Duration, n.Time + n.Duration) - n.Time;
                    if (overlap <= 0)
                    {
                        bends.RemoveAt(j);
                        continue;
                    }
                    // A brief shared attack does not explain a note
                    // which keeps ringing after the other player lets go.
                    if (
                        a.Bend
                        || overlap < .1
                        || (n.Duration - overlap > .37 && overlap < n.Duration * .58)
                        || Math.Abs(held.Pitch - n.Pitch) > 4
                    )
                        continue;
                    int together = 0;
                    for (double t = n.Time; t < n.Time + Math.Min(overlap, .24); t += .02)
                        if (Math.Abs((held.Pitch - n.Pitch) * 100 + NotePath.Position(held, t * PluckMap.Hz)) < 47)
                            together++;
                    if (together >= 4)
                        front = false;
                }
                if (a.Bend)
                    bends.Add(n);
            }
            double arrival = 0;
            if (
                front
                && a.Bend
                && !n.Slide
                && n.Cents is { Length: >= 4 } path
                && a.Length >= 4
                && n.Velocity >= 72
            )
            {
                int top = path.Max();
                int j = Array.FindIndex(path, c => c >= top - 20);
                if (top >= 120 && j > 1 && path[0] < 55)
                {
                    int end = j;
                    while (end + 1 < path.Length && path[end + 1] >= .62 * top)
                        end++;
                    double dt = n.Duration / (path.Length - 1);
                    arrival = n.Time + j * dt + Math.Min((end - j) * dt, .36);
                }
            }
            result[i] = a with
            {
                Arrival = arrival,
                Foreground = front,
                Reduction = true,
                HeldBend =
                    front
                    && a.Bend
                    && a.Velocity >= 44
                    && (
                        StringReview.MovingVoice(n, n.Time)
                        || n.Duration >= .45 && n.Cents?.Count(c => Math.Abs((int)c) >= 54) >= 5
                    ),
            };
        }
        return result;
    }

    // A fleeting note on one guitar can be immediately followed by a
    // chord on another. Keep it on the independent part, but allow the
    // single-player reduction to omit a quiet, unreachable pickup.
    internal static HashSet<int> OutOfReach(Score score, Dictionary<(int Step, int Pitch), Detection> events)
    {
        HashSet<int> omit = [];
        Hit? previous = null;
        int when = 0;
        for (int bar = 0; bar < score.Bars.Count; bar++)
            foreach (var hit in score.Bars[bar].Hits)
            {
                int at = bar * score.BarSize + hit.Step;
                if (
                    previous?.Notes is [{ Fret: > 0 } tone]
                    && hit.Notes.Length > 1
                    && previous.Velocity < .64 * hit.Velocity
                )
                {
                    var old = events[(when, tone.Pitch())];
                    double next = hit.Notes.Min(n => events[(at, n.Pitch())].Time);
                    bool jump = hit.Notes.Where(n => n.Fret > 0).All(n => Math.Abs(n.Fret - tone.Fret) > 7);
                    if (
                        jump
                        && next - old.Time < .135
                        && old.Cents?.Any(c => Math.Abs((int)c) > 60) != true
                        && hit.Notes.Any(n => n.Fret > 0)
                    )
                        omit.Add(when);
                }
                previous = hit;
                when = at;
            }
        return omit;
    }

    // A voice-leading path through the heard pitches. Favor a distinct
    // upper voice but avoid switching strings at every ringing harmonic.
    internal static IEnumerable<Attack> Lead(Attack[] input, double grid)
    {
        var groups = input.GroupBy(n => n.Step).Select(g => g.ToArray()).ToArray();
        var parent = new int[groups.Length][];
        double[] costs = [];
        for (int i = 0; i < groups.Length; i++)
        {
            var choices = groups[i];
            var next = new double[choices.Length];
            parent[i] = new int[next.Length];
            for (int j = 0; j < choices.Length; j++)
            {
                var a = choices[j];
                double best = 0;
                for (int k = 0; k < costs.Length; k++)
                {
                    var old = groups[i - 1][k];
                    double gap = (a.Step - old.Step) * grid;
                    double cost =
                        costs[k]
                        + Math.Max(0, Math.Abs(old.Pitch - a.Pitch) - 4) * .035 * Math.Clamp(1 - gap, 0, 1);
                    if (k == 0 || cost < best)
                    {
                        best = cost;
                        parent[i][j] = k;
                    }
                }
                next[j] =
                    best
                    - .026 * (a.Pitch - 55)
                    - .58 * a.Strength
                    - .024 * Math.Min(a.Length, 6)
                    - .0035 * a.Velocity
                    - (a.Bend ? .24 : 0);
            }
            costs = next;
        }
        if (costs.Length == 0)
            return [];
        int pick = Array.IndexOf(costs, costs.Min());
        var result = new Attack[groups.Length];
        for (int i = groups.Length - 1; i >= 0; i--)
        {
            result[i] = groups[i][pick];
            pick = parent[i][pick];
        }
        return UpperVoice(result);
    }

    static IEnumerable<Attack> UpperVoice(Attack[] path)
    {
        Attack? sounding = null;
        foreach (var a in path)
        {
            // A low strum underneath a sustained solo does not constitute
            // a new melody note. Once the lead ends, allow a register change.
            if (
                sounding is { } high
                && high.Step + high.Length > a.Step
                && !a.Bend
                && a.Pitch < high.Pitch - 6
                && (a.Velocity < high.Velocity || high.Bend || a.Pitch < high.Pitch - 11)
            )
                continue;
            sounding = a;
            yield return a;
        }
    }

    // A conservative alternative for listening through dense overdubs.
    // Use the local peak, so a whole quiet passage is not removed.
    internal static IEnumerable<Attack> Focus(Attack[] input, double grid)
    {
        var phrase = new Queue<int>();
        int right = 0;
        int radius = (int)Math.Ceiling(.48 / grid);
        foreach (var chord in input.GroupBy(n => n.Step))
        {
            while (right < input.Length && input[right].Step <= chord.Key + radius)
                phrase.Enqueue(right++);
            while (phrase.Count > 0 && input[phrase.Peek()].Step < chord.Key - radius)
                phrase.Dequeue();
            int peak = phrase.Max(i => input[i].Velocity);
            foreach (var note in chord)
                if (
                    note.Bend
                    || (note.Velocity >= peak * .44 && note.Strength >= .68)
                    || (note.Velocity >= peak * .70 && note.Length >= 2)
                )
                    yield return note;
        }
    }

    internal static IEnumerable<Attack> Rhythm(Attack[] input) =>
        input
            .GroupBy(n => n.Step)
            .SelectMany(group => group.Count() >= 2 ? group : group.Where(n => n.Pitch <= 58));
}
