using FretStudio.Audio;

namespace FretStudio.Music;

/// <summary>A bounded, zero-copy view into the next bars, including per-bar
/// repetitions. Distances are measured in score steps relative to now.</summary>
public readonly record struct VisibleMeasure(int Index, int Pass, double Start)
{
    public static int Fill(
        Span<VisibleMeasure> destination,
        Score score,
        PlayOptions options,
        double position,
        int pass,
        double lead,
        double lookAhead
    )
    {
        if (position >= score.TotalSteps || position < 0)
            return 0;
        int bar = (int)position / score.BarSize;
        double start = bar * score.BarSize - position + lead;
        int count = 0;
        while (start <= lookAhead && bar < score.Bars.Count && count < destination.Length)
        {
            destination[count++] = new(bar, pass, start);
            start += score.BarSize;
            if (pass < options.PlaysPerBar && options.Loop)
            {
                pass++;
                continue;
            }
            pass = 1;
            bar = options.Loop && bar == options.LoopTo ? options.LoopFrom : bar + 1;
        }
        return count;
    }
}
