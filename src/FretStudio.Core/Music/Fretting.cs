namespace FretStudio.Music;

// Six 5-bit slots. Zero means unused, one is an open string. Enumerating
// transitions through chord shapes must not allocate per candidate.
internal readonly record struct Fretting(int Positions, int Bends)
{
    internal int Fret(int s) => ((Positions >> ((s - 1) * 5)) & 31) - 1;

    internal bool Uses(int s) => Fret(s) >= 0;

    // String spacing is fixed, but fret spacing nearly halves by the
    // octave. Avoid a five-fret stretch by the nut. The extra reach
    // high on the neck is for two independent fingers, not full grips.
    internal static int SpanLimit(int first, int fingers = 0, bool bending = false) =>
        first <= 3 || bending && first < 7 ? 3
        : first < 7 || bending || fingers > 2 ? 4
        : 5;

    internal Fretting Add(Tone t, bool bend)
    {
        int shift = (t.String - 1) * 5;
        int positions = (Positions & ~(31 << shift)) | ((t.Fret + 1) << shift);
        int bends = bend ? Bends | (1 << t.String) : Bends & ~(1 << t.String);
        return new(positions, bends);
    }

    internal bool Reachable()
    {
        int low = 25,
            high = 0,
            fingers = 0;
        int bend = 0,
            support = 0,
            bentStrings = 0;
        for (int s = 1; s <= 6; s++)
        {
            int fret = Fret(s);
            if (fret <= 0)
                continue;
            low = Math.Min(low, fret);
            high = Math.Max(high, fret);
            if (high - low > SpanLimit(low, fingers, Bends != 0))
                return false;
            // Reserve a supporting finger for a bend. Two bent strings
            // can share support in a double stop at the same fret.
            if ((Bends & (1 << s)) != 0)
            {
                if (++bentStrings > 2 || bend != 0 && Math.Abs(bend - fret) > 2)
                    return false;
                support = bend != 0 && bend != fret ? 2 : 1;
                bend = fret;
            }
            // A partial barre can pass under higher fretted notes, but
            // cannot cross a ringing open string, a lower fret or a bend.
            bool shares = false;
            if ((Bends & (1 << s)) == 0)
                for (int other = s - 1; other >= 1; other--)
                {
                    int prev = Fret(other);
                    if (prev < 0)
                        continue;
                    if (prev < fret || (Bends & (1 << other)) != 0)
                        break;
                    if (prev == fret)
                    {
                        shares = true;
                        break;
                    }
                }
            if (!shares && ++fingers > 4)
                return false;
        }
        return fingers + support <= 4 && high - low <= SpanLimit(low, fingers, bentStrings > 0);
    }
}
