using System.Numerics;
using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// The 279 ms windows separate low fundamentals from louder octaves.
// Compare successive windows to follow a ringing string while the
// other strings change. Shorter frames still determine pick times.
internal sealed partial class ChordSustain(GuitarPreview clip, PartialSpectrum signal)
{
    const int Size = 8192,
        Length = 6144,
        Hop = Transcriber.SampleRate / 10;
    const int Low = 40,
        Count = 19,
        Width = 38,
        Frames = 32;
    static readonly Radix2 Plan = new(Size);
    static readonly float[] Window = Enumerable
        .Range(0, Length)
        .Select(j => (float)(2.0 / Length * (1 - Math.Cos(Math.Tau * j / Length))))
        .ToArray();

    readonly record struct Band(float Level, float Portion, float Offset, float Pan);

    readonly Band[] bands = new Band[Frames * Width];
    readonly float[] input = new float[2 * Length];
    readonly float[] re = new float[Size],
        im = new float[Size];
    readonly float[] power = new float[Size / 2 + 1];

    Band At(int frame, int pitch) => bands[(frame + 2) * Width + pitch - Low];

    void Measure(int start, Span<Band> peaks)
    {
        peaks.Clear();
        if (start < 0 || start + Length > clip.Samples)
            return;
        clip.ReadStereo(start, input);
        Array.Clear(re);
        Array.Clear(im);
        for (int j = 0; j < Length; j++)
        {
            int i = Plan.Reverse[j];
            re[i] = input[2 * j] * Window[j];
            im[i] = input[2 * j + 1] * Window[j];
        }
        Plan.Transform(re, im);
        float top = 0;
        for (int j = 24; j <= Size / 2; j++)
        {
            int m = Size - j;
            float v = .25f * (re[j] * re[j] + im[j] * im[j] + re[m] * re[m] + im[m] * im[m]);
            power[j] = v;
            top = Math.Max(top, v);
        }
        if (top < 1e-12f)
            return;
        float total = MathF.Sqrt(top) + .055f * signal.Reference;
        // Limit peak interpolation to the fretted fundamentals.
        for (int j = 28; j <= 288; j++)
        {
            float v = power[j];
            if (v < power[j - 1] || v <= power[j + 1])
                continue;
            float a = MathF.Log(Math.Max(1e-9f, power[j - 1] / v));
            float b = MathF.Log(Math.Max(1e-9f, power[j + 1] / v));
            float u = .5f * (b - a) / Math.Max(.0001f, -a - b);
            float pitch = 69 + 12 * MathF.Log2((j + u) * Transcriber.SampleRate / (Size * 440f));
            int p = (int)MathF.Round(pitch);
            if (p < Low || p >= Low + Width || Math.Abs(pitch - p) > .37f)
                continue;
            int m = Size - j;
            float lr = re[j] + re[m],
                li = im[j] - im[m];
            float pan = 1 - (lr * lr + li * li) / Math.Max(1e-12f, 4 * v);
            float level = MathF.Sqrt(v) * MathF.Exp(.125f * (b - a) * u) / signal.Reference;
            if (level > peaks[p - Low].Level)
                peaks[p - Low] = new(level, level * signal.Reference / total, pitch - p, pan);
        }
    }

    // A brief palm mute can end inside one bass FFT window. Track the
    // complex amplitude of its fundamental in overlapping short windows.
    // The reference oscillator runs across the whole attack. A true string
    // must hold its phase after the initial pick noise has disappeared.
    Detection? Muted(double time, int pitch, float before)
    {
        const int width = Length / 3;
        const int stride = Transcriber.SampleRate / PluckMap.Hz;
        int center = (int)Math.Round(time * Transcriber.SampleRate);
        const int first = 4,
            last = 8,
            frames = 22;
        int start = center + first * stride - width / 2;
        int size = width + (frames - first) * stride;
        if (start < 0 || start + size > clip.Samples)
            return null;

        float hz = Hertz(Bin(pitch));
        double omega = Math.Tau * hz / Transcriber.SampleRate;
        var (sin, cos) = Math.SinCos(omega);
        double x = 1,
            y = 0;
        for (int j = 0; j < width; j++)
        {
            float window = Window[3 * j] * 3;
            re[j] = (float)x * window;
            im[j] = (float)y * window;
            (x, y) = (x * cos - y * sin, y * cos + x * sin);
        }
        float level = 0,
            min = float.PositiveInfinity;
        var sum = Vector4.Zero;
        int stop = last;
        float peak = 0;
        for (int f = first; f <= frames; f++)
        {
            int offset = (f - first) * stride;
            clip.ReadStereo(start + offset, input.AsSpan(0, 2 * width));
            var band = Vector4.Zero;
            for (int j = 0; j < width; j++)
            {
                float l = input[2 * j],
                    r = input[2 * j + 1];
                band += new Vector4(l * re[j], l * im[j], r * re[j], r * im[j]);
            }
            float v = band.Length();
            if (f <= last)
            {
                var (s, c) = MathF.SinCos((float)(offset * omega));
                sum += c * band + s * new Vector4(-band.Y, band.X, -band.W, band.Z);
                min = Math.Min(min, v);
                level += v;
                if (f < last)
                    continue;
                if (sum.Length() < .86f * level)
                    return null;
                peak = level / (last - first + 1);
                level = peak / (MathF.Sqrt(2) * signal.Reference);
                if (level < .017f || level < 3 * before || min < .32f * peak)
                    return null;
            }
            else if (v >= peak * .36f)
            {
                if (f > stop + 1 || v > 2.4f * peak)
                    return null;
                stop = f;
            }
        }
        if (stop > frames - 5)
            return null;
        return Evidence(time, pitch, (stop + .5) / PluckMap.Hz, .60 + Math.Min(.21, level), At(1, pitch).Offset);
    }

    static Detection Evidence(double time, int pitch, double duration, double strength, float offset)
    {
        short cents = (short)Math.Round(100 * offset);
        return new(time, duration, pitch, strength) { Cents = [cents, cents], IndependentFundamental = true };
    }

    Detection? Ringing(double time, int p, int limit, float before, bool lower, bool quiet)
    {
        float initial = Math.Max(At(1, p).Level, Math.Max(At(2, p).Level, At(3, p).Level));
        if (initial < (quiet ? .029f : .052f) || initial < 1.8f * before)
            return null;
        int count = 0,
            stop = 0,
            apart = 0;
        float sum = 0,
            square = 0,
            amplitude = 0,
            mean = 0,
            highest = 0;
        for (int f = 2; f <= limit; f++)
        {
            var z = At(f, p);
            if (z.Portion < (quiet ? .018f : .14f) || z.Level < (quiet ? .014f : .027f))
            {
                if (f - stop >= 3 && f >= 4)
                    break;
                continue;
            }
            sum += z.Offset;
            square += z.Offset * z.Offset;
            mean += z.Portion;
            amplitude += z.Level;
            highest = Math.Max(z.Level, highest);
            count++;
            stop = f;
            if (lower || quiet)
            {
                var other = At(f, lower ? p - 12 : p + 12);
                if (other.Level > .031f && other.Pan * z.Pan < -.06f)
                    apart++;
            }
        }
        if (stop < 12 || count < .78 * (stop - 1))
            return null;
        float offset = sum / count;
        float variance = Math.Max(0, square / count - offset * offset);
        // If the lower octave is already present, a stable partial alone
        // proves nothing. Look for two different stereo positions. This
        // also allows a very quiet but spatially distinct fundamental.
        if (lower && apart * 3 < count)
            return null;
        if (quiet)
        {
            if (apart * 2 < count || variance > .0081f || amplitude < .022f * count)
                return null;
        }
        else if (variance > .0169f || amplitude < .06f * count || mean < .23f * count || highest < .094f)
            return null;
        double score = .63 + mean / count * .25 + .09 * Math.Min(1, amplitude / count / .17);
        return Evidence(time, p, (stop + .45) / 10d, Math.Min(.89, score), offset);
    }

    // Do not cut a confirmed note just because the pickup loses its
    // fundamental. The fifth and higher odd partials must decay with
    // it. Even partials can belong to the upper octave of the chord.
    bool Damped(Detection n, double duration)
    {
        if (n.Duration - duration < .15 || n.Duration > 1 || n.Cents?.Any(c => Math.Abs((int)c) > 45) == true)
            return false;
        int onset = Start(n);
        int end = onset + (int)Math.Round(duration * PluckMap.Hz);
        int vanished = 0;
        for (int h = 5; h <= 13; h += 2)
        {
            if (h % 3 == 0)
                continue;
            float f = Hertz(Bin(n.Pitch)) * h;
            float width = Math.Min(32, 6 + .014f * f);
            float early = 0,
                late = 0;
            for (int j = 2; j <= 6; j++)
            {
                early += signal.Find(onset + j, f, width).Level;
                late += signal.Find(end + j, f, width).Level;
            }
            if (early > .045f * signal.Reference && late < .28f * early)
                vanished++;
        }
        return vanished >= 2;
    }

    void Examine(
        List<Detection> notes,
        int first,
        int last,
        int end,
        int length,
        int voices,
        Span<double> until,
        CancellationToken cancel
    )
    {
        double t = notes[first].Time;
        int centre = (int)Math.Round(t * Transcriber.SampleRate);
        for (int i = -2; i <= length; i++)
        {
            if ((i & 7) == 0)
                cancel.ThrowIfCancellationRequested();
            Measure(centre + i * Hop - Length / 2, bands.AsSpan((i + 2) * Width, Width));
        }
        int from = first;
        while (from > 0 && notes[from - 1].Time >= t - .045)
            from--;
        for (int p = Low; p < Low + Count; p++)
        {
            if (until[p - Low] > t - .10)
                continue;
            int match = -1,
                limit = length;
            bool upper = false,
                lower = false,
                octave = false,
                fifth = false;
            for (int j = from; j < end; j++)
            {
                var n = notes[j];
                if (j < last)
                {
                    if (n.Pitch == p && (match < 0 || n.Strength > notes[match].Strength))
                        match = j;
                    if (j < first || n.Strength < NoteFusion.Floor)
                        continue;
                    upper |= n.Pitch - p is 12 or 19 or 24;
                    lower |= p >= Low + 12 && n.Pitch == p - 12;
                    if (n.Duration < .6 || n.Slide)
                        continue;
                    octave |= n.Pitch == p + 12;
                    fifth |= n.Pitch - p is -7 or 7 or 19;
                }
                else if (n.Strength >= NoteFusion.Floor && n.Pitch == p)
                    limit = Math.Min(limit, (int)((n.Time - t) * 10) - 1);
            }
            if (limit < 6 || !upper && !lower && match < 0)
                continue;
            var old = match < 0 ? default : notes[match];
            if (old.Repeated || old.Foreground || old.Slide || old.PhaseReset)
                continue;
            bool confirmed = old.Strength >= NoteFusion.Floor;
            // Only the exposed octave and a fifth justify searching
            // below the short-window noise floor for a muted root.
            bool openFifth = octave && fifth && !lower;
            if (confirmed && !octave)
                continue;
            float before = Math.Max(At(-1, p).Level, At(-2, p).Level);
            double time = match >= 0 ? old.Time : t;
            Detection? found = null;
            if (voices >= 3 && limit >= 12)
            {
                found = Ringing(time, p, limit, before, lower, false);
                if (found == null && openFifth)
                    found = Ringing(time, p, limit, before, false, true);
            }
            if (found == null && openFifth && voices < 6)
                found = Muted(time, p, before);
            if (found is not { } value)
                continue;
            if (confirmed)
            {
                if (value.Duration < .4 && Damped(old, value.Duration))
                    old = old with { Duration = value.Duration, Cents = value.Cents };
                notes[match] = old with { IndependentFundamental = true };
            }
            else if (match >= 0)
                notes[match] = value with { StringCosts = old.StringCosts };
            else
            {
                notes.Add(value);
                until[p - Low] = value.Time + value.Duration;
            }
        }
    }

    internal static void Apply(
        List<Detection> notes,
        GuitarPreview clip,
        PartialSpectrum signal,
        CancellationToken cancel
    )
    {
        int count = notes.Count;
        ChordSustain? scanner = null;
        Span<double> until = stackalloc double[Count];
        until.Fill(-1);
        int previous = 0;
        for (int i = 0; i < count; )
        {
            cancel.ThrowIfCancellationRequested();
            int first = i++;
            if (notes[first].Strength < NoteFusion.Floor)
                continue;
            double t = notes[first].Time;
            int held = 0,
                voices = 0;
            double longest = 0;
            for (i = first; i < count && notes[i].Time <= t + .068; i++)
            {
                var a = notes[i];
                if (a.Strength < NoteFusion.Floor)
                    continue;
                voices++;
                if (a.Duration >= .65)
                    held++;
                longest = Math.Max(longest, a.Duration);
            }
            if (held < 2 || longest < 1.04)
                continue;
            while (previous < first)
            {
                var a = notes[previous++];
                int index = a.Pitch - Low;
                if ((uint)index < Count && a.Strength >= NoteFusion.Floor)
                    until[index] = Math.Max(until[index], a.Time + a.Duration);
            }
            int end = i;
            int length = Math.Min(Frames - 3, (int)Math.Ceiling(10 * longest + 2));
            double picked = -1;
            while (end < count && notes[end].Time < t + 3.1)
            {
                var a = notes[end++];
                if (a.Strength < NoteFusion.Floor)
                    continue;
                if (a.Time - picked < .067)
                {
                    length = Math.Min(length, (int)((picked - t) * 10) - 1);
                    break;
                }
                picked = a.Time;
            }
            if (length < 10)
                continue;
            scanner ??= new(clip, signal);
            scanner.Examine(notes, first, i, end, length, voices, until, cancel);
        }
        if (notes.Count != count)
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }
}
