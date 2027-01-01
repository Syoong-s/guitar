namespace FretStudio.Analysis;

internal sealed record GuitarVoice(GuitarPreview Audio, IReadOnlyList<Detection> Notes, double EnsembleGain = .7);

internal sealed record GuitarPair(GuitarVoice Lead, GuitarVoice Rhythm)
{
    // Both lists are nonempty and ordered by time after voice recovery.
    internal Detection First => Lead.Notes[0].Time < Rhythm.Notes[0].Time ? Lead.Notes[0] : Rhythm.Notes[0];
    internal Detection Last => Lead.Notes[^1].Time > Rhythm.Notes[^1].Time ? Lead.Notes[^1] : Rhythm.Notes[^1];

    // Half-time is a valid reading for a slow accompaniment. Switch to
    // double time only when the sixteenth-note grid would keep merging
    // separate strokes on at least one guitar. Ignore staggered strums.
    internal int ResolvePulse(int tempo)
    {
        bool Crowded(IReadOnlyList<Detection> notes)
        {
            int close = 0,
                strokes = 0;
            double previous = -1;
            foreach (var n in notes)
            {
                double gap = n.Time - previous;
                if (gap < .075)
                    continue;
                if (gap < .92 * 15 / tempo)
                    close++;
                previous = n.Time;
                strokes++;
            }
            return close >= 3 && close * 16 >= strokes;
        }
        return tempo < 85 && (Crowded(Lead.Notes) || Crowded(Rhythm.Notes)) ? 2 * tempo : tempo;
    }
}

internal sealed record GuitarReview(
    GuitarPreview? Audio,
    bool Accelerated,
    List<Detection> Recovered,
    BeatTrack? Track,
    bool Expressive = false,
    int Held = 0,
    int Articulated = 0,
    bool UsedOriginal = false,
    bool CheckedParts = false,
    GuitarPair? Parts = null
)
{
    internal GuitarPreview? Preview(GuitarPart part) =>
        part switch
        {
            GuitarPart.Lead => Parts?.Lead.Audio,
            GuitarPart.Rhythm => Parts?.Rhythm.Audio,
            _ => Audio,
        };
}

internal static class Ensemble
{
    internal static Dictionary<PitchView, List<Detection>> Detect(
        GuitarStems audio,
        bool stereo,
        IProgress<int>? progress,
        CancellationToken cancel
    )
    {
        PitchView[] views =
            stereo && audio.HasWidth
                ? [PitchView.Center, PitchView.Left, PitchView.Right, PitchView.Effects, PitchView.Original]
                : [PitchView.Center, PitchView.Effects, PitchView.Original];
        var results = new List<Detection>[views.Length];
        int[] percent = new int[views.Length];
        Parallel.For(
            0,
            views.Length,
            new ParallelOptions
            {
                CancellationToken = cancel,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            },
            i =>
            {
                var view = views[i];
                int position = 0;
                int Read(float[] samples, int offset, int count)
                {
                    int n = audio.Read(view, position, samples.AsSpan(offset, count));
                    position += n;
                    return n;
                }
                void Update(int p)
                {
                    lock (percent)
                    {
                        if (p <= percent[i])
                            return;
                        int last = percent.Sum() * 40 / (100 * views.Length);
                        percent[i] = p;
                        int next = percent.Sum() * 40 / (100 * views.Length);
                        if (next > last)
                            progress?.Report(55 + next);
                    }
                }
                results[i] = Transcriber.Detect(Read, audio.Preview.Seconds, Update, cancel, true).Events;
                Update(100);
            }
        );
        return views.Select((v, i) => (v, i)).ToDictionary(p => p.v, p => results[p.i]);
    }

    internal static AnalysisResult Listen(
        GuitarStems audio,
        bool stereo,
        bool accelerated,
        IProgress<int>? progress,
        CancellationToken cancel
    )
    {
        var views = Detect(audio, stereo, progress, cancel);
        var result = Combine(audio, views, stereo, accelerated, cancel);
        progress?.Report(100);
        return result;
    }

    internal static AnalysisResult Align(
        AnalysisResult analysis,
        GuitarStems audio,
        Detection[] strong,
        GuitarReview review,
        CancellationToken cancel
    )
    {
        var result = analysis with { Separation = review };
        if (review.Parts is { } parts && strong.Length != 0)
        {
            if (parts.First.Time < strong[0].Time)
                strong = [parts.First, .. strong];
            if (parts.Last.Time > strong[^1].Time)
                strong = [.. strong, parts.Last];
        }
        var timing = BeatTrack.Trace(strong, audio.DrumFlux, analysis.Tempo, cancel);
        if (timing == null)
            return result;
        var (beats, unit) = result.SuggestMeter();
        if (!timing.Improves(strong, analysis.Tempo, beats * 16 / unit))
            return result;
        return result with { Separation = review with { Track = timing } };
    }

    internal static AnalysisResult Combine(
        GuitarStems audio,
        Dictionary<PitchView, List<Detection>> views,
        bool stereo,
        bool accelerated,
        CancellationToken cancel
    )
    {
        var (events, rescued) = NoteFusion.Merge(audio, views, cancel);
        var strong = events.Where(n => n.Strength >= NoteFusion.Floor).ToArray();
        int bpm = Transcriber.EstimateTempo(strong);
        audio.Blend(rescued, cancel);
        return Align(
            new(events, bpm, audio.Preview.Seconds) { Stereo = stereo },
            audio,
            strong,
            new(audio.Preview, accelerated, rescued, null),
            cancel
        );
    }
}
