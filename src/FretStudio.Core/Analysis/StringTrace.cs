using FretStudio.Music;

namespace FretStudio.Analysis;

// Energy along a continuously moving pitch, in 25-cent bins. A local
// maximum moving to the next fret is not necessarily a new pick attack.
internal sealed class StringTrace
{
    const int Width = 4,
        First = 36,
        Count = 57 * Width,
        Size = 4096,
        Length = 2048;
    static readonly Radix2 Plan = new(Size);
    static readonly float[] Window = Enumerable
        .Range(0, Length)
        .Select(i => (float)(1 - Math.Cos(Math.Tau * i / Length)) / Length)
        .ToArray();
    static readonly float[] Frequencies = Enumerable
        .Range(0, Count)
        .Select(i =>
            (float)(Guitar.Hertz(First) * Math.Pow(2.0, i / (12.0 * Width)) * Size / Transcriber.SampleRate)
        )
        .ToArray();

    // Half-dB resolution. At most 14 MB for the maximum recording length.
    readonly byte[] power;
    readonly int frames;

    internal StringTrace(GuitarStems audio, PitchView source, CancellationToken cancel, bool stereo = false)
        : this(audio.Preview, cancel, stereo ? null : audio, source) { }

    internal StringTrace(
        GuitarPreview preview,
        CancellationToken cancel,
        GuitarStems? audio = null,
        PitchView source = PitchView.Center
    )
    {
        bool stereo = audio == null;
        frames = (preview.Samples + 440) / 441;
        power = new byte[frames * Count];
        var re = new float[Size];
        var im = new float[Size];
        var samples = new float[stereo ? Length * 2 : Length];
        var magnitude = new float[Size / 2];
        float At(float index)
        {
            int i = (int)index;
            return magnitude[i] + (magnitude[i + 1] - magnitude[i]) * (index - i);
        }
        for (int frame = 0; frame < frames; frame++)
        {
            if ((frame & 31) == 0)
                cancel.ThrowIfCancellationRequested();
            Array.Clear(samples);
            int pos = frame * 441 - Length / 2;
            if (stereo)
                preview.ReadStereo(Math.Max(0, pos), samples.AsSpan(Math.Max(0, -pos) * 2));
            else
                audio!.Read(source, Math.Max(0, pos), samples.AsSpan(Math.Max(0, -pos)));
            Array.Clear(re);
            Array.Clear(im);
            for (int j = 0; j < Length; j++)
                if (stereo)
                {
                    re[Plan.Reverse[j]] = samples[j * 2] * Window[j];
                    im[Plan.Reverse[j]] = samples[j * 2 + 1] * Window[j];
                }
                else
                    re[Plan.Reverse[j]] = samples[j] * Window[j];
            Plan.Transform(re, im);
            // A real and an imaginary channel share a transform. Averaging
            // mirrored powers cancels cross terms without cancelling a
            // guitar panned out of phase on the two sides.
            for (int j = 0; j < magnitude.Length; j++)
            {
                float Squared(int k) => re[k] * re[k] + im[k] * im[k];
                magnitude[j] = stereo && j > 0 ? .5f * (Squared(j) + Squared(Size - j)) : Squared(j);
            }
            for (int j = 0; j < Count; j++)
            {
                float k = Frequencies[j];
                float energy = At(k) + .51f * At(2 * k) + .23f * At(3 * k) + .11f * At(4 * k);
                power[frame * Count + j] = (byte)
                    Math.Clamp(220 + MathF.Round(20 * MathF.Log10(energy + 1e-12f)), 0, 255);
            }
        }
    }

    static int Bin(int pitch) => (pitch - First) * Width;

    int Power(int frame, int bin) => (uint)frame >= frames || (uint)bin >= Count ? 0 : power[frame * Count + bin];

    internal int Ridge(int frame, int pitch, int offset) => Power(frame, Bin(pitch) + offset);

    internal double Level(int frame, int pitch, int cents = 0)
    {
        int b = Bin(pitch) + (int)Math.Round(cents / 25d);
        return .5 * Math.Max(Power(frame, b), Math.Max(Power(frame, b - 1), Power(frame, b + 1))) - 110;
    }

    // The two separated views are normalized independently for inference.
    // Check their pre-normalization levels before promoting a faint pick.
    internal double Loudest(int frame)
    {
        int peak = 0;
        for (int j = frame; j <= frame + 5 && j < frames; j++)
        for (int k = Bin(40); k <= Bin(88); k += Width)
            peak = Math.Max(peak, Power(j, k));
        return .5 * peak - 110;
    }

    internal (double Rise, double Dip, double Peak) Attack(int frame, int pitch)
    {
        double before = 0,
            high = -110,
            low = 0;
        for (int i = -5; i <= 4; i++)
        {
            double level = Level(frame + i, pitch);
            if (i <= -2)
                before += level * .25;
            if (i < 0)
                low = Math.Min(low, level);
            else
                high = Math.Max(high, level);
        }
        return (high - before, high - low, high);
    }

    // A delay pedal can keep a pitch audible after the string has been
    // muted. Look for a persistent step down, not the gradual decay of a
    // held note. Do not interpret a bend away from this bin as a mute.
    internal int Release(int first, int pitch, int length)
    {
        if (length < 25)
            return length;
        Span<double> area = stackalloc double[257];
        area[0] = 0;
        for (int i = 0; i < length; i++)
            area[i + 1] = area[i] + Level(first + i, pitch);
        double best = 4.35;
        int stop = length;
        for (int i = Math.Max(12, length / 3); i + 11 <= length; i++)
        {
            double a = (area[i - 1] - area[i - 6]) / 5;
            double prior = (area[i - 6] - area[i - 12]) / 6;
            double b = (area[i + 6] - area[i + 1]) / 5;
            double after = (area[i + 11] - area[i + 6]) / 5;
            double drop = Math.Min(a, prior) - Math.Max(b, after);
            double contrast = drop - .5 * Math.Abs(a - prior);
            if (contrast < best || b > a - 4 || a < -88)
                continue;
            // A short valley between two maxima is not an end.
            bool recovers = false;
            for (int j = i + 11; j <= Math.Min(length, i + 25); j++)
                if ((area[j] - area[j - 5]) / 5 > a - 2.8)
                {
                    recovers = true;
                    break;
                }
            if (recovers)
                continue;
            best = contrast;
            stop = i;
        }
        return stop;
    }

    // Follow smooth vibrato and bends, without following an unrelated
    // harmonic. Only move beyond the current semitone on network support.
    internal short[]? Curve(int frame, int pitch, int length, bool bend)
    {
        if (length < 6)
            return null;
        int n = Math.Min(256, length),
            origin = Bin(pitch),
            last = 0,
            min = 0,
            max = 0;
        var result = new short[n];
        int radius = bend ? 10 : 2;
        double initial = Level(frame + 2, pitch);
        for (int i = 1; i < n; i++)
        {
            int at = frame + i;
            double best = double.NegativeInfinity;
            int index = last;
            for (int j = Math.Max(-radius, last - 2); j <= Math.Min(radius, last + 2); j++)
            {
                int b = origin + j;
                double strength = (Power(at - 1, b) + 2 * Power(at, b) + Power(at + 1, b)) * .125 - 110;
                double value = strength - .55 * Math.Abs(j - last) - .11 * Math.Abs(j);
                if (value > best && strength > initial - 25)
                {
                    index = j;
                    best = value;
                }
            }
            last = index;
            int bin = origin + last;
            int low = Power(at, bin - 1),
                center = Power(at, bin),
                high = Power(at, bin + 1);
            double correction = Math.Clamp(.5 * (high - low) / Math.Max(1, 2 * center - low - high), -.5, .5);
            double cents = (last + correction) * 25;
            result[i] = (short)Math.Round(.34 * result[i - 1] + .66 * cents);
            min = Math.Min(result[i], min);
            max = Math.Max(result[i], max);
        }
        if (!bend && (min > -24 || max < 24 || max - min < 62))
            return null;
        if (bend && max - min < 53)
            return null;
        return result;
    }
}
