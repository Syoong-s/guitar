using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// A single descending pitch cannot identify a tremolo arm. Require a
// synchronized dip and return on at least three independent strings.
// Measure simultaneity in real time, allowing a slightly staggered strum.
internal static class TremoloBar
{
    static bool Dip(Detection note)
    {
        if (
            note.Strength < NoteFusion.Floor
            || note.Slide
            || note.Duration < .22
            || note.Cents is not { Length: >= 9 } path
            || Math.Abs((int)path[0]) > 32
            || Math.Abs((int)path[^1]) > 36
        )
            return false;
        int lowest = 0;
        for (int j = 1; j < path.Length; j++)
        {
            if (path[j] > 45 || path[j] < -400 || Math.Abs(path[j] - path[j - 1]) > 68)
                return false;
            lowest = Math.Min(lowest, path[j]);
        }
        return lowest <= -85;
    }

    static bool Together(Detection a, Detection b)
    {
        int first = Math.Max(Start(a), Start(b));
        int last = Math.Min(Start(a) + Steps(a), Start(b) + Steps(b));
        int active = 0,
            consistent = 0;
        for (int t = first; t < last; t++)
        {
            float x = Position(a, t),
                y = Position(b, t);
            if (Math.Min(x, y) > -46)
                continue;
            active++;
            if (Math.Abs(x - y) < 24)
                consistent++;
        }
        return active >= 5 && consistent >= .82 * active;
    }

    internal static HashSet<int>? Identify(IReadOnlyList<Detection> notes, CancellationToken cancel)
    {
        HashSet<int>? result = null;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var a = notes[i];
            if (!Dip(a))
                continue;
            int match = -1;
            for (int j = i + 1; j < notes.Count && notes[j].Time - a.Time <= .090; j++)
            {
                var b = notes[j];
                if (Math.Abs(b.Pitch - a.Pitch) % 12 == 0 || !Dip(b) || !Together(a, b))
                    continue;
                if (match < 0)
                {
                    match = j;
                    continue;
                }
                if (Math.Abs(notes[match].Pitch - b.Pitch) % 12 == 0 || !Together(notes[match], b))
                    continue;
                result ??= [];
                result.Add(i);
                result.Add(match);
                result.Add(j);
            }
        }
        return result;
    }
}
