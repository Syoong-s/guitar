using FretStudio.Music;

namespace FretStudio.Analysis;

// A quick change of fret often produces two good pitch detections.
// Join them only if the waveform keeps vibrating through the change.
// A pair of adjacent pitches or a weak second note alone is insufficient.
internal static class Legato
{
    const int Rate = Transcriber.SampleRate;
    const int Radius = 1100;

    static bool Stable(Detection n)
    {
        if (n.Pitch < 47 || n.Duration is < .10 or > 1.65 || n.Slide || n.TremoloBar || n.PhaseReset)
            return false;
        if (n.Cents is { } curve)
            foreach (int x in curve)
                if (Math.Abs(x) > 46)
                    return false;
        return true;
    }

    static bool Landing(Detection held, Detection target)
    {
        if (held.Pitch == target.Pitch || held.Cents is not { Length: >= 7 } path)
            return false;
        int step = StringGesture.LegatoStep(path, held.Duration);
        if (held.Pitch + step != target.Pitch)
            return false;
        // The second detection must straddle the actual finger change.
        double t = target.Time - held.Time;
        return StringGesture.Travel(StringGesture.Sample(path, (t - .03) / held.Duration), step) == 0
            && StringGesture.Travel(StringGesture.Sample(path, (t + .03) / held.Duration), step) == step;
    }

    // A second pitch detector can report the destination of a hammer-on
    // as a quiet new pluck. If kept, this asks another finger to play the
    // same pitch on a second string and often leaves a very short click.
    // Keep independent attacks, notes with their own tail and clear stereo
    // pairs. Uncertainty about the weaker note alone never removes it.
    internal static bool DoublesLanding(IReadOnlyList<Detection> notes, int index)
    {
        var n = notes[index];
        if (
            n.Velocity is <= 0 or > 24
            || n.Foreground
            || n.Restored
            || n.Repeated
            || n.IndependentFundamental
            || n.Strength >= .8
            || !Stable(n)
        )
            return false;
        for (int j = index - 1; j >= 0; j--)
        {
            var held = notes[j];
            if (n.Time - held.Time > 2.5)
                break;
            if (
                held.Strength < .8
                || held.Velocity < n.Velocity * 2.5
                || n.Time + n.Duration > held.Time + held.Duration + .03
                || n.Pan * held.Pan < 0 && Math.Min(Math.Abs((int)n.Pan), Math.Abs((int)held.Pan)) >= 32
            )
                continue;
            if (Landing(held, n))
                return true;
        }
        return false;
    }

    // Period similarity on a short window centered on 'at'. The two
    // sides share one energy denominator so a new attack after even a
    // very short mute is penalized. A silent window has zero confidence.
    static (double Period, double Confidence, double Energy) PeriodAt(
        ReadOnlySpan<float> audio,
        int at,
        int half,
        int low,
        int high
    )
    {
        double best = 0,
            energy = 0;
        int selected = 0;
        for (int lag = low; lag <= high; lag++)
        {
            int offset = at - half - (lag + 1) / 2;
            double power = 0,
                product = 0;
            for (int j = offset; j < offset + 2 * half; j++)
            {
                float a = audio[j],
                    b = audio[j + lag];
                power += a * a + b * b;
                product += a * b;
            }
            if (power < 1e-8 || 2 * product <= best * power)
                continue;
            best = 2 * product / power;
            energy = power;
            selected = lag;
        }
        return (selected, best, energy);
    }

    static bool Connected(GuitarPreview clip, Detection first, Detection second, out double change)
    {
        change = second.Time;
        int center = (int)Math.Round(change * Rate);
        if (center < Radius || center + Radius > clip.Samples)
            return false;
        Span<float> data = stackalloc float[4 * Radius];
        if (clip.ReadStereo(center - Radius, data) != Radius * 2)
            return false;
        // A stereo effect can invert one channel. Use a single polarity
        // throughout the transition and avoid canceling the entire note.
        double cross = 0;
        for (int k = 0; k < 2 * Radius; k++)
            cross += data[2 * k] * data[2 * k + 1];
        float sign = cross < 0 ? -1 : 1;
        for (int k = 0; k < 2 * Radius; k++)
            data[k] = .5f * (data[2 * k] + sign * data[2 * k + 1]);
        double a = Rate / Guitar.Hertz(first.Pitch),
            b = Rate / Guitar.Hertz(second.Pitch);
        int low = (int)Math.Floor(Math.Min(a, b) * .98),
            high = (int)Math.Ceiling(Math.Max(a, b) * 1.02);
        int half = Math.Max(44, (int)Math.Min(a, b)),
            hop = Math.Max(12, half / 2);
        double before = 0,
            after = 0,
            level = 0,
            confidence = 1;
        int count = 0;
        // Require several stable cycles at each pitch, not a ringing
        // chord or a smooth slide through both of them.
        for (int offset = 402; offset <= 706; offset += hop)
        {
            var left = PeriodAt(data, Radius - offset, half, low, high);
            var right = PeriodAt(data, Radius + offset, half, low, high);
            before += left.Period;
            after += right.Period;
            level += left.Energy;
            confidence = Math.Min(confidence, Math.Min(left.Confidence, right.Confidence));
            count++;
        }
        double gap = b - a;
        if (
            confidence < .80
            || Math.Abs(before / count - a) > Math.Abs(gap) * .21
            || Math.Abs(after / count - b) > Math.Abs(gap) * .21
        )
            return false;
        double energy = level / count,
            floor = 1,
            continuous = 1,
            last = 0,
            reverse = 0;
        int crossing = int.MaxValue;
        for (int t = -352; t <= 352; t += hop)
        {
            var current = PeriodAt(data, Radius + t, half, low, high);
            continuous = Math.Min(continuous, current.Confidence);
            floor = Math.Min(floor, current.Energy / energy);
            if (continuous < .43 || floor < .12)
                return false;
            double step = Math.Clamp((current.Period - a) / gap, 0, 1);
            if (step >= .5 && crossing == int.MaxValue)
                crossing = t;
            reverse += Math.Max(0, last - step);
            last = step;
        }
        if (crossing is < -286 or > 286 || reverse > .38 || last < .70)
            return false;
        // Require an uninterrupted envelope even when the two individual
        // frets are perfectly periodic. Strong interference vetoes a link.
        if (floor < .36 && continuous < .89 || continuous < .64 && (floor < .55 || confidence < .90))
            return false;
        // Sustain estimates sometimes overlap across a fret change. In
        // that case demand a single strong period on BOTH sides, with
        // no significant level dip or reversal during the handoff.
        if (
            first.Time + first.Duration - second.Time > .045
            && (confidence < .94 || continuous < .78 || floor < .6 || reverse > .2)
        )
            return false;
        change += (crossing - .5 * hop) / Rate;
        return true;
    }

    static bool Compatible(Detection first, Detection second)
    {
        double overlap = first.Time + first.Duration - second.Time;
        if (overlap < -.03 || second.IndependentFundamental || Math.Abs(first.Pan - second.Pan) > 24)
            return false;
        if (overlap <= .045)
            return Stable(first);
        if (first.Strength < .8 || first.TremoloBar || second.Restored || first.PhaseReset)
            return false;
        // A short residual can be detector lag. For longer overlaps the
        // first curve itself must already cross to the second pitch at
        // the reported attack. Retain notes with a distinct release.
        return overlap <= .14 && Stable(first) || overlap <= second.Duration + .03 && Landing(first, second);
    }

    static Detection? Motion(Detection left, Detection right, double change)
    {
        double duration = right.Time + right.Duration - left.Time;
        int delta = (right.Pitch - left.Pitch) * 100;
        int steps = (int)Math.Round(duration * PluckMap.Hz);
        var curve = new short[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            double t = left.Time + duration * i / steps;
            double x = StringGesture.Sample(left.Cents, (t - left.Time) / left.Duration);
            double y = delta + StringGesture.Sample(right.Cents, (t - right.Time) / right.Duration);
            curve[i] = (short)Math.Round(x + (y - x) * Math.Clamp(.5 + (t - change) / .016, 0, 1));
        }
        if (StringGesture.LegatoStep(curve, duration) * 100 != delta)
            return null;
        return left with
        {
            Duration = duration,
            Cents = curve,
            Slide = true,
            Ring = null,
            Expression = null,
            Harmonics = null,
        };
    }

    // The player can choose the single-guitar arrangement instead of
    // the lead. Only transfer a link when the same two attacks are in
    // its foreground and neither belongs to the rhythm player as well.
    internal sealed class Arrangement(List<Detection> mix, IReadOnlyList<Detection> rhythm)
    {
        int first,
            other;
        bool[]? removed;

        int Find(Detection note, Detection? target = null)
        {
            while (other < rhythm.Count && rhythm[other].Time < note.Time - .05)
                other++;
            for (int k = other; k < rhythm.Count && rhythm[k].Time < note.Time + .05; k++)
                if (rhythm[k].Pitch == note.Pitch && rhythm[k].Strength >= NoteFusion.Floor)
                    return -1;
            while (first < mix.Count && mix[first].Time < note.Time - .03)
                first++;
            for (int k = first; k < mix.Count && mix[k].Time <= note.Time + .03; k++)
            {
                var n = mix[k];
                if (
                    n.Pitch == note.Pitch
                    && n.Foreground
                    && n.Strength >= NoteFusion.Floor
                    && !n.Repeated
                    && (Stable(n) || target.HasValue && Landing(n, target.Value))
                )
                    return k;
            }
            return -1;
        }

        internal void Transfer(Detection a, Detection b, double change)
        {
            int left = Find(a, b),
                right = Find(b);
            if (
                left < 0
                || right <= left
                || Math.Abs(mix[right].Duration - b.Duration) > .12
                || !Compatible(mix[left], mix[right])
                || Motion(mix[left], mix[right], change) is not { } linked
            )
                return;
            mix[left] = linked;
            (removed ??= new bool[mix.Count])[right] = true;
        }

        internal void Finish()
        {
            if (removed == null)
                return;
            int next = 0;
            mix.RemoveAll(_ => removed[next++]);
        }
    }

    internal static void Join(
        List<Detection> notes,
        GuitarPreview clip,
        CancellationToken cancel,
        Arrangement? arrangement = null
    )
    {
        int previous = -1,
            written = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (n.Strength >= NoteFusion.Floor)
            {
                if (previous >= 0)
                {
                    var prior = notes[previous];
                    if (
                        Math.Abs(prior.Pitch - n.Pitch) is >= 1 and <= 3
                        && !n.Repeated
                        && n.Time - prior.Time is >= .11 and <= 1.3
                        && n.Time - prior.Time + n.Duration < 2.45
                        && Stable(n)
                        && Compatible(prior, n)
                        && Connected(clip, prior, n, out double change)
                        && Motion(prior, n, change) is { } linked
                    )
                    {
                        notes[previous] = linked;
                        arrangement?.Transfer(prior, n, change);
                        continue;
                    }
                }
                previous = written;
            }
            notes[written++] = n;
        }
        if (written < notes.Count)
            notes.RemoveRange(written, notes.Count - written);
        arrangement?.Finish();
    }
}
