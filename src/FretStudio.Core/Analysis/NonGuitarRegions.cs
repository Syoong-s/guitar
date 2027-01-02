using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

// Separation is not an instrument detector. A resonator can be routed almost
// entirely to guitar, and a normalised pitch window can turn an inaudible
// drum residual into a confident note. Check the unnormalised mix as well.
internal sealed partial class NonGuitarRegions
{
    const int Rate = Transcriber.SampleRate,
        Blocks = 5,
        Hop = Rate / Blocks,
        MaxPickGap = 2 * Rate,
        MaxPickLength = 6 * Hop,
        Size = 4096;
    static readonly Radix2 Plan = new(Size);
    static readonly float[] Window = Enumerable
        .Range(0, Size)
        .Select(i => (float)(.5 - .5 * Math.Cos(Math.Tau * i / Size)))
        .ToArray();
    readonly List<(int Start, int End)> spans = [];
    readonly int sampleCount;
    internal bool Empty => spans.Count == 0;
    internal bool CoversRecording => spans.Count == 1 && spans[0] == (0, sampleCount);

    NonGuitarRegions(int samples) => sampleCount = samples;

    readonly record struct StringCue(
        bool Played,
        bool Picked = false,
        int Start = 0,
        int End = 0,
        int Pitch = 0,
        int BassDivisor = 0,
        bool Strong = false,
        bool Panned = false
    )
    {
        internal bool Clear => End > Start;
    }

    readonly record struct Slice(bool Background, bool Thump, bool Tail, StringCue Cue, int Octaves = 0)
    {
        internal static readonly Slice Quiet = new(false, false, true, default);
        internal bool Played => Cue.Played;
    }

    internal static NonGuitarRegions Find(
        GuitarStems audio,
        PluckMap pickup,
        PluckMap? shape,
        PluckMap? context,
        bool isolated,
        CancellationToken cancel,
        PluckMap? original = null,
        PluckMap? motion = null,
        PluckMap? sideShape = null
    )
    {
        int samples = audio.Preview.Samples;
        var result = new NonGuitarRegions(samples);
        if (samples < Hop * 6 || audio.Original.Count == 0)
            return result;
        var slices = new Slice[(samples + Hop - 1) / Hop];
        var carriers = isolated ? new int[slices.Length] : null;
        var x = new float[Size];
        var re = new float[Size];
        var im = new float[Size];
        for (int i = 0; i < slices.Length; ++i)
        {
            if ((i & 15) == 0)
                cancel.ThrowIfCancellationRequested();
            int pos = i * Hop;
            // Include the end of short final blocks without zero-padding
            // a sustained pitch into an apparent broadband transient.
            int from = Math.Min(pos, samples - Size);
            audio.Read(PitchView.Original, from, x);
            double mix = 0;
            for (int j = 0; j < Size; ++j)
            {
                mix += x[j] * x[j];
                re[Plan.Reverse[j]] = x[j] * Window[j];
            }
            if (mix < Size * 1e-9)
            {
                slices[i] = Slice.Quiet;
                continue;
            }
            Array.Clear(im);
            Plan.Transform(re, im);
            for (int j = 1; j < Size / 2; ++j)
                x[j] = re[j] * re[j] + im[j] * im[j];
            var mid = audio.CenterCheck?.CheckCenter(i, x) ?? default;
            var spectrum = Spectrum.Measure(x);
            double total = spectrum.Total;
            // At the start of a bass pulse its upper partials can lead
            // the fundamental. Recheck a short, ambiguous pick against
            // the next spectrum, without running a second transform.
            if (i > 0 && slices[i - 1].Cue is { BassDivisor: > 0 } prior)
            {
                var next = Partials.Measure(x, prior.Pitch);
                // Require the same lower octave and the same partials,
                // allowing 3 dB of decay in the upper components.
                if (
                    next.BassDivisor == prior.BassDivisor
                    && next.DominatedByBass(total)
                    && next.HasString(.5 * total)
                )
                    slices[i - 1] = slices[i - 1] with { Cue = default };
            }
            bool faint = isolated && QuietStem(audio.Preview, from, mix);
            // The first separation can send the attack into the effects
            // stem. Keep a confirmed short pick for the later blend.
            var cue = Evidence(x, total, i, spectrum.BassHeavy, pickup, shape, context);
            if (faint && !cue.Clear)
                cue = default;
            if (original != null && motion != null && (isolated || !cue.Strong))
            {
                // The separator or the mix context head can miss a pick
                // under a loud effect. Require two time-aligned votes on
                // the original and a strong harmonic series to restore it.
                var raw = Evidence(x, total, i, spectrum.BassHeavy, original, motion, null);
                cue = raw.Clear && raw.Strong ? raw : cue with { Strong = false };
            }
            // In a selected channel a bell can be a strong fundamental
            // and a single octave. Require more than that when the middle
            // channel also contains broad metallic ringing.
            if (mid.Bell && !cue.Clear && cue.Picked && spectrum.High > .1 * total && spectrum.Low < .08 * total)
            {
                var parts = Partials.Measure(x, cue.Pitch);
                if (Math.Max(parts.Third, parts.Fourth) < .003 * total)
                    cue = default;
            }
            if (audio.CenterCheck is { } stereo && !isolated && shape != null && original != null)
            {
                var wide = PannedPick(stereo, x, total, i, pickup, shape, original);
                if (wide.Clear)
                {
                    // A centered pulse just before the pick can sound
                    // like an earlier attack on the same low string.
                    int at = wide.Start / Hop;
                    if (
                        at > 0
                        && slices[at - 1].Cue is { BassDivisor: > 0 } early
                        && stereo.CenterBass(at, early.Pitch, early.BassDivisor)
                    )
                        slices[at - 1] = slices[at - 1] with { Cue = default };
                    if (at < i)
                        slices[at] = slices[at] with { Cue = wide };
                    else
                        cue = wide;
                }
            }
            bool sameBass =
                spectrum.Deep > .40 * total || spectrum.Low > .70 * total && spectrum.Line < .17 * total;
            bool thump = spectrum.Thump || mid.Thump && sameBass;
            bool background =
                spectrum.Rumble
                || spectrum.Bell
                || spectrum.BellOverBass(x)
                || spectrum.Bass
                || thump
                || mid.Bell
                || mid.Rumble
                || mid.Bass && sameBass;
            int octaves = audio.CenterCheck?.IndependentOctaves(i, x, total) ?? 0;
            slices[i] = new(background, thump, faint || spectrum.Tail || mid.Tail, cue, octaves);
            if (carriers != null && spectrum.Upper > .012 * total)
                carriers[i] = Carrier(x, total);
        }
        if (!isolated && audio.CenterCheck is { } selected && original != null && shape != null)
            result.ProtectEntries(selected, slices, pickup, shape, original, sideShape, cancel);
        bool hasEntries = result.picks.Count != 0;
        result.Group(slices);
        if (!result.Empty)
        {
            result.AlignEdges(audio, pickup, slices, cancel);
            if (isolated ? original != null && motion != null : shape != null)
                result.RememberPicks(slices);
            if (hasEntries && result.picks.Count > 1)
                result.picks.Sort((a, b) => a.Start.CompareTo(b.Start));
        }
        if (carriers != null && !result.CoversRecording)
            result.FindRinging(carriers);
        return result;
    }

    readonly record struct Spectrum(
        double Total,
        double Deep,
        double Low,
        double Concentration,
        double Bright,
        double High,
        double Upper,
        double PulsePeak,
        double Line,
        double LowerStrings,
        double Top
    )
    {
        // A sustained bass note has a few narrow peaks, unlike a motor
        // or a mechanical rumble with the same total low-frequency power.
        public bool BassHeavy => Low > .81 * Total && Bright < .10 * Total;
        public bool Rumble => BassHeavy && Concentration < .09 * Low * Low;
        public bool Bell => High > .18 * Total && Upper > .045 * Total && Top > .009 * Total && Low < .19 * Total;

        // A pulse and a bell can each dilute the other's share of total
        // power. Look for a sub-bass-dominated low band and a narrow line
        // above a sparse midrange. Require both effects to be audible.
        // Group still requires persistence and protects string attacks.
        public bool BellOverBass(float[] power)
        {
            if (Math.Min(Deep, High) <= .05 * Total || Deep <= .5 * Low)
                return false;
            double aboveBass = Total - Low;
            if (
                High > .32 * aboveBass
                && Upper > .10 * aboveBass
                && Top > .015 * aboveBass
                && Low + High > .72 * Total
                && Line < .14 * Total
            )
                return true;

            // A chime's strongest ring can fall in the guitar's top
            // octave. Look for a gap between treble and pulse. Preserve
            // a high fret with its own harmonics even if both heads miss.
            if (LowerStrings >= .12 * Total || Top <= .13 * High || Upper <= .05 * aboveBass)
                return false;
            int root = 800 * Size / Rate;
            for (int bin = root + 1; bin <= 1500 * Size / Rate; ++bin)
                if (power[bin] > power[root])
                    root = bin;
            if (power[root] < .03 * Total)
                return true;
            // Measure from the actual peak for bends and detuned guitars.
            for (int harmonic = 2; harmonic <= 3; ++harmonic)
            {
                int center = root * harmonic;
                int width = (int)Math.Ceiling(.01 * center);
                for (int bin = center - width; bin <= center + width; ++bin)
                    if (power[bin] >= .005 * Total)
                        return false;
            }
            return true;
        }

        public bool Bass => Deep > .46 * Total && Low > .83 * Total && Bright < .115 * Total && Line < .20 * Total;
        public bool Thump =>
            Deep > .55 * Total && PulsePeak < .49 * Deep && Low > .71 * Total && Bright < .13 * Total;
        public bool Tail => Line < .14 * Total || Top > .004 * Total || Deep > .16 * Total;

        public static Spectrum Measure(float[] x)
        {
            double total = 0,
                deep = 0,
                low = 0,
                concentration = 0,
                bright = 0,
                lowerStrings = 0,
                high = 0,
                upper = 0;
            float pulsePeak = 0,
                line = 0,
                top = 0;
            for (int j = 1; j < Size / 2; ++j)
            {
                float p = x[j];
                total += p;
                int hz = j * Rate / Size;
                if (hz is >= 20 and < 58)
                {
                    deep += p;
                    pulsePeak = Math.Max(pulsePeak, p);
                }
                if (hz < 250)
                {
                    low += p;
                    concentration += (double)p * p;
                }
                if (hz is >= 75 and < 1500)
                {
                    line = Math.Max(line, p);
                    if (hz < 800)
                        lowerStrings += p;
                }
                if (hz >= 360)
                    bright += p;
                if (hz >= 2100)
                {
                    high += p;
                    top = Math.Max(top, p);
                }
                if (hz >= 3900)
                    upper += p;
            }
            return new(total, deep, low, concentration, bright, high, upper, pulsePeak, line, lowerStrings, top);
        }
    }

    static bool QuietStem(GuitarPreview clip, int start, double mix)
    {
        double limit = mix * .003 * 2 * 32768 * 32768;
        for (int i = start; i < start + Size; )
        {
            int c = i / GuitarPreview.Chunk,
                j = i % GuitarPreview.Chunk;
            var l = clip.Left[c];
            var r = clip.Right[c];
            int end = Math.Min(l.Length, j + start + Size - i);
            i += end - j;
            for (; j < end; ++j)
            {
                limit -= (double)l[j] * l[j] + (double)r[j] * r[j];
                if (limit <= 0)
                    return false;
            }
        }
        return true;
    }

    readonly record struct Partials(
        double Root,
        double Second,
        double Third,
        double Fourth,
        double Sub,
        int BassDivisor
    )
    {
        public double Strongest => Math.Max(Second, Third);

        // A driven guitar can have almost no fundamental. Consecutive
        // upper partials imply the missing pitch even when the second
        // harmonic is much louder. A single octave is not sufficient.
        // Compare the two consecutive partials together to the bass
        // below them. A coincident kick can exceed either partial alone.
        public bool UpperSeries(double total) =>
            Math.Min(Second, Third) > .025 * total
            && Second + Third > .15 * total
            && Fourth > .012 * total
            && Sub < .50 * (Second + Third);

        public bool HasString(double total) =>
            Root >= .012 * total && Strongest >= .004 * total || UpperSeries(total);

        public bool DominatedByBass(double total) => Sub > .21 * total && Sub > 1.7 * Math.Max(Root, Strongest);

        public static Partials Measure(float[] power, int pitch)
        {
            double hz = Music.Guitar.Hertz(pitch);
            double bin = hz * Size / Rate;
            double Peak(double partial)
            {
                int k = (int)Math.Round(bin * partial);
                int width = Math.Max(1, (int)Math.Ceiling(.017 * k));
                double value = 0;
                for (int j = k - width; j <= k + width; ++j)
                    value = Math.Max(value, power[j]);
                return value;
            }
            double sub = 0;
            int bass = 0;
            for (int divisor = 2; divisor <= 4; divisor *= 2)
            {
                if (hz / divisor is < 20 or >= 65)
                    continue;
                double candidate = Peak(1.0 / divisor);
                if (candidate > sub)
                {
                    sub = candidate;
                    bass = divisor;
                }
            }
            return new(Peak(1), Peak(2), Peak(3), Peak(4), sub, bass);
        }
    }

    // A bright solo and a low sustained string can both cross the band
    // thresholds. Protect the actual pitch only when two independent heads
    // and a related partial agree. A lone sinusoid does not pass this test.
    static StringCue Evidence(
        float[] power,
        double total,
        int block,
        bool bassHeavy,
        PluckMap pickup,
        PluckMap? shape,
        PluckMap? context
    )
    {
        if (shape == null)
            return default;
        int first = block * (Hz / Blocks);
        for (int pitch = 40; pitch < 40 + Pitches; ++pitch)
        {
            int support = 0;
            for (int t = first; t < first + Hz / Blocks; ++t)
            {
                if (
                    shape.Read(t, pitch, Ring) >= .62f
                    && (
                        pickup.Read(t, pitch, Ring) >= .62f
                        || context != shape && context?.Read(t, pitch, Ring) >= .62f
                    )
                )
                    ++support;
            }
            if (support < 3)
                continue;
            // The second and fourth partials of a low pulse can generate
            // two apparently independent string votes. Neither is decisive
            // when the same sub-bass fundamental dominates the spectrum.
            var parts = Partials.Measure(power, pitch);
            // An attack vote on the octave of an equally loud bass
            // fundamental cannot establish an independent string. An
            // already corroborated pick needs the stronger veto above.
            if (
                parts.Sub > .08 * total && parts.Sub > .90 * Math.Max(parts.Root, parts.Strongest)
                || !parts.HasString(total)
            )
                continue;
            var (root, second, third, _, sub, bass) = parts;
            double harmonics = parts.Strongest;
            int review = sub > .003 * total && sub > .08 * root ? bass : 0;
            // Under a strong bass, require either one very clear harmonic
            // or two related partials. This protects a quieter guitar while
            // excluding the low hum that can fool both pitch estimators.
            if (
                bassHeavy
                && harmonics < .045 * total
                && (harmonics < .018 * total || Math.Min(second, third) < .005 * total)
            )
                continue;
            // One short pick may be bracketed by several seconds of
            // effects. Check that both onsets agree to within one frame
            // and both harmonics support the same string.
            bool strong = root + second + third > .18 * total && harmonics > .05 * total;
            // For a pick at the end of the preceding block most of its
            // energy is here. In that case use the actual 20 ms onset.
            for (int t = first - (strong ? 6 : 2); t < first + Hz / Blocks; ++t)
            {
                float attack = pickup.Read(t, pitch);
                if (attack < .88f || attack < pickup.Peak(t, pitch, -1, 1) || shape.Peak(t, pitch, -1, 1) < .78f)
                    continue;
                if (
                    (sub < .5 * root || parts.UpperSeries(total))
                    && root + second + third > .10 * total
                    && harmonics > .014 * total
                    && Math.Min(second, third) > .003 * total
                )
                {
                    // Sustain evidence can start a frame or two after
                    // the onset, particularly on a muted or distorted pick.
                    bool Held(int frame) =>
                        shape.Read(frame, pitch, Ring) >= .62f && pickup.Read(frame, pitch, Ring) >= .62f;
                    int ring = t;
                    while (ring < t + 2 && !Held(ring))
                        ring++;
                    int stop = ring;
                    while (stop < t + (strong ? 6 : 3) * (Hz / Blocks) && Held(stop))
                    {
                        if (
                            stop >= t + 5
                            && pickup.Read(stop, pitch) > .88f
                            && shape.Peak(stop, pitch, -1, 1) > .78f
                        )
                            break;
                        stop++;
                    }
                    if (stop >= ring + 3)
                        return new(true, true, t * (Rate / Hz), stop * (Rate / Hz), pitch, review, strong);
                }
                if (!bassHeavy)
                    return new(true, true, Pitch: pitch, BassDivisor: review);
            }
            return new(true);
        }
        return default;
    }

    // Insist on a run, not an individual cymbal, kick or palm mute. Track
    // decays on either side. A corroborated playing window breaks the run
    // even if there is still ringing or sub-bass under the guitar.
    void Group(Slice[] slices)
    {
        int n = slices.Length;
        var guard = new bool[n];
        for (int i = 0; i < n; ++i)
        {
            if (!slices[i].Played)
                continue;
            int live = 0;
            for (int j = Math.Max(0, i - 3); j <= Math.Min(n - 1, i + 3); ++j)
                if (slices[j].Played)
                    ++live;
            guard[i] =
                live >= 3
                || slices[i].Cue.Clear
                || i > 0 && slices[i - 1].Cue.Clear
                || slices[i].Cue.Picked && !slices[i].Background && live >= 2;
        }
        var seed = new bool[n];
        for (int i = 0; i < n; ++i)
        {
            if (!slices[i].Background || guard[i])
                continue;
            int dense = 0,
                pulses = 0;
            for (int j = i; j < Math.Min(n, i + 14) && !guard[j]; ++j)
            {
                if (j < i + 12 && slices[j].Background)
                    ++dense;
                if (slices[j].Thump)
                    ++pulses;
                if (slices[j].Background && (j < i + 12 && dense >= 8 || pulses >= 3))
                    Array.Fill(seed, true, i, j - i + 1);
            }
        }
        // A short pick splits a continuing background into two runs.
        // A run too short on its own can borrow confirmation across a
        // brief interruption. Do not propagate through a whole phrase
        // or use the newly inferred runs as seeds for further expansion.
        bool Nearby(int from, int direction)
        {
            int played = 0;
            for (int k = 1; k <= 12; ++k)
            {
                int j = from + direction * k;
                if ((uint)j >= n || guard[j] && ++played > 3)
                    break;
                if (seed[j])
                    return true;
            }
            return false;
        }
        // Only bridge two confirmed runs. Without that second anchor a
        // weak string following the background would lose its attack.
        bool ContinuousTail(int start, int end)
        {
            if (end - start > 2 * Blocks)
                return false;
            for (int i = start; i < end; ++i)
                if (guard[i] || slices[i].Cue.Picked || !slices[i].Tail)
                    return false;
            return true;
        }
        // A clip can begin just before a real pick. With no earlier
        // history, require repeated pulses and uninterrupted decay up
        // to the independently confirmed attack.
        bool LeadingPulses(int end)
        {
            if (end >= n || !slices[end].Cue.Clear)
                return false;
            int count = 0;
            for (int i = 0; i < end; ++i)
            {
                if (!slices[i].Tail || slices[i].Cue.Picked)
                    return false;
                if (slices[i].Thump)
                    ++count;
            }
            return count >= 2;
        }
        int first = -1,
            last = -1,
            evidence = 0,
            missing = 0;
        bool confirmed = false;
        for (int i = 0; i <= n; ++i)
        {
            if (i < n && !guard[i])
            {
                if (first < 0)
                    first = i;
                if (slices[i].Background || seed[i])
                {
                    last = i;
                    ++evidence;
                    missing = 0;
                    confirmed |= seed[i];
                }
                else
                    ++missing;
                if (missing <= 12)
                    continue;
            }
            if (
                confirmed
                || evidence >= 3
                    && last - first < 20
                    && (Nearby(first, -1) || Nearby(last, 1) || first == 0 && LeadingPulses(i))
            )
            {
                // Before an effect, an unrecognised tail can still be the
                // previous string dying away. Locate the change from the
                // first background block if the preceding phrase was live.
                bool fromMusic = first > 0 && guard[first - 1];
                while (
                    first < last
                    && !slices[first].Background
                    && (fromMusic || !slices[first].Tail || slices[first].Played)
                )
                    first++;
                int end = last + 1;
                while (end < i && slices[end].Tail && !slices[end].Played)
                    end++;
                int stop = Math.Min(sampleCount, end * Hop);
                if (spans.Count > 0 && ContinuousTail(spans[^1].End / Hop, first))
                    spans[^1] = (spans[^1].Start, stop);
                else
                    spans.Add((first * Hop, stop));
            }
            first = last = -1;
            evidence = missing = 0;
            confirmed = false;
        }
    }

    // The scene detector runs at 5 Hz. A pick in the last fraction of a
    // window should survive in full, even after splicing or resampling.
    // Measure the change on the original, before the separator's pre-echo.
    void AlignEdges(GuitarStems audio, PluckMap pickup, Slice[] slices, CancellationToken cancel)
    {
        const int side = Rate / 25;
        var wave = new float[2 * (Hop + side) + 1];
        var energy = new double[wave.Length];
        var changes = new double[wave.Length];
        int Refine(int edge, bool rising)
        {
            int from = edge - Hop - side;
            if (from < 0 || from + wave.Length > sampleCount)
                return edge;
            audio.Read(PitchView.Original, from, wave);
            for (int i = 1; i < wave.Length; ++i)
            {
                double delta = wave[i] - wave[i - 1];
                energy[i] = energy[i - 1] + wave[i] * wave[i];
                changes[i] = changes[i - 1] + delta * delta;
            }
            double best = rising ? 12 : 8;
            int point = edge;
            for (int i = side; i < wave.Length - side; ++i)
            {
                double a = energy[i] - energy[i - side] + 1e-6;
                double b = energy[i + side] - energy[i] + 1e-6;
                double da = changes[i] - changes[i - side] + 1e-6;
                double db = changes[i + side] - changes[i] + 1e-6;
                double ratio = (b + 12 * db) / (a + 12 * da);
                // A chime can replace a guitar with almost no change in
                // level. In that case the spectral balance changes abruptly.
                if (!rising)
                    ratio = Math.Max(1 / ratio, db * a / (da * b));
                if (ratio > best)
                {
                    point = from + i + 1;
                    best = ratio;
                }
            }
            if (Math.Abs(point - edge) < Rate / 250)
                return edge;
            if (!rising)
                return point - Rate / 500;
            int frame = (int)Math.Round(point * (double)Hz / Rate);
            for (int pitch = 40; pitch < 40 + Pitches; ++pitch)
                if (pickup.Peak(frame, pitch, -2, 2) > .68f)
                    return point;
            return edge;
        }
        int previous = 0;
        for (int i = 0; i < spans.Count; ++i)
        {
            cancel.ThrowIfCancellationRequested();
            var (start, end) = spans[i];
            int a = Refine(start, false),
                b = Refine(end, true);
            // The loudest change can follow a distorted pick by a few
            // milliseconds. A supported attack in either adjacent block
            // should survive quantization to the 20 ms network grid.
            if (audio.CenterCheck != null && b > end)
                for (int j = end / Hop; j < slices.Length && j <= end / Hop + 1; ++j)
                {
                    var cue = slices[j].Cue;
                    if (cue.Clear && cue.Start >= end && b > cue.Start && b - cue.Start <= 2 * (Rate / Hz))
                        b = cue.Start;
                }
            // Both local searches may lock on to the same transient.
            // For a single short pick, trust the corroborated 20 ms
            // interval over the 200 ms acoustic block. Never invert a gap.
            if (i > 0 && start - previous <= MaxPickGap)
            {
                var prior = spans[i - 1];
                var pick = slices[previous / Hop].Cue;
                // A ringing tail can delay the next background block.
                // In a wider gap only trust a verified pick in the mix.
                bool brief = start - previous <= 3 * Hop;
                if (pick.Clear && (brief || pick.Strong))
                {
                    prior.End = Math.Clamp(prior.End, pick.Start - Rate / Hz, pick.Start);
                    // A panned pick also has a measured stereo envelope.
                    // Honour that sustain without bridging the subsequent
                    // background region or shifting the next pick.
                    int limit = pick.Panned ? b - Hop : start + Hop;
                    a = Math.Max(a, Math.Min(pick.End, limit));
                    // After a short, wide pick the continuing pulse can
                    // take a few blocks to dominate again. A tail with
                    // no string evidence should not become a new attack.
                    if (pick.Panned && start - pick.End is >= Hop and <= 3 * Hop)
                    {
                        int j = (pick.End + Hop - 1) / Hop;
                        while (j * Hop < start && slices[j].Tail && !slices[j].Played)
                            ++j;
                        if (j * Hop == start)
                            a = pick.End + Rate / Hz;
                    }
                }
                else if (brief && a - prior.End < Hop / 2)
                {
                    prior.End = previous;
                    a = start;
                }
                spans[i - 1] = prior;
            }
            spans[i] = (a, b);
            previous = end;
        }
    }

    // A network time stamp is the centre of a 20 ms cell. Keep an onset
    // on the first grid point straddling the return of the guitar.
    int NoteEnd(int end) => end == sampleCount ? end : end - Rate / Hz;

    internal bool Rejects(double time)
    {
        int sample = (int)Math.Round(time * Rate);
        foreach (var (start, end) in spans)
        {
            if (sample < start)
                return false;
            if (sample < NoteEnd(end))
                return true;
        }
        return false;
    }

    internal void Filter(List<Detection> notes)
    {
        if (Empty)
            return;
        int keep = 0;
        for (int i = 0; i < notes.Count; ++i)
        {
            var note = notes[i];
            foreach (var (start, end) in spans)
            {
                double boundary = start / (double)Rate;
                if (note.Time + note.Duration <= boundary)
                    break;
                if (note.Time >= NoteEnd(end) / (double)Rate)
                    continue;
                double length = boundary - note.Time;
                note = length > 0 ? StringReview.TrimAt(note, length) with { Ring = null } : default;
                break;
            }
            if (note.Duration > 0)
                notes[keep++] = note;
        }
        notes.RemoveRange(keep, notes.Count - keep);
    }

    // Keep the native time axis. Only touch the guitar bus and the stored
    // lead. Rhythm is their sample-by-sample difference, not a third copy.
    internal void Suppress(GuitarPreview clip)
    {
        const int fade = Rate / 250;
        foreach (var (start, end) in spans)
        {
            for (int i = Math.Max(0, start - fade); i < Math.Min(clip.Samples, end + fade); )
            {
                int chunk = i / GuitarPreview.Chunk,
                    offset = i % GuitarPreview.Chunk;
                var l = clip.Left[chunk];
                var r = clip.Right[chunk];
                int count = Math.Min(l.Length - offset, end + fade - i);
                if (i >= start && i < end)
                {
                    count = Math.Min(count, end - i);
                    Array.Clear(l, offset, count);
                    Array.Clear(r, offset, count);
                }
                else
                {
                    if (i < start)
                        count = Math.Min(count, start - i);
                    for (int j = 0; j < count; ++j)
                    {
                        double d = Math.Max(start - i - j, i + j - end);
                        double gain = .5 - .5 * Math.Cos(Math.PI * d / fade);
                        l[offset + j] = (short)Math.Round(l[offset + j] * gain);
                        if (l != r)
                            r[offset + j] = (short)Math.Round(r[offset + j] * gain);
                    }
                }
                i += count;
            }
        }
    }
}
