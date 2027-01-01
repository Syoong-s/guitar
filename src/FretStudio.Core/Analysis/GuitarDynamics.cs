namespace FretStudio.Analysis;

// A quiet backing figure should stay behind a strong lead. Estimate touch
// from the stem a listener hears, with a floor from the wider instrument
// signal for genuine notes that the separator has partially removed.
internal static class GuitarDynamics
{
    internal static void Apply(
        List<Detection> notes,
        StringTrace wide,
        GuitarStems audio,
        bool solo,
        CancellationToken cancel
    )
    {
        var stem = solo ? wide : new StringTrace(audio, PitchView.Center, cancel, true);
        var level = new double[notes.Count];
        var peaks = new List<double>();
        for (int j = 0; j < notes.Count; j++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[j];
            int first = (int)Math.Round(n.Time * PluckMap.Hz);
            int frames = Math.Clamp((int)Math.Round(n.Duration * PluckMap.Hz), 2, 8);
            double sum = 0;
            for (int i = 1; i <= frames; i++)
            {
                int cents = n.Cents is { } curve ? curve[Math.Min(curve.Length - 1, i)] : 0;
                double local = stem.Level(first + i, n.Pitch, cents);
                double rescue = wide.Level(first + i, n.Pitch, cents) - 13;
                sum += Math.Pow(10, Math.Max(local, rescue) / 10);
            }
            level[j] = 10 * Math.Log10(sum / frames + 1e-12);
            if (n.Strength >= NoteFusion.Floor)
                peaks.Add(level[j]);
        }
        if (peaks.Count == 0)
            return;
        peaks.Sort();
        double reference = peaks[(int)(peaks.Count * .85)];
        Span<double> envelope = stackalloc double[128];
        for (int j = 0; j < notes.Count; j++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[j];
            double touch = Math.Clamp(94 * Math.Pow(10, (level[j] - reference) * .04), 14, 116);
            int frames = (int)Math.Round(n.Duration * PluckMap.Hz);
            int count = Math.Min(128, 1 + frames / 3);
            byte[]? expression = null;
            if (frames >= 12)
            {
                int first = (int)Math.Round(n.Time * PluckMap.Hz);
                double top = 0,
                    bottom = 0;
                // About 17 control points per second. Subtract the natural
                // roll-off of a picked sample before shaping the sustain.
                for (int k = 0; k < count; k++)
                {
                    int center = (int)Math.Round((frames - 1) * k / (double)(count - 1));
                    double power = 0;
                    int start = Math.Max(1, center - 2),
                        last = Math.Min(frames - 1, center + 2);
                    for (int i = start; i <= last; i++)
                    {
                        int cents = n.Cents is { } curve ? curve[Math.Min(curve.Length - 1, i)] : 0;
                        double local = stem.Level(first + i, n.Pitch, cents);
                        double rescue = wide.Level(first + i, n.Pitch, cents) - 13;
                        power += Math.Pow(10, Math.Max(local, rescue) / 10);
                    }
                    double db = 10 * Math.Log10(power / (last - start + 1) + 1e-12) - level[j];
                    double target = .78 * db + Math.Min(9, center * .096);
                    double prior = k == 0 ? 0 : envelope[k - 1];
                    envelope[k] = Math.Clamp(Math.Clamp(target, -22, 3), prior - 6, prior + 2.6);
                    top = Math.Max(envelope[k], top);
                    bottom = Math.Min(envelope[k], bottom);
                }
                if (top - bottom > 2.3)
                {
                    expression = new byte[count];
                    for (int k = 0; k < count; k++)
                        expression[k] = (byte)Math.Round(127 * Math.Pow(10, (envelope[k] - top) / 20));
                    touch *= Math.Pow(10, top / 20);
                }
            }
            notes[j] = n with { Velocity = (int)Math.Min(127, Math.Round(touch)), Expression = expression };
        }
    }
}
