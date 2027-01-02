using FretStudio.Music;

namespace FretStudio.Analysis;

internal sealed record RingExtension(double End, double Offset);

public readonly record struct Detection(double Time, double Duration, int Pitch, double Strength)
{
    internal short[]? Cents { get; init; }
    internal byte[]? Expression { get; init; }
    internal byte[]? Harmonics { get; init; }
    internal sbyte Pan { get; init; }
    internal byte Spread { get; init; }
    internal int Velocity { get; init; }
    internal bool Foreground { get; init; }
    internal bool Repeated { get; init; }
    internal bool PhaseReset { get; init; }
    internal bool IndependentFundamental { get; init; }
    internal bool Restored { get; init; }
    internal bool Slide { get; init; }
    internal bool TremoloBar { get; init; }

    // Earlier detection frame when the apparent repick may be a continuation.
    internal int? HoldFrom { get; init; }
    internal int StringCosts { get; init; }
    internal RingExtension? Ring { get; init; }
}

public enum GuitarPart
{
    Mix,
    Lead,
    Rhythm,
}

public sealed record Candidate(string Label, string Description, Score Score, int Fit)
{
    public GuitarPart Part { get; init; }
}

public sealed record AnalysisResult(List<Detection> Detections, int Tempo, double Duration)
{
    public bool Stereo { get; init; }
    internal bool PitchOnly { get; init; }
    internal string? GpuName { get; init; }
    internal GuitarReview? Separation { get; init; }
    internal double Threshold =>
        Separation is { Audio: not null } or { Expressive: true }
            ? NoteFusion.Floor
            : Math.Clamp(Detections.Max(n => n.Strength) * .62, .28, .56);
    public double Origin => Detections.Count == 0 ? 0 : FirstStrong(Threshold);

    double FirstStrong(double floor)
    {
        double first = Detections.FirstOrDefault(d => d.Strength >= floor, Detections[0]).Time;
        if (Separation?.Parts is { } parts)
            first = Math.Min(first, parts.First.Time);
        return first;
    }

    // Detect a recurring group of three quarters before trying to separate
    // simple triple and compound duple. The onset grid alone cannot
    // distinguish them, so compare the subdivision accents and bass returns.
    public (int Beats, int Unit) SuggestMeter()
    {
        if (Detections.Count < 12 || Duration * Tempo < 60 * 18)
            return (4, 4);
        double first = Origin,
            threshold = Threshold;
        int count = Math.Clamp((int)Math.Round(Duration * Tempo / 15) + 2, 32, Score.MaxBars * 32);
        var weights = new double[count];
        var bass = new double[count];
        int last = 0;
        foreach (var n in Detections)
        {
            if (n.Strength < threshold || n.Time < first - .055)
                continue;
            int i = Math.Clamp((int)Math.Round((n.Time - first) * Tempo / 15), 0, count - 1);
            weights[i] += .6 * n.Strength * n.Strength;
            bass[i] = Math.Max(bass[i], n.Strength * Math.Clamp((64 - n.Pitch) / 12.0, 0, 1));
            last = Math.Max(last, i);
        }
        if (last < 64)
            return (4, 4);
        var triple = new double[12];
        var common = new double[16];
        for (int i = 0; i <= last; i++)
        {
            weights[i] += bass[i];
            triple[i % 12] += weights[i];
            common[i % 16] += weights[i];
        }
        double mean = triple.Sum() / (last + 1);
        if (mean <= 0)
            return (4, 4);
        double Similarity(int lag)
        {
            double sum = 0,
                left = 0,
                right = 0;
            for (int i = lag; i <= last; i++)
            {
                double a = weights[i] - mean,
                    b = weights[i - lag] - mean;
                sum += a * b;
                left += a * a;
                right += b * b;
            }
            return sum / Math.Sqrt(Math.Max(1e-10, left * right));
        }
        double strength = Similarity(12);
        bool repeated = strength > Similarity(16) + .11;
        double firstTriple = triple[0] / triple.Average();
        double firstCommon = common[0] / common.Average();
        bool accents = firstTriple > firstCommon + .45 && firstTriple >= 2.4;
        double compound = (triple[6] - (triple[4] + triple[8]) * .5) / triple.Average();
        if (strength < .23 || !accents && !(repeated && compound > .24))
            return (4, 4);
        return compound > .18 ? (6, 8) : (3, 4);
    }

    static HashSet<int> ReviewBars(Attack[] notes, int size, double floor)
    {
        var uncertain = new HashSet<int>();
        foreach (var group in notes.GroupBy(n => n.Step / size))
        {
            int clear = 0,
                marginal = 0,
                omitted = 0;
            foreach (var note in group)
                if (note.Strength >= floor + .06)
                    clear++;
                else if (note.Strength >= floor)
                    marginal++;
                else if (note.Strength > floor - .07)
                    omitted++;
            if (
                (clear == 0 && marginal + omitted > 0)
                || (marginal + omitted >= 4 && marginal + omitted > clear * 2)
            )
                uncertain.Add(group.Key);
        }
        return uncertain;
    }

    public Candidate[] Arrange(
        string title,
        int bpm,
        int beats,
        int unit,
        CancellationToken cancel = default,
        bool followTempo = true
    )
    {
        if (bpm is < 30 or > 260 || beats is < 1 or > 12 || unit is not (4 or 8) || beats * 16 / unit > 32)
            throw new ArgumentException("请检查速度和拍号。");
        if (Detections.Count == 0)
            throw new InvalidDataException("没有识别到吉他音域内的音符。请尝试更清晰的独奏录音。");
        int size = beats * 16 / unit;
        var markers = followTempo && bpm == Tempo ? Separation?.Track?.Bars(size) : null;
        double grid = 15.0 / bpm;
        double floor = Threshold;
        double origin = FirstStrong(floor);
        bool expressive = Separation is { Expressive: true };
        bool playable = Separation?.CheckedParts == true;
        var parts = Separation?.Parts;
        // Use a shared clock, but do not restrict either part to the six
        // strings or the strongest pitch chosen for the combined tab.
        (Attack[] Notes, Dictionary<(int Step, int Pitch), Detection>? Performance) Quantize(
            IReadOnlyList<Detection> detections,
            bool separate = false
        )
        {
            static byte[]? Tail(byte[]? samples)
            {
                if (samples is not { Length: >= 2 })
                    return null;
                byte[] tail = new byte[samples.Length];
                int energy = 0;
                for (int i = samples.Length - 1; i >= 0; i--)
                {
                    energy += samples[i] * samples[i];
                    tail[i] = (byte)Math.Round(Math.Sqrt((double)energy / (samples.Length - i)));
                }
                return tail;
            }
            List<Attack> attacks = [];
            Dictionary<(int Step, int Pitch), Detection>? performance = expressive ? [] : null;
            double onset = -1;
            int current = 0;
            var slides = playable ? StringSlide.Identify(detections, cancel) : null;
            var dips = playable ? TremoloBar.Identify(detections, cancel) : null;
            for (int i = 0; i < detections.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var d = detections[i];
                if (playable && Legato.DoublesLanding(detections, i))
                    continue;
                bool slide = slides?.Contains(i) == true;
                int shift = playable ? StringGesture.LegatoStep(d.Cents, d.Duration) : 0;
                if (dips?.Contains(i) == true)
                {
                    slide = false;
                    d = d with { TremoloBar = true };
                }
                else if (shift != 0 && d.Pitch + shift > 40 && d.Pitch + shift <= 88)
                    slide = true;
                else if (playable)
                    d = StringSlide.Release(detections, i, ref slide);
                if (slide)
                    d = d with { Slide = true };
                if (d.Time < origin - .055)
                    continue;
                double local = grid;
                if (markers != null)
                {
                    while (current + 2 < markers.Length && d.Time - origin >= markers[current + 1])
                        current++;
                    local = (markers[current + 1] - markers[current]) / size;
                }
                // Keep a weak alternative from moving the pulse of a stronger
                // attack. Real strums retain their individual picking offsets.
                if (expressive || d.Time - onset > Math.Min(.066, local * .52))
                    onset = d.Time;
                double start = markers?[current] ?? 0;
                int step = (int)Math.Max(0, Math.Round((onset - origin - start) / local) + current * size);
                if (step >= Score.MaxBars * size)
                    throw new InvalidDataException("量化后超过 2048 小节，请降低速度或截取一段再试。");
                if (
                    performance != null
                    && (
                        !performance.TryGetValue((step, d.Pitch), out var previous)
                        || d.Strength > previous.Strength
                    )
                )
                    performance[(step, d.Pitch)] = d;
                int low = 0,
                    high = 0;
                if (playable && !d.TremoloBar && d.Cents is { } curve)
                {
                    int below = (int)Math.Round(curve.Min() / 100d);
                    if (slide || below < 0 && d.Pitch + below > 40 && curve.Min() <= -65)
                        low = Math.Min(0, below);
                    if (slide)
                        high = Math.Max(0, (int)Math.Round(curve.Max() / 100d));
                }
                attacks.Add(
                    new(
                        step,
                        Math.Max(1, (int)Math.Round(d.Duration / local)),
                        d.Pitch,
                        d.Velocity > 0 ? d.Velocity : (int)Math.Clamp(60 + d.Strength * 53, 42, 116),
                        d.Strength,
                        Bend: !d.TremoloBar
                            && (
                                playable
                                    ? StringGesture.NeedsFinger(d.Cents, d.Duration)
                                    : d.Cents?.Any(c => Math.Abs((int)c) >= 75) == true
                            )
                    )
                    {
                        StringCosts = d.StringCosts,
                        Foreground = separate && d.Foreground,
                        Time = d.Time,
                        Duration = d.Duration,
                        SlidePath = slide ? d.Cents : null,
                        LegatoStep = slide ? shift : 0,
                        Layered = parts != null,
                        Restored = parts != null && d.Restored && !d.Foreground,
                        Tail = playable ? Tail(d.Expression) : null,
                        Slide = slide,
                        SlideLow = low,
                        SlideHigh = high,
                        BendPeak = playable && !slide && d.Cents is { Length: > 0 } motion ? motion.Max() : 0,
                    }
                );
            }
            var selected = attacks
                .GroupBy(a => a.Step)
                .OrderBy(g => g.Key)
                .SelectMany(g =>
                    g.OrderByDescending(n => n.Strength)
                        .DistinctBy(n => n.Pitch)
                        .OrderByDescending(n => parts != null && performance?[(n.Step, n.Pitch)].Foreground == true)
                        .ThenByDescending(n => n.Strength)
                        // A quiet overtone can score higher than the root.
                        // Let the playable arranger weigh complete voicings.
                        .Take(playable ? int.MaxValue : 6)
                )
                .ToArray();
            return (selected, performance);
        }

        var (all, performance) = Quantize(Detections);
        var balanced = all.Where(a => a.Strength >= floor).ToArray();
        if (balanced.Length == 0)
            balanced = [all.MaxBy(a => a.Strength)];
        var melody = balanced.GroupBy(n => n.Step).Select(g => g.MaxBy(a => a.Strength + (a.Pitch - 55) * .014));
        var reference = all.ToDictionary(a => (a.Step, a.Pitch));
        List<Candidate> result = [];
        var uncertain = Separation is null ? [] : ReviewBars(all, size, floor);

        double totalWeight = all.Sum(a => a.Strength * a.Strength);
        static bool SameTab(Score left, Score right)
        {
            if (left.Bars.Count != right.Bars.Count)
                return false;
            for (int i = 0; i < left.Bars.Count; i++)
            {
                var a = left.Bars[i].Hits;
                var b = right.Bars[i].Hits;
                if (a.Count != b.Count)
                    return false;
                for (int j = 0; j < a.Count; j++)
                    if (
                        a[j].Step != b[j].Step
                        || a[j].Length != b[j].Length
                        || !a[j].Notes.AsSpan().SequenceEqual(b[j].Notes)
                    )
                        return false;
            }
            return true;
        }
        Score Write(
            string label,
            IEnumerable<Attack> input,
            int position,
            Dictionary<(int Step, int Pitch), Detection>? expression,
            HashSet<int> review
        )
        {
            cancel.ThrowIfCancellationRequested();
            List<Bar> Layout(IEnumerable<Attack> events) =>
                Fingering.Arrange(
                    events,
                    size,
                    0,
                    position,
                    cancel: cancel,
                    fillGaps: !expressive,
                    letRing: expressive,
                    playable: playable,
                    secondsPerStep: grid
                );
            var score = new Score
            {
                Title = title,
                Artist = "音频识谱",
                Category = label,
                Bpm = bpm,
                Artwork = 5,
                Numerator = beats,
                Denominator = unit,
                Bars = Layout(input),
            };
            if (playable && parts != null && expression != null && expression == performance)
            {
                var skip = ExpressiveTab.OutOfReach(score, expression);
                if (skip.Count > 0)
                    score.Bars = Layout(input.Where(n => !skip.Contains(n.Step)));
            }
            for (int i = 0; i < score.Bars.Count; i++)
            {
                if (markers != null)
                {
                    int bar = Math.Min(markers.Length - 2, i);
                    score.Bars[i].TempoRatio = grid * size / (markers[bar + 1] - markers[bar]);
                }
                if (review.Contains(i))
                    score.Bars[i].Note = "待核对 · 部分音符的起音或声部不清晰";
            }
            if (expression != null)
            {
                ExpressiveTab.Attach(score, expression, origin, grid, cancel, markers, playable);
                score.MatchTone = score.HasTone;
            }
            score.Validate();
            return score;
        }

        void Add(string label, string detail, IEnumerable<Attack> input, int position)
        {
            var score = Write(label, input, position, performance, uncertain);
            if (score.Count == 0 || result.Any(c => SameTab(c.Score, score)))
                return;
            // Relative fit to detected pitch-time evidence, including a weak-note
            // penalty. The result is a ranking score, not an accuracy estimate.
            double hitWeight = 0,
                excess = 0;
            int jumpCount = 0;
            double prev = 0;
            for (int i = 0; i < score.Bars.Count; i++)
                foreach (var hit in score.Bars[i].Hits)
                {
                    foreach (var tone in hit.Notes)
                    {
                        var a = reference[(i * size + hit.Step, tone.Pitch())];
                        hitWeight += a.Strength * a.Strength;
                        excess += Math.Max(0, floor + .04 - a.Strength) * 4.8;
                    }
                    var pos = hit.Notes.Where(t => t.Fret > 0).Select(t => t.Fret).DefaultIfEmpty(0).Average();
                    if (pos * prev != 0 && Math.Abs(pos - prev) > 4)
                        jumpCount++;
                    if (pos != 0)
                        prev = pos;
                }
            double support = hitWeight / Math.Max(.001, totalWeight + excess);
            int fit = (int)
                Math.Clamp(Math.Round(100 * support - 12.0 * jumpCount / Math.Max(1, score.Count)), 0, 100);
            result.Add(new(label, detail, score, fit));
        }

        int position = Fingering.SuggestPosition(balanced);
        if (expressive)
            Add(
                "电吉他",
                parts == null ? "分弦记录拨弦、延音和推弦" : "单人指法，换把冲突时保留主音与推弦",
                parts == null ? balanced : ExpressiveTab.Solo(balanced, performance!),
                position
            );
        else if (Separation?.Audio == null)
            Add("均衡指弹", "保留和声与低音，自动选把位", balanced, position);
        else
            Add("均衡指弹", "按声部与起音筛选，保留吉他和声", balanced, position);
        Add("完整和声", "保留更多轻音和同时发声的音符", all, position);
        if (expressive)
        {
            Add("精简谱", "突出清晰拨弦，减少伴奏干扰", ExpressiveTab.Focus(balanced, grid), position);
            if (parts == null)
            {
                Add(
                    Separation!.CheckedParts ? "高声部练习" : "主音吉他",
                    "优先连贯的高声部，减少伴奏干扰",
                    ExpressiveTab.Lead(balanced, grid),
                    position
                );
                Add(
                    Separation.CheckedParts ? "和弦练习" : "节奏吉他",
                    "优先保留低音与节奏和弦",
                    ExpressiveTab.Rhythm(balanced),
                    position
                );
            }
        }
        else
            Add("主旋律", "每个起音选一个突出音，适合跟练", melody, position);
        int reserved = parts == null ? 0 : 2;
        if (position > 2 && (!expressive || result.Count + reserved < 5))
            Add("低把位", "偏好空弦与低品位，适合入门", balanced, 1);
        if ((!expressive || result.Count + reserved < 4) && (position < 4 || position > 7))
            Add("中把位", "偏好第 5 品附近的同音指法", balanced, 5);
        if (position < 8 && (!expressive || result.Count + reserved < 5))
            Add("高把位", "偏好第 10 品附近的同音指法", balanced, 10);
        if (result.Count == 0)
            throw new InvalidDataException("没有可演奏的音符，请尝试清晰的吉他独奏。");
        var ranked = result.OrderByDescending(r => r.Fit).ToList();
        // A reduction may deliberately omit a backing attack to finish a
        // bend. Dense candidates are not necessarily better by one point.
        if (parts != null && result[0].Label == "电吉他" && result[0].Fit + 3 >= ranked[0].Fit)
        {
            ranked.Remove(result[0]);
            ranked.Insert(0, result[0]);
        }
        if (parts != null)
        {
            Score Voice(GuitarVoice source, string label)
            {
                var (notes, details) = Quantize(source.Notes, true);
                return Write(
                    label,
                    notes,
                    Fingering.SuggestPosition(notes),
                    details,
                    ReviewBars(notes, size, floor)
                ) with
                {
                    EnsembleGain = source.EnsembleGain,
                };
            }

            var lead = Voice(parts.Lead, "主音吉他");
            var rhythm = Voice(parts.Rhythm, "节奏吉他");
            // Single-instrument tabs are independent listening choices.
            // Ranking them against all notes would penalize the intended rests.
            ranked.Insert(
                1,
                new Candidate("主音吉他", "独立音轨与指法，保留推弦和延音", lead, 0) { Part = GuitarPart.Lead }
            );
            ranked.Insert(
                2,
                new Candidate("节奏吉他", "独立音轨与指法，保留扫弦和分解和弦", rhythm, 0)
                {
                    Part = GuitarPart.Rhythm,
                }
            );
            // A note recovered only on a separated part may outlast the
            // combined guitar. Switching versions must keep the same clock.
            int bars = ranked.Max(c => c.Score.Bars.Count);
            foreach (var candidate in ranked)
            {
                var score = candidate.Score;
                for (int i = 0; i < bars; i++)
                {
                    if (i >= score.Bars.Count)
                        score.Bars.Add(new Bar());
                    if (markers != null)
                    {
                        int bar = Math.Min(i, markers.Length - 2);
                        score.Bars[i].TempoRatio = grid * size / (markers[bar + 1] - markers[bar]);
                    }
                }
                score.Validate();
            }
        }
        if (playable)
            foreach (var candidate in ranked)
                if (candidate.Part != GuitarPart.Mix || candidate.Label is "电吉他" or "完整和声")
                {
                    Separation!.Preview(candidate.Part)?.Review?.Annotate(candidate.Score, origin, cancel);
                    candidate.Score.Validate();
                }
        return ranked.ToArray();
    }
}

public static class Transcriber
{
    public const int SampleRate = PitchNetwork.Rate;
    public const int MaxSeconds = 20 * 60;
    const int Pad = 15,
        Valid = PitchNetwork.Frames - 2 * Pad;
    const int First = 40,
        Last = 88,
        Range = Last - First + 1;
    const double SecondsPerFrame = (double)PitchNetwork.Hop / SampleRate;

    // Read mono 22050 Hz floating-point PCM in overlapping blocks. CQT
    // boundaries are discarded. Only two bytes per pitch per frame survive.
    public static AnalysisResult Listen(
        Func<float[], int, int, int> read,
        double secondsHint,
        IProgress<int>? progress = null,
        CancellationToken cancel = default
    )
    {
        var (events, samples) = Detect(read, secondsHint, progress is null ? null : progress.Report, cancel, false);
        if (events.Count == 0)
            throw new InvalidDataException("未检测到清晰音高。请检查音量或换用吉他独奏片段。");
        int bpm = EstimateTempo(events);
        progress?.Report(100);
        return new(events, bpm, (double)samples / SampleRate);
    }

    internal static (List<Detection> Events, int Samples) Detect(
        Func<float[], int, int, int> read,
        double secondsHint,
        Action<int>? progress,
        CancellationToken cancel,
        bool sensitive,
        IPitchWindow? predictor = null
    )
    {
        if (secondsHint > MaxSeconds + .25)
            throw new InvalidDataException("单次支持 20 分钟以内的音频，请分段导入。");
        var model = predictor ?? new PitchNetwork();
        var window = new float[PitchNetwork.Samples];
        const int advance = Valid * PitchNetwork.Hop;
        var frames = new List<byte[]>();
        int start = Pad * PitchNetwork.Hop,
            samples = 0,
            written = 0;
        bool eof = false;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            while (start < window.Length && !eof)
            {
                int n = read(window, start, window.Length - start);
                if (n <= 0)
                {
                    eof = true;
                    break;
                }
                samples += n;
                start += n;
                if (samples > SampleRate * MaxSeconds)
                    throw new InvalidDataException("音频超过 20 分钟，请分段导入。");
            }
            if (written * PitchNetwork.Hop >= samples)
                break;
            Array.Clear(window, start, window.Length - start);
            int count = Math.Min(Valid, (samples - 1) / PitchNetwork.Hop + 1 - written);
            byte[] block = new byte[Valid * Range * 2];
            if (window.Any(x => Math.Abs(x) > .0005f))
            {
                model.Predict(window, cancel);
                for (int t = 0; t < count; t++)
                for (int p = 0; p < Range; p++)
                {
                    int src = (t + Pad) * PitchNetwork.Pitches + p + First - 21;
                    int dest = (t * Range + p) * 2;
                    block[dest] = (byte)Math.Clamp((int)(model.Notes[src] * 255 + .5f), 0, 255);
                    block[dest + 1] = (byte)Math.Clamp((int)(model.Onsets[src] * 255 + .5f), 0, 255);
                }
            }
            frames.Add(block);
            written += count;
            if (secondsHint > 0)
                progress?.Invoke((int)Math.Clamp(95.0 * samples / (SampleRate * secondsHint), 0, 95));
            if (count < Valid)
                break;
            window.AsSpan(advance).CopyTo(window);
            start = window.Length - advance;
        }

        return (Decode(frames, written, cancel, sensitive), samples);
    }

    static List<Detection> Decode(List<byte[]> frames, int count, CancellationToken cancel, bool sensitive)
    {
        List<Detection> found = [];
        for (int p = 0; p < Range; p++)
        {
            cancel.ThrowIfCancellationRequested();
            int Value(int f, int kind = 0) =>
                f < 0 || f >= count ? 0 : frames[f / Valid][((f % Valid) * Range + p) * 2 + kind];
            int last = -20;
            for (int f = 0; f < count; f++)
            {
                int attack = Value(f, 1);
                if (
                    attack < (sensitive ? 70 : 87)
                    || attack < Value(f - 1, 1)
                    || attack <= Value(f + 1, 1)
                    || f - last < 8
                )
                    continue;
                bool local = true;
                int amp = 0;
                for (int j = -6; j <= 6; j++)
                {
                    if (Value(f + j, 1) > attack)
                        local = false;
                    if (j >= 0)
                        amp = Math.Max(amp, Value(f + j));
                }
                if (!local || amp < (sensitive ? 48 : 60) || f + 3 >= count)
                    continue;
                int sum = 0,
                    end = f;
                for (int j = f; j < f + 12; j++)
                    sum += Value(j);
                if (sum < (sensitive ? 380 : 510))
                    continue;
                int rise = Math.Clamp(amp - Math.Min(Value(f - 5), Value(f - 3)), 0, 255);
                double weight = (attack * .49 + amp * .18 + sum / 12.0 * .08 + rise * .25) / 255;
                // A ringing note may receive a second onset when a neighbour is
                // plucked. Suppress those peaks if there is no new energy.
                if (rise < 32 && Value(f - 4) > 92 && attack < 197)
                    weight *= .68;
                if (weight < (sensitive ? .24 : .305))
                    continue;
                int quiet = 0;
                for (int j = f; j < Math.Min(count, f + 440); j++)
                {
                    if (
                        j - f >= 8
                        && Value(j, 1) > 126
                        && Value(j, 1) > Value(j - 1, 1)
                        && Value(j, 1) >= Value(j + 1, 1)
                    )
                        break;
                    if (Value(j) >= 59)
                    {
                        quiet = 0;
                        end = j;
                    }
                    else if (++quiet >= 5)
                        break;
                }
                if (end - f < 4)
                    continue;
                found.Add(
                    new(
                        Math.Max(0, (f - .45) * SecondsPerFrame),
                        (end - f + 1) * SecondsPerFrame,
                        p + First,
                        weight
                    )
                );
                last = f;
            }
        }
        return found.OrderBy(n => n.Time).ToList();
    }

    internal static int EstimateTempo(IReadOnlyList<Detection> notes)
    {
        if (notes.Count < 3)
            return 90;
        var accents = new List<Detection>();
        foreach (var n in notes.Take(6000))
        {
            if (n.Strength < .285)
                continue;
            if (accents.Count > 0 && n.Time - accents[^1].Time < .07)
                accents[^1] = accents[^1] with { Strength = Math.Max(n.Strength, accents[^1].Strength) };
            else
                accents.Add(n);
        }
        if (accents.Count < 3)
            return 90;
        // Match onset distances to quarter, eighth and sixteenth divisions.
        // Use local intervals for rubato, plus a global phase term for steady tracks.
        double best = double.NegativeInfinity;
        int tempo = 90;
        Span<double> ranks = stackalloc double[211];
        for (int bpm = 50; bpm <= 210; bpm++)
        {
            double score = 0,
                beat = 60.0 / bpm;
            double quarterX = 0,
                quarterY = 0,
                eighthX = 0,
                eighthY = 0,
                sixteenthX = 0,
                sixteenthY = 0;
            for (int i = 0; i < accents.Count; i++)
            {
                var a = accents[i];
                var (sin, cos) = Math.SinCos(Math.Tau * a.Time / beat);
                quarterX += cos;
                quarterY += sin;
                double x = cos * cos - sin * sin,
                    y = 2 * sin * cos;
                eighthX += x;
                eighthY += y;
                sixteenthX += x * x - y * y;
                sixteenthY += 2 * x * y;
                for (int j = i + 1; j < Math.Min(accents.Count, i + 7); j++)
                {
                    double steps = (accents[j].Time - a.Time) / beat * 4;
                    int nearest = (int)Math.Round(steps);
                    if (nearest > 24)
                        break;
                    if (nearest < 1)
                        continue;
                    double emphasis =
                        nearest % 4 == 0 ? 1.25
                        : nearest % 2 == 0 ? .95
                        : .42;
                    double dist = (steps - nearest) * beat / 4;
                    score +=
                        a.Strength
                        * accents[j].Strength
                        * emphasis
                        * Math.Exp(-dist * dist / .0011)
                        / Math.Sqrt(j - i);
                }
            }
            static double Power(double x, double y) => Math.Sqrt(x * x + y * y);
            score +=
                .045 * Power(quarterX, quarterY)
                + .16 * Power(eighthX, eighthY)
                + .055 * Power(sixteenthX, sixteenthY);
            score /= 1 + .000075 * Math.Pow(bpm - 100, 2);
            ranks[bpm] = score;
            if (score > best)
            {
                best = score;
                tempo = bpm;
            }
        }
        // An arpeggio with regular eighths can make twice the pulse look
        // attractive. Only resolve an octave tie if the slower grid still
        // explains the strong attacks and the fast one has no subdivisions.
        if (tempo >= 136 && tempo % 2 == 0 && ranks[tempo / 2] >= best * .92 && accents.Count >= 16)
        {
            int onBeat = 0,
                strong = 0;
            double origin = accents[0].Time;
            foreach (var a in accents)
            {
                if (a.Strength < .48)
                    continue;
                strong++;
                double phase = (a.Time - origin) * tempo / 60;
                if (Math.Abs(phase - Math.Round(phase)) < .108)
                    onBeat++;
            }
            if (strong >= 12 && onBeat >= .85 * strong)
                return tempo / 2;
        }
        return tempo;
    }
}
