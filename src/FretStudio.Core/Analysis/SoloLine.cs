using FretStudio.Music;
using static FretStudio.Analysis.NotePath;
using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

// A note-level check independent of the part mask. Re-enter only on
// a real neural onset, with new energy on several guitar partials.
// A steady chord, an echo or a late finger vibrato is not a new pick.
internal sealed class SoloLine
{
    internal readonly record struct Stroke(int Frame, int Pitch, short[] Path, bool Moving, bool Shared)
    {
        internal int End => Frame + Path.Length;
    }

    static float Frequency(int cents) => 440f * MathF.Pow(2, (cents - 6900) / 1200f);

    readonly Stroke[] strokes;
    readonly float[] centers;
    internal ReadOnlySpan<Stroke> Strokes => strokes;

    static bool HasBacking(PartMap stage, int t, int pitch)
    {
        int classes = 0;
        for (int k = 40; k <= pitch - 2; k++)
        {
            if (stage.Peak(t, k, PartHead.Rhythm, -5, 2) < .62f || stage.Peak(t, k, PartHead.Attack, -5, 2) < .55f)
                continue;
            int sustained = 0;
            for (int j = 1; j <= 9; j++)
                if (stage.Read(t + j, k, PartHead.RhythmSound) > .65f)
                    sustained++;
            if (sustained < 6)
                continue;
            int key = 1 << (k % 12);
            if (classes != 0 && key != classes)
                return true;
            classes = key;
        }
        return false;
    }

    // Short excerpts may not contain four independent solo entrances.
    // Before doing a spectral pass require distinct attacks with two
    // sustained backing tones. Only accept a split if the measured
    // string motion confirms multiple pitches over that backing.
    internal static bool OverChords(
        PartEvidence parts,
        IReadOnlyList<Detection> hits,
        Func<PartialSpectrum> spectrum,
        CancellationToken cancel
    )
    {
        var stage = parts.Stage;
        int previous = -10,
            candidates = 0;
        foreach (var n in hits)
        {
            int t = Start(n);
            if (
                n.Strength < NoteFusion.Floor
                || n.Pitch < 55
                || t - previous < 9
                || stage.Peak(t, n.Pitch, PartHead.Lead) < .42f
                || stage.Peak(t, n.Pitch, PartHead.LeadSound, 1, 6) < .55f
                || !HasBacking(stage, t, n.Pitch)
            )
                continue;
            previous = t;
            if (++candidates >= 3)
                break;
        }
        if (candidates < 3)
            return false;
        var line = Find(parts, spectrum(), null, cancel);
        if (line == null)
            return false;
        int count = 0,
            shared = 0,
            first = -1,
            firstPitch = -1;
        bool change = false;
        foreach (var pick in line.strokes)
        {
            if (!pick.Moving || pick.Path.Length < 12 || !HasBacking(stage, pick.Frame, pick.Pitch))
                continue;
            if (first < 0)
            {
                first = pick.Frame;
                firstPitch = pick.Pitch;
            }
            if (pick.Pitch != firstPitch)
                change = true;
            count++;
            if (pick.Shared)
                shared++;
            if (count >= 3 && change && shared >= 2 && pick.Frame - first >= 2 * Hz)
                return true;
        }
        return false;
    }

    SoloLine(List<Stroke> notes, int length)
    {
        strokes = notes.ToArray();
        centers = new float[length];
        foreach (var note in strokes)
        {
            if (!note.Shared)
                continue;
            for (int i = 0; i < note.Path.Length; i++)
                centers[note.Frame + i] = Frequency(100 * note.Pitch + note.Path[i]);
        }
    }

    static bool Fresh(PartialSpectrum signal, int t, int pitch)
    {
        float f = (float)Guitar.Hertz(pitch);
        float all = 0,
            growth = 0,
            odd = 0,
            low = 0;
        int distinct = 0;
        for (int h = 1; h <= 12; h++)
        {
            float hz = f * h * (1 + .000012f * (h * h - 1));
            if (hz > 8000)
                break;
            float radius = Math.Min(.34f * f, 5 + .016f * hz);
            float before = 0,
                after = 0;
            for (int j = 0; j < 6; j++)
            {
                before += signal.Find(t - j - 2, hz, radius).Level;
                after += signal.Find(t + j + 1, hz, radius).Level;
            }
            after /= 6;
            before /= 6;
            all += after;
            float rise = Math.Max(0, after - before);
            if (h <= 3)
                low += after;
            if ((h & 1) != 0)
                odd += after;
            growth += rise;
            if (rise > .028f * signal.Reference)
                distinct++;
        }
        return distinct >= 3
            && all > .50f * signal.Reference
            && growth > .235f * all
            && low > .23f * all
            && odd > .23f * all;
    }

    // A switch between two stationary strings can look like a sloped
    // line after smoothing. Require simultaneous motion of independent
    // partials at intermediate pitches, not just two loud end points.
    static bool Gliding(PartialSpectrum signal, short[] trace, int start, int end, int pitch)
    {
        int high = 0,
            low = 0,
            travel = 0,
            matched = 0;
        for (int t = start; t < end; t++)
        {
            int cents = trace[t] - 100 * pitch;
            high = Math.Max(high, cents);
            low = Math.Min(low, cents);
            if (t <= start || t >= end - 1)
                continue;
            int delta = trace[t + 1] - trace[t - 1];
            if (Math.Abs(delta) < 20 || Math.Abs(delta) > 80)
                continue;
            travel += Math.Abs(delta);
            float a = Frequency(trace[t - 1]);
            float b = Frequency(trace[t + 1]);
            int good = 0,
                odd = 0;
            for (int h = 1; h <= 12; h++)
            {
                float factor = h * (1 + .000012f * (h * h - 1));
                float left = a * factor,
                    right = b * factor;
                if (Math.Min(left, right) > 7800)
                    break;
                var before = signal.Find(t - 1, left, 3 + .012f * left);
                var after = signal.Find(t + 1, right, 3 + .012f * right);
                if (Math.Min(before.Level, after.Level) < .026f * signal.Reference)
                    continue;
                float difference = (after.Hz - before.Hz) * 1731 / left;
                if (Math.Sign(difference) != Math.Sign(delta) || Math.Abs(difference - delta) > 16)
                    continue;
                good++;
                if ((h & 1) != 0)
                    odd++;
            }
            if (good >= 2 && odd > 0)
                matched += Math.Abs(delta);
        }
        return Math.Max(high, -low) >= 78
            && Math.Max(high, -low) <= 370
            && high - low >= 78
            && matched >= 85
            && matched >= .24f * travel;
    }

    internal static SoloLine? Find(
        PartEvidence parts,
        PartialSpectrum signal,
        HarmonyLine? parallel,
        CancellationToken cancel
    )
    {
        var trace = StringRidges.Trace(signal, cancel);
        List<Stroke> found = [];
        for (int first = 0; first < trace.Length; )
        {
            cancel.ThrowIfCancellationRequested();
            int start = first++;
            while (first < trace.Length && Math.Abs(trace[first] - trace[first - 1]) <= 40)
                first++;
            int length = first - start;
            if (length < 8)
                continue;
            int prior = found.Count == 0 ? 0 : Math.Max(found[^1].Frame + 6, found[^1].End - 6);
            for (int t = Math.Max(prior, start - 6); t < first - 5; t++)
            {
                int initial = Math.Clamp(t + 2, start, first - 1);
                int pitch = (trace[initial] + 50) / 100;
                if (pitch < 55 || pitch > 87 || parallel?.Active(t) == true)
                    continue;
                var m = parts.Stage;
                float attack = m.Read(t, pitch, PartHead.Attack);
                if (
                    attack < .63f
                    || attack <= m.Peak(t, pitch, PartHead.Attack, -2, -1)
                    || attack < m.Peak(t, pitch, PartHead.Attack, 1, 2)
                )
                    continue;
                float role = m.Peak(t, pitch, PartHead.Lead);
                float held = m.Peak(t, pitch, PartHead.LeadSound, 1, 6);
                if (held < .55f || role < .35f)
                    continue;
                float accompaniment = m.Peak(t, pitch, PartHead.Rhythm);
                bool ambiguous = accompaniment > .56f && held > .61f;
                int from = Math.Max(t, start);
                int stop = Math.Min(t + 200, first);
                for (int j = t + 6; j < stop; j++)
                {
                    if (
                        m.Read(j, pitch, PartHead.Attack) > .82f
                        && m.Peak(j, pitch, PartHead.Lead) > .62f
                        && Fresh(signal, j, pitch)
                    )
                    {
                        stop = j;
                        break;
                    }
                }
                if (stop - from < 7)
                    continue;
                bool moving = Gliding(signal, trace, from, stop, pitch);
                if (!moving)
                {
                    if (!ambiguous || stop - from < 9 || attack < .70f || !Fresh(signal, t, pitch))
                        continue;
                    if (role < .81f || role < accompaniment + .02f)
                    {
                        // For a buried high string require multiple lower
                        // chord attacks, plus a dominant, lasting ridge.
                        int below = 0;
                        for (int k = 40; k < pitch; k++)
                            if (m.Peak(t, k, PartHead.Rhythm, -6, 2) > .57f)
                                below++;
                        if (pitch < 62 || below < 3 || stop - from < 15 || role < .37f || from == t)
                            continue;
                    }
                }
                else if (role < .59f && !ambiguous)
                    continue;
                if (t < start - 2 && !Fresh(signal, t, pitch))
                    continue;
                var curve = new short[stop - t];
                for (int j = t; j < stop; j++)
                {
                    int at = Math.Max(start, j);
                    float cents =
                        (trace[Math.Max(start, at - 1)] + 2 * trace[at] + trace[Math.Min(at + 1, stop - 1)]) * .25f
                        - 100 * pitch;
                    curve[j - t] = (short)Math.Clamp(MathF.Round(cents), -400, 400);
                }
                if (Math.Abs((int)curve[0]) > 58)
                    continue;
                if (!moving && ambiguous && SmallBend.Refine(signal, t, pitch, curve))
                    moving = true;
                found.Add(new(t, pitch, curve, moving, ambiguous));
                t = stop - 1;
            }
        }
        return found.Count == 0 ? null : new SoloLine(found, trace.Length);
    }

    // A mask prior is needed only when the rhythm model claims the same
    // attack. Keep the original stereo evidence on all other frequencies.
    internal void Guide(int t, Span<float> mask, int size)
    {
        if ((uint)t >= centers.Length || centers[t] == 0)
            return;
        float f = centers[t] * size / Transcriber.SampleRate;
        float gain = t > 0 && t + 1 < centers.Length && centers[t - 1] > 0 && centers[t + 1] > 0 ? .80f : .48f;
        for (int h = 1; h <= 12; h++)
        {
            float c = f * h * (1 + .000012f * (h * h - 1));
            if (c >= mask.Length)
                break;
            float width = Math.Min(.37f * f, 2 + .013f * c);
            for (int k = Math.Max(1, (int)(c - width)); k <= Math.Min(c + width, mask.Length - 1); k++)
            {
                float d = (k - c) / width;
                mask[k] = Math.Max(mask[k], gain * Math.Min(1, 1.5f * (1 - d * d)));
            }
        }
    }

    static bool Moving(Detection n) => n.Slide || n.Cents?.Any(c => Math.Abs((int)c) >= 65) == true;

    // The highest partial of a driven string can get its own TAB digit
    // and force the real note onto a wound string far up the neck. Remove
    // it only if it shadows the same bend and has no independent onset.
    static bool Overtone(Detection n, Stroke pick, PartEvidence parts)
    {
        if (
            !pick.Moving
            || n.Slide
            || n.IndependentFundamental
            || Math.Abs(Start(n) - pick.Frame) > 3
            || n.Pitch - pick.Pitch is not (12 or 19 or 24 or 28 or 31)
            || parts.Stage.Peak(pick.Frame, n.Pitch, PartHead.Attack) > .56f
            || n.Cents == null
        )
            return false;
        int samples = 0,
            close = 0;
        int stop = Math.Min(pick.End, Start(n) + Steps(n));
        for (int t = Math.Max(Start(n), pick.Frame); t < stop; t++)
        {
            var v = pick.Path[t - pick.Frame];
            if (Math.Abs((int)v) < 35)
                continue;
            samples++;
            if (Math.Abs(Position(n, t) - v) < 40)
                close++;
        }
        return samples >= 3 && close >= .7 * samples;
    }

    // Do not relabel a correctly transcribed bend, or copy the same
    // trajectory onto a second, independently held string.
    internal void Assign(List<Detection> line, PartEvidence parts, CancellationToken cancel)
    {
        int cursor = 0;
        foreach (var pick in strokes)
        {
            cancel.ThrowIfCancellationRequested();
            while (cursor < line.Count && Start(line[cursor]) < pick.Frame - 5)
                cursor++;
            int index = -1,
                late = -1;
            bool occupied = false;
            for (int j = cursor; j < line.Count && Start(line[j]) < pick.End; j++)
            {
                var n = line[j];
                int distance = Start(n) - pick.Frame;
                if (n.Pitch == pick.Pitch && Math.Abs(distance) <= 4)
                    index = j;
                else if (n.Pitch == pick.Pitch && distance > 4 && late < 0)
                    late = j;
                if (Math.Abs(distance) <= 4 && (Moving(n) || n.Velocity >= 57))
                    occupied = true;
            }

            int t = pick.Frame,
                pitch = pick.Pitch;
            bool delayed = false;
            if (
                index < 0
                && late >= 0
                && !Moving(line[late])
                && !line[late].Repeated
                && Start(line[late]) - t <= 20
                && parts.Peak(Start(line[late]), pitch, PartHead.Attack) < .45f
            )
            {
                delayed = true;
                index = late;
            }
            if (index >= 0 && !delayed && (!pick.Moving || line[index].Slide))
                continue;
            if (
                index < 0
                && (
                    occupied
                    || !pick.Shared
                    || parts.Stage.Peak(t, pitch, PartHead.Lead) < .80f
                    || pick.Path.Length < 12
                )
            )
                continue;

            bool harmonic = false;
            if (pick.Moving)
            {
                for (int j = cursor; j < line.Count && Start(line[j]) <= t + 3; j++)
                {
                    if (j == index || !Overtone(line[j], pick, parts))
                        continue;
                    line.RemoveAt(j);
                    if (index > j)
                        index--;
                    j--;
                    harmonic = true;
                }
            }
            if (index >= 0 && !delayed && !harmonic)
            {
                var n = line[index];
                int count = 0,
                    wrong = 0;
                bool subtle = pick.Path.Max() < 65 && pick.Path.Min() > -45;
                for (int j = 2; j < pick.Path.Length; j++)
                {
                    if (Math.Abs((int)pick.Path[j]) < (subtle ? 45 : 65))
                        continue;
                    count++;
                    if (
                        Start(n) + Steps(n) <= t + j
                        || Math.Abs(Position(n, t + j) - pick.Path[j]) > (subtle ? 19 : 42)
                    )
                        wrong++;
                }
                if (wrong < 3 || wrong * 3 < count || !subtle && n.Duration > pick.Path.Length / (double)Hz + .18)
                    continue;
                if (subtle && Moving(n))
                    continue;
            }
            // Preserve a real second stroke, in particular a re-picked
            // pre-bend. Never extend the new contour through it.
            int length = pick.Path.Length;
            for (int j = cursor; j < line.Count && Start(line[j]) < t + length; j++)
                if (j != index && line[j].Pitch == pitch && Start(line[j]) > t)
                    length = Start(line[j]) - t;
            if (length < 5)
                continue;
            var prior =
                index < 0
                    ? new Detection(t / (double)Hz, length / (double)Hz, pitch, .86) { Velocity = 80 }
                    : line[index];
            var updated = prior with
            {
                Time = delayed ? t / (double)Hz : prior.Time,
                Duration = length / (double)Hz,
                Strength = Math.Max(.82, prior.Strength),
                Cents = pick.Path[..length],
                HoldFrom = null,
                Ring = null,
                Foreground = true,
                Restored = false,
                Harmonics = null,
                Expression = null,
            };
            if (index >= 0)
                line.RemoveAt(index);
            int insert = cursor;
            while (insert < line.Count && line[insert].Time < updated.Time)
                insert++;
            line.Insert(insert, updated);
        }
    }
}
