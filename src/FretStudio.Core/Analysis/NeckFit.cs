using FretStudio.Formats;
using FretStudio.Music;

namespace FretStudio.Analysis;

// A second fingering for the same performance. Keep every attack, release,
// articulation and sounding pitch. Never shorten a held string to make room.
internal sealed record NeckFit(Score? Copy, int Bar, int Moved, int PreBends, int PeakCents)
{
    internal const int Limit = 22;

    static bool Above(Tone t, PlayedTone? voice, int available) =>
        t.Fret > available || voice?.Slide != null && voice.SlideRange(t.Fret).High > available;

    internal static bool Needed(Score score)
    {
        int available = Limit - score.Capo;
        foreach (var bar in score.Bars)
        foreach (var hit in bar.Hits)
        {
            foreach (var t in hit.Notes)
                if (t.Fret > available)
                    return true;
            if (hit.Performance != null)
                foreach (var v in hit.Performance)
                    if (v.Slide != null && Above(hit.Notes.First(t => t.String == v.String), v, available))
                        return true;
        }
        return false;
    }

    internal static NeckFit Arrange(Score source, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        if (!Needed(source))
            return new(null, -1, 0, 0, 0);
        var score = source.Copy() with
        {
            Id = Guid.NewGuid(),
            Title = ScoreFiles.Trim(source.Title, 90) + " · 22 品",
            CompanionId = null,
            EnsembleGain = null,
        };
        int available = Limit - score.Capo;
        var seconds = new double[score.Bars.Count + 1];
        // The reach sweep expects tones and voices in matching order.
        // Treat ordinary grid notes as holds when checking their neighbours.
        for (int b = 0; b < score.Bars.Count; b++)
        {
            cancel.ThrowIfCancellationRequested();
            seconds[b + 1] = seconds[b] + 15.0 * score.BarSize / score.BpmAt(b);
            var bar = score.Bars[b];
            for (int i = 0; i < bar.Hits.Count; i++)
            {
                var h = bar.Hits[i];
                var voices = new PlayedTone[h.Notes.Length];
                for (int j = 0; j < voices.Length; j++)
                {
                    int line = h.Notes[j].String;
                    voices[j] = h.Performance?.First(n => n.String == line) ?? new(line, 0, h.Length, h.Velocity);
                }
                bar.Hits[i] = h with { Performance = voices };
            }
        }

        int first = -1,
            moved = 0,
            bends = 0,
            peak = 0;
        for (int b = 0; b < score.Bars.Count; b++)
        {
            cancel.ThrowIfCancellationRequested();
            var bar = score.Bars[b];
            for (int i = 0; i < bar.Hits.Count; i++)
            {
                var h = bar.Hits[i];
                var original = source.Bars[b].Hits[i];
                int k = 0;
                while (k < h.Notes.Length && !Above(h.Notes[k], h.Performance![k], available))
                    k++;
                if (k == h.Notes.Length)
                    continue;
                int step = b * score.BarSize + h.Step;
                if (!Place(score, h, seconds, step, original.Performance != null, cancel))
                    return new(null, b, 0, 0, 0);
                if (first < 0)
                    first = b;
                for (int j = 0; j < h.Notes.Length; j++)
                {
                    var t = h.Notes[j];
                    var old = original.Notes[j];
                    if (t.String != old.String)
                        moved++;
                    else if (t.Fret != old.Fret)
                    {
                        bends++;
                        peak = Math.Max(peak, h.Performance![j].Cents!.Max());
                    }
                }
            }
        }
        for (int b = 0; b < score.Bars.Count; b++)
        {
            var hits = score.Bars[b].Hits;
            for (int i = 0; i < hits.Count; i++)
                if (source.Bars[b].Hits[i].Performance == null)
                    hits[i] = hits[i] with { Performance = null };
        }
        score.Validate();
        return new(score, first, moved, bends, peak);
    }

    // Each affected note has at most two choices. Prefer the adjacent
    // thinner string, then try pre-bending on the original string.
    static bool Place(Score score, Hit h, double[] seconds, int step, bool expressive, CancellationToken cancel)
    {
        int available = Limit - score.Capo;
        var v = h.Performance!;
        int changed = 0;
        for (int j = 0; j < v.Length; j++)
            if (Above(h.Notes[j], v[j], available))
            {
                if (!HeldStrings.CanKeep(score, seconds, step, v[j], cancel))
                    return false;
                changed |= 1 << j;
            }

        bool Assign(int i, Fretting grip)
        {
            if (i == v.Length)
            {
                if (!grip.Reachable())
                    return false;
                for (int j = 0; j < v.Length; j++)
                    if ((changed & (1 << j)) != 0 && !HeldStrings.CanKeep(score, seconds, step, v[j], cancel))
                        return false;
                return true;
            }
            var t = h.Notes[i];
            var voice = v[i];
            bool bend = voice.Cents?.Any(x => Math.Abs((int)x) >= 65) == true;
            if ((changed & (1 << i)) == 0)
                return !grip.Uses(t.String) && Assign(i + 1, grip.Add(t, bend));
            int s = t.String - 1;
            if (s > 0 && !grip.Uses(s))
            {
                var next = new Tone(s, t.Pitch() - Guitar.Open[s]);
                var range = voice.SlideRange(next.Fret);
                if (range.Low >= 1 && range.High <= available)
                {
                    h.Notes[i] = next;
                    v[i] = voice with
                    {
                        String = s,
                        PickString = voice.PickString == 0 ? (byte)t.String : voice.PickString,
                    };
                    if (Assign(i + 1, grip.Add(next, bend)))
                        return true;
                    h.Notes[i] = t;
                    v[i] = voice;
                }
            }
            if (
                !expressive
                || t.String > 3
                || grip.Uses(t.String)
                || voice.Slide != null
                || score.Sound == GuitarSound.Nylon
            )
                return false;
            // Rebase the entire curve, including the first sample. Don't
            // clamp an excessive bend or turn a slide into a bent note.
            int delta = 100 * (t.Fret - available);
            short[] curve = voice.Cents ?? [0, 0];
            if (
                voice.SampleShift + delta / 100 > 2
                || curve[0] + delta < 65
                || curve.Any(c => c + delta is < 0 or > 300)
            )
                return false;
            h.Notes[i] = t with { Fret = available };
            v[i] = voice with
            {
                Cents = Array.ConvertAll(curve, c => (short)(c + delta)),
                SampleShift = (byte)(voice.SampleShift + delta / 100),
            };
            if (Assign(i + 1, grip.Add(h.Notes[i], true)))
                return true;
            h.Notes[i] = t;
            v[i] = voice;
            return false;
        }
        return Assign(0, default);
    }
}
