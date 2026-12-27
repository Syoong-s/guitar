namespace FretStudio.Music;

public readonly record struct Attack(
    int Step,
    int Length,
    int Pitch,
    int Velocity = 88,
    double Strength = 1,
    Tone? Preferred = null
);

/// <summary>
/// Find playable chord shapes and use dynamic programming to choose a path
/// through them. A note may have several positions; optimizing one attack at
/// a time tends to produce unnecessary jumps across the neck.
/// </summary>
public static class Fingering
{
    sealed record Shape(Tone[] Notes, double Position, double Cost);

    sealed record Group(int Step, int Length, int Velocity, List<Shape> Shapes);

    public static List<Bar> Arrange(
        IEnumerable<Attack> source,
        int size,
        int capo = 0,
        int position = 1,
        int minimumBars = 1,
        CancellationToken cancel = default,
        bool fillGaps = false
    )
    {
        var groups = new List<Group>();
        foreach (
            var chord in source
                .Where(a => a.Pitch >= 40 + capo && a.Pitch <= 88 && a.Step >= 0)
                .GroupBy(a => a.Step)
                .OrderBy(g => g.Key)
        )
        {
            cancel.ThrowIfCancellationRequested();
            if (chord.Key >= Score.MaxBars * size)
                throw new InvalidDataException("曲谱太长，请分段导入。");
            var notes = chord
                .OrderByDescending(a => a.Strength)
                .ThenByDescending(a => a.Pitch)
                .DistinctBy(a => a.Preferred is Tone t ? (a.Pitch, t.String) : (a.Pitch, 0))
                .Take(6)
                .ToList();
            var choices = new List<Shape>();
            while (notes.Count > 0)
            {
                var sorted = notes.OrderByDescending(a => a.Pitch).ToArray();
                if (
                    sorted.All(a =>
                        a.Preferred is Tone p
                        && p.String is >= 1 and <= 6
                        && p.Fret >= 0
                        && p.Fret <= 24 - capo
                        && p.Pitch(capo) == a.Pitch
                    )
                    && sorted.Select(n => n.Preferred!.Value.String).Distinct().Count() == sorted.Length
                )
                {
                    var original = sorted.Select(n => n.Preferred!.Value).ToArray();
                    choices.Add(new(original, Hand(original), 0));
                }
                else
                    Explore(sorted, new Tone[sorted.Length], 0, 0, 25, 0, capo, position, choices);
                if (choices.Count > 0)
                    break;
                notes.RemoveAt(notes.Count - 1);
            }
            if (notes.Count == 0)
                continue;
            groups.Add(
                new(chord.Key, notes.Max(a => a.Length), Math.Clamp(notes.Max(a => a.Velocity), 1, 127), choices)
            );
        }

        int count = Math.Max(minimumBars, groups.Count == 0 ? 1 : groups[^1].Step / size + 1);
        if (count > Score.MaxBars)
            throw new InvalidDataException("小节过多，请分段导入。");
        var bars = Enumerable.Range(0, count).Select(_ => new Bar()).ToList();
        if (groups.Count == 0)
            return bars;

        // The state only depends on the previous chord. Store backpointers, not paths.
        var parent = new int[groups.Count][];
        double[] costs = groups[0].Shapes.Select(s => s.Cost).ToArray();
        for (int i = 1; i < groups.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var prev = groups[i - 1];
            var cur = groups[i];
            var next = new double[cur.Shapes.Count];
            parent[i] = new int[next.Length];
            for (int j = 0; j < next.Length; j++)
            {
                next[j] = double.PositiveInfinity;
                for (int k = 0; k < costs.Length; k++)
                {
                    double score =
                        costs[k]
                        + cur.Shapes[j].Cost
                        + Transition(prev.Shapes[k], cur.Shapes[j], cur.Step - prev.Step);
                    if (score >= next[j])
                        continue;
                    next[j] = score;
                    parent[i][j] = k;
                }
            }
            costs = next;
        }
        int best = Array.IndexOf(costs, costs.Min());
        for (int i = groups.Count - 1; i >= 0; i--)
        {
            var g = groups[i];
            int gap = i == groups.Count - 1 ? size - g.Step % size : groups[i + 1].Step - g.Step;
            int length = Math.Min(gap, size - g.Step % size);
            // Fill very short articulation gaps. Long silent passages remain rests.
            if (g.Length < length && (!fillGaps || g.Length < length - 1 || length > 4))
                length = Math.Max(1, g.Length);
            bars[g.Step / size].Hits.Add(new(g.Step % size, length, g.Shapes[best].Notes, g.Velocity));
            if (i > 0)
                best = parent[i][best];
        }
        foreach (var bar in bars)
        {
            bar.Hits.Reverse();
            bar.Chord = Guitar.Harmony(bar.Hits.SelectMany(h => h.Notes));
        }
        return bars;
    }

    // A recorded pitch is not evidence for a unique string. A high solo tends
    // to sit near the middle strings, while frequent open-string notes or
    // bass notes below A2 favor first position. Use robust pitch quantiles
    // rather than the highest outlier in a noisy recording.
    public static int SuggestPosition(IEnumerable<Attack> music, int capo = 0)
    {
        var pitches = music.Select(n => n.Pitch - capo).Order().ToArray();
        if (pitches.Length < 4)
            return 1;
        int low = pitches[pitches.Length / 10],
            median = pitches[pitches.Length / 2],
            high = pitches[pitches.Length * 9 / 10];
        int open = pitches.Count(p => Guitar.Open.Contains(p));
        int chromatic = pitches.Count(p => p % 12 is 1 or 3 or 6 or 8 or 10);
        if (
            high <= 64 && open * 4 >= pitches.Length
            || open * 3 >= pitches.Length && high <= 67
            || chromatic * 7 < pitches.Length && high <= 67
            || low <= 42 && median < 55
        )
            return 1;
        int center = median - 54;
        return Math.Clamp(center, 4, Math.Clamp(low - 39, 5, 12));
    }

    static double Hand(Tone[] tones) =>
        tones.Where(t => t.Fret > 0).Select(t => t.Fret).DefaultIfEmpty(0).Average();

    static void Explore(
        Attack[] notes,
        Tone[] path,
        int i,
        int last,
        int low,
        int high,
        int capo,
        int target,
        List<Shape> choices
    )
    {
        if (i == notes.Length)
        {
            double pos = Hand(path);
            double spread = Math.Max(0, high - low);
            double cost = spread * spread * .17;
            foreach (var t in path)
            {
                if (t.Fret == 0)
                    cost += target <= 1 ? -.12 : 1.1;
                else
                    cost += .14 * Math.Abs(t.Fret - target) + .07 * Math.Max(0, t.Fret - 12);
            }
            choices.Add(new([.. path], pos, cost));
            return;
        }
        for (int s = last + 1; s <= 7 - (notes.Length - i); s++)
        {
            int fret = notes[i].Pitch - Guitar.Open[s] - capo;
            if (fret < 0 || fret > 24 - capo)
                continue;
            int min = fret > 0 ? Math.Min(fret, low) : low,
                max = Math.Max(fret, high);
            if (max - min > (min < 7 ? 4 : 5))
                continue;
            path[i] = new(s, fret);
            Explore(notes, path, i + 1, s, min, max, capo, target, choices);
        }
    }

    static double Transition(Shape a, Shape b, int gap)
    {
        double shift = a.Position * b.Position == 0 ? 0 : Math.Abs(a.Position - b.Position);
        double cost = .2 * shift + .52 * Math.Max(0, shift - 3);
        if (a.Notes.Length == 1 && b.Notes.Length == 1)
            cost += Math.Abs(a.Notes[0].String - b.Notes[0].String) * .18;
        foreach (var old in a.Notes)
        foreach (var note in b.Notes)
            if (old.Pitch() == note.Pitch() && old != note)
                cost += .9;
        return cost * Math.Min(1, 4.0 / gap);
    }
}
