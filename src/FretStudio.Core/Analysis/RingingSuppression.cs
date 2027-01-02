using FretStudio.Music;

namespace FretStudio.Analysis;

internal sealed partial class NonGuitarRegions
{
    readonly List<(int Start, int End)> ringing = [];

    // A bright cymbal has energy here but rarely repeats the same narrow
    // peak. A lone harmonic has a peak but little energy outside that line.
    static int Carrier(float[] spectrum, double total)
    {
        const int first = 4850 * Size / Rate,
            last = 10450 * Size / Rate;
        double high = 0;
        int peak = first;
        for (int bin = first; bin < last; ++bin)
        {
            high += spectrum[bin];
            if (spectrum[bin] > spectrum[peak])
                peak = bin;
        }
        if (high < .012 * total || spectrum[peak] < .001 * total)
            return 0;
        for (int bin = Math.Max(first, peak - 9); bin <= Math.Min(last - 1, peak + 9); ++bin)
            high -= spectrum[bin];
        return high > .006 * total ? peak : 0;
    }

    void FindRinging(int[] carriers)
    {
        const int margin = 13;
        int gap = 0;
        for (int i = 0; i < carriers.Length; ++i)
        {
            int key = carriers[i];
            int center = i * Hop + Hop / 2;
            while (gap < spans.Count && spans[gap].End <= center)
                ++gap;
            if (key == 0 || gap < spans.Count && spans[gap].Start <= center)
                continue;
            int matches = 0;
            for (int j = Math.Max(0, i - 7); j <= Math.Min(carriers.Length - 1, i + 7); ++j)
                if (Math.Abs(carriers[j] - key) <= 4)
                    ++matches;
            if (matches < 8)
                continue;
            // Never overlap-add back into an already silent interval.
            int start = Math.Max((i - margin) * Hop, gap > 0 ? spans[gap - 1].End : 0);
            int end = Math.Min((i + margin + 1) * Hop, gap < spans.Count ? spans[gap].Start : sampleCount);
            if (ringing.Count > 0 && start <= ringing[^1].End)
                ringing[^1] = (ringing[^1].Start, end);
            else
                ringing.Add((start, end));
        }
    }

    // A guitar really is playing under these rings. Leave the attacks and
    // the moving partials in place. Attenuate unrelated sharp peaks and
    // the very high carrier, with one gain per bin across
    // the bus, lead and both stereo channels. Rhythm is their residual.
    internal void ReduceRinging(
        GuitarPreview bus,
        GuitarPreview? lead,
        Detection[] notes,
        PluckMap pickup,
        PluckMap? shape,
        CancellationToken cancel
    )
    {
        if (ringing.Count == 0)
            return;
        const int half = Size / 2,
            step = Size / 4;
        var re = new float[Size];
        var im = new float[Size];
        var wave = new float[2 * Size];
        var overlap = new float[2 * Size];
        var leadOverlap = lead == null ? null : new float[2 * Size];
        var change = new float[half + 1];
        var envelope = new float[half + 1];
        var sum = new double[half + 2];
        var keys = new bool[PluckMap.Pitches];
        int first = 0;
        foreach (var (start, end) in ringing)
        {
            Array.Clear(overlap);
            if (leadOverlap != null)
                Array.Clear(leadOverlap);
            for (int pos = start - (Size - step); pos < end; pos += step)
            {
                cancel.ThrowIfCancellationRequested();
                double time = (pos + half) / (double)Rate;
                Array.Clear(envelope);
                Array.Clear(keys);
                while (first < notes.Length && notes[first].Time + notes[first].Duration < time - .10)
                    ++first;
                for (int i = first; i < notes.Length && notes[i].Time <= time + .06; ++i)
                {
                    var note = notes[i];
                    if (note.Time + note.Duration < time - .10)
                        continue;
                    double cents = StringGesture.Sample(note.Cents, (time - note.Time) / note.Duration);
                    Protect(envelope, keys, note.Pitch + cents * .01);
                }
                // Include corroborated quiet strings even when they were
                // too soft for the recommended score.
                int t = (int)Math.Round(time * PluckMap.Hz);
                if (shape != null)
                    for (int j = 0; j < keys.Length; ++j)
                        if (
                            !keys[j]
                            && pickup.Read(t, 40 + j, PluckMap.Ring) > .77f
                            && shape.Read(t, 40 + j, PluckMap.Ring) > .77f
                        )
                            Protect(envelope, keys, 40 + j);

                Analyze(bus, pos);
                for (int j = 0; j <= half; ++j)
                {
                    int k = (Size - j) % Size;
                    sum[j + 1] = sum[j] + re[j] * re[j] + im[j] * im[j] + re[k] * re[k] + im[k] * im[k];
                }
                for (int j = 0; j <= half; ++j)
                {
                    int low = Math.Max(0, j - 11),
                        high = Math.Min(half + 1, j + 12);
                    double mean = (sum[high] - sum[low]) / (high - low);
                    double peak = (sum[j + 1] - sum[j]) / (mean + 1e-9);
                    double hz = j * (double)Rate / Size;
                    double sharp = Math.Clamp((peak - .55) / 1.4, 0, 1) * Math.Clamp((hz - 70) / 280, 0, 1);
                    double shelf = 1 - .92 * Math.Clamp((hz - 3550) / 2150, 0, 1);
                    double gain = shelf * (1 - .57 * sharp * (1 - envelope[j]));
                    // 4x overlapping squared Hann windows sum to 1.5.
                    change[j] = (float)((gain - 1) / (Size * 1.5));
                }
                WriteHop(bus, overlap, pos, start, end);
                if (lead != null)
                {
                    Analyze(lead, pos);
                    WriteHop(lead, leadOverlap!, pos, start, end);
                }
            }
        }

        void Analyze(GuitarPreview clip, int pos)
        {
            // Two real channels per transform. Only the first hop is
            // overwritten, after all frames touching it have been read.
            Array.Clear(wave);
            clip.ReadStereo(Math.Max(0, pos), wave.AsSpan(2 * Math.Max(0, -pos)));
            for (int j = 0; j < Size; ++j)
            {
                int k = Plan.Reverse[j];
                re[k] = Window[j] * wave[j * 2];
                im[k] = Window[j] * wave[j * 2 + 1];
            }
            Plan.Transform(re, im);
        }

        void WriteHop(GuitarPreview clip, float[] tail, int pos, int start, int end)
        {
            for (int j = 0; j < Size; ++j)
            {
                int k = Plan.Reverse[j];
                float scale = change[Math.Min(j, Size - j)];
                wave[k] = scale * re[j];
                wave[Size + k] = -scale * im[j];
            }
            var left = wave.AsSpan(0, Size);
            var right = wave.AsSpan(Size);
            Plan.Transform(left, right);
            for (int j = 0; j < Size; ++j)
            {
                tail[2 * j] += left[j] * Window[j];
                tail[2 * j + 1] -= right[j] * Window[j];
            }
            if (pos >= start)
            {
                for (int j = 0; j < Math.Min(step, end - pos); ++j)
                {
                    int sample = pos + j;
                    double fade = Math.Min(
                        start == 0 ? 1 : (double)(sample - start) / Hop,
                        end == sampleCount ? 1 : (double)(end - sample) / Hop
                    );
                    int c = sample / GuitarPreview.Chunk,
                        k = sample % GuitarPreview.Chunk;
                    var l = clip.Left[c];
                    var r = clip.Right[c];
                    double scale = Math.Min(1, fade) * 32768;
                    l[k] = Add(l[k], scale * tail[2 * j]);
                    if (r != l)
                        r[k] = Add(r[k], scale * tail[2 * j + 1]);
                }
            }
            Array.Copy(tail, 2 * step, tail, 0, tail.Length - 2 * step);
            Array.Clear(tail, tail.Length - 2 * step, 2 * step);
        }
    }

    static short Add(short value, double delta) =>
        (short)Math.Clamp(Math.Round(value + delta), short.MinValue, short.MaxValue);

    static void Protect(float[] envelope, bool[] keys, double pitch)
    {
        int key = (int)Math.Round(pitch) - 40;
        if ((uint)key < keys.Length)
            keys[key] = true;
        double root = 440 * Math.Pow(2, (pitch - 69) / 12);
        for (double hz = root; hz < 5900; hz += root)
        {
            double centre = hz * Size / Rate;
            double width = (8 + .008 * hz) * Size / Rate;
            int begin = Math.Max(0, (int)(centre - 3 * width));
            for (int j = begin; j <= centre + 3 * width; ++j)
            {
                double d = (j - centre) / width;
                envelope[j] = Math.Max(envelope[j], (float)Math.Exp(-.5 * d * d));
            }
        }
    }
}
