namespace FretStudio.Audio;

public readonly record struct PitchReading(double Hertz, int Midi, double Cents, double Confidence)
{
    public string Name => Music.Guitar.Name(Midi);
}

/// <summary>YIN difference function with quadratic lag interpolation. Monophonic input only.</summary>
public static class Tuner
{
    public const int Rate = 22050,
        Samples = 2048;

    public static PitchReading? Detect(ReadOnlySpan<float> audio)
    {
        if (audio.Length < Samples)
            return null;
        const int max = 360,
            min = 16,
            length = Samples - max;
        Span<double> curve = stackalloc double[max + 1];
        double energy = 0;
        for (int j = 0; j < length; j++)
            energy += audio[j] * audio[j];
        if (energy < length * .000004)
            return null;
        double sum = 0;
        for (int lag = 1; lag <= max; lag++)
        {
            double d = 0;
            for (int j = 0; j < length; j++)
            {
                float diff = audio[j] - audio[j + lag];
                d += diff * diff;
            }
            sum += d;
            curve[lag] = sum > 1e-12 ? lag * d / sum : 1;
        }
        int best = 0;
        for (int i = min + 1; i < max; i++)
        {
            if (curve[i] > .22 || curve[i] > curve[i - 1] || curve[i] > curve[i + 1])
                continue;
            best = i;
            break;
        }
        if (best == 0)
            return null;
        double a = curve[best - 1],
            b = curve[best],
            c = curve[best + 1];
        double correction = Math.Abs(a + c - 2 * b) > 1e-9 ? (a - c) / (2 * (a + c - 2 * b)) : 0;
        double frequency = Rate / (best + correction);
        double midi = 69 + 12 * Math.Log2(frequency / 440.0);
        return new(frequency, (int)Math.Round(midi), (midi - Math.Round(midi)) * 100, 1 - b);
    }
}
