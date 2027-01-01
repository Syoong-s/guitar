using FretStudio.Music;
using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// Once a bend arrives at its destination the network can stop associating
// that sound with the original fret. Follow the audible pitch while one
// string explains most of the signal. Never turn its tail into a new pick.
internal sealed class RingingPitch(PartialSpectrum signal, PitchField field, bool isolated)
{
    const int Hz = PluckMap.Hz;
    internal const int Limit = 500;

    bool Measure(int frame, int pitch, float guess, out float cents, bool continuous = false, bool fading = false)
    {
        cents = guess;
        if (signal.Level(frame) < (isolated ? .014f : .065f) * signal.Reference)
            return false;
        float f = Hertz(Bin(pitch)) * MathF.Pow(2, guess / 1200);
        float total = 0,
            power = 0,
            odd = 0,
            sum = 0,
            weight = 0;
        float largest = 0;
        foreach (var p in signal.At(frame))
        {
            float value = p.Level * p.Level;
            total += value;
            int h = (int)MathF.Round(p.Hz / f);
            if (h < 1 || h > 18)
                continue;
            float center = f * h * (1 + .000012f * (h * h - 1));
            float difference = p.Hz - center;
            float radius = Math.Min(.4f * f, 5.8f + .036f * center);
            if (Math.Abs(difference) > radius)
                continue;
            float d = 1731.23f * difference / center;
            if (Math.Abs(d) > 84)
                continue;
            float contribution = value * (1 - .45f * difference * difference / (radius * radius));
            power += contribution;
            largest = Math.Max(largest, contribution);
            if ((h & 1) != 0)
                odd += contribution;
            float w = contribution * Math.Min(1, center * .003f);
            sum += w * d;
            weight += w;
        }
        if (odd < .014f * power || weight <= 0)
            return false;
        cents = guess + sum / weight;
        // A fast mute may leave two or more steadily fading overtones
        // between picks. Require a clear harmonic family, a stable pitch
        // and a falling envelope to bridge a short model dropout.
        if (
            fading
            && power > .52f * total
            && largest < .93f * power
            && Math.Abs(sum) < 24 * weight
            && field.Sound(frame, pitch, (int)cents) > .19f
        )
            return true;
        if (power < .62f * total)
            return false;
        return Math.Abs(cents) <= PlayedTone.SlideLimit
            && (
                power > .88f * total
                || field.Sound(frame, pitch, (int)cents) > .42f
                || continuous
                    && field.Read(frame, pitch, PitchField.Sustain) > .49f
                    && field.Sound(frame, pitch) > .4f
            );
    }

    static Detection Shape(Detection n, ReadOnlySpan<float> path)
    {
        int length = path.Length;
        int count = Math.Min(256, length + 1);
        var curve = new short[count];
        for (int j = 0; j < count; j++)
        {
            float at = Math.Min(length - 1, j * length / (float)(count - 1));
            int k = (int)at;
            float v = path[k] + (path[Math.Min(k + 1, length - 1)] - path[k]) * (at - k);
            curve[j] = (short)MathF.Round(v);
        }
        return n with { Duration = length / (double)Hz, Cents = curve };
    }

    // Only leave the bend range during an exposed, continuous gesture.
    // Do not jump to a new pitch when the player mutes and picks again.
    // Represent an unusually wide movement as a same-string slide.
    internal Detection Slide(Detection n, int next)
    {
        if (!isolated || n.Pitch == 40 || n.Cents is not { } prior)
            return n;
        int at = Array.FindIndex(prior, c => Math.Abs((int)c) >= 260);
        if (at < 0)
            return n;
        int first = Start(n),
            end = Math.Min(Limit, Math.Min(signal.Frames, next) - first);
        int start = Math.Max(2, (int)Math.Round(at * n.Duration * Hz / (prior.Length - 1)) - 3);
        if (start + 6 >= end)
            return n;
        Span<float> pitch = stackalloc float[Limit];
        for (int j = 0; j < start; j++)
            pitch[j] = Position(n, first + j);
        int direction = Math.Sign((int)prior[at]);
        int stop = start,
            wide = 0;
        float last = pitch[start - 1],
            peak = 0;
        for (int j = start; j < end; j++)
        {
            int t = first + j;
            bool found = Measure(t, n.Pitch, last, out float value);
            // A glissando spreads energy over nearby bins. Predict the
            // next center from the last increment before trying wider steps.
            float velocity = last - pitch[j - 2];
            if (!found && direction * velocity > 16)
                found = Measure(t, n.Pitch, last + velocity, out value);
            if (!found && j < start + 24)
                found = Measure(t, n.Pitch, last + direction * 108, out value);
            // An exceptionally fast slide can cross two semitones per
            // 20 ms frame. It needs prior motion in the same direction.
            bool accelerating = j >= start + 2 && direction * velocity > 44;
            if (!found && accelerating && j < start + 24)
                found = Measure(t, n.Pitch, last + direction * 202, out value);
            if (
                !found
                || Math.Abs(value - last) > (accelerating ? 236 : 163)
                || value * direction < -45
                || signal.Level(t) > signal.Level(t - 1) * 2.6f
            )
                break;
            pitch[j] = last = value;
            stop = j + 1;
            peak = Math.Max(peak, Math.Abs(value));
            if (Math.Abs(value) >= 430)
                wide++;
        }
        if (
            wide < 5
            || stop < Steps(n) - 2
            || peak < 453
            || n.Pitch + Math.Round(peak / 100) * direction is < 41 or > 88
        )
            return n;
        var shape = Shape(n, pitch[..stop]);
        long low = (long)Math.Round(shape.Cents!.Min() / 100d);
        long high = (long)Math.Round(shape.Cents!.Max() / 100d);
        return Guitar.Positions(n.Pitch, 0).Any(t => t.Fret > 0 && t.Fret + low > 0 && t.Fret + high <= 24)
            ? shape
            : n;
    }

    // A slowly swelling sustained string may not cross the ensemble's
    // threshold until well after its first pick. Move the existing attack
    // only when the earlier peak wins, the pitch remains audible through
    // the whole gap, and no stronger new pluck intervenes.
    internal Detection EarlierAttack(Detection n, int earliest, PluckMap? guitar = null, PartEvidence? parts = null)
    {
        const int window = 26;
        int first = Start(n),
            length = Steps(n);
        if (n.Repeated || length < 9 || length + window >= 250 || first < earliest + 6)
            return n;
        float attack = field.Peak(first, n.Pitch, PitchField.Attack, -2, 2);
        if (attack > .81f)
            return n;
        float reference = signal.Level(first);
        if (reference < .15f * signal.Reference)
            return n;
        Span<float> before = stackalloc float[window + 1];
        float guess = Position(n, first),
            best = Math.Max(.69f, attack + .055f);
        // A separation mask can open late on a bent string. A pick
        // shared by the original guitar analysis and the lead classifier
        // may anchor the same string. Protect genuine repeated attacks.
        bool delayed =
            guitar != null
            && parts != null
            && n.Pitch >= 54
            && attack < .41f
            && guitar.Peak(first, n.Pitch, -2, 2) < .48f
            && parts.Stage.Peak(first, n.Pitch, PartHead.Lead) < .48f;
        int found = 0,
            misses = 0;
        for (int i = 1; i <= window && first - i >= earliest; i++)
        {
            int t = first - i;
            float onset = field.Read(t, n.Pitch, PitchField.Attack);
            if (delayed)
            {
                float source = guitar!.Read(t, n.Pitch);
                float lead = parts!.Stage.Read(t, n.Pitch, PartHead.Lead);
                if (
                    source > .8f
                    && lead > .52f
                    && onset > .14f
                    && parts.Stage.Peak(t, n.Pitch, PartHead.LeadSound, 1, 5) > .66f
                )
                    onset = Math.Max(onset, (source + lead) * .5f);
            }
            if (signal.Level(t) < .12f * reference || signal.Level(t) < .045f * signal.Reference)
                break;
            if (i > 1 && field.Read(t, n.Pitch, PitchField.Sustain) < .43f && onset < .55f)
                break;
            if (Measure(t, n.Pitch, guess, out float value, continuous: true) && Math.Abs(value) < 160)
                guess = value;
            else if (++misses > 1)
                break;
            before[i] = guess;
            if (i >= 5 && onset > best)
            {
                found = i;
                best = onset;
            }
        }
        if (found == 0)
            return n;
        var moved = n with { Time = (first - found) / (double)Hz };
        Span<float> samples = stackalloc float[256];
        for (int i = 0; i < found; i++)
            samples[i] = before[found - i];
        for (int j = 0; j < length; j++)
            samples[j + found] = Position(n, first + j);
        return Shape(moved, samples[..(found + length)]) with { Duration = n.Time + n.Duration - moved.Time };
    }

    internal Detection Extend(Detection n, int next)
    {
        int first = Start(n),
            duration = Steps(n);
        int end = Math.Min(Limit, Math.Min(signal.Frames, next) - first);
        if (n.Duration > 5 || duration < 6 || duration + (isolated ? 3 : 1) >= end)
            return n;
        int support = 0;
        float previous = 0;
        for (int i = duration - 5; i < duration; i++)
        {
            int t = first + i;
            if (Measure(t, n.Pitch, Position(n, t), out _))
                support++;
            previous += signal.Level(t) * .2f;
        }
        if (support < 3)
            return n;
        Span<float> tail = stackalloc float[Limit];
        int stop = duration;
        float guess = Position(n, first + duration - 1);
        bool moving = n.Cents?.Any(x => Math.Abs((int)x) > 48) == true;
        for (int i = duration; i < end; i++)
        {
            int t = first + i;
            float level = signal.Level(t);
            // A muted note may leave a quieter, nearly perfect copy of
            // its harmonics in the amplifier. Require corroboration to
            // cross a sharp break at the model's release.
            if (
                isolated
                && !moving
                && i < duration + 3
                && level < .52f * previous
                && field.Read(t, n.Pitch, PitchField.Sustain) < .35f
                && field.Sound(t, n.Pitch) < .36f
            )
                break;
            if (
                level > previous * 2.35f
                || level > previous * 1.42f
                    && field.Peak(t, n.Pitch + (int)MathF.Round(guess / 100), PitchField.Attack) > .84f
            )
                break;
            bool fading = !isolated && i < duration + 11 && level < previous * 1.30f;
            bool found = Measure(t, n.Pitch, guess, out float value, fading: fading);
            if (found && (Math.Abs(value) > 400 || !moving && Math.Abs(value) >= 60))
                break;
            if (!found)
            {
                if (i - stop >= 2)
                    break;
                tail[i] = guess;
                continue;
            }
            tail[i] = guess = value;
            stop = i + 1;
            previous = .73f * previous + .27f * level;
        }
        if (stop - duration < (isolated ? 4 : 2))
            return n;
        for (int j = 0; j < duration; j++)
            tail[j] = Position(n, first + j);
        return Shape(n, tail[..stop]);
    }
}
