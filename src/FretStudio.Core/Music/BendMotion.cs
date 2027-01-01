namespace FretStudio.Music;

// Readable changes of direction for a player or a notation program.
// Keep the original high-resolution contour for synthesis and MIDI.
internal readonly record struct BendMotion(double From, double To, int Start, int End)
{
    internal static BendMotion[] Describe(short[] cents)
    {
        if (cents.Length < 2)
            return [];
        int direction = 0,
            peak = 0,
            index = 0,
            previous = 0,
            last = 0;
        List<BendMotion> turns = [];
        if (cents[0] >= 65)
        {
            previous = peak = (int)Math.Round(cents[0] / 50d) * 50;
            turns.Add(new(0, 0, 0, previous));
        }
        void Mark(int at, int value)
        {
            int target = (int)Math.Round(value / 50d) * 50;
            if (target == previous || at <= last)
                return;
            double tolerance = Math.Clamp(Math.Abs(target - previous) * .12, 16, 27);
            int start = last,
                end = at;
            while (start + 1 < end && Math.Abs(cents[start + 1] - previous) <= tolerance)
                start++;
            while (end - 1 > start && Math.Abs(cents[end - 1] - target) <= tolerance)
                end--;
            turns.Add(new(start / (cents.Length - 1d), end / (cents.Length - 1d), previous, target));
            previous = target;
            last = at;
        }
        for (int i = 1; i < cents.Length; i++)
        {
            int v = cents[i];
            if (direction == 0)
            {
                if (Math.Abs(v - previous) < 65)
                    continue;
                direction = Math.Sign(v - previous);
            }
            if ((v - peak) * direction > 0)
            {
                peak = v;
                index = i;
            }
            else if ((peak - v) * direction >= 76)
            {
                Mark(index, peak);
                if (turns.Count >= 8)
                    return turns.ToArray();
                direction = -direction;
                peak = v;
                index = i;
            }
        }
        if (direction != 0)
            Mark(index, peak);
        return turns.ToArray();
    }
}
