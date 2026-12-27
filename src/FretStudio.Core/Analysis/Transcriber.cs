using FretStudio.Music;

namespace FretStudio.Analysis;

public readonly record struct Detection(double Time, double Duration, int Pitch, double Strength);

public sealed record Candidate(string Label, string Description, Score Score, int Fit);

public sealed record AnalysisResult(List<Detection> Detections, int Tempo, double Duration)
{
    public bool Stereo { get; init; }
    double Threshold => Math.Clamp(Detections.Max(n => n.Strength) * .62, .28, .56);
    public double Origin => Detections.Count == 0 ? 0 : FirstStrong(Threshold);

    double FirstStrong(double floor) => Detections.FirstOrDefault(d => d.Strength >= floor, Detections[0]).Time;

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

    public Candidate[] Arrange(string title, int bpm, int beats, int unit, CancellationToken cancel = default)
    {
        if (bpm is < 30 or > 260 || beats is < 1 or > 12 || unit is not (4 or 8) || beats * 16 / unit > 32)
            throw new ArgumentException("请检查速度和拍号。");
        if (Detections.Count == 0)
            throw new InvalidDataException("没有识别到吉他音域内的音符。请尝试更清晰的独奏录音。");
        int size = beats * 16 / unit;
        double grid = 15.0 / bpm;
        double floor = Threshold;
        double origin = FirstStrong(floor);
        List<Attack> attacks = [];
        double onset = -1;
        foreach (var d in Detections)
        {
            cancel.ThrowIfCancellationRequested();
            if (d.Time < origin - .055)
                continue;
            if (d.Time - onset > Math.Min(.066, grid * .52))
                onset = d.Time;
            int step = (int)Math.Max(0, Math.Round((onset - origin) / grid));
            if (step >= Score.MaxBars * size)
                throw new InvalidDataException("量化后超过 2048 小节，请降低速度或截取一段再试。");
            attacks.Add(
                new(
                    step,
                    Math.Max(1, (int)Math.Round(d.Duration / grid)),
                    d.Pitch,
                    (int)Math.Clamp(60 + d.Strength * 53, 42, 116),
                    d.Strength
                )
            );
        }
        var all = attacks
            .GroupBy(a => a.Step)
            .SelectMany(g => g.OrderByDescending(n => n.Strength).DistinctBy(n => n.Pitch).Take(6))
            .ToArray();
        var balanced = all.Where(a => a.Strength >= floor).ToArray();
        if (balanced.Length == 0)
            balanced = [all.MaxBy(a => a.Strength)];
        var melody = balanced.GroupBy(n => n.Step).Select(g => g.MaxBy(a => a.Strength + (a.Pitch - 55) * .014));
        var reference = all.ToDictionary(a => (a.Step, a.Pitch));
        List<Candidate> result = [];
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
        void Add(string label, string detail, IEnumerable<Attack> input, int position)
        {
            cancel.ThrowIfCancellationRequested();
            var score = new Score
            {
                Title = title,
                Artist = "音频识谱",
                Category = label,
                Bpm = bpm,
                Artwork = 5,
                Numerator = beats,
                Denominator = unit,
                Bars = Fingering.Arrange(input, size, 0, position, cancel: cancel, fillGaps: true),
            };
            score.Validate();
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
        Add("均衡指弹", "保留较清晰的和声与低音，自动选择把位", balanced, position);
        Add("完整和声", "保留更多轻音和同时发声的音符", all, position);
        Add("主旋律", "每个起音选一个突出音，适合跟练", melody, position);
        if (position > 2)
            Add("低把位", "偏好空弦与低品位，适合入门", balanced, 1);
        if (position < 4 || position > 7)
            Add("中把位", "偏好第 5 品附近的同音指法", balanced, 5);
        if (position < 8)
            Add("高把位", "偏好第 10 品附近的同音指法", balanced, 10);
        if (result.Count == 0)
            throw new InvalidDataException("没有可演奏的音符，请尝试清晰的吉他独奏。");
        return result.OrderByDescending(r => r.Fit).ToArray();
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
        if (secondsHint > MaxSeconds + .25)
            throw new InvalidDataException("单次支持 20 分钟以内的音频，请分段导入。");
        var model = new PitchNetwork();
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
                progress?.Report((int)Math.Clamp(95.0 * samples / (SampleRate * secondsHint), 0, 95));
            if (count < Valid)
                break;
            window.AsSpan(advance).CopyTo(window);
            start = window.Length - advance;
        }

        var events = Decode(frames, written, cancel);
        if (events.Count == 0)
            throw new InvalidDataException("未检测到清晰音高。请检查音量或换用吉他独奏片段。");
        int bpm = EstimateTempo(events);
        progress?.Report(100);
        return new(events, bpm, (double)samples / SampleRate);
    }

    static List<Detection> Decode(List<byte[]> frames, int count, CancellationToken cancel)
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
                if (attack < 87 || attack < Value(f - 1, 1) || attack <= Value(f + 1, 1) || f - last < 8)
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
                if (!local || amp < 60 || f + 3 >= count)
                    continue;
                int sum = 0,
                    end = f;
                for (int j = f; j < f + 12; j++)
                    sum += Value(j);
                if (sum < 510)
                    continue;
                int rise = Math.Clamp(amp - Math.Min(Value(f - 5), Value(f - 3)), 0, 255);
                double weight = (attack * .49 + amp * .18 + sum / 12.0 * .08 + rise * .25) / 255;
                // A ringing note may receive a second onset when a neighbour is
                // plucked. Suppress those peaks if there is no new energy.
                if (rise < 32 && Value(f - 4) > 92 && attack < 197)
                    weight *= .68;
                if (weight < .305)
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
            if (score > best)
            {
                best = score;
                tempo = bpm;
            }
        }
        return tempo;
    }
}
