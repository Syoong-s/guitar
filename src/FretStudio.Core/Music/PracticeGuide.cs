namespace FretStudio.Music;

/// <summary>Local practice hints, never stored as part of an imported score.</summary>
public static class PracticeGuide
{
    public static Tone[] Next(
        Score song,
        int index,
        int step,
        int loopStart = -1,
        int loopEnd = -1,
        bool repeatCurrent = false
    )
    {
        if (index < 0 || index >= song.Bars.Count)
            return [];
        var found = song.Bars[index].Hits.FirstOrDefault(h => h.Step > step);
        if (found != null)
            return found.Notes;
        int next =
            repeatCurrent ? index
            : loopStart >= 0 && index == loopEnd ? loopStart
            : index + 1;
        if (next < 0 || next >= song.Bars.Count)
            return [];
        return song.Bars[next].Hits.FirstOrDefault()?.Notes ?? [];
    }

    // Estimate a left-hand fingering. Include nearby arpeggiated notes when
    // they form a single grip. For an impossible stretch leave the hint blank.
    // Index 1 is the high E string. 0 means an open string, -1 means unknown.
    public static int[] Fingers(Tone[] notes, Bar? bar = null)
    {
        var result = new int[7];
        var held = notes.Where(t => t.Fret != 0).ToArray();
        if (held.Length == 0)
            return result;
        Array.Fill(result, -1);
        foreach (var note in notes)
            if (note.Fret == 0)
                result[note.String] = 0;
        var grip = notes;
        if (bar != null)
        {
            var all = bar.Hits.SelectMany(h => h.Notes).Distinct().ToArray();
            var frets = all.Where(t => t.Fret != 0).Select(t => t.Fret).ToArray();
            if (
                frets.Length > 0
                && frets.Max() - frets.Min() < 4
                && all.DistinctBy(t => t.String).Count() == all.Length
            )
                grip = all;
        }
        var groups = grip.Where(t => t.Fret > 0)
            .GroupBy(t => t.Fret)
            .OrderBy(g => g.Key)
            .Select(g => g.OrderByDescending(t => t.String).ToArray())
            .ToList();
        int first = groups[0][0].Fret;
        int last = groups[^1][0].Fret;
        if (last - first > 4 || groups.Count > 4)
            return result;
        int hand = last <= 4 ? 1 : first;
        int count = groups.Sum(g => g.Length);
        var usesBarre = new HashSet<int>();
        // Only suggest a barre if no open string or lower fret would be blocked.
        for (int i = 0; i < groups.Count && count > 4; i++)
        {
            var line = groups[i];
            if (
                line.Length < 2
                || grip.Any(t => t.String < line[0].String && t.String > line[^1].String && t.Fret < line[0].Fret)
            )
                continue;
            usesBarre.Add(i);
            count -= line.Length - 1;
        }
        if (count > 4)
            return result;
        int cursor = 1;
        for (int i = 0; i < groups.Count; i++)
        {
            var line = groups[i];
            int finger = Math.Clamp(line[0].Fret - hand + 1, cursor, 5 - count);
            foreach (var t in line)
                result[t.String] = usesBarre.Contains(i) ? finger : finger++;
            if (usesBarre.Contains(i))
                finger++;
            cursor = finger;
            count -= usesBarre.Contains(i) ? 1 : line.Length;
        }
        return result;
    }
}
