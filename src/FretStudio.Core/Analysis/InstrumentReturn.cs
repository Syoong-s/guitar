using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

internal sealed partial class PluckConsensus
{
    // A separated guitar can disappear into the keyboard estimate for
    // several seconds. The instrument view includes that estimate. Use it
    // only to locate a dropout, then verify actual levels before returning
    // any samples. This runs before the stereo and individual voice models.
    internal void RecoverInstrument(GuitarStems audio, CancellationToken cancel)
    {
        if (
            solo
            || !audio.HasGuitarSignal
            || expertBroad == null
            || wide == null
            || original == null
            || mixContour == null
            || broad == null
            || expert == null
            || contour == null
            || audio.Keys.Count == 0
            || audio.Keys.Count != audio.Preview.Left.Count
            || audio.Side.Count != audio.Keys.Count
        )
            return;

        int n = primary.Frames;
        var played = new int[n + 1];
        var lost = new int[n + 1];
        var bends = new int[n + 1];
        int lastPlayed = -5,
            lastLost = -5;
        for (int t = 0; t < n; ++t)
        {
            if ((t & 255) == 0)
                cancel.ThrowIfCancellationRequested();
            bool active = false,
                missing = false,
                moving = false;
            for (int pitch = 40; pitch <= 88; ++pitch)
            {
                if (
                    wide.Read(t, pitch, Bend) > .70
                    && wide.Read(t, pitch, Ring) > .65
                    && mixContour.Read(t, pitch, Bend) > .67
                    && broad.Read(t, pitch, Bend) > .55
                )
                    moving = true;
                float peak = wide.Read(t, pitch);
                if (
                    peak < .72
                    || wide.Peak(t, pitch, -2, -1) >= peak
                    || wide.Peak(t, pitch, 1, 2) > peak
                    || broad.Peak(t, pitch, -2, 2) < .78
                    || expertBroad.Peak(t, pitch, -2, 2) < .72
                    || original.Peak(t, pitch, -2, 2) < .55
                    || mixContour.Peak(t, pitch, -2, 2) < .55
                    || wide.Peak(t, pitch, -2, 2, Ring) < .60
                )
                    continue;
                active = true;
                if (
                    primary.Peak(t, pitch, -2, 2) < .5
                    && expert.Peak(t, pitch, -2, 2) < .52
                    && contour.Peak(t, pitch, -2, 2) < .55
                )
                    missing = true;
            }
            // A strum counts once regardless of the number of strings.
            if (active && t - lastPlayed >= 4)
                lastPlayed = t;
            if (missing && t - lastLost >= 4)
                lastLost = t;
            played[t + 1] = played[t] + (t == lastPlayed ? 1 : 0);
            lost[t + 1] = lost[t] + (t == lastLost ? 1 : 0);
            bends[t + 1] = bends[t] + (moving ? 1 : 0);
        }
        if (lost[n] < 4 || played[n] - lost[n] < 5 || bends[n] < 7)
            return;

        var (keys, guitar) = ReturnLevels(audio, n, cancel);
        var gain = new float[n + 1];
        for (int t = 0; t < n; t++)
        {
            if (lost[t + 1] == lost[t])
                continue;
            int lo = Math.Max(0, t - 75),
                hi = Math.Min(n, t + 76);
            int count = lost[hi] - lost[lo];
            // Require a cluster of missed strokes, a nearby moving string,
            // and a strong transfer of power out of the guitar and FX bus.
            if (
                count < 4
                || count < (played[hi] - played[lo]) * .54
                || bends[Math.Min(n, t + 201)] - bends[Math.Max(0, t - 200)] < 7
            )
                continue;
            double k = keys[hi] - keys[lo],
                g = guitar[hi] - guitar[lo];
            if (k < 1.8 * g || k < (hi - lo) * 1e6)
                continue;
            // Crossfade at both ends. Concurrent windows share one return.
            for (int i = Math.Max(0, t - 67); i <= Math.Min(n, t + 94); i++)
                gain[i] = Math.Max(gain[i], Math.Clamp(Math.Min(i - t + 67, t + 94 - i) / 13f, 0, 1));
        }
        ApplyReturn(audio, gain, cancel);
    }

    const int ReturnHop = Transcriber.SampleRate / Hz;

    static (double[] Keys, double[] Guitar) ReturnLevels(GuitarStems audio, int n, CancellationToken cancel)
    {
        var keys = new double[n + 1];
        var guitar = new double[n + 1];
        for (int t = 0; t < n; t++)
        {
            if ((t & 255) == 0)
                cancel.ThrowIfCancellationRequested();
            double a = 0,
                b = 0;
            int end = Math.Min(audio.Preview.Samples, (t + 1) * ReturnHop);
            for (int i = t * ReturnHop; i < end; i += 11)
            {
                int j = i / GuitarPreview.Chunk,
                    k = i % GuitarPreview.Chunk;
                double keyboard = audio.Keys[j][k];
                double center = (audio.Preview.Left[j][k] + audio.Preview.Right[j][k]) * .5 + audio.Effects[j][k];
                double side = audio.Side[j][k];
                a += keyboard * keyboard;
                b += center * center + side * side;
            }
            keys[t + 1] = keys[t] + a;
            guitar[t + 1] = guitar[t] + b;
        }
        return (keys, guitar);
    }

    static void ApplyReturn(GuitarStems audio, float[] gain, CancellationToken cancel)
    {
        for (int t = 0; t + 1 < gain.Length; t++)
        {
            if ((t & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            if (gain[t] == 0 && gain[t + 1] == 0)
                continue;
            int end = Math.Min(audio.Preview.Samples, (t + 1) * ReturnHop);
            for (int i = t * ReturnHop; i < end; i++)
            {
                int j = i / GuitarPreview.Chunk,
                    k = i % GuitarPreview.Chunk;
                float factor = gain[t] + (gain[t + 1] - gain[t]) * (i - t * ReturnHop) / ReturnHop;
                int add = (int)MathF.Round(audio.Keys[j][k] * factor);
                var left = audio.Preview.Left[j];
                var right = audio.Preview.Right[j];
                left[k] = (short)Math.Clamp(left[k] + add, short.MinValue, short.MaxValue);
                right[k] = (short)Math.Clamp(right[k] + add, short.MinValue, short.MaxValue);
            }
        }
    }
}
