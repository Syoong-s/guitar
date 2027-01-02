using FretStudio.Music;
using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

// Two harmonised guitars can move in lockstep. A short role window may
// then call every upper voice "rhythm", and the isolated tracks simply
// confirm that mistake. Check for parallel attacks on the unsplit guitar
// bus before applying either the role mask or the six-string limit.
internal sealed class HarmonyLine
{
    internal readonly record struct Pair(int Frame, int Upper, int Lower, float Score);

    readonly record struct Stroke(int Frame, int Count, int High, float Brightness, Pair[] Choices);

    readonly record struct Evidence(int Pitch, float Body, float Fresh, float Attack, float Role);

    readonly Pair[] picks;
    readonly int[] nearest;
    internal ReadOnlySpan<Pair> Picks => picks;

    internal bool Active(int frame) => (uint)frame < nearest.Length && nearest[frame] >= 0;

    HarmonyLine(Pair[] notes, int frames)
    {
        picks = notes;
        nearest = new int[frames];
        Array.Fill(nearest, -1);
        for (int i = 0; i < notes.Length; i++)
        {
            var p = notes[i];
            int end = Math.Min(p.Frame + 16, i + 1 < notes.Length ? notes[i + 1].Frame : frames);
            for (int f = Math.Max(0, p.Frame - 1); f < Math.Min(end, frames); f++)
                nearest[f] = i;
        }
    }

    // Ignore a mere octave coincidence. An upper note should bring a
    // new family of partials, including energy outside the even harmonics.
    static (float Body, float Fresh) Power(PartialSpectrum signal, int frame, int pitch)
    {
        float f = (float)Guitar.Hertz(pitch);
        float sum = 0,
            attack = 0,
            odd = 0,
            first = 0;
        for (int h = 1; h <= 9; h++)
        {
            float hz = f * h * (1 + .000012f * (h * h - 1));
            if (hz > 6300)
                break;
            float width = Math.Min(.35f * f, 5f + .015f * hz);
            float before = 0,
                after = 0;
            for (int t = -5; t <= -2; t++)
                before += signal.Find(frame + t, hz, width).Level;
            for (int t = 1; t <= 6; t++)
                after += signal.Find(frame + t, hz, width).Level;
            float value = after / 6;
            float weight = 1 / (.68f + .23f * h);
            sum += weight * value;
            attack += weight * Math.Max(0, value - .21f * before);
            if ((h & 1) != 0)
                odd += value * weight;
            if (h <= 3)
                first += value * weight;
        }
        float distinct = MathF.Sqrt((.14f * sum + odd) * (.15f * sum + first));
        float body = MathF.Sqrt(sum * distinct);
        return (body, body * attack / Math.Max(1e-6f, sum));
    }

    static Stroke Measure(PartialSpectrum signal, PartEvidence parts, int frame, int count)
    {
        float total = 0,
            treble = 0;
        for (int j = 1; j <= 6; j++)
            foreach (var p in signal.At(frame + j))
            {
                total += p.Level * p.Level;
                if (p.Hz >= 1100)
                    treble += p.Level * p.Level;
            }
        float brightness = treble / Math.Max(1e-10f, total);
        // A fade changes the absolute energy while the ratio between
        // the voices remains measurable. Retain the lower threshold
        // only for well-defined attacks above the local noise floor.
        float floor = Math.Max(.00016f, Math.Min(.012f * signal.Reference, .048f * MathF.Sqrt(total / 6)));
        List<Evidence> tones = [];
        float peak = 0;
        int high = 0;
        for (int p = 55; p <= 88; p++)
        {
            float attack = parts.Peak(frame, p, PartHead.Attack);
            if (attack < .45f || parts.Peak(frame, p, PartHead.Sound, 1, 5) < .46f)
                continue;
            var (body, fresh) = Power(signal, frame, p);
            if (body < floor)
                continue;
            float lead = parts.Peak(frame, p, PartHead.Lead);
            float role = parts.Peak(frame, p, PartHead.Rhythm);
            if (attack > .7f && role >= lead)
                high++;
            tones.Add(new(p, body, fresh, attack, lead));
            peak = Math.Max(peak, body);
        }
        List<Pair> choices = [];
        foreach (var a in tones)
        foreach (var b in tones)
        {
            int interval = a.Pitch - b.Pitch;
            if (interval is < 3 or > 9 or 6 || Math.Min(a.Body, b.Body) < .35f * peak)
                continue;
            if (a.Fresh + b.Fresh < .19f * peak)
                continue;
            float Value(Evidence e) => (.45f * e.Body + .95f * e.Fresh) / peak + .26f * e.Attack + .15f * e.Role;
            float spacing = interval switch
            {
                3 or 4 => .27f,
                5 => .15f,
                7 => -.13f,
                _ => -.03f,
            };
            float score = Value(a) + .83f * Value(b) + spacing + .027f * (a.Pitch - 65);
            choices.Add(new(frame, a.Pitch, b.Pitch, score));
        }
        return new(frame, count, high, brightness, choices.OrderByDescending(c => c.Score).Take(10).ToArray());
    }

    // Repeated chords, tremolo picking, and a high arpeggiated backing
    // under a clearly classified solo should stay on their existing part.
    static void Trace(List<Stroke> strokes, List<Pair> output)
    {
        if (strokes.Count < 5)
            return;
        // In a dense run, energy left by the previous stroke may fire a
        // second, diffuse onset. Only discount it when two better attacks
        // bracket it and the surrounding intervals support the longer gap.
        // A genuine fast passage has equally short adjacent intervals.
        for (int i = strokes.Count - 2; i > 0; i--)
        {
            var s = strokes[i];
            if (s.Count > 3 || s.High > 1 || s.Choices[0].Score > 1.76f)
                continue;
            var prev = strokes[i - 1];
            var follow = strokes[i + 1];
            int gap = follow.Frame - prev.Frame;
            if (
                s.Frame - prev.Frame > 7
                || follow.Frame - s.Frame > 7
                || gap < 8
                || prev.High + follow.High < 3
                || prev.Count + follow.Count < 8
            )
                continue;
            int regular = 0;
            for (int j = Math.Max(1, i - 5); j < Math.Min(strokes.Count, i + 7); j++)
                if (j != i && j != i + 1 && Math.Abs(strokes[j].Frame - strokes[j - 1].Frame - gap) <= 2)
                    regular++;
            if (regular >= 3)
                strokes.RemoveAt(i);
        }
        int n = strokes.Count;
        int dense = 0,
            bright = 0,
            conflict = 0;
        float[] previous = new float[10],
            next = new float[10];
        var back = new byte[n * 10];
        for (int i = 0; i < n; i++)
        {
            var s = strokes[i];
            if (s.Count >= 5)
                dense++;
            if (s.Brightness > .33f)
                bright++;
            if (s.High >= 3)
                conflict++;
            for (int k = 0; k < s.Choices.Length; k++)
            {
                var a = s.Choices[k];
                float best = i == 0 ? 0 : float.NegativeInfinity;
                if (i > 0)
                {
                    var before = strokes[i - 1].Choices;
                    for (int j = 0; j < before.Length; j++)
                    {
                        int up = a.Upper - before[j].Upper,
                            down = a.Lower - before[j].Lower;
                        float travel = .078f * (Math.Max(0, Math.Abs(up) - 8) + Math.Max(0, Math.Abs(down) - 8));
                        float score = previous[j] - travel - .08f * Math.Abs(up - down);
                        if (up == 0 || down == 0)
                            score -= .54f;
                        if (up * down < 0)
                            score -= .55f;
                        if (score > best)
                        {
                            best = score;
                            back[i * 10 + k] = (byte)j;
                        }
                    }
                }
                next[k] = best + a.Score;
            }
            (next, previous) = (previous, next);
        }
        if (dense * 3 < n || bright * 2 < n || conflict * 2 < n)
            return;
        var path = new Pair[n];
        int pos = 0;
        for (int i = 1; i < strokes[^1].Choices.Length; i++)
            if (previous[i] > previous[pos])
                pos = i;
        int moving = 0;
        for (int i = n - 1; i >= 0; i--)
        {
            path[i] = strokes[i].Choices[pos];
            pos = back[i * 10 + pos];
            if (i < n - 1 && (path[i].Upper - path[i + 1].Upper) * (path[i].Lower - path[i + 1].Lower) > 0)
                moving++;
        }
        if (moving * 2 < n)
            return;
        // Make the decision locally. One long, bright solo must not
        // re-label a quieter verse connected to it by regular attacks.
        for (int i = 0; i < n; i++)
        {
            int begin = Math.Max(0, i - 6),
                end = Math.Min(n, i + 7);
            float shine = 0,
                support = 0;
            int tension = 0,
                close = 0,
                parallel = 0;
            for (int j = begin; j < end; j++)
            {
                var chord = strokes[j];
                shine += chord.Brightness;
                support += Math.Min(8, chord.Count);
                if (chord.High >= 3)
                    tension++;
                if (path[j].Upper - path[j].Lower <= 5)
                    close++;
                if (j > begin && (path[j].Upper - path[j - 1].Upper) * (path[j].Lower - path[j - 1].Lower) > 0)
                    parallel++;
            }
            int length = end - begin;
            if (
                shine >= .57f * length
                && support >= 5.15f * length
                && tension * 2 >= length
                && close * 4 >= 3 * length
                && parallel * 2 >= length - 1
            )
                output.Add(path[i]);
        }
    }

    internal static HarmonyLine? Find(PartEvidence parts, PartialSpectrum signal, CancellationToken cancel) =>
        Probe(parts, () => signal, cancel);

    internal static HarmonyLine? Probe(PartEvidence parts, Func<PartialSpectrum> spectrum, CancellationToken cancel)
    {
        if (parts.Isolated == null || parts.Track == null)
            return null;
        int frames = parts.Stage.Frames;
        // Cluster neural attacks, allowing a short rake. No click grid or
        // fixed meter is required and no silent frames produce new notes.
        var activity = new int[frames];
        for (int t = 0; t < frames; t++)
        {
            if ((t & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            for (int p = 40; p <= 88; p++)
            {
                float pick = parts.Stage.Read(t, p, PartHead.Attack);
                if (
                    pick < .64f
                    || parts.Stage.Peak(t, p, PartHead.Attack, -2, -1) >= pick
                    || parts.Stage.Peak(t, p, PartHead.Attack, 1, 2) > pick
                )
                    continue;
                activity[t]++;
            }
        }
        List<(int Frame, int Count)> groups = [];
        for (int i = 0; i < frames; i++)
        {
            if (activity[i] == 0)
                continue;
            int first = i,
                sum = 0,
                weight = 0;
            for (; i < Math.Min(frames, first + 4); i++)
            {
                sum += i * activity[i];
                weight += activity[i];
            }
            i--;
            if (weight >= 3)
                groups.Add(((sum + weight / 2) / weight, weight));
        }
        if (groups.Count < 8 || groups.Count(g => g.Count >= 5) < 3)
            return null;
        var signal = spectrum();
        List<Pair> result = [];
        List<Stroke> run = [];
        foreach (var (frame, count) in groups)
        {
            cancel.ThrowIfCancellationRequested();
            if (run.Count != 0 && frame - run[^1].Frame > 24)
            {
                Trace(run, result);
                run.Clear();
            }
            var stroke = Measure(signal, parts, frame, count);
            if (stroke.Choices.Length != 0)
                run.Add(stroke);
        }
        Trace(run, result);
        // Do not reinterpret a short collection of incidental chords.
        // Demand several supported changes, including enough time to
        // distinguish a phrase from a single rake or its delayed copies.
        List<Pair> confirmed = [];
        for (int start = 0; start < result.Count; )
        {
            int end = start + 1;
            float total = result[start].Score;
            while (end < result.Count && result[end].Frame - result[end - 1].Frame <= 24)
                total += result[end++].Score;
            if (
                end - start >= 8
                && result[end - 1].Frame - result[start].Frame >= Hz
                && total >= 2.05f * (end - start)
            )
            {
                // Fast rhythm chords can continue under an independent
                // singing bend. Its measured motion and sustained lead
                // activation contradict the shared-attack hypothesis.
                int separate = 0;
                for (int k = start; k < end; k++)
                {
                    int t = result[k].Frame;
                    for (int pitch = 40; pitch <= 88; pitch++)
                    {
                        if (
                            parts.Stage.Peak(t, pitch, PartHead.Moving, 0, 5) < .78f
                            || parts.Stage.Peak(t, pitch, PartHead.Lead, -4, 3) < .64f
                            || parts.Stage.Peak(t, pitch, PartHead.LeadSound, 0, 5) < .78f
                        )
                            continue;
                        separate++;
                        break;
                    }
                }
                if (separate * 3 < end - start)
                    confirmed.AddRange(result.GetRange(start, end - start));
            }
            start = end;
        }
        return confirmed.Count == 0 ? null : new([.. confirmed], frames);
    }

    // Adjacent rakes can be closer than two onset tolerances. Give
    // each real attack to the nearest stroke exactly once, in both the
    // independent parts and the reduction.
    (double Start, double End) Window(int k)
    {
        int at = picks[k].Frame;
        double left = at - 4,
            right = at + 4.000001;
        if (k > 0)
            left = Math.Max(left, (at + picks[k - 1].Frame) * .5);
        if (k + 1 < picks.Length)
            right = Math.Min(right, (at + picks[k + 1].Frame) * .5);
        return (left / Hz, right / Hz);
    }

    // Both upper voices have actual attacks on the original guitar bus.
    // Keep one playable line per player in these passages. Suppress other
    // entries at the same instant only; independent attacks between the
    // paired strokes and their original timings remain available.
    internal void Assign(List<Detection> lead, List<Detection> rhythm, PartEvidence parts, CancellationToken cancel)
    {
        void Write(List<Detection> notes, bool top)
        {
            List<Detection> result = new(notes.Count);
            int first = 0;
            for (int k = 0; k < picks.Length; k++)
            {
                cancel.ThrowIfCancellationRequested();
                var p = picks[k];
                int pitch = top ? p.Upper : p.Lower;
                double time = p.Frame / (double)Hz;
                var (start, end) = Window(k);
                while (first < notes.Count && notes[first].Time < start)
                    result.Add(notes[first++]);
                Detection? matched = null;
                while (first < notes.Count && notes[first].Time < end)
                {
                    var n = notes[first++];
                    if (n.Pitch == pitch && (!matched.HasValue || n.Strength > matched.Value.Strength))
                        matched = n;
                    else if (
                        n.Pitch != pitch
                        && (n.Slide || n.Duration > .36 && n.Cents?.Any(v => Math.Abs((int)v) >= 115) == true)
                        && parts.Peak(p.Frame, n.Pitch, PartHead.Moving, 0, 5) > .75f
                    )
                        result.Add(n);
                }
                double limit = k + 1 < picks.Length ? (picks[k + 1].Frame - p.Frame) / (double)Hz : .34;
                float confidence = parts.Peak(p.Frame, pitch, PartHead.Attack);
                int t = p.Frame;
                for (int j = p.Frame - 1; j <= p.Frame + 1; j++)
                    if (parts.Read(j, pitch, PartHead.Attack) > parts.Read(t, pitch, PartHead.Attack))
                        t = j;
                var chosen = matched ?? new Detection(t / (double)Hz, Math.Min(.26, limit), pitch, confidence);
                double until = Math.Min(.42, Math.Max(.08, time + limit - chosen.Time));
                bool gesture = chosen.Slide || chosen.Cents?.Any(c => Math.Abs((int)c) >= 65) == true;
                if (!gesture)
                    chosen = chosen with { Duration = Math.Min(until, Math.Max(chosen.Duration, until * .82)) };
                result.Add(
                    chosen with
                    {
                        Strength = Math.Max(.76, chosen.Strength),
                        Velocity = chosen.Velocity > 0 ? chosen.Velocity : (int)(51 + confidence * 50),
                        Foreground = top,
                        Restored = false,
                        HoldFrom = null,
                    }
                );
            }
            for (; first < notes.Count; first++)
                result.Add(notes[first]);
            notes.Clear();
            notes.AddRange(result.OrderBy(n => n.Time));
        }
        Write(lead, true);
        Write(rhythm, false);
    }

    // The single-player version must see the same two verified attacks.
    // Let the normal grip search decide whether to take both strings.
    internal void Combine(List<Detection> notes, GuitarPair pair, CancellationToken cancel)
    {
        List<Detection> result = new(notes.Count);
        int mixed = 0,
            upper = 0,
            lower = 0;
        for (int k = 0; k < picks.Length; k++)
        {
            cancel.ThrowIfCancellationRequested();
            var pick = picks[k];
            var (left, right) = Window(k);
            while (mixed < notes.Count && notes[mixed].Time < left)
                result.Add(notes[mixed++]);
            Detection? Find(IReadOnlyList<Detection> part, ref int start, int pitch)
            {
                while (start < part.Count && part[start].Time < left)
                    start++;
                for (int j = start; j < part.Count && part[j].Time < right; j++)
                {
                    var n = part[j];
                    if (n.Pitch == pitch)
                        return n;
                }
                return null;
            }
            var upperNote = Find(pair.Lead.Notes, ref upper, pick.Upper);
            var lowerNote = Find(pair.Rhythm.Notes, ref lower, pick.Lower);
            if (!upperNote.HasValue || !lowerNote.HasValue)
                continue;
            while (mixed < notes.Count && notes[mixed].Time < right)
            {
                var n = notes[mixed++];
                if (
                    n.Pitch != pick.Upper
                    && n.Pitch != pick.Lower
                    && n.IndependentFundamental
                    && (n.Slide || n.Cents?.Any(c => Math.Abs((int)c) >= 115) == true)
                )
                    result.Add(n);
            }
            result.Add(upperNote.Value with { Foreground = true });
            result.Add(lowerNote.Value with { Foreground = false });
        }
        for (; mixed < notes.Count; mixed++)
            result.Add(notes[mixed]);
        notes.Clear();
        notes.AddRange(result.OrderBy(n => n.Time));
    }

    // Apply the prior only to the measured harmonic families. Preserve
    // unclaimed frequencies and give shared harmonics a soft allocation.
    internal void Guide(int frame, Span<float> mask, int fftSize)
    {
        if ((uint)frame >= nearest.Length || nearest[frame] < 0)
            return;
        int i = nearest[frame];
        var p = picks[i];
        float gain = Math.Clamp(Math.Min(frame - p.Frame + 2, 16 + p.Frame - frame) / 2f, 0, 1);
        float upper = (float)Guitar.Hertz(p.Upper) * fftSize / Transcriber.SampleRate;
        float lower = (float)Guitar.Hertz(p.Lower) * fftSize / Transcriber.SampleRate;
        Reinforce(mask, lower, upper, gain, false);
        Reinforce(mask, upper, lower, gain, true);
    }

    static void Reinforce(Span<float> mask, float pitch, float other, float gain, bool lead)
    {
        for (int h = 1; h <= 12; h++)
        {
            float center = pitch * h * (1 + .000012f * (h * h - 1));
            if (center >= mask.Length)
                break;
            float radius = 1.65f + .018f * center;
            for (int j = Math.Max(1, (int)(center - radius)); j <= Math.Min(mask.Length - 1, center + radius); j++)
            {
                float x = (j - center) / radius;
                float d = (j - other * MathF.Round(j / other)) / radius;
                float own = 1 - .52f * Math.Max(0, 1 - d * d);
                float amount = .95f * gain * own * Math.Min(1, 1.8f * (1 - x * x));
                mask[j] = lead ? Math.Max(mask[j], amount) : Math.Min(mask[j], 1 - amount);
            }
        }
    }
}
