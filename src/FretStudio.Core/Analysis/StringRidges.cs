using FretStudio.Music;
using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

// Check the unsplit guitar bus independently of both voice masks. A bend
// moves several partials by the same ratio. Tracking the loudest FFT bin
// alone tends to jump by an octave, or follow the stationary chord below it.
internal static class StringRidges
{
    const int First = 54,
        Last = 91,
        Width = (Last - First) * 10 + 1;
    const sbyte Reset = 127;
    static readonly float[] Offsets = Enumerable
        .Range(1, 14)
        .Select(h => 120 * MathF.Log2(h * (1 + .000012f * (h * h - 1))))
        .ToArray();

    struct Support
    {
        internal float Total,
            Odd,
            Low;
        internal readonly float Weight => MathF.Sqrt(Total * (.15f * Total + Odd)) + .45f * MathF.Sqrt(Low * Total);
    }

    // Scatter each partial onto its possible fundamentals at 10-cent
    // resolution. The odd and low partials reject sub-octave aliases.
    static void Measure(PartialSpectrum signal, int t, Span<Support> values)
    {
        values.Clear();
        float level = .20f * signal.Reference + .80f * signal.Level(t);
        foreach (var peak in signal.At(t))
        {
            if (peak.Hz < 113 || peak.Hz > 8100)
                continue;
            float pitch = (69 - First) * 10 + 120 * MathF.Log2(peak.Hz / 440);
            float weight = MathF.Sqrt(peak.Level / level) * Math.Min(1.3f, .45f + peak.Hz / 1700);
            float radius = Math.Min(3.6f, 1.2f + 620 / peak.Hz);
            for (int i = 0; i < Offsets.Length; i++)
            {
                float center = pitch - Offsets[i];
                if (center < -radius)
                    break;
                int end = Math.Min(Width - 1, (int)(center + radius));
                for (int j = Math.Max(0, (int)MathF.Ceiling(center - radius)); j <= end; j++)
                {
                    float distance = (j - center) / radius;
                    float contribution = weight * (1 - distance * distance);
                    ref var value = ref values[j];
                    value.Total += contribution;
                    if ((i & 1) == 0)
                        value.Odd += contribution;
                    if (i < 4)
                        value.Low += contribution;
                }
            }
        }
    }

    // Path memory is one byte per cell. Trace in bounded blocks with
    // overlap so even a long import does not retain a full pitch lattice.
    internal static short[] Trace(PartialSpectrum signal, CancellationToken cancel)
    {
        const int Block = 4096,
            Context = 48;
        var previous = new float[Width];
        var next = new float[Width];
        var support = new Support[Width];
        var back = new sbyte[(Math.Min(Block, signal.Frames) + 2 * Context) * Width];
        var strongest = new int[back.Length / Width];
        var result = new short[signal.Frames];
        for (int start = 0; start < signal.Frames; start += Block)
        {
            int first = Math.Max(0, start - Context),
                end = Math.Min(signal.Frames, start + Block + Context);
            Array.Clear(previous);
            for (int frame = first; frame < end; frame++)
            {
                if ((frame & 63) == 0)
                    cancel.ThrowIfCancellationRequested();
                int t = frame - first;
                Measure(signal, frame, support);
                float top = float.NegativeInfinity;
                int index = 0;
                for (int k = 0; k < Width; k++)
                {
                    float best = -4.1f;
                    sbyte move = Reset;
                    for (int i = Math.Max(0, k - 4); i <= Math.Min(Width - 1, k + 4); i++)
                    {
                        int d = i - k;
                        float v = previous[i] - .085f * d * d - .075f * Math.Abs(d);
                        if (v > best)
                        {
                            best = v;
                            move = (sbyte)d;
                        }
                    }
                    back[t * Width + k] = move;
                    float score = next[k] = best + support[k].Weight;
                    if (score > top)
                    {
                        index = k;
                        top = score;
                    }
                }
                strongest[t] = index;
                for (int k = 0; k < Width; k++)
                    previous[k] = next[k] - top;
            }
            int p = strongest[end - first - 1];
            for (int f = end - 1; f >= start; f--)
            {
                if (f < start + Block)
                    result[f] = (short)(p * 10 + First * 100);
                var delta = back[(f - first) * Width + p];
                if (f > first)
                    p = delta == Reset ? strongest[f - first - 1] : p + delta;
            }
        }
        return result;
    }
}
