namespace FretStudio.Analysis;

// Split only the guitar recording that is actually heard at review time.
// No synthesized notes or instruments from the full mix enter either stem.
internal sealed class PartSeparator
{
    const int Size = 2048,
        Middle = Size / 2,
        Hop = Transcriber.SampleRate / PluckMap.Hz;
    const int Radius = 75,
        Capacity = 2 * Radius + 1;
    static readonly Radix2 Plan = new(Size);
    static readonly float[] Window = Enumerable
        .Range(0, Size)
        .Select(i => (float)(.5 - .5 * Math.Cos(Math.Tau * i / Size)))
        .ToArray();
    static readonly float[] Synthesis = DualWindow();
    static readonly (int Index, float Weight)[] Grid = Enumerable
        .Range(0, Middle + 1)
        .Select(i =>
        {
            double frequency = Math.Max(1, i) * (double)Transcriber.SampleRate / Size;
            double index = Math.Clamp(
                3 * (69 - 28 + 12 * Math.Log2(frequency / 440)),
                0,
                PickupFeatures.Bins - 1.001
            );
            return ((int)index, (float)(index - (int)index));
        })
        .ToArray();

    static float[] DualWindow()
    {
        var sums = new float[Hop];
        for (int j = 0; j < Size; j++)
            sums[j % Hop] += Window[j] * Window[j];
        return Window.Select((x, j) => x / (Size * sums[j % Hop])).ToArray();
    }

    sealed class Frame
    {
        internal readonly float[] Real = new float[Size],
            Imag = new float[Size];
        internal readonly float[] Mask = new float[Middle + 1];
        internal readonly byte[] Pan = new byte[Middle + 1];
        internal readonly StereoProfile.Bucket[] Histogram = new StereoProfile.Bucket[StereoProfile.Buckets];

        internal void Analyze(int frame, PartEvidence parts, float w, StereoFocus? scan)
        {
            Plan.Transform(Real, Imag);
            var stage = parts.Stage.Mask(frame);
            var only = (parts.Isolated ?? parts.Stage).Mask(frame);
            Array.Clear(Histogram);
            for (int j = 0; j <= Middle; j++)
            {
                var (k, t) = Grid[j];
                float a = stage[k] + t * (stage[k + 1] - stage[k]);
                float b = only[k] + t * (only[k + 1] - only[k]);
                float p = (.8f * a + .2f * b) / 255;
                p = Mask[j] = p * w / (1 - p + p * w);
                int mirror = (Size - j) & (Size - 1);
                float l = Real[j] + Real[mirror],
                    li = Imag[j] - Imag[mirror],
                    r = Imag[j] + Imag[mirror],
                    ri = Real[mirror] - Real[j];
                float x = l * l + li * li,
                    y = r * r + ri * ri;
                float right = MathF.Sqrt(y),
                    left = MathF.Sqrt(x),
                    total = left + right;
                // Estimate fixed positions only inside the guitar band,
                // during the sparse spatial pass (roughly 75 to 5250 Hz).
                if (scan != null && j is >= 7 and < 488)
                    scan.Include(left, right, l * r + li * ri, p);
                byte index = (byte)MathF.Round((StereoProfile.Buckets - 1) * right / (total + 1e-9f));
                Pan[j] = index;
                ref var bin = ref Histogram[index];
                bin.Lead += total * p * p;
                bin.Rhythm += total * (1 - p) * (1 - p);
                float factor = total / (x + y + 1e-8f);
                bin.Left += x * factor;
                bin.Right += y * factor;
                bin.Cross += (l * r + li * ri) * factor;
            }
        }

        // For nearby sources a soft mask can leave a quieter copy of
        // the same waveform on both tracks. Transfer part of the common
        // component only. Preserve orthogonal, opposing and evenly split
        // energy, and keep at least 62% of the weaker projection.
        static float Redistribution(float total, float lead, float dot, float strength)
        {
            float shared = dot - lead; // dot(lead, mixture - lead)
            if (total < 1e-8f || shared <= 0)
                return 0;
            float rhythm = total + lead - 2 * dot;
            float match = Math.Min(1, shared / MathF.Sqrt(Math.Max(1e-14f, lead * rhythm)));
            float p = Math.Clamp(dot / total, 0, 1);
            float shift = 1.4f * (match * match * strength) * p * (1 - p) * (2 * p - 1);
            return Math.Clamp(shift, -.38f * p, .38f * (1 - p));
        }

        internal void Filter(
            StereoProfile profile,
            float[] real,
            float[] imag,
            StageDirection.Pair axes,
            bool playback
        )
        {
            var project = new StereoFocus.Projection(axes);
            float distance = profile.Distance;
            float close = playback && axes.Trust < .01f ? Math.Clamp((.48f - distance) * 5, 0, 1) : 0;
            float wide = playback ? .42f * Math.Clamp((distance - .47f) * 7, 0, 1) : 0;
            // Unpack two real spectra and repack their filtered complex
            // conjugate in bit-reversed order for one shared inverse FFT.
            for (int j = 0; j <= Middle; j++)
            {
                int m = (Size - j) & (Size - 1);
                float l = (Real[j] + Real[m]) * .5f,
                    li = (Imag[j] - Imag[m]) * .5f,
                    r = (Imag[j] + Imag[m]) * .5f,
                    ri = (Real[m] - Real[j]) * .5f;
                var (aa, ab, ba, bb) = profile.Matrix(Mask[j], Pan[j], wide);
                float u = aa * l + ab * r,
                    ui = aa * li + ab * ri;
                float v = ba * l + bb * r,
                    vi = ba * li + bb * ri;
                if (axes.Trust > 0)
                    project.Apply(l, li, r, ri, ref u, ref ui, ref v, ref vi);
                if (close > 0)
                {
                    float d = Redistribution(
                        l * l + li * li + r * r + ri * ri,
                        u * u + ui * ui + v * v + vi * vi,
                        l * u + li * ui + r * v + ri * vi,
                        close
                    );
                    u += d * l;
                    ui += d * li;
                    v += d * r;
                    vi += d * ri;
                }
                int low = Plan.Reverse[j],
                    high = Plan.Reverse[m];
                real[low] = u - vi;
                imag[low] = -ui - v;
                real[high] = u + vi;
                imag[high] = ui - v;
            }
            Plan.Transform(real, imag);
        }
    }

    readonly float[] samples = new float[2 * Size],
        re = new float[Size],
        im = new float[Size];
    readonly float[] left = new float[Size],
        right = new float[Size];

    static short Quantize(float value, short source)
    {
        // Reserve enough headroom for the integer residual too. The two
        // exported 16-bit files then sum exactly, even at full scale.
        int lower = Math.Max(short.MinValue, source - short.MaxValue);
        int upper = Math.Min(short.MaxValue, source - short.MinValue);
        return (short)Math.Clamp((int)MathF.Round(value * 32768), lower, upper);
    }

    // Measure the side of the new energy rather than the loudest
    // sustained tone. Reuse the separator's stereo FFT ring.
    static void Measure(PickDirection image, Frame[] ring, int t, int frames, int pitch)
    {
        float frequency = 440f * MathF.Pow(2, (pitch - 69) / 12f) * Size / Transcriber.SampleRate;
        Span<float> sums = stackalloc float[161];
        sums.Clear();
        float mass = 0;
        for (int h = 1; h <= 14; h++)
        {
            int center = (int)MathF.Round(h * frequency);
            if (center >= Middle - 1)
                break;
            float past = 0;
            for (int k = Math.Max(-5, -t - 2); k <= Math.Min(4, frames + 1 - t); k++)
            {
                var row = ring[(t + k + 2) % ring.Length];
                float left = 0,
                    right = 0,
                    phase = 0,
                    high = 0;
                int place = 0;
                for (int j = center - 1; j <= center + 1; j++)
                {
                    float l = row.Real[j] + row.Real[Size - j],
                        li = row.Imag[j] - row.Imag[Size - j];
                    float r = row.Imag[j] + row.Imag[Size - j],
                        ri = row.Real[Size - j] - row.Real[j];
                    float a = MathF.Sqrt(l * l + li * li),
                        b = MathF.Sqrt(r * r + ri * ri);
                    if (a + b <= high)
                        continue;
                    high = a + b;
                    left = a;
                    right = b;
                    phase = li * r - l * ri;
                    place = j;
                }
                if (k < 0)
                {
                    past += high * high;
                    continue;
                }
                if (high < 1e-5f)
                    continue;
                if (place != center)
                {
                    int j = place + place - center;
                    float l = row.Real[j] + row.Real[Size - j],
                        li = row.Imag[j] - row.Imag[Size - j];
                    float r = row.Imag[j] + row.Imag[Size - j],
                        ri = row.Real[Size - j] - row.Real[j];
                    if (MathF.Sqrt(l * l + li * li) + MathF.Sqrt(r * r + ri * ri) > high)
                        continue;
                }
                float prior = MathF.Sqrt(.2f * past);
                if (high <= prior)
                    continue;
                float d = 40f * phase / (high * high);
                float w = (1 - prior / high) * MathF.Sqrt(high) / (1 + d * d) / (1 + .022f * h);
                int id = Math.Clamp(80 + (int)MathF.Round(150 * (right - left) / high), 0, 160);
                sums[id] += w;
                mass += w;
            }
        }
        if (mass < .05f)
        {
            image.Mark(0, 0);
            return;
        }
        float acc = sums[0];
        int m = 0;
        while (acc < mass * .5f && m < 160)
            acc += sums[++m];
        float close = 0;
        for (int j = Math.Max(0, m - 8); j <= Math.Min(160, m + 8); j++)
            close += sums[j];
        image.Mark((m - 80) / 150f, Math.Min(1, close / mass * 1.58f));
    }

    internal StageDirection? Direction { get; private set; }
    internal HarmonyLine? Harmony { get; private set; }
    internal SoloLine? Solo { get; private set; }

    internal static bool Overdub(
        GuitarPreview source,
        PartEvidence parts,
        IReadOnlyList<Detection> hits,
        CancellationToken cancel,
        out HarmonyLine? harmony
    )
    {
        PartialSpectrum? signal = null;
        PartialSpectrum Spectrum() => signal ??= new PartialSpectrum(source, cancel);
        harmony = HarmonyLine.Probe(parts, Spectrum, cancel);
        return harmony != null || SoloLine.OverChords(parts, hits, Spectrum, cancel);
    }

    // Two close sources can have too little stereo energy to justify
    // a full pitch-by-pitch panning model. Skip the direction scan for
    // mono material even in that case.
    static bool HasStereo(GuitarPreview source)
    {
        double energy = 0,
            side = 0;
        for (int i = 0; i < source.Left.Count; i++)
        {
            var a = source.Left[i];
            var b = source.Right[i];
            for (int j = 0; j < a.Length; j += 47)
            {
                double l = a[j],
                    r = b[j];
                energy += l * l + r * r;
                side += (l - r) * (l - r);
            }
        }
        return side > .001 * energy;
    }

    (GuitarPreview Source, PartEvidence Parts, GuitarPreview Lead)? pending;

    internal GuitarPreview Split(
        GuitarPreview source,
        PartEvidence parts,
        CancellationToken cancel,
        PickDirection? image = null,
        HarmonyLine? harmony = null
    )
    {
        cancel.ThrowIfCancellationRequested();
        pending = null;
        Direction = null;
        Harmony = null;
        Solo = null;
        if (parts.Track != null && parts.Isolated != null)
        {
            var signal = new PartialSpectrum(source, cancel);
            Harmony = harmony ?? HarmonyLine.Find(parts, signal, cancel);
            Solo = SoloLine.Find(parts, signal, Harmony, cancel);
        }
        var lead = new GuitarPreview();
        foreach (var chunk in source.Left)
            lead.Append(new short[chunk.Length], new short[chunk.Length]);
        Process(source, parts, lead, image, false, cancel);
        pending = (source, parts, lead);
        return lead;
    }

    // After onset and pitch inference the analysis buffer is no longer
    // needed. Write the listening version into the same chunks. The rhythm
    // part is a live difference view, so it updates without a third copy.
    internal void Refine(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var (source, parts, lead) = pending ?? throw new InvalidOperationException("需要先分离吉他声部。");
        pending = null;
        Process(source, parts, lead, null, true, cancel);
    }

    void Process(
        GuitarPreview source,
        PartEvidence parts,
        GuitarPreview lead,
        PickDirection? image,
        bool playback,
        CancellationToken cancel
    )
    {
        Array.Clear(left);
        Array.Clear(right);
        var profile = new StereoProfile();
        var layout = new PartActivity(parts, cancel);
        int count = (source.Samples + Hop - 1) / Hop;
        void Scan(Frame next, int t, float bias, StereoFocus? scan = null)
        {
            int first = t * Hop - Middle;
            Array.Clear(samples);
            source.ReadStereo(Math.Max(0, first), samples.AsSpan(Math.Max(0, -first) * 2));
            for (int i = 0; i < Size; i++)
            {
                int k = Plan.Reverse[i];
                next.Real[k] = samples[2 * i] * Window[i];
                next.Imag[k] = samples[2 * i + 1] * Window[i];
            }
            next.Analyze(t, parts, bias, scan);
            if (scan == null)
            {
                Harmony?.Guide(t, next.Mask, Size);
                Solo?.Guide(t, next.Mask, Size);
            }
        }

        if (!playback && count > 5 * StageDirection.Block && (parts.Pan != null || HasStereo(source)))
        {
            Direction = new StageDirection(count);
            // One out of five frames is sufficient to locate stable sources.
            var tmp = new Frame();
            Direction.Analyze(
                (at, row, scan) =>
                {
                    for (int t = at; t < Math.Min(count, at + StageDirection.Block); t += 5)
                    {
                        Scan(tmp, t, 1, scan);
                        for (int j = 0; j < row.Length; j++)
                            row[j].Add(tmp.Histogram[j], 1);
                    }
                },
                cancel
            );
            if (parts.Pan?.Intervals is { } positions)
                Direction.Align(positions);
        }
        var ring = new Frame[Math.Min(Capacity, count + 4)];
        for (int t = -2; t < count + 2 + Radius; t++)
        {
            cancel.ThrowIfCancellationRequested();
            if (t >= Capacity - 2)
                profile.Accumulate(ring[(t + 2 - Capacity) % ring.Length].Histogram, -1);
            if (t < count + 2)
            {
                var next = ring[(t + 2) % ring.Length] ??= new Frame();
                Scan(next, t, layout.Bias(t));
                profile.Accumulate(next.Histogram, 1);
            }
            int current = t - Radius;
            if (current < -2)
                continue;
            if (current >= 0 && current < count && image != null)
                while (image.Next(current, out int p))
                    Measure(image, ring, current, count, p);
            profile.Update(parts.Pan?.Direction(current) ?? default);
            profile.Correct(parts.Pan == null ? default : Direction?.At(current) ?? default);
            ring[(current + 2) % ring.Length]
                .Filter(profile, re, im, Direction?.Focus(current) ?? default, playback);
            int start = current * Hop - Middle;
            for (int i = 0; i < Size; i++)
            {
                int pos = (start + i) & (Size - 1);
                left[pos] += re[i] * Synthesis[i];
                right[pos] -= im[i] * Synthesis[i];
            }
            for (int i = start; i < start + Hop; i++)
            {
                int pos = i & (Size - 1);
                if ((uint)i < source.Samples)
                {
                    int chunk = i / GuitarPreview.Chunk,
                        offset = i % GuitarPreview.Chunk;
                    lead.Left[chunk][offset] = Quantize(left[pos], source.Left[chunk][offset]);
                    lead.Right[chunk][offset] = Quantize(right[pos], source.Right[chunk][offset]);
                }
                left[pos] = right[pos] = 0;
            }
        }
    }
}
