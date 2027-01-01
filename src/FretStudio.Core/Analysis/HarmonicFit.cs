using FretStudio.Music;

namespace FretStudio.Analysis;

// Estimate an electric guitar's tone from the partials the score can
// actually produce. A high note and the second partial of a low note can
// occupy the same peak. Share its power instead of amplifying it twice.
internal static class HarmonicFit
{
    const int Width = PlayedTone.Partials;
    const int Stride = PlayedTone.Controls;
    const int Detuned = PlayedTone.Detuned;
    const int Hz = PluckMap.Hz;

    sealed class StringModel
    {
        internal readonly int Index,
            Start,
            Steps;
        internal readonly float[] Levels,
            Contour,
            Deviations;
        internal readonly float[] Prior = new float[Width];
        readonly float StartDelay,
            Duration;
        internal float Loudness;
        internal double Energy,
            Direction,
            Difference;

        // Estimate a stable image for a single pluck, not a new pan
        // every frame. Subtract the side energy already due to panning.
        internal (sbyte Pan, byte Spread) Stereo()
        {
            if (Energy < 1e-10)
                return default;
            double pan = Math.Clamp(Direction / Energy / 100, -1, 1);
            double direct = .5 * (1 - Math.Sqrt(1 - pan * pan));
            double diffuse = Math.Clamp((Difference / Energy / 255 - direct) / (1 - direct), 0, .36);
            return ((sbyte)Math.Round(100 * pan), (byte)Math.Round(100 * Math.Sqrt(diffuse)));
        }

        internal readonly float Trust;

        internal StringModel(Detection n, int index)
        {
            Index = index;
            Start = (int)Math.Round(n.Time * Hz);
            StartDelay = (float)(n.Time * Hz - Start);
            Duration = (float)(n.Duration * Hz);
            Steps = Math.Clamp((int)Math.Round(n.Duration * Hz), 2, RingingPitch.Limit);
            Contour = new float[Steps];
            Levels = new float[Width * Steps];
            Deviations = new float[Detuned * Steps];
            float hz = (float)Guitar.Hertz(n.Pitch);
            for (int t = 0; t < Steps; t++)
            {
                double cents = 0;
                if (n.Cents is { Length: >= 2 } p)
                {
                    double at = Math.Min(
                        p.Length - 1,
                        Math.Max(0, t - StartDelay) * (p.Length - 1) / (Hz * n.Duration)
                    );
                    int j = Math.Min((int)at, p.Length - 2);
                    cents = p[j] + (p[j + 1] - p[j]) * (at - j);
                }
                Contour[t] = hz * MathF.Pow(2, (float)cents / 1200);
            }
            Trust = n.Strength >= NoteFusion.Floor ? 1 : .12f;
            for (int k = 0; k < Width; k++)
                Prior[k] = (.3f + Math.Clamp(n.Velocity / 100f, 0, 1.3f)) / MathF.Pow(k + 1, .61f);
        }

        internal void Estimate()
        {
            float peak = 0;
            for (int k = 0; k < Width; k++)
            {
                float sum = 0;
                for (int t = 0; t < Steps; t++)
                {
                    float v = Levels[t * Width + k];
                    sum += v * v;
                }
                Prior[k] = MathF.Sqrt(sum / Steps);
                peak = Math.Max(peak, Prior[k]);
            }
            // Leave room for a harmonic that appears only on the attack.
            for (int k = 0; k < Width; k++)
                Prior[k] += .13f * peak / MathF.Sqrt(k + 1) + 1e-8f;
            Array.Clear(Levels);
            Array.Clear(Deviations);
            Energy = Direction = Difference = 0;
        }

        internal byte[] Encode(IStringSpectrum signal, float[]? attack, out byte[] expression)
        {
            int count = Math.Clamp(Steps + 1, 3, 128);
            byte[] result = new byte[count * Stride];
            expression = new byte[count];
            Span<float> levels = stackalloc float[128];
            Span<float> row = stackalloc float[Width];
            float highest = 0;
            for (int i = 0; i < count; i++)
            {
                // Avoid a new string colouring the release of the previous
                // note. Measure the final control just before the note ends.
                float when = Math.Clamp(StartDelay + Duration * i / (count - 1), 0, Steps - 1);
                int center = (int)MathF.Round(when),
                    low = (int)when,
                    high = Math.Min(low + 1, Steps - 1);
                float u = when - low;
                float sum = 0;
                for (int k = 0; k < Width; k++)
                {
                    float a = Levels[low * Width + k],
                        b = Levels[high * Width + k];
                    float level = a + (b - a) * u;
                    sum += level * level;
                    row[k] = level;
                }
                float norm = MathF.Sqrt(sum);
                // Do not normalize the harmonic profile against a borrowed
                // level. Only adjust the envelope of a verified unison.
                float pressure = norm;
                if (attack != null && center < attack.Length)
                    pressure = Math.Max(norm, Math.Min(4.5f * norm, attack[center]));
                levels[i] = pressure;
                highest = Math.Max(highest, pressure);
                float scale = 1 / Math.Max(norm, .000001f);
                for (int k = 0; k < Width; k++)
                    result[i * Stride + k] = (byte)
                        Math.Clamp(MathF.Round(255 * MathF.Sqrt(row[k] * scale)), 0, 255);
                for (int k = 0; k < Detuned; k++)
                {
                    float offset = Deviations[low * Detuned + k] * (1 - u) + Deviations[high * Detuned + k] * u;
                    result[i * Stride + Width + k] = (byte)Math.Clamp(MathF.Round(128 + offset * 4), 0, 255);
                }
                signal.Noise(Start + center).CopyTo(result.AsSpan(i * Stride + Width + Detuned));
            }
            Loudness = highest;
            float gain = 127 / Math.Max(highest, 1e-6f);
            for (int i = 0; i < count; i++)
                expression[i] = (byte)Math.Clamp(MathF.Round(levels[i] * gain), 0, 127);
            return result;
        }
    }

    readonly record struct Assignment(int Index, int Offset, float Weight, float Match);

    static void Assign(List<StringModel> active, int t, ReadOnlySpan<PartialSpectrum.Peak> peaks)
    {
        Span<Assignment> claim = stackalloc Assignment[32];
        foreach (var peak in peaks)
        {
            int count = 0;
            float total = 0;
            for (int i = 0; i < active.Count && count < claim.Length; i++)
            {
                var note = active[i];
                int j = t - note.Start;
                float f = note.Contour[j];
                int h = (int)(peak.Hz / f + .5f);
                if (h < 1 || h > Width)
                    continue;
                float harmonic = f * h * (1 + .000012f * (h * h - 1));
                float radius = Math.Min(.42f * f, 7.4f + harmonic * .024f);
                float d = (peak.Hz - harmonic) / radius;
                if (Math.Abs(d) >= 1)
                    continue;
                float match = 1 - d * d;
                float weight = note.Prior[h - 1] * match;
                weight = weight * weight * note.Trust;
                claim[count++] = new(i, j * Width + h - 1, weight, match);
                total += weight;
            }
            for (int j = 0; j < count; j++)
            {
                var a = claim[j];
                var n = active[a.Index];
                float value = peak.Level * a.Match * MathF.Sqrt(a.Weight / Math.Max(1e-20f, total));
                ref var slot = ref n.Levels[a.Offset];
                if (value <= slot)
                    continue;
                double gain = (value - slot) * (value + slot);
                n.Energy += gain;
                n.Direction += gain * peak.Pan;
                n.Difference += gain * peak.Side;
                slot = value;
                int h = a.Offset % Width;
                if (h < Detuned)
                {
                    int step = a.Offset / Width;
                    float hz = n.Contour[step] * (h + 1) * (1 + .000012f * h * (h + 2));
                    float delta = 1731.23f * (peak.Hz - hz) / hz;
                    n.Deviations[step * Detuned + h] = Math.Clamp(delta, -26, 26) * a.Match;
                }
            }
        }
    }

    internal static void Apply(
        List<Detection> notes,
        IStringSpectrum signal,
        CancellationToken cancel,
        IReadOnlyDictionary<(int Frame, int Pitch), float[]>? shared = null
    )
    {
        if (notes.Count == 0)
            return;
        var models = new StringModel[notes.Count];
        for (int i = 0; i < notes.Count; i++)
            models[i] = new(notes[i], i);
        List<StringModel> active = [];
        Span<PartialSpectrum.Peak> buffer = stackalloc PartialSpectrum.Peak[IStringSpectrum.Capacity];
        for (int pass = 0; pass < 2; pass++)
        {
            int next = 0;
            active.Clear();
            for (int t = 0; t < signal.Frames; t++)
            {
                if ((t & 31) == 0)
                    cancel.ThrowIfCancellationRequested();
                while (next < models.Length && models[next].Start <= t)
                    active.Add(models[next++]);
                for (int i = active.Count - 1; i >= 0; i--)
                    if (t >= active[i].Start + active[i].Steps)
                        active.RemoveAt(i);
                if (active.Count > 0)
                    Assign(active, t, signal.Read(t, buffer));
            }
            if (pass == 0)
                foreach (var model in models)
                    model.Estimate();
        }
        foreach (var model in models)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[model.Index];
            var profile = model.Encode(
                signal,
                shared?.GetValueOrDefault((model.Start, n.Pitch)),
                out var expression
            );
            // Keep the tail of a genuine diminuendo. Never bring a peak
            // with no measured support back to the old sample-volume floor.
            if (model.Loudness < 1e-7f)
            {
                notes[model.Index] = n with { Velocity = 1, Expression = expression, Harmonics = null };
                continue;
            }
            double velocity = 77 * Math.Pow(model.Loudness / signal.Reference, .84);
            if (velocity > 91)
                velocity = 127 - 36 * Math.Exp((91 - velocity) / 36);
            // An abrupt pitch change only after the string has gone
            // silent often belongs to the next instrument. Keep the real
            // motion of quiet notes by using this string's own envelope.
            short[]? curve = n.Cents;
            if (curve is { Length: >= 4 } && expression[^1] < 5)
            {
                int at = expression.Length - 1;
                while (at > 0 && expression[at] < 9)
                    at--;
                int last = (int)Math.Round(at * (curve.Length - 1d) / (expression.Length - 1));
                if (
                    last < curve.Length - 2
                    && curve.Take(last + 1).All(x => Math.Abs((int)x) < 60)
                    && curve.Skip(last + 1).Any(x => Math.Abs((int)x) >= 65)
                )
                {
                    curve = (short[])curve.Clone();
                    Array.Fill(curve, curve[last], last + 1, curve.Length - last - 1);
                }
            }
            var (pan, spread) = model.Stereo();
            notes[model.Index] = n with
            {
                Pan = pan,
                Spread = spread,
                Cents = curve,
                Velocity = (int)Math.Clamp(Math.Round(velocity), 2, 127),
                Expression = expression,
                Harmonics = profile,
            };
        }
    }
}
