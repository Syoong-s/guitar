namespace FretStudio.Music;

// Changes to a performed tab are scoped to one string. Build an immutable
// edit first so the editor can undo both bars with one history entry.
internal sealed record SustainEdit(int OtherBar, Hit First, Hit Second)
{
    static double Offset(Hit hit, int line) => hit.Performance?.FirstOrDefault(p => p.String == line)?.Offset ?? 0;

    internal static double Limit(Score song, int bar, Hit hit, int line)
    {
        int size = song.BarSize;
        double start = Math.Max(0, bar * size + hit.Step + Offset(hit, line));
        double stop = Math.Min(song.TotalSteps, start + 128);
        for (int b = bar; b < song.Bars.Count && b * size - .49 < stop; b++)
            foreach (var h in song.Bars[b].Hits)
            {
                if (b == bar && h.Step <= hit.Step)
                    continue;
                if (h.Notes.Any(n => n.String == line))
                    return Math.Min(stop, b * size + h.Step + Offset(h, line)) - start;
            }
        return stop - start;
    }

    internal static SustainEdit? Plan(Score song, int bar, Hit hit, Tone tone)
    {
        if (tone.String == 0 || hit.Performance?.FirstOrDefault(p => p.String == tone.String) is not { } first)
            return null;
        int size = song.BarSize;
        double start = Math.Max(0, bar * size + hit.Step + first.Offset);
        for (int b = bar; b < song.Bars.Count && b * size - .49 <= start + 128; b++)
            foreach (var h in song.Bars[b].Hits)
            {
                if (b == bar && h.Step <= hit.Step)
                    continue;
                double column = b * size + h.Step;
                // The next pitch on this string must not be overwritten. A
                // matching pitch on another string is safe only until then.
                var next = h.Notes.FirstOrDefault(n => n.String == tone.String);
                if (next.String != 0 && next != tone)
                    return null;
                if (next.String == 0)
                    next = h.Notes.FirstOrDefault(n => n.Pitch(song.Capo) == tone.Pitch(song.Capo));
                if (next.String == 0)
                    continue;
                var second = h.Performance?.FirstOrDefault(n => n.String == next.String)
                    ?? new PlayedTone(next.String, 0, h.Length, h.Velocity);
                if (next.String != tone.String && second.Slide != null)
                    return null;
                double onset = column + second.Offset;
                if (onset - start > first.Length + song.Pulse)
                    return null;
                // A third attack can have cut the second note short. Carry
                // over only its audible duration, even when moving strings.
                double end = onset + Math.Min(second.Length, Limit(song, b, h, next.String));
                if (end - start > 128 || end <= start)
                    return null;
                if (next.String != tone.String && end - start > Limit(song, bar, hit, tone.String))
                    return null;

                // A quieter unison on another string may sit entirely inside
                // the held note. Removing it must leave the original tail intact.
                var held =
                    next.String != tone.String && end <= start + first.Length
                        ? first
                        : Join(song, first, second, start, onset, end);
                return new(
                    b,
                    hit with
                    {
                        Performance = hit.Performance.Select(p => p.String == tone.String ? held : p).ToArray(),
                    },
                    h with
                    {
                        Notes = h.Notes.Where(n => n.String != next.String).ToArray(),
                        Performance = h.Performance?.Where(p => p.String != next.String).ToArray(),
                    }
                );
            }
        return null;
    }

    static PlayedTone Join(Score song, PlayedTone first, PlayedTone second, double start, double onset, double end)
    {
        double t = song.TimeAt(start);
        double split = song.TimeAt(onset) - t;
        double before = Math.Min(split, song.TimeAt(start + first.Length) - t);
        double total = song.TimeAt(end) - t;
        double At(int i, int n) => total * i / (n - 1);
        static double Read<T>(T[]? points, double u, double fallback)
            where T : struct, IConvertible
        {
            if (points == null)
                return fallback;
            double pos = Math.Clamp(u, 0, 1) * (points.Length - 1);
            int j = Math.Min(points.Length - 2, (int)pos);
            return Convert.ToDouble(points[j]) * (1 - (pos - j)) + Convert.ToDouble(points[j + 1]) * (pos - j);
        }
        short[]? curve = null;
        if (first.Curve != null || second.Curve != null)
        {
            curve = new short[Math.Clamp((int)Math.Ceiling(total * 50) + 1, 2, 256)];
            for (int i = 0; i < curve.Length; i++)
            {
                double now = At(i, curve.Length);
                double value = Read(first.Curve, now / before, 0);
                if (now > split && second.Curve != null)
                    value = Read(second.Curve, (now - split) / (total - split), value);
                curve[i] = (short)Math.Round(value);
            }
        }
        byte[]? loudness = null;
        if (first.Expression != null || second.Expression != null)
        {
            loudness = new byte[Math.Clamp((int)Math.Ceiling(total * 17) + 1, 2, 128)];
            for (int i = 0; i < loudness.Length; i++)
            {
                double now = At(i, loudness.Length);
                double level = Read(first.Expression, now / before, 127);
                if (now > split && second.Expression != null)
                {
                    // Match the second tail to the first one without adding
                    // a fresh volume attack where the pick was removed.
                    double u = (now - split) / (total - split);
                    level *= Math.Min(1, Read(second.Expression, u, 127) / Math.Max(1, (int)second.Expression[0]));
                }
                loudness[i] = (byte)Math.Round(level);
            }
        }
        // A manually joined sustain has a different envelope and no second
        // pick. Fall back to the selected guitar on this edited string.
        return first.WithCurve(curve, first.Slide != null || second.Slide != null) with
        {
            Length = end - start,
            Expression = loudness,
            Harmonics = null,
            Pan = 0,
            Spread = 0,
        };
    }
}
