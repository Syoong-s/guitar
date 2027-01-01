using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class Unplayed
{
    // Timing and filtering in the two views can disagree. A note may have
    // had no unique partial at its attack yet emerge quite clearly as the
    // neighbouring strings decay, or ring through the next strum.
    internal void Project(List<Detection> notes, GuitarPair pair, PluckMap? recovery, CancellationToken cancel)
    {
        Array.Clear(taken);
        foreach (var n in notes)
        {
            if (n.Strength >= NoteFusion.Floor)
                MarkVoice(n);
        }
        // Complete a sounding string before considering a new one.
        // A reserved partial must not support two decisions.
        Project(notes, pair.Lead, true, recovery, true, cancel);
        notes.Sort((a, b) => a.Time.CompareTo(b.Time));
        Project(notes, pair.Rhythm, false, recovery, true, cancel);
        notes.Sort((a, b) => a.Time.CompareTo(b.Time));
        Project(notes, pair.Lead, true, recovery, false, cancel);
        notes.Sort((a, b) => a.Time.CompareTo(b.Time));
        Project(notes, pair.Rhythm, false, recovery, false, cancel);
        notes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }

    void MarkVoice(Detection n)
    {
        int start = Start(n);
        for (int t = Math.Max(0, start); t < Math.Min(frames, start + Steps(n)); t++)
            Reserve(t, Bin(n.Pitch) + (int)MathF.Round(Position(n, t) * .05f));
    }

    void Project(
        List<Detection> notes,
        GuitarVoice voice,
        bool solo,
        PluckMap? recovery,
        bool extend,
        CancellationToken cancel
    )
    {
        int from = 0,
            count = notes.Count;
        Span<int> until = stackalloc int[PluckMap.Pitches];
        until.Clear();
        foreach (var n in voice.Notes)
        {
            cancel.ThrowIfCancellationRequested();
            double volume = n.Velocity * voice.EnsembleGain;
            if (n.Strength < .6 || n.Duration < .14 || volume < (solo ? 17 : 22) || n.Harmonics == null)
                continue;
            int start = Start(n),
                stop = Math.Min(frames, start + Steps(n));
            if (start < 0 || until[n.Pitch - 40] > start + 3)
                continue;
            while (from < count && notes[from].Time + 5.2 < n.Time)
                from++;
            int match = -1;
            bool conflict = false;
            for (int j = from; j < count; j++)
            {
                var old = notes[j];
                if (old.Time >= n.Time + n.Duration + .02)
                    break;
                if (old.Pitch != n.Pitch || old.Strength < NoteFusion.Floor)
                    continue;
                if (Math.Abs(old.Time - n.Time) < .086)
                {
                    if (match >= 0)
                        conflict = true;
                    match = j;
                }
                else if (old.Time > n.Time)
                    stop = Math.Min(stop, Start(old));
                else if (old.Time + old.Duration > n.Time + .045)
                    conflict = true;
            }
            if (conflict)
                continue;
            bool lengthen = match >= 0;
            if (lengthen != extend)
                continue;
            Detection previous = lengthen ? notes[match] : default;
            int first = lengthen ? Math.Max(start + 2, Start(previous) + Steps(previous) + 1) : start + 1;
            if (first + 4 >= stop || stop < start + Steps(n) - 2)
                continue;
            if (
                lengthen
                && (
                    previous.Foreground && !solo
                    || previous.Slide
                    || n.Slide
                    || Math.Abs(previous.Time - n.Time) > .053
                    || previous.Cents?.Any(c => Math.Abs((int)c) > 58) == true
                    || n.Cents?.Any(c => Math.Abs((int)c) > 58) == true
                )
            )
                continue;
            float q = recovery?.Peak(start, n.Pitch, -2, 2) ?? 0;
            float on = field.Peak(start, n.Pitch, PitchField.Attack, -3, 3);
            var w = UnclaimedPartials(n, first, stop);
            bool prominent =
                w.Hits >= (lengthen ? 3 : 4)
                && w.Level > .040f
                && w.Ratio > (lengthen ? .04f : .095f)
                && w.Fraction > .22f
                && w.Free > .126f;
            if (lengthen && w.Hold > .73f && w.Level > .055f && w.Hits >= 3 && w.Fraction > .22f)
                prominent = true;
            if (
                !lengthen
                && volume >= 48
                && w.Hold > .79f
                && on > .42f
                && w.Level > .09f
                && w.Hits >= 4
                && w.Fraction > .28f
            )
                prominent = true;
            if (!prominent)
                continue;
            bool supported =
                on > .61f || q > .68f || n.Strength > .78 && volume > 31 || volume > 47 && w.Hold > .79f;
            if (lengthen)
            {
                if (w.Ratio < .153f && w.Odd < .075f && w.Hold < .6f)
                    continue;
            }
            else if (!supported || w.Odd < .092f && w.Hold < .75f || w.Hold < .3f && q < .66f && volume < 47)
                continue;
            var projected = n with
            {
                Strength = lengthen ? previous.Strength : Math.Min(n.Strength, .87),
                Foreground = lengthen ? previous.Foreground : solo && volume >= 25,
                Restored = !lengthen || previous.Restored,
                Repeated = lengthen ? previous.Repeated : n.Repeated,
                Harmonics = null,
                Expression = null,
            };
            if (lengthen)
                notes[match] = projected;
            else
                notes.Add(projected);
            MarkVoice(projected);
            until[n.Pitch - 40] = stop;
        }
    }

    readonly record struct SustainEvidence(
        int Hits,
        float Level,
        float Ratio,
        float Fraction,
        float Free,
        float Odd,
        float Hold
    );

    SustainEvidence UnclaimedPartials(Detection n, int first, int end)
    {
        float free = 0,
            odd = 0,
            power = 0,
            volume = 0,
            sustained = 0;
        int hits = 0;
        for (int t = first; t < end; t++)
        {
            float f = Hertz(Bin(n.Pitch)) * MathF.Pow(2, Position(n, t) / 1200);
            float level = signal.Level(t);
            float left = 0;
            int index = -1;
            foreach (var p in signal.At(t))
            {
                index++;
                int h = (int)(p.Hz / f + .5f);
                if (h < 1 || h > 12)
                    continue;
                float d = (p.Hz - f * h * (1 + .000012f * (h * h - 1))) / Math.Min(f * .4f, 4 + .018f * p.Hz);
                if (Math.Abs(d) >= 1)
                    continue;
                float e = p.Level * p.Level * (1 - d * d) / (1 + .06f * (h - 1));
                power += e;
                if ((taken[t] & (1UL << index)) != 0)
                    continue;
                left += e;
                if ((h & 1) != 0)
                    odd += e;
            }
            free += left;
            volume += level * level;
            if (left > level * level * .069f && left > .00072f * signal.Reference * signal.Reference)
                hits++;
            sustained += field.Read(t, n.Pitch, PitchField.Sustain);
        }
        int count = end - first;
        return new(
            hits,
            MathF.Sqrt(free / count) / signal.Reference,
            free / (volume + 1e-14f),
            hits / (float)count,
            free / (power + 1e-14f),
            odd / (free + 1e-14f),
            sustained / count
        );
    }
}
