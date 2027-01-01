using FretStudio.Audio;
using FretStudio.Music;

namespace FretStudio.Analysis;

// Check the notes that can actually sound *after* quantization, fingering,
// early releases and fret changes. Reuse the review FFT but never retain
// its full working set or create a note solely from a spectral discrepancy.
internal sealed class PerformanceReview : IStringSpectrum
{
    const int Rate = PluckMap.Hz / 2,
        Peaks = IStringSpectrum.Capacity,
        ReviewCount = 8,
        Unit = 8192;

    readonly record struct Partial(ushort QuarterHz, ushort Level, sbyte Pan, byte Side);

    readonly Partial[] peaks;
    readonly byte[] texture;
    readonly QuietPicks? quiet;
    internal Dictionary<(int Frame, int Pitch), float[]>? Shared { get; init; }

    public int Frames => peaks.Length / Peaks;
    public float Reference => 1;

    public ReadOnlySpan<byte> Noise(int frame) =>
        texture.AsSpan(Math.Min(frame, Frames - 1) * PlayedTone.Bands, PlayedTone.Bands);

    public ReadOnlySpan<PartialSpectrum.Peak> Read(int frame, Span<PartialSpectrum.Peak> buffer)
    {
        int count = 0;
        foreach (var peak in peaks.AsSpan(frame * Peaks, Peaks))
        {
            if (peak.Level == 0)
                break;
            buffer[count++] = new(peak.QuarterHz * .25f, peak.Level / (float)Unit, peak.Pan, peak.Side);
        }
        return buffer[..count];
    }

    internal PerformanceReview(PartialSpectrum spectrum, CancellationToken cancel, QuietPicks? quiet = null)
    {
        this.quiet = quiet;
        peaks = new Partial[Peaks * spectrum.Frames];
        texture = new byte[spectrum.Frames * PlayedTone.Bands];
        double scale = Unit / spectrum.Reference;
        for (int t = 0; t < spectrum.Frames; t++)
        {
            if ((t & 255) == 0)
                cancel.ThrowIfCancellationRequested();
            spectrum.Noise(t).CopyTo(texture.AsSpan(t * PlayedTone.Bands));
            var strongest = peaks.AsSpan(Peaks * t, Peaks);
            foreach (var peak in spectrum.At(t))
            {
                int v = (int)Math.Min(ushort.MaxValue, peak.Level * scale);
                if (v <= strongest[^1].Level || peak.Hz < 65)
                    continue;
                int i = Peaks - 1;
                while (i > 0 && strongest[i - 1].Level < v)
                {
                    strongest[i] = strongest[i - 1];
                    i--;
                }
                strongest[i] = new((ushort)Math.Round(4 * peak.Hz), (ushort)v, peak.Pan, peak.Side);
            }
        }
    }

    // The first pass shares a spectral peak among *all* candidate notes.
    // After a fingering change, an omitted octave or a damped string must
    // no longer consume some of another string's power. Fit only the notes
    // that the player will actually sound. Never add notes, move an onset,
    // or change the fret, pitch trajectory or duration in this pass.
    HashSet<(int Frame, int Pitch)>? Balance(
        Score score,
        PerformanceMap map,
        double origin,
        CancellationToken cancel
    )
    {
        List<Detection> played = new(map.Notes.Length);
        foreach (var n in map.Notes)
            played.Add(
                new(origin + map.Elapsed(0, n.Start), n.Seconds, n.Pitch, 1)
                {
                    Cents = n.Cents,
                    Velocity = n.Velocity,
                }
            );
        HarmonicFit.Apply(played, this, cancel, Shared);
        var used = quiet?.Balance(played, this, cancel);
        int size = score.BarSize;
        for (int i = 0; i < played.Count; i++)
        {
            var d = played[i];
            if (d.Harmonics == null)
                continue;
            var n = map.Notes[i];
            var hit = score.Bars[n.Written / size].At(n.Written % size);
            if (hit?.Performance is not { } voices)
                continue;
            for (int j = 0; j < voices.Length; j++)
                if (voices[j].String == n.String)
                {
                    voices[j] = voices[j] with
                    {
                        Velocity = d.Velocity,
                        Expression = d.Expression,
                        Harmonics = d.Harmonics,
                        Pan = d.Pan,
                        Spread = d.Spread,
                    };
                    break;
                }
        }
        return used;
    }

    static bool Explained(double hz, ReadOnlySpan<double> fundamentals)
    {
        foreach (double frequency in fundamentals)
        {
            int k = (int)Math.Round(hz / frequency);
            if (k is < 1 or > PlayedTone.Partials)
                continue;
            double expected = k * frequency * (1 + .000012 * (k * k - 1));
            if (Math.Abs(hz - expected) < Math.Min(7 + hz * .02, frequency * .4))
                return true;
        }
        return false;
    }

    internal void Annotate(Score score, double origin, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (Frames == 0 || PerformanceMap.Build(score) is not { } map)
            return;
        var recovered = score.HasTone ? Balance(score, map, origin, cancel) : null;
        int size = score.BarSize;
        var worst = new (double Loss, int Frame, bool Gap)[score.Bars.Count];
        var strings = new PerformanceMap.Note[7];
        Span<double> starts = stackalloc double[7],
            freqs = stackalloc double[6];
        int next = 0,
            bar = 0,
            run = 0;
        double first = 0,
            second = 0;
        for (int t = Math.Max(0, (int)Math.Ceiling(origin * Rate)); t * 2 < Frames; t++)
        {
            if ((t & 255) == 0)
                cancel.ThrowIfCancellationRequested();
            double time = (double)t / Rate - origin;
            while (time >= map.Elapsed(0, (bar + 1) * size))
                if (++bar >= worst.Length)
                    break;
            if (bar == worst.Length)
                break;
            while (next < map.Notes.Length && map.Elapsed(0, map.Notes[next].Start) <= time)
            {
                var n = map.Notes[next++];
                strings[n.String] = n;
                starts[n.String] = map.Elapsed(0, n.Start);
            }
            int count = 0;
            for (int s = 1; s <= 6; s++)
            {
                ref var note = ref strings[s];
                if (note.Seconds <= 0)
                    continue;
                double delta = time - starts[s];
                if (delta >= note.Seconds)
                    continue;
                double cents = 0;
                if (note.Cents is { Length: >= 2 } c)
                {
                    double p = delta / note.Seconds * (c.Length - 1);
                    int j = Math.Min((int)p, c.Length - 2);
                    cents = c[j] + (p - j) * (c[j + 1] - c[j]);
                }
                freqs[count++] = 440 * Math.Pow(2, (note.Pitch - 69 + cents / 100) / 12);
            }
            double total = 0,
                missing = 0;
            foreach (var peak in peaks.AsSpan(t * 2 * Peaks, ReviewCount))
            {
                if (peak.Level < Unit * .04)
                    break;
                double a = (double)peak.Level / Unit;
                total += a * a;
                if (!Explained(peak.QuarterHz * .25, freqs[..count]))
                    missing += a * a;
            }
            // A brief pick noise, leakage during a rest or the tail of a
            // delay should not by itself mark an entire measure for review.
            if (missing < .075 || missing < .38 * total)
            {
                run = 0;
                continue;
            }
            double value = missing / total * Math.Sqrt(Math.Min(total, 3));
            double loss = first + second + value;
            if (++run >= 3 && loss > worst[bar].Loss)
                worst[bar] = (loss, t, count == 0);
            first = second;
            second = value;
        }
        if (recovered != null || Shared != null)
        {
            int last = -10;
            foreach (var note in map.Notes)
            {
                int tick = (int)Math.Round((origin + map.Elapsed(0, note.Start)) * PluckMap.Hz);
                bool unison = Shared?.ContainsKey((tick, note.Pitch)) == true;
                if (!unison && recovered?.Contains((tick, note.Pitch)) != true)
                    continue;
                int index = note.Written / size;
                if (index - last > 1 && string.IsNullOrWhiteSpace(score.Bars[index].Note))
                {
                    worst[index] = default;
                    var reason = unison ? "两把琴同音起奏，已估算主音力度" : "分离轨过弱，已按原音估算力度";
                    score.Bars[index].Note = $"待核对 · {Guitar.Clock((double)tick / PluckMap.Hz)} 附近{reason}";
                }
                last = index;
            }
        }
        int limit = Math.Min(12, (worst.Length + 17) / 18);
        foreach (
            int i in Enumerable
                .Range(0, worst.Length)
                .Where(i => worst[i].Loss > 0 && string.IsNullOrWhiteSpace(score.Bars[i].Note))
                .OrderByDescending(i => worst[i].Loss)
                .Take(limit)
        )
        {
            var (_, frame, gap) = worst[i];
            var detail = gap ? "谱面休止，录音仍有强音" : "有强音未对应，复听延音或和声";
            score.Bars[i].Note = $"待核对 · {Guitar.Clock((double)frame / Rate)} 附近{detail}";
        }
    }
}
