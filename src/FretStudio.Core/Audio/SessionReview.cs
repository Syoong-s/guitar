namespace FretStudio.Audio;

public readonly record struct PracticePause(int Bar, int Count, double Longest);

public sealed record SessionReview(int Measures, int Matched, double Tempo, int LastBar, PracticePause[] Pauses)
{
    public double PracticeSpeed(int writtenBpm) =>
        Math.Clamp(Math.Round(Tempo * .8 / writtenBpm * 20) / 20, .25, 1);
}

// Aggregate only confirmed landmarks. No audio, pitch history or timing trace
// is needed by the review screen. Song rests and manual seeks are excluded.
internal sealed class PracticeStats(int barCount)
{
    readonly int[] visits = new int[barCount];
    readonly int[] pauses = new int[barCount];
    readonly double[] longest = new double[barCount];
    double tempoSum;
    int lastBar,
        matched,
        measures;

    public void Add(int bar, double tempo, double expected, double elapsed)
    {
        if (visits[bar]++ == 0)
            measures++;
        lastBar = bar;
        matched++;
        tempoSum += tempo;
        double delay = elapsed - expected;
        if (expected <= 0 || delay < Math.Max(1.35, expected * .85))
            return;
        pauses[bar]++;
        longest[bar] = Math.Max(longest[bar], delay);
    }

    public SessionReview? Snapshot()
    {
        if (matched < 4)
            return null;
        var points = Enumerable
            .Range(0, pauses.Length)
            .Where(i => pauses[i] > 0)
            .OrderByDescending(i => pauses[i])
            .ThenByDescending(i => longest[i])
            .Take(3)
            .Select(i => new PracticePause(i, pauses[i], longest[i]))
            .ToArray();
        return new(measures, matched, tempoSum / matched, lastBar, points);
    }
}
