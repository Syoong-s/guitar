using FretStudio.Music;

namespace FretStudio.Analysis;

// The fingering search works on written sixteenths. Apply its reach
// constraint a second time on the performed clock, including staggered
// strums, ties across barlines and local tempo changes.
internal static class HeldStrings
{
    readonly record struct StringNote(
        Tone Tone,
        PlayedTone[] Notes,
        int Index,
        double Start,
        bool Bend,
        int LegatoStep
    )
    {
        internal PlayedTone Voice => Notes[Index];
        internal double End => Start + Voice.Length;

        internal double Weight(double at)
        {
            double level = Voice.Velocity / 112d;
            if (Voice.Expression is { } envelope)
            {
                int k = (int)
                    Math.Clamp((at - Start) / Voice.Length * (envelope.Length - 1), 0, envelope.Length - 1);
                int peak = 0;
                for (int j = k; j < envelope.Length; j++)
                    peak = Math.Max(peak, (int)envelope[j]);
                level *= .15 + peak / 127d;
            }
            return (Bend || Voice.Slide != null ? 2.1 : .28) + level * (2.2 + Math.Min(3, (End - at) * .45));
        }
    }

    internal static void Apply(Score score, double[] seconds, CancellationToken cancel, bool revoice = false)
    {
        Dictionary<PlayedTone[], List<PlayedTone>>? interrupted = revoice ? [] : null;
        // Trimming a slide resamples its curve. Check the revised curve
        // once more before accepting a hand shape near a crossing.
        for (int pass = 0; pass < 3; pass++)
            if (!Sweep(score, seconds, cancel, interrupted: interrupted))
                break;
        if (interrupted is { Count: > 0 })
            Revoice(score, seconds, interrupted, cancel);
    }

    // An actual strum can cross a grid boundary. The two written
    // shapes can each be playable, but requiring the second one can
    // reduce an earlier sustained voice to a click. Revoice only those
    // clipped attacks, preserving every other string and its duration.
    static void Revoice(
        Score score,
        double[] seconds,
        Dictionary<PlayedTone[], List<PlayedTone>> interrupted,
        CancellationToken cancel
    )
    {
        for (int b = 0; b < score.Bars.Count; b++)
        {
            var bar = score.Bars[b];
            bool changed = false;
            for (int i = bar.Hits.Count - 1; i >= 0; i--)
            {
                var hit = bar.Hits[i];
                if (hit.Performance is not { } voices || !interrupted.TryGetValue(voices, out var lost))
                    continue;
                int step = b * score.BarSize + hit.Step;
                var keep = voices.Where(v => lost.All(c => c.String != v.String)).ToList();
                var tones = keep.Select(v => hit.Notes.First(n => n.String == v.String)).ToList();
                foreach (var voice in lost.OrderByDescending(v => v.Velocity))
                {
                    var old = hit.Notes.First(n => n.String == voice.String);
                    // Prefer an open string or the original hand position.
                    // Never borrow a string that would mute another voice.
                    var choices = Enumerable
                        .Range(1, 6)
                        .Select(s => new Tone(s, old.Pitch() - Guitar.Open[s]))
                        .Where(t =>
                            t.Fret >= 0 && t.Fret <= 24 - score.Capo && !tones.Any(a => a.String == t.String)
                        )
                        .OrderBy(t =>
                            t.String == old.String ? -1
                            : t.Fret == 0 ? 0
                            : Math.Abs(t.Fret - old.Fret)
                        );
                    foreach (var t in choices)
                    {
                        var replacement = voice with { String = t.String };
                        tones.Add(t);
                        keep.Add(replacement);
                        bar.Hits[i] = hit with { Notes = [.. tones], Performance = [.. keep] };
                        if (CanKeep(score, seconds, step, replacement, cancel))
                            break;
                        keep.RemoveAt(keep.Count - 1);
                        tones.RemoveAt(tones.Count - 1);
                    }
                }
                if (keep.Count == 0)
                    bar.Hits.RemoveAt(i);
                else
                    bar.Hits[i] = hit with
                    {
                        Notes = [.. tones],
                        Performance = [.. keep],
                        Velocity = keep.Max(n => n.Velocity),
                    };
                changed = true;
            }
            if (changed)
                bar.Chord = Guitar.Harmony(bar.Hits.SelectMany(h => h.Notes));
        }
    }

    internal static bool CanKeep(
        Score score,
        double[] seconds,
        int step,
        PlayedTone voice,
        CancellationToken cancel
    )
    {
        double start = Math.Max(0, step + voice.Offset);
        return !Sweep(score, seconds, cancel, start, start + voice.Length);
    }

    // A strum can begin a few milliseconds before the previous grip
    // has completely released. Permit a small damper adjustment only
    // on the end of a non-moving string and only before the new grip.
    internal static bool CanShift(
        Score score,
        double[] seconds,
        int step,
        PlayedTone[] voices,
        CancellationToken cancel
    )
    {
        double first = Math.Max(0, step + voices.Min(v => v.Offset));
        double last = step + voices.Max(v => v.Offset + v.Length);
        return !Sweep(score, seconds, cancel, first, last, true);
    }

    static bool Sweep(
        Score score,
        double[] seconds,
        CancellationToken cancel,
        double from = -1,
        double until = double.PositiveInfinity,
        bool shifting = false,
        Dictionary<PlayedTone[], List<PlayedTone>>? interrupted = null
    )
    {
        bool trimmed = false;
        int size = score.BarSize;
        var active = new StringNote[7];
        var prior = new StringNote[6];
        var incoming = new StringNote[6];
        double Time(double step)
        {
            int bar = Math.Clamp((int)(step / size), 0, seconds.Length - 2);
            return seconds[bar] + (step / size - bar) * (seconds[bar + 1] - seconds[bar]);
        }
        void Stop(StringNote held, double step, PlayedTone? replacement = null)
        {
            if (held.End <= step)
                return;
            if (from >= 0)
            {
                if (
                    shifting
                    && held.Start < from
                    && held.Voice.Slide == null
                    && !held.Bend
                    && held.End - step <= .12 * held.Voice.Length
                    && Time(held.End) - Time(step) <= .035
                )
                    return;
                trimmed |= step >= from - .0011 && step < until && held.End - step > .00005;
                return;
            }
            var n = held.Voice;
            trimmed |= n.Slide != null;
            double fraction = (Time(step) - Time(held.Start)) / (Time(held.End) - Time(held.Start));
            // A measured short mute or a grace note is left as played.
            // Only reconsider soft, non-moving voices cut very early by
            // a stronger attack. Do not touch a bend or an actual release.
            if (
                interrupted != null
                && !held.Bend
                && n.Slide == null
                && n.Velocity <= 36
                && fraction < .28
                && Time(step) - Time(held.Start) < .052
                && Time(held.End) - Time(held.Start) > .105
                && replacement != null
                && replacement.Velocity >= n.Velocity * 1.3
            )
            {
                if (!interrupted.TryGetValue(held.Notes, out var group))
                    interrupted.Add(held.Notes, group = []);
                group.Add(n);
            }
            held.Notes[held.Index] = Cut(
                n,
                Math.Max(.0001, Math.Round(step - held.Start, 4)),
                Math.Clamp(fraction, 0, 1)
            );
        }
        Tone Position(StringNote held, double at)
        {
            if (held.Voice.Slide is not { } path)
                return held.Tone;
            double from = Time(held.Start);
            double cents = StringGesture.Sample(path, (Time(at) - from) / (Time(held.End) - from));
            int delta = (int)Math.Round(StringGesture.Travel(cents, held.LegatoStep));
            return held.Tone with { Fret = held.Tone.Fret + delta };
        }
        void Fit(double at, int fresh)
        {
            int count = 0;
            Fretting hand = default;
            for (int s = 1; s <= 6; s++)
            {
                var held = active[s];
                if (held.Notes == null)
                    continue;
                if (held.End <= at)
                {
                    active[s] = default;
                    continue;
                }
                if (s == fresh)
                {
                    hand = hand.Add(Position(held, at), held.Bend);
                    continue;
                }
                int k = count++;
                double Priority(StringNote n)
                {
                    // A moving fret can cross the reach limit a few ms
                    // after a pick. Protect the new attack from turning
                    // into a click, unless it is weaker than the slide.
                    double bonus =
                        fresh != 0
                            ? n.Notes == active[fresh].Notes
                                ? 12
                                : 0
                            : Time(at) - Time(n.Start) < .04
                                ? .09 * Math.Max(n.Voice.Velocity - 28, 0)
                                : 0;
                    return n.Weight(at) + bonus;
                }
                while (k > 0 && Priority(prior[k - 1]) < Priority(held))
                {
                    prior[k] = prior[k - 1];
                    k--;
                }
                prior[k] = held;
            }
            for (int j = 0; j < count; j++)
            {
                var old = prior[j];
                var next = hand.Add(Position(old, at), old.Bend);
                if (next.Reachable())
                    hand = next;
                else
                {
                    Stop(
                        old,
                        fresh == 0 ? Math.Max(old.Start + .0001, at - .001) : at,
                        fresh != 0 && old.Notes != active[fresh].Notes ? active[fresh].Voice : null
                    );
                    active[old.Tone.String] = default;
                }
            }
        }
        // Work in real seconds, including a tempo change during the slide.
        // Wake up only when the nearest physical fret changes. Sampling
        // every few milliseconds misses conflicts between two moving strings.
        PriorityQueue<int, double>? moves = null;
        void Schedule(StringNote held)
        {
            if (held.Voice.Slide is not { } path)
                return;
            moves ??= new();
            double begin = Time(held.Start),
                interval = (Time(held.End) - begin) / (path.Length - 1);
            void Crossing(double index)
            {
                double time = begin + interval * index + 1e-8;
                int i = Array.BinarySearch(seconds, time);
                int bar = Math.Clamp(i >= 0 ? i : ~i - 1, 0, seconds.Length - 2);
                double step = size * (bar + (time - seconds[bar]) / (seconds[bar + 1] - seconds[bar]));
                moves.Enqueue(held.Tone.String, step);
            }
            for (int j = 1; j < path.Length; j++)
            {
                int a = path[j - 1],
                    b = path[j];
                int from = (int)Math.Round(StringGesture.Travel(a, held.LegatoStep)),
                    to = (int)Math.Round(StringGesture.Travel(b, held.LegatoStep));
                if (from == to)
                    continue;
                // Only the two fingers at the endpoints touch the string.
                // Use the exact instant at which the board switches fingers.
                if (held.LegatoStep != 0)
                {
                    Crossing(j - 1 + (50.0 * held.LegatoStep - a) / (b - a));
                    continue;
                }
                int direction = Math.Sign(to - from);
                for (int fret = from; fret != to; fret += direction)
                    Crossing(j - 1 + (100.0 * fret + 50 * direction - a) / (b - a));
            }
        }
        void Move(double to)
        {
            if (moves == null)
                return;
            while (moves.TryPeek(out int line, out double at) && at <= to)
            {
                moves.Dequeue();
                // A replacement on this string may already have damped it.
                if (active[line].Notes != null && active[line].Voice.Slide != null)
                    Fit(at, 0);
            }
        }
        // A saved note lasts at most 128 steps. In a read-only check
        // start far enough back to include any previously held slide.
        int firstBar = Math.Max(0, (int)((from - 129) / size));
        for (int b = firstBar; b < score.Bars.Count && b * size < until + .5; b++)
        {
            cancel.ThrowIfCancellationRequested();
            foreach (var hit in score.Bars[b].Hits)
            {
                if (hit.Performance is not { } tones)
                    continue;
                for (int i = 0; i < tones.Length; i++)
                {
                    var n = tones[i];
                    var tone = hit.Notes[i];
                    double at = Math.Max(0, b * size + hit.Step + n.Offset);
                    bool bend =
                        !n.TremoloBar
                        && n.Cents != null
                        && StringGesture.NeedsFinger(n.Cents, Time(at + n.Length) - Time(at));
                    int legato =
                        n.Slide == null ? 0 : StringGesture.LegatoStep(n.Slide, Time(at + n.Length) - Time(at));
                    incoming[i] = new(tone, tones, i, at, bend, legato);
                }
                Array.Sort(incoming, 0, tones.Length, ByTime.Instance);
                for (int i = 0; i < tones.Length; i++)
                {
                    var fresh = incoming[i];
                    double at = fresh.Start;
                    Move(at);
                    int str = fresh.Tone.String;
                    if (active[str].Notes != null)
                        Stop(active[str], at, fresh.Voice);
                    active[str] = fresh;
                    Schedule(fresh);
                    Fit(at, str);
                }
            }
        }
        Move(until);
        return trimmed;
    }

    sealed class ByTime : IComparer<StringNote>
    {
        internal static readonly ByTime Instance = new();

        public int Compare(StringNote a, StringNote b) => a.Start.CompareTo(b.Start);
    }

    // Do not compress a later release or a bend into the shortened note.
    // Keep the original sampling times and interpolate only the prefix.
    internal static PlayedTone Cut(PlayedTone n, double length, double fraction)
    {
        int Count(int old) => Math.Max(2, 1 + (int)Math.Ceiling((old - 1) * fraction));
        byte[]? Sample(byte[]? values, int width)
        {
            if (values == null)
                return null;
            int old = values.Length / width,
                rows = Count(old);
            var result = new byte[rows * width];
            for (int j = 0; j < rows; j++)
            {
                double pos = (old - 1) * fraction * j / (rows - 1);
                int k = Math.Min((int)pos, old - 2);
                for (int h = 0; h < width; h++)
                {
                    int p = k * width + h;
                    result[j * width + h] = (byte)
                        Math.Round(values[p] + (pos - k) * (values[p + width] - values[p]));
                }
            }
            return result;
        }
        short[]? curve = null;
        if (n.Curve is { } original)
        {
            curve = new short[Count(original.Length)];
            for (int i = 0; i < curve.Length; i++)
            {
                double pos = (original.Length - 1) * fraction * i / (curve.Length - 1);
                int k = Math.Min((int)pos, original.Length - 2);
                curve[i] = (short)Math.Round(original[k] + (pos - k) * (original[k + 1] - original[k]));
            }
        }
        return n.WithCurve(curve, n.Slide != null) with
        {
            Length = length,
            Expression = Sample(n.Expression, 1),
            Harmonics = Sample(n.Harmonics, PlayedTone.Controls),
        };
    }
}
