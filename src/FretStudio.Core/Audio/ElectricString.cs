using System.Runtime.CompilerServices;
using FretStudio.Music;

namespace FretStudio.Audio;

// A bank of partials, driven solely by the fretted pitch and its bend.
// Each note owns a few slowly varying tone controls, never an audio clip.
// Glide between controls in the original note time even after a seek.
internal struct ElectricString
{
    const int Width = PlayedTone.Partials;
    const int Stride = PlayedTone.Controls,
        Bands = PlayedTone.Bands,
        Detuned = PlayedTone.Detuned;
    const int Size = 4096;
    static readonly float[] Sine = Enumerable
        .Range(0, Size)
        .Select(k => (float)Math.Sin(Math.Tau * k / Size))
        .ToArray();

    struct Partial
    {
        internal float Phase,
            Rate,
            Level,
            Delta,
            Drift,
            Glide,
            Brightness;
    }

    [InlineArray(Width)]
    struct Bank
    {
        Partial first;
    }

    // Resonators color a deterministic excitation. Store just six band
    // levels in the tab; regenerate the pick and amplifier noise locally.
    readonly record struct Filter(float Gain, float Pole, float Damping, float Level);

    static readonly Filter[] Filters = new[] { 150, 435, 1010, 1950, 3220, 7950 }
        .Select(hz =>
        {
            double omega = Math.Tau * hz / Player.Rate;
            double a = Math.Sin(omega) * .26,
                gain = a / (1 + a);
            return new Filter(
                (float)gain,
                (float)(2 * Math.Cos(omega) / (1 + a)),
                (float)((a - 1) / (a + 1)),
                (float)Math.Sqrt(3.0 / gain)
                    * (
                        hz > 6000 ? 2.75f
                        : hz > 3000 ? 2.15f
                        : hz < 300 ? 2.32f
                        : 1.79f
                    )
            );
        })
        .ToArray();

    struct Resonator
    {
        internal float Level,
            Delta,
            First,
            Second,
            Input1,
            Input2,
            Focus1,
            Focus2;
    }

    [InlineArray(Bands)]
    struct Noise
    {
        Resonator first;
    }

    Noise noise;
    uint random;
    float x1,
        x2,
        body,
        pickBody;
    Bank bank;
    byte[]? color;
    int count,
        interval,
        age;
    double frame,
        step;
    internal readonly bool Active => color != null;

    internal void Start(
        byte[]? harmonics,
        int midi,
        int skipped,
        int duration,
        double fraction,
        bool up,
        bool wide = false
    )
    {
        color = harmonics;
        if (color == null)
            return;
        // Even at the maximum supported pitch excursion, stay below
        // Nyquist. A little string stiffness separates the upper partials.
        double hz = Guitar.Hertz(midi);
        count = Math.Min(Width, (int)((wide ? .24 : .38) * Player.Rate / hz));
        noise = default;
        random = (uint)(3221 * midi + skipped + (up ? 58902 : 74239));
        x1 = x2 = body = pickBody = 0;
        step = (color.Length / Stride - 1) * fraction / Math.Max(1, duration + skipped);
        frame = skipped * step;
        age = skipped;
        interval = -1;
        for (int k = 0; k < count; k++)
        {
            double rate = (k + 1) * hz * (1 + .000012 * k * (k + 2)) * Size / Player.Rate;
            // Retain upper partials lost to the pickup's finite analysis
            // window. Avoid boosting the noise floor above the cabinet.
            double frequency = rate * Player.Rate / Size;
            float upper = Math.Clamp((float)((frequency - 1300) / 3000), 0, 1);
            float rolloff = Math.Clamp((float)((frequency - 4600) / 2200), 0, 1);
            bank[k] = new()
            {
                Brightness = 1 + .24f * upper - .32f * rolloff,
                Phase = (float)((skipped * rate + 1277 * (k * k + 2) + (up ? 733 * k : 0)) % Size),
                Rate = (float)rate,
            };
        }
    }

    void Update(int next)
    {
        var source = color!;
        int index = next * Stride;
        float u = (float)(frame - next);
        interval = next;
        for (int k = 0; k < count; k++)
        {
            float from = source[index + k] * (1f / 255);
            float to = source[index + k + Stride] * (1f / 255);
            float change = to * to - from * from;
            ref var p = ref bank[k];
            p.Level = (from * from + change * u) * p.Brightness;
            p.Delta = change * (float)step * p.Brightness;
            if (k < Detuned)
            {
                int pitch = index + Width + k;
                float delta = source[pitch + Stride] - source[pitch];
                const float unit = .00014441f; // 1/4 cent as a fractional frequency
                p.Drift = (source[pitch] - 128 + delta * u) * unit;
                p.Glide = delta * unit * (float)step;
            }
        }
        for (int k = 0; k < Bands; k++)
        {
            int j = index + Width + Detuned + k;
            float from = source[j] * (1f / 255);
            float to = source[j + Stride] * (1f / 255);
            float value = Texture(from, k, next);
            float change = Texture(to, k, next + 1) - value;
            float gain = .5f * Filters[k].Level;
            noise[k].Level = gain * (value + u * change);
            noise[k].Delta = gain * change * (float)step;
        }
    }

    // The six residual bands are measured across the whole chord. A
    // cymbal leaking into a long sustain must not turn into a new pick
    // on *every* string. Retain the short, bright contact at the attack
    // and a much quieter, bounded cabinet floor while the string rings.
    // Use the control's position so seeking doesn't restart the contact.
    readonly float Texture(float level, int band, int point)
    {
        float energy = level * level;
        if (band < 3)
            return energy;
        float pick = Math.Clamp(1 - (float)(point / Math.Max(1e-12, step * (.072 * Player.Rate))), 0, 1);
        float limit = band switch
        {
            3 => .24f,
            4 => .14f,
            _ => .075f,
        };
        float floor = band switch
        {
            3 => .50f,
            4 => .32f,
            _ => .16f,
        };
        return Math.Min(energy, limit) * (floor + (1 - floor) * pick * pick);
    }

    float Friction()
    {
        random = unchecked(1664525u * random + 1013904223u);
        float x = unchecked((int)random) * (1f / 2147483648);
        float diff = x - x2;
        x2 = x1;
        x1 = x;
        float sum = 0;
        for (int k = 0; k < Bands; k++)
        {
            ref var r = ref noise[k];
            ref readonly var f = ref Filters[k];
            float value = f.Gain * diff + f.Pole * r.First + f.Damping * r.Second;
            r.Second = r.First;
            r.First = value;
            // A second bandpass keeps string friction near its measured
            // frequency instead of leaking it across the whole treble range.
            float filtered = f.Gain * (value - r.Input2) + f.Pole * r.Focus1 + f.Damping * r.Focus2;
            r.Input2 = r.Input1;
            r.Input1 = value;
            r.Focus2 = r.Focus1;
            r.Focus1 = filtered;
            sum += (k == Bands - 1 ? .76f * filtered + .37f * value : filtered) * r.Level;
            r.Level += r.Delta;
        }
        body += .56f * (sum - body);
        return body;
    }

    internal float Next(float ratio, float pick)
    {
        int next = Math.Min((int)frame, color!.Length / Stride - 2);
        if (next != interval)
            Update(next);
        frame += step;
        float total = 0;
        float snap = Math.Max(0, 1 - age / 1630f);
        float bite = snap * snap;
        ratio *= 1 + .0016f * bite;
        for (int k = 0; k < count; k++)
        {
            ref var p = ref bank[k];
            total += Sine[(int)p.Phase & (Size - 1)] * p.Level;
            p.Level += p.Delta;
            p.Phase += p.Rate * ratio * (1 + p.Drift);
            p.Drift += p.Glide;
            if (p.Phase >= Size)
                p.Phase -= Size;
        }
        // The existing electric sample supplies the short pick transient,
        // which a harmonic series by itself cannot express.
        float attack = Math.Min(1, age / 115f);
        total += Friction() * (.62f + .43f * bite);
        pickBody += .14f * (pick - pickBody);
        total *= 1 + .22f * bite;
        age++;
        return total * (.32f * 32768f * attack) + pick * .019f + (pick - .77f * pickBody) * .44f * bite;
    }
}
