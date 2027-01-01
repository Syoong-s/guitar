namespace FretStudio.Analysis;

// A digital echo preserves the *waveform*. Equal spacing between attacks
// alone is ambiguous, especially for tremolo picking. Look for a narrow,
// broadband autocorrelation peak at the same lag in neighboring windows.
internal sealed class EchoMap
{
    const int Size = 32768,
        Rate = Transcriber.SampleRate / 2,
        Hop = Rate * 6 / 5;
    static readonly Radix2 Plan = new(Size);
    readonly int[] lag;

    internal EchoMap(GuitarStems audio, PitchView view, CancellationToken cancel)
    {
        lag = new int[(audio.Preview.Samples + 2 * Hop - 1) / (2 * Hop)];
        var samples = new float[4 * Rate];
        var re = new float[Size];
        var im = new float[Size];
        var sum = new double[Size / 2 + 2];
        for (int j = 0; j < lag.Length; j++)
        {
            cancel.ThrowIfCancellationRequested();
            int n = audio.Read(view, j * 2 * Hop, samples);
            if (n < Rate)
                break;
            Array.Clear(re);
            Array.Clear(im);
            for (int i = 0; i < n / 2; i++)
                re[Plan.Reverse[i]] = .5f * (samples[2 * i] + samples[2 * i + 1]);
            Plan.Transform(re, im);
            for (int i = 0; i <= Size / 2; i++)
            {
                float x = re[i] * re[i] + im[i] * im[i];
                samples[i] = x;
                sum[i + 1] = sum[i] + x;
            }
            if (sum[^1] < 1e-5)
                continue;
            // Whitening prevents a sustained fundamental and its own
            // harmonics from dominating the autocorrelation.
            double floor = sum[^1] * .0008 / (Size / 2);
            for (int i = 0; i <= Size / 2; i++)
            {
                int lo = Math.Max(i - 32, 0),
                    hi = Math.Min(i + 33, Size / 2 + 1);
                float weight = (float)(samples[i] / Math.Max(floor, (sum[hi] - sum[lo]) / (hi - lo)));
                re[Plan.Reverse[i]] = weight;
                if (i > 0)
                    re[Plan.Reverse[Size - i]] = weight;
            }
            Array.Clear(im);
            Plan.Transform(re, im);
            int best = Rate / 12;
            for (int i = best + 1; i <= Rate * 3 / 5; i++)
                if (Math.Abs(re[i]) > Math.Abs(re[best]))
                    best = i;
            double peak = Math.Abs(re[best]),
                local = 0;
            for (int i = best - 30; i <= best + 30; i++)
                local += Math.Abs(re[i]);
            if (peak > .095 * re[0] && peak > 5 * local / 61)
                lag[j] = best;
        }
    }

    internal double Delay(double time)
    {
        int at = (int)(time * Rate / Hop);
        for (int i = Math.Max(at - 2, 0); i <= Math.Min(at + 2, lag.Length - 1); i++)
            if (lag[i] > 0)
                for (int j = i + 1; j <= Math.Min(at + 2, lag.Length - 1); j++)
                    if (Math.Abs(lag[i] - lag[j]) <= 2)
                        return lag[i] / (double)Rate;
        return 0;
    }
}
