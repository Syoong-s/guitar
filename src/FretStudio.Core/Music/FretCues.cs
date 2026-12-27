using FretStudio.Audio;

namespace FretStudio.Music;

/// <summary>One onset on the neck. Due is in sixteenths. A sustained note
/// has a non-positive Due. Every string of a chord shares the same arrival.</summary>
public readonly record struct FretCue(int Bar, int Pass, Hit Hit, int Depth, double Due, double Progress);

/// <summary>A bounded view of the sounding chord and the next few attacks.
/// Rendering, playback and live following use the same measure traversal.</summary>
public sealed class FretCues
{
    public const int Capacity = 6;
    readonly FretCue[] cues = new FretCue[Capacity];
    int count;
    public ReadOnlySpan<FretCue> Visible => cues.AsSpan(0, count);
    public int Bar { get; private set; }
    public int NextBar { get; private set; }
    public double LocalStep { get; private set; }

    public void Update(
        Score song,
        PlayOptions options,
        double position,
        int pass,
        double lead,
        int preview,
        bool showFuture
    )
    {
        count = 0;
        int size = song.BarSize;
        Bar = Math.Clamp((int)position / size, 0, song.Bars.Count - 1);
        NextBar = -1;
        double inBar = position - Bar * size;
        LocalStep = lead > 0 ? -lead : inBar - lead;
        if (position >= song.TotalSteps || position < 0)
            return;

        int limit = !showFuture
            ? 0
            : preview switch
            {
                0 => 1,
                2 => 5,
                _ => 3,
            };
        double horizon =
            (
                preview switch
                {
                    0 => 8,
                    2 => 24,
                    _ => 16,
                }
            ) + Math.Max(lead, 0);
        Span<VisibleMeasure> bars = stackalloc VisibleMeasure[16];
        int n = VisibleMeasure.Fill(
            bars,
            song,
            options,
            position,
            pass,
            lead,
            Math.Max(horizon, size + Math.Max(lead, 0))
        );
        if (n > 1)
            NextBar = bars[1].Index;

        double previous = double.NegativeInfinity;
        int depth = 0;
        for (int i = 0; i < n; i++)
        {
            var measure = bars[i];
            foreach (var hit in song.Bars[measure.Index].Hits)
            {
                double due = measure.Start + hit.Step;
                if (i == 0 && lead > 0)
                {
                    // Seeking inside a sustained note restarts its remaining
                    // duration when the count-in ends. Earlier attacks stay off.
                    if (hit.End <= inBar)
                        continue;
                    due = Math.Max(lead, due);
                }
                bool future = due > 0;
                if (future && (++depth > limit || due > horizon))
                    return;
                if (due + hit.Length > 0)
                {
                    // The next target fills over one inter-onset interval,
                    // limited to a beat after a long written rest.
                    double window = Math.Min(song.Pulse, due - previous);
                    double progress = future ? Math.Clamp(1 - due / window, 0, 1) : -due / hit.Length;
                    cues[count++] = new(measure.Index, measure.Pass, hit, depth, due, progress);
                }
                previous = due;
            }
        }
    }
}
