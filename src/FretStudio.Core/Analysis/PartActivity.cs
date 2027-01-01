namespace FretStudio.Analysis;

// Tilt the separation only during a sustained gap. The look-ahead protects
// the beginning of a quiet pick, the look-behind protects a fading tail.
internal sealed class PartActivity
{
    readonly float[] tilt;

    internal PartActivity(PartEvidence parts, CancellationToken cancel)
    {
        int n = parts.Stage.Frames;
        var main = new float[n];
        var backing = new float[n];
        tilt = new float[n];
        for (int t = 0; t < n; t++)
        {
            if ((t & 255) == 0)
                cancel.ThrowIfCancellationRequested();
            for (int k = 40; k <= 88; k++)
            {
                main[t] = Math.Max(main[t], parts.Read(t, k, PartHead.LeadSound));
                backing[t] = Math.Max(backing[t], parts.Read(t, k, PartHead.RhythmSound));
            }
        }
        for (int t = 0; t < n; t++)
        {
            float a = 0,
                b = 0;
            for (int j = Math.Max(0, t - 14); j <= Math.Min(n - 1, t + 12); j++)
            {
                a = Math.Max(a, main[j]);
                b = Math.Max(b, backing[j]);
            }
            float slope = Math.Clamp((a - b) * 2, -1, 1) * Math.Clamp((Math.Abs(a - b) - .4f) * 2.4f, 0, 1);
            tilt[t] = MathF.Exp(slope * 3.2f);
        }
    }

    internal float Bias(int frame) => tilt[Math.Clamp(frame, 0, tilt.Length - 1)];
}
