using FretStudio.Music;
using static FretStudio.Analysis.NotePath;
using Peak = FretStudio.Analysis.PartialSpectrum.Peak;

namespace FretStudio.Analysis;

// Look beyond the bend range when one harmonic family dominates for
// the entire gesture. Do not cross to another string at a pitch crossing.
internal sealed class FretTravel(PartialSpectrum signal, GuitarPreview source)
{
    const int Hz = PluckMap.Hz,
        Max = 180;

    internal readonly record struct Sound(float Pitch, float Purity, float Level);

    Sound Measure(int t)
    {
        float level = signal.Level(t);
        if (level < .025f * signal.Reference)
            return default;
        ReadOnlySpan<Peak> row = signal.At(t);
        Peak main = default,
            second = default;
        float total = 0;
        foreach (var p in row)
        {
            total += p.Level * p.Level;
            if (p.Level > main.Level)
            {
                second = main;
                main = p;
            }
            else if (p.Level > second.Level)
                second = p;
        }
        if (total < 1e-10f)
            return default;
        float best = 0,
            measured = 0,
            purity = 0;
        for (int voice = 0; voice < 2; voice++)
        {
            float hz = voice == 0 ? main.Hz : second.Hz;
            if (voice == 1 && second.Level < .12f * main.Level)
                break;
            for (int divisor = 1; divisor <= 7; divisor++)
            {
                float centre = hz / divisor;
                if (centre < 78)
                    break;
                if (centre > 1395)
                    continue;
                float score = 0,
                    sum = 0,
                    weight = 0,
                    good = 0,
                    odd = 0;
                foreach (var p in row)
                {
                    int h = (int)MathF.Round(p.Hz / centre);
                    if (h < 1 || h > 18)
                        continue;
                    float multiple = h * (1 + .000012f * (h * h - 1));
                    float err = (p.Hz - centre * multiple) / Math.Min(.39f * centre, 4.7f + .031f * p.Hz);
                    if (Math.Abs(err) > 1.32f)
                        continue;
                    float v = p.Level * p.Level;
                    float w = v * Math.Max(.05f, 1f - err * err * .58f);
                    good += w;
                    if ((h & 1) != 0)
                        odd += w;
                    score += w / (.95f + .05f * h);
                    w *= Math.Min(1, p.Hz * .0035f);
                    sum += w * (p.Hz / multiple);
                    weight += w;
                }
                if (odd < .019f * good || score <= best)
                    continue;
                best = score;
                measured = sum / weight;
                purity = good / total;
            }
        }
        return new(measured == 0 ? 0 : 6900 + 1200 * MathF.Log2(measured / 440), purity, level / signal.Reference);
    }

    internal void Review(List<Detection> notes, CancellationToken cancel)
    {
        var row = new Sound[signal.Frames];
        for (int t = 0; t < row.Length; t++)
        {
            if ((t & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            row[t] = Measure(t);
        }
        int count = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            Detection n = notes[i];
            int skip = i;
            if (
                n.Strength >= NoteFusion.Floor
                && n.Pitch > 40
                && n.Duration >= .105
                && n.Duration < (Max - 3) / (float)Hz
                && (
                    (n.Duration >= .14 ? Trace(n, row, notes, i, out skip) : null)
                    ?? Launch(n, row, notes, i, out skip)
                )
                    is { } updated
            )
            {
                n = updated;
                i = skip;
            }
            notes[count++] = Descent(
                Falloff(Refine(n, row)),
                row,
                i + 1 < notes.Count ? Start(notes[i + 1]) : row.Length
            );
        }
        notes.RemoveRange(count, notes.Count - count);
    }

    // A sharp release can happen between two feature centres. Keep
    // the fret and endpoints, but let a dominant harmonic trace set the
    // timing of the movement within the next two frames.
    static Detection Refine(Detection n, Sound[] row)
    {
        if (
            n.Strength < NoteFusion.Floor
            || n.Slide
            || n.Duration < .15
            || n.Duration > 5
            || n.Cents is not { Length: >= 5 } curve
            || !curve.Any(c => Math.Abs((int)c) >= 66)
            || curve.Any(c => Math.Abs((int)c) > 396)
        )
            return n;
        int first = (int)Math.Floor(n.Time * Hz);
        if ((uint)first >= row.Length)
            return n;
        int count = Math.Min(row.Length - first, (int)Math.Ceiling((n.Time + n.Duration) * Hz) - first + 1);
        if (count < 6 || count > 253)
            return n;
        Span<float> change = stackalloc float[254];
        change[..count].Clear();
        bool improved = false;
        for (int i = 2; i < count - 1; i++)
        {
            int t = first + i;
            float pitch = Position(n, t);
            float before = Position(n, t - 2);
            float after = Position(n, t + 2);
            if (Math.Max(Math.Abs(pitch - before), Math.Abs(pitch - after)) < 95)
                continue;
            var v = row[t];
            if (v.Level < .065f || v.Purity < .48f)
                continue;
            float real = v.Pitch - n.Pitch * 100;
            float error = real - pitch;
            if (
                Math.Abs(error) < 38
                || Math.Abs(error) > 184
                || real < Math.Min(before, Math.Min(pitch, after)) - 24
                || real > Math.Max(before, Math.Max(pitch, after)) + 24
            )
                continue;
            float a = row[t - 1].Pitch - n.Pitch * 100,
                b = row[t + 1].Pitch - n.Pitch * 100;
            if (Math.Min(Math.Abs(a - real), Math.Abs(b - real)) > 59)
                continue;
            change[i] = error * Math.Clamp(3f * (v.Purity - .42f), .48f, .95f);
            if (Math.Abs(change[i]) > 3)
                improved = true;
        }
        if (!improved)
            return n;
        var result = (short[])curve.Clone();
        for (int k = 1; k < result.Length - 1; k++)
        {
            double u = Math.Clamp((n.Time + n.Duration * k / (result.Length - 1)) * Hz - first, 0, count - 1.00001);
            int j = (int)u;
            double corrected = result[k] + change[j] + (u - j) * (change[j + 1] - change[j]);
            result[k] = (short)Math.Clamp(Math.Round(corrected), -399, 399);
        }
        return n with { Cents = result };
    }

    // A slow downward shift may be divided between the two adjacent
    // fret labels. Track the fundamental itself through the final part
    // of the note. Never delete the following pick or join over a mute.
    internal Detection Descent(Detection n, Sound[] row, int next)
    {
        if (
            n.Strength < NoteFusion.Floor
            || n.Slide
            || n.Pitch < 47
            || n.Duration is < .17 or > 5
            || n.Cents?.Any(k => Math.Abs((int)k) >= 70) == true
        )
            return n;
        int last = Math.Min(signal.Frames - 1, (int)Math.Floor((n.Time + n.Duration) * Hz));
        int start = Math.Max(2, Math.Max(Start(n), last - 17));
        if (last - start < 7)
            return n;
        Span<float> path = stackalloc float[26];
        float root = Hertz(Bin(n.Pitch));
        int lo = -1,
            hi = -1,
            moved = 0,
            steady = 0;
        float before = 0;
        int reliable = 0;
        for (int t = start; t <= last; t++)
        {
            float level = signal.Level(t);
            float top = 0,
                current = 0;
            if (level > .085f * signal.Reference)
            {
                foreach (var peak in signal.At(t))
                {
                    if (peak.Hz > root * 2.18f)
                        break;
                    if (peak.Level < level * .38f)
                        continue;
                    int h = peak.Hz > root * 1.43f ? 2 : 1;
                    float pitch = 1200 * MathF.Log2(peak.Hz / (h * root));
                    float delta = pitch - before;
                    if (pitch > 67 || pitch < -380 || delta < -95 || delta > (lo < 0 ? 62 : 29))
                        continue;
                    float v = peak.Level * (1 - .0022f * Math.Abs(delta)) / (h == 1 ? 1 : 1.18f);
                    if (v <= top)
                        continue;
                    top = v;
                    current = pitch;
                }
            }
            float dominant = row[t].Pitch - n.Pitch * 100;
            if (
                row[t].Level > .12f
                && row[t].Purity > .79f
                && dominant is >= -380 and < 60
                && dominant - before is >= -96 and <= 33
            )
            {
                current = dominant;
                top = level;
            }
            if (top <= level * .31f)
            {
                if (moved >= 3 && before < -79 && (reliable >= 2 || before < -120))
                    break;
                lo = -1;
                before = 0;
                steady = moved = reliable = 0;
                continue;
            }
            if (lo < 0)
            {
                if (current >= -49)
                {
                    if (steady++ > 0 && before - current > 28)
                        lo = t - 1;
                }
                else if (steady > 0)
                    lo = t - 1;
                else
                    continue;
            }
            if (lo >= 0 && current < before - 14)
                moved++;
            if (lo >= 0 && current < -51 && Math.Abs(dominant - current) < 30 && row[t].Purity >= .72)
                reliable++;
            path[t - start] = before = current;
            hi = t;
        }
        if (lo >= start && hi == last && moved >= 2 && before < -54 && reliable > 0)
        {
            int limit = Math.Min(row.Length, Math.Min(next, last + 8));
            for (int t = last + 1; t < limit; t++)
            {
                float value = row[t].Pitch - n.Pitch * 100;
                if (
                    row[t].Purity < .75f
                    || row[t].Level < .09f
                    || value > before + 22
                    || value < before - 65
                    || value < -380
                )
                    break;
                if (value < before - 14)
                    moved++;
                reliable++;
                before = path[t - start] = value;
                hi = t;
            }
        }
        if (
            lo < start
            || moved < 3
            || before > -79
            || hi - lo < 3
            || last - hi > 6
            || Interrupted(lo, hi - 1, true)
        )
            return n;
        if (before > -125 && (reliable < 2 || n.Duration < .56))
            return n;
        bool match = false;
        for (int t = lo + 2; t <= hi; t++)
        {
            float hz = root * MathF.Pow(2, path[t - start] / 1200);
            if (signal.Find(t, hz, 6 + .016f * hz).Level >= .44f * signal.Level(t))
                match = true;
        }
        if (!match || !Guitar.Positions(n.Pitch, 0).Any(a => a.Fret + Math.Round(before / 100) > 0))
            return n;
        double duration = hi > last ? Math.Max(n.Duration, (hi + .4) / Hz - n.Time) : n.Duration;
        int size = Math.Clamp((int)Math.Round(duration * 100), 8, 255);
        var result = new short[size + 1];
        for (int i = 0; i <= size; i++)
        {
            double t = (n.Time + duration * i / size) * Hz;
            int j = (int)t;
            double value =
                t <= lo ? Position(n, t)
                : t >= hi ? before
                : path[j - start] + (t - j) * (path[j + 1 - start] - path[j - start]);
            result[i] = (short)Math.Round(value);
        }
        return n with { Cents = result, Slide = true, Duration = duration };
    }

    // A player can slide away from the last fret of a phrase and
    // mute without arriving at another sustained note. The ordinary
    // bend tracker can turn around at the boundary of its search.
    Detection Falloff(Detection n)
    {
        if (
            n.Strength < NoteFusion.Floor
            || n.Slide
            || n.Pitch < 48
            || n.Duration is < .22 or > 4.96
            || n.Cents is not { Length: >= 6 } bend
            || !bend.Any(x => x <= -156)
            || bend.Any(x => Math.Abs((int)x) > 400)
        )
            return n;
        int first = Start(n),
            length = Math.Min(Steps(n), signal.Frames - first);
        if (first < 0 || length < 10)
            return n;
        int k = Math.Max(4, length - 18);
        while (
            k < length - 2
            && (Position(n, first + k) > -134 || Position(n, first + k) - Position(n, first + k - 3) > -116)
        )
            k++;
        if (k >= length - 2)
            return n;
        int start = k - 2;
        float current = Position(n, first + start);
        float rate = (Position(n, first + k) - current) * .5f;
        if (rate > -34 || current > 102 || current < -62)
            return n;
        Span<float> offsets = stackalloc float[251];
        float origin = n.Pitch * 100;
        int good = 0,
            root = 0,
            last = start,
            streak = 0;
        int released = 0;
        for (int j = start + 1; j < length; j++)
        {
            float predict = current + Math.Min(rate, -26) * (j - last);
            float target = origin + predict;
            float top = 0,
                best = 0;
            int found = 0;
            float level = signal.Level(first + j);
            if (level < .031f * signal.Reference || target < 4030 || predict < -1220)
                break;
            foreach (var peak in signal.At(first + j))
            {
                if (peak.Level < .19f * level)
                    continue;
                for (int h = 1; h <= 5; h++)
                {
                    float offset = 6900 + 1200 * MathF.Log2(peak.Hz / (440 * h)) - origin;
                    float error = Math.Abs(offset - predict);
                    float step = (offset - current) / (j - last);
                    if (error > 99 || step > 15 || step < -189 || offset < -1200 || origin + offset < 4100)
                        continue;
                    float score = peak.Level * (1 - error / 130f) / (.76f + .24f * h);
                    if (score <= top)
                        continue;
                    top = score;
                    best = offset;
                    found = h;
                }
            }
            if (top < .173f * level)
            {
                if (j - last > 1)
                    break;
                continue;
            }
            float change = (best - current) / (j - last);
            if (change > -20)
            {
                if (++released > 1)
                    break;
            }
            else
                released = 0;
            if (found == 1)
                root++;
            for (int i = last + 1; i < j; i++)
                offsets[i] = current + change * (i - last);
            offsets[j] = best;
            if (last + 1 == j)
                streak++;
            rate = .6f * change + .4f * rate;
            last = j;
            current = best;
            good++;
        }
        if (
            current > -423
            || good < 6
            || root < 4
            || streak < 5
            || last < length - 4
            || Interrupted(first + start, first + last, true)
        )
            return n;
        if (!Guitar.Positions(n.Pitch, 0).Any(x => x.Fret + Math.Round(current / 100) > 0))
            return n;
        for (int i = 0; i <= start; i++)
            offsets[i] = Position(n, first + i);
        for (int i = last + 1; i <= length; i++)
            offsets[i] = current;
        var result = new short[length + 1];
        for (int i = 0; i <= length; i++)
        {
            double frame = Math.Clamp((n.Time + i * n.Duration / length) * Hz - first, 0, length - .00001);
            int j = (int)frame;
            result[i] = (short)Math.Round(offsets[j] + (frame - j) * (offsets[j + 1] - offsets[j]));
        }
        return n with { Cents = result, Slide = true };
    }

    static bool Steady(Sound x, float pitch) => x.Purity >= .66f && Math.Abs(x.Pitch - pitch) <= 42;

    // A fast change within the FFT window can split a partial or
    // move the best divisor by an octave. Prefer a peak consistent with
    // the two sustained endpoints when the unconstrained vote jumps.
    float Nearby(int t, float expected, float offset)
    {
        if (Math.Abs(offset - expected) < 121)
            return offset;
        float guess = 440 * MathF.Pow(2, (expected - 6900) / 1200);
        float top = 0,
            best = offset;
        foreach (var p in signal.At(t))
        {
            int h = (int)MathF.Round(p.Hz / guess);
            if (h < 1 || h > 9 || p.Level < signal.Level(t) * .29f)
                continue;
            float value = 6900 + 1200 * MathF.Log2(p.Hz / (440 * h));
            float delta = Math.Abs(value - expected);
            if (delta > 176)
                continue;
            float strength = p.Level * (1 - .0038f * delta) / MathF.Sqrt(h);
            if (strength <= top)
                continue;
            top = strength;
            best = value;
        }
        return best;
    }

    // A picked note can cross-fade into the resonance of the previous
    // one. Observe actual level on shorter windows: FFT peaks spread out
    // during a slide, but most of the wide-band signal remains audible.
    bool Interrupted(int left, int right, bool fading = false)
    {
        Span<float> samples = stackalloc float[2 * 330];
        float low = float.MaxValue,
            high = 0;
        int hop = Transcriber.SampleRate / Hz;
        for (int i = (left - 2) * hop; i < (right + (fading ? 0 : 2)) * hop; i += 110)
        {
            int n = source.ReadStereo(i, samples);
            float power = 0;
            for (int j = 0; j < 2 * n; j++)
                power += samples[j] * samples[j];
            if (fading && low < .047f * high && power > low * 6)
                return true;
            low = Math.Min(low, power);
            high = Math.Max(high, power);
        }
        return low < (fading ? .004f : .047f) * high;
    }

    float Similarity(int a, int z, float p, float q)
    {
        float x = 0,
            y = 0,
            sum = 0;
        float f = 440 * MathF.Pow(2, (p - 6900) / 1200);
        float g = 440 * MathF.Pow(2, (q - 6900) / 1200);
        for (int i = 1; i <= 11; i++)
        {
            float u = 0,
                v = 0;
            for (int j = 0; j < 4; j++)
            {
                u += signal.Find(a - j, f * i, Math.Min(f * .33f, 6 + i * f * .02f)).Level;
                v += signal.Find(z + j, g * i, Math.Min(g * .33f, 6 + i * g * .02f)).Level;
            }
            sum += u * v;
            x += u * u;
            y += v * v;
        }
        return sum / MathF.Sqrt(x * y + 1e-20f);
    }

    // Require stable pitches on both sides of the motion. Permit short
    // octave errors on the first plateau, never another fretted pitch.
    static bool Departure(Sound[] row, int first, int end, float origin, out int left)
    {
        left = first + 2;
        while (left < first + 5 && left < end && !Steady(row[left], origin))
            left++;
        int anchored = 0,
            uncertain = 0;
        while (left < end)
        {
            if (Steady(row[left], origin))
            {
                anchored++;
                uncertain = 0;
            }
            else if (
                anchored < 2
                || row[left].Level < .04f
                || row[left].Purity > .64f && Math.Abs(row[left].Pitch - origin) < 1110
                || ++uncertain > 5
            )
                break;
            left++;
        }
        left -= Math.Min(uncertain, 5);
        if (anchored < 4)
            return false;
        left--;
        return true;
    }

    static bool Arrival(Sound[] row, int left, int end, out int right, out float target)
    {
        right = left + 2;
        target = 0;
        for (; right + 6 < end && right - left <= 31; right++)
        {
            Sound a = row[right];
            if (a.Level < .025f)
                return false;
            if (a.Purity < .74f)
                continue;
            target = 100 * MathF.Round(a.Pitch / 100);
            int stable = 0;
            while (stable < 6 && Steady(row[right + stable], target))
                stable++;
            if (stable == 6)
                break;
        }
        if (right + 6 >= end || right - left > 31 || right - left < 3 || target is < 4100 or > 8800)
            return false;
        return true;
    }

    // Within the transition, restore at most two missing frames at once.
    // Motion with no intermediate pitches is more likely a pair of picks.
    bool Track(Sound[] row, Span<float> curve, int first, int left, int right, float origin, float move)
    {
        float distance = Math.Abs(move);
        int measured = 0,
            interior = 0,
            missing = 0,
            heard = 0,
            natural = 0;
        float max = 0,
            min = 10,
            last = 0;
        for (int j = left; j <= right; j++)
        {
            var s = row[j];
            max = Math.Max(max, s.Level);
            min = Math.Min(min, s.Level);
            if (j == left || j == right)
                continue;
            float at = (j - left) / (float)(right - left);
            float expected = move * at;
            float offset = s.Pitch - origin;
            static float Apart(float x) => Math.Abs(x - 1200 * MathF.Round(x / 1200));
            if (s.Purity > .35f && Apart(offset) > 57 && Apart(offset - move) > 57)
                heard++;
            else if (
                j > left + 1
                && j < right - 1
                && s.Purity > .86f
                && (Apart(offset - move) < 39 || Apart(offset) < 39)
            )
                return false;
            offset += 1200 * MathF.Round((expected - offset) / 1200);
            if (Math.Abs(offset - expected) < 100 && s.Purity > .57f)
                natural++;
            offset = Nearby(j, origin + expected, origin + offset) - origin;
            float progress = offset / move;
            if (
                s.Purity > .34f
                && Math.Abs(offset - expected) < Math.Min(255, 72 + .15f * distance)
                && progress is > -.08f and < 1.08f
                && (offset - last) * Math.Sign(move) > -53
                && Math.Abs(offset - last) < 365 * (1 + missing)
            )
            {
                measured++;
                if (progress > .116f && progress < .884f)
                    interior++;
                missing = 0;
                last = offset;
            }
            else
            {
                if (++missing > 2)
                    return false;
                offset = expected;
            }
            curve[j - first] = offset;
        }
        if (distance < 98 * (right - left) && natural < .71f * (right - left - 1))
            return false;
        if (
            heard < 2
            || min < .10 * max
            || measured < (right - left - 1) * .57f
            || interior < 2
            || Interrupted(left, right)
            || Math.Abs(last - move) > 355 * (1 + missing)
        )
            return false;
        return true;
    }

    // A repick on the destination fret must keep its own attack.
    static int Endpoint(
        Sound[] row,
        Span<float> curve,
        List<Detection> notes,
        int skip,
        int first,
        int end,
        int right,
        float origin,
        float target
    )
    {
        int stop = right;
        while (stop < end && Steady(row[stop], target))
        {
            if (stop > right + 2 && skip + 1 < notes.Count && Start(notes[skip + 1]) <= stop)
                break;
            if (stop > right + 5 && row[stop].Level > 2.4f * row[stop - 1].Level)
                break;
            if (
                stop > right + 5
                && row[stop].Level < .26f * row[stop - 4].Level
                && (stop + 1 >= end || row[stop + 1].Level < .25f * row[stop - 4].Level)
            )
                break;
            curve[stop - first] = row[stop].Pitch - origin;
            stop++;
        }
        return stop;
    }

    // Octave correction can also fold a low backing chord into a
    // plausible path. Before erasing a detected attack at the landing
    // fret, require at least one intermediate pitch in the original
    // register. Allow octave-only tracking when there is no such attack.
    internal static bool Crossed(ReadOnlySpan<Sound> transition, float origin, float move)
    {
        foreach (var point in transition)
        {
            float progress = (point.Pitch - origin) / move;
            if (point.Purity > .35f && progress is > .08f and < .92f)
                return true;
        }
        return false;
    }

    // A short upward slide can reach the end of the bend detector's
    // search range before either plateau lasts long enough to be a note.
    // Require the actual start and landing, and follow the intervening
    // harmonics before consuming any spurious picks inside the transition.
    Detection? Launch(Detection n, Sound[] row, List<Detection> notes, int index, out int skip)
    {
        skip = index;
        int first = Start(n);
        if (n.Slide || first < 0 || first + 12 >= row.Length || Math.Abs(Position(n, first)) > 55)
            return null;
        bool moving = n.Cents is { Length: >= 3 } c && c.Max() >= 172;
        if (
            !moving
            && (
                index + 1 == notes.Count
                || Start(notes[index + 1]) > first + 14
                || notes[index + 1].Pitch < n.Pitch + 3
            )
        )
            return null;
        int end = Math.Min(first + Max, row.Length);
        float origin = 100 * n.Pitch;
        int count = 0,
            left = first;
        for (int j = first; j < Math.Min(end, first + 11); j++)
        {
            if (Steady(row[j], origin))
            {
                if (j - left > 3)
                    break;
                left = j;
                count++;
            }
            if (j > left + 2 || row[j].Pitch > origin + 72 && row[j].Purity > .79)
                break;
        }
        if (left < first + 2 || count < 2 || left >= first + Steps(n) + 2)
            return null;
        if (
            !Arrival(row, left, end, out int right, out float target)
            || target < origin + 450
            || target > origin + 1200
            || right > first + 25
            || right > first + Steps(n) + 7
            || right - left < 4
            || right - left > 18
        )
            return null;
        float move = target - origin;
        if (!Guitar.Positions(n.Pitch, 0).Any(t => t.Fret > 0 && t.Fret + move / 100 <= 24))
            return null;
        Span<float> curve = stackalloc float[Max + 1];
        for (int j = first; j <= left; j++)
            curve[j - first] = Steady(row[j], origin) ? row[j].Pitch - origin : Math.Clamp(Position(n, j), -42, 42);
        if (!Track(row, curve, first, left, right, origin, move))
            return null;
        int direct = 0;
        for (int j = left + 1; j < right; j++)
        {
            var q = row[j];
            float step = q.Pitch - origin;
            if (q.Purity > .5 && step > 54 && step < move - 54 && Math.Abs(step - curve[j - first]) < 104)
                direct++;
        }
        float likeness = Similarity(Math.Max(left, first + 3), right, origin, target);
        if (likeness < .56f || (direct < 1 || !moving) && likeness < .79f)
            return null;
        for (int i = index + 1; i < notes.Count; i++)
        {
            var a = notes[i];
            int frame = Start(a);
            if (frame > right + 1)
                break;
            if (frame <= left || a.Pitch <= n.Pitch || a.Pitch * 100 > target + 72)
                return null;
            bool landing = Math.Abs(a.Pitch * 100 - target) <= 88;
            if (landing && (direct < 1 || a.Strength >= .9))
                return null;
            if (
                !landing
                && (
                    a.Strength > .78 && likeness < .8
                    || Math.Abs(a.Pitch * 100 - origin - curve[Math.Min(right - 1, frame) - first]) > 620
                )
            )
                return null;
            skip = i;
        }
        int stop = Endpoint(row, curve, notes, skip, first, end, right, origin, target);
        if (stop < right + 6)
            return null;
        return Gesture(n, curve, first, stop, true);
    }

    Detection? Trace(Detection n, Sound[] row, List<Detection> notes, int index, out int skip)
    {
        skip = index;
        int first = Start(n);
        if ((uint)first >= row.Length)
            return null;
        int end = Math.Min(first + Max, row.Length);
        float origin = n.Pitch * 100;
        if (!Departure(row, first, end, origin, out int left))
            return null;
        if (
            left < first + 5
            || left > first + Steps(n) + 4
            || left + 9 >= end
            || index + 1 < notes.Count && Start(notes[index + 1]) < left - 1
        )
            return null;
        if (!Arrival(row, left, end, out int right, out float target))
            return null;
        float move = target - origin,
            distance = Math.Abs(move);
        if (distance < 300 || distance > 1200 || distance > 296 * (right - left))
            return null;
        Span<float> curve = stackalloc float[Max + 1];
        for (int j = first; j <= left; j++)
            curve[j - first] = Steady(row[j], origin) ? row[j].Pitch - origin : Math.Clamp(Position(n, j), -43, 43);
        if (!Track(row, curve, first, left, right, origin, move))
            return null;
        for (int k = index + 1; k < notes.Count; k++)
        {
            var a = notes[k];
            int frame = Start(a);
            if (frame > right + 2)
                break;
            if (
                a.Strength >= NoteFusion.Floor
                && (
                    frame < left - 1
                    || Math.Abs(a.Pitch * 100 - target) <= 86
                        && !Crossed(row.AsSpan(left + 1, right - left - 1), origin, move)
                    || Math.Abs((a.Pitch * 100 - origin) - curve[Math.Clamp(frame, first, right - 1) - first]) > 260
                        && Math.Abs(a.Pitch * 100 - target) > 86
                )
            )
                return null;
            skip = k;
        }
        float agreement = Similarity(left, right, origin, target);
        if (agreement < (skip == index ? .66f : .79f))
            return null;
        if (distance < 88 * (right - left))
        {
            float previous = 0;
            for (int j = left + 1; j <= right; j++)
            {
                float now = j == right ? move : curve[j - first];
                if (Math.Abs(now - previous) > Math.Max(137, 2.5f * distance / (right - left)))
                    return null;
                previous = now;
            }
        }
        int stop = Endpoint(row, curve, notes, skip, first, end, right, origin, target);
        if (stop < first + Steps(n) - 3 || stop < right + 6)
            return null;
        return Gesture(n, curve, first, stop, move < 0 || distance > 400);
    }

    static Detection? Gesture(Detection n, Span<float> curve, int first, int stop, bool slide)
    {
        int length = stop - first;
        curve[length] = curve[length - 1];
        var path = new short[length + 1];
        for (int k = 0; k <= length; k++)
        {
            double frame = Math.Clamp(k + n.Time * Hz - first, 0, length - .00001);
            int j = (int)frame;
            path[k] = (short)
                Math.Clamp((int)Math.Round(curve[j] + (frame - j) * (curve[j + 1] - curve[j])), -1200, 1200);
        }
        int low = (int)Math.Round(path.Min() / 100d),
            high = (int)Math.Round(path.Max() / 100d);
        if (!Guitar.Positions(n.Pitch, 0).Any(t => t.Fret + low > 0 && t.Fret + high <= 24))
            return null;
        return n with { Duration = length / (double)Hz, Cents = path, Slide = slide };
    }
}
