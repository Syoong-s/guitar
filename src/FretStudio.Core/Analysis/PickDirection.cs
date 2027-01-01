namespace FretStudio.Analysis;

// Estimate small, repeatable left/right differences that fall between
// neighbouring bins of the broader stereo map.
internal sealed class PickDirection
{
    internal readonly record struct Strike(int Frame, int Pitch, float Label);

    readonly List<Strike> Events = [];
    readonly List<(float Angle, float Trust)> measurements = [];
    readonly Dictionary<int, float> location = [];
    int current;

    internal PickDirection(List<Detection> notes, PartEvidence parts)
    {
        foreach (var note in notes)
        {
            if (note.Strength < NoteFusion.Floor)
                continue;
            int t = (int)Math.Round(note.Time * PluckMap.Hz);
            if ((uint)t >= parts.Stage.Frames)
                continue;
            var (a, b) = parts.Voices(t, note.Pitch);
            Events.Add(new(t, note.Pitch, (float)(a - b)));
        }
        Events.Sort((x, y) => x.Frame.CompareTo(y.Frame));
    }

    internal bool Next(int t, out int p)
    {
        p = 0;
        if (current >= Events.Count || Events[current].Frame != t)
            return false;
        p = Events[current++].Pitch;
        return true;
    }

    internal void Mark(float pan, float trust) => measurements.Add((pan, trust));

    static int Slot(int t, int pitch) => t * PluckMap.Pitches + pitch - 40;

    internal float At(int t, int pitch) => location.GetValueOrDefault(Slot(t, pitch));

    const int Half = 100;

    static (float Angle, float Trust) Center(double[] weights)
    {
        double total = 0;
        foreach (double w in weights)
            total += w;
        if (total < 1.35)
            return default;
        int j = 0;
        double sum = weights[0];
        while (j < 2 * Half && sum < .5 * total)
            sum += weights[++j];
        double narrow = 0,
            offset = 0;
        for (int i = Math.Max(0, j - 11); i <= Math.Min(2 * Half, j + 11); i++)
        {
            double w = weights[i] * Math.Clamp(1.5 - .125 * Math.Abs(i - j), 0, 1);
            narrow += w;
            offset += w * (i - Half);
        }
        if (narrow < 1)
            return default;
        return (
            (float)(offset / narrow) / 150,
            Math.Clamp((float)(narrow / total - .43) * 3.5f, 0, 1) * Math.Min(1, (float)total / 4)
        );
    }

    internal void Resolve()
    {
        double[] high = new double[2 * Half + 1],
            low = new double[2 * Half + 1];
        int first = 0,
            last = 0;
        void Include(int j, int sign)
        {
            var n = Events[j];
            float q = n.Label;
            if (Math.Abs(q) < .32)
                return;
            var (a, p) = measurements[j];
            int slot = Math.Clamp((int)MathF.Round(a * 150) + Half, 0, 2 * Half);
            (q >= 0 ? high : low)[slot] += sign * Math.Abs(q) * p;
        }
        int next = -1;
        float a = 0,
            b = 0,
            tr = 0;
        for (int i = 0; i < measurements.Count; i++)
        {
            var x = Events[i];
            if (x.Frame >= next)
            {
                while (last < measurements.Count && Events[last].Frame <= x.Frame + 525)
                    Include(last++, 1);
                while (first < last && Events[first].Frame < x.Frame - 525)
                    Include(first++, -1);
                var (u, p) = Center(high);
                var (v, r) = Center(low);
                a = u;
                b = v;
                float width = Math.Abs(a - b);
                tr =
                    Math.Min(p, r)
                    * Math.Clamp((width - .024f) * 32, 0, 1)
                    * Math.Clamp((.305f - width) * 10, 0, 1);
                next = x.Frame + 10;
            }
            if (tr <= 0)
                continue;
            var (z, w) = measurements[i];
            float da = Math.Abs(z - a),
                db = Math.Abs(z - b);
            float value = (db - da) / Math.Abs(a - b) * tr * w * Math.Clamp(1.45f - 10 * Math.Min(da, db), 0, 1);
            location[Slot(x.Frame, x.Pitch)] = value;
        }
    }
}
