namespace FretStudio.Music;

public readonly record struct Attack(
    int Step,
    int Length,
    int Pitch,
    int Velocity = 88,
    double Strength = 1,
    Tone? Preferred = null,
    bool Bend = false
)
{
    // Real attack and motion times complement the written sixteenths.
    internal double Time { get; init; }
    internal double Duration { get; init; }
    internal short[]? SlidePath { get; init; }
    internal int LegatoStep { get; init; }
    internal bool Foreground { get; init; }
    internal bool HeldBend { get; init; }
    internal double Arrival { get; init; }
    internal bool Reduction { get; init; }
    internal int StringCosts { get; init; }
    internal bool Layered { get; init; }
    internal bool Restored { get; init; }
    internal bool Slide { get; init; }
    internal int SlideLow { get; init; }
    internal int SlideHigh { get; init; }
    internal int BendPeak { get; init; }
    internal byte[]? Tail { get; init; }
}

/// <summary>
/// Find playable chord shapes and use dynamic programming to choose a path
/// through them. A note may have several positions; optimizing one attack at
/// a time tends to produce unnecessary jumps across the neck.
/// </summary>
public static class Fingering
{
    sealed record Shape(
        Tone[] Notes,
        double Position,
        double Cost,
        Fretting Grip = default,
        Attack[]? Kept = null,
        double Time = 0
    );

    sealed record Group(int Step, int Length, int Velocity, List<Shape> Shapes, Attack[] Voices);

    readonly record struct Ringing(
        int Until,
        int Fret,
        double Weight,
        bool Bend,
        int Start,
        byte[]? Tail,
        double Time,
        double Duration,
        short[]? SlidePath,
        int LegatoStep,
        double Arrival
    )
    {
        // A finger moving along a string changes the reach available
        // for an intervening chord. Interpolate in performed time.
        internal int At(double time)
        {
            if (SlidePath is not { Length: > 1 } c || Duration <= 0 || time <= Time)
                return Fret;
            double cents = StringGesture.Sample(c, (time - Time) / Duration);
            return Fret + (int)Math.Round(StringGesture.Travel(cents, LegatoStep));
        }

        internal double Importance(int step)
        {
            if (Tail is not { } a)
                return Weight;
            int i = Math.Min(a.Length - 1, (step - Start) * (a.Length - 1) / (Until - Start));
            double v = a[i] / 127d;
            return Weight * (.20 + 1.55 * v);
        }
    }

    // The same note can be reached from several left-hand positions.
    // Keep the interval of index-finger frets which are still possible.
    // An open string on its own does not reset the player's position.
    internal readonly record struct PositionRange(int Low, int High, int Step)
    {
        // Fret spacing halves every octave. Combine distance along
        // the neck with the number of frets the hand must relocate.
        static readonly double[] Travel = Enumerable
            .Range(0, 25)
            .Select(fret => 29 * (1 - Math.Pow(2, -fret / 12.0)))
            .ToArray();

        internal double Advance(Fretting hand, int step, double period, out PositionRange result)
        {
            int first = 25,
                last = 0;
            for (int s = 1; s <= 6; s++)
            {
                int fret = hand.Fret(s);
                if (fret <= 0)
                    continue;
                first = Math.Min(first, fret);
                last = Math.Max(last, fret);
            }
            if (last == 0)
            {
                result = this;
                return 0;
            }
            int lo = Math.Max(1, last - 3),
                hi = first;
            if (lo > hi)
                lo = hi = (lo + hi) / 2;
            if (Low == 0 || (step - Step) * period >= .55)
            {
                result = new(lo, hi, step);
                return 0;
            }
            if (lo <= High && hi >= Low)
            {
                result = new(Math.Max(lo, Low), Math.Min(hi, High), step);
                return 0;
            }
            int near = lo > High ? lo : hi;
            result = new(near, near, step);
            double dt = (step - Step) * period;
            double shift = Math.Max(lo - High, Low - hi);
            double distance = Math.Abs(Travel[near] - Travel[lo > High ? High : Low]);
            double reach = Math.Max(0, shift * .78 + distance * .22 - 1.55);
            return .85 * shift * Math.Min(1, .48 / Math.Max(.001, dt))
                + Math.Min(50, 5.5 * reach * reach) * Math.Clamp((.40 - dt) * 4.25, 0, 1);
        }
    }

    static Ringing[] Sound(Group chord, Shape shape, Ringing[]? old)
    {
        var active = old == null ? new Ringing[7] : (Ringing[])old.Clone();
        if (old != null && shape.Grip != default)
        {
            _ = Carry(old, chord.Step, shape.Grip, shape.Time, out int released, out _);
            for (int s = 1; s <= 6; s++)
                if ((released & (1 << s)) != 0)
                    active[s] = default;
        }
        for (int i = 0; i < shape.Notes.Length; i++)
        {
            var tone = shape.Notes[i];
            var note = (shape.Kept ?? chord.Voices)[i];
            double weight =
                shape.Grip == default
                    ? (note.Bend ? 2.75 : .46) + .006 * note.Velocity
                    : (note.Bend ? 1.58 : .20) + .011 * note.Velocity;
            if (note.Foreground)
                weight += (note.Bend ? 1.65 : .78) + .026 * note.Velocity;
            if (note.Tail != null)
            {
                weight *= .28 + .010 * note.Velocity;
                if (!note.Foreground)
                    weight *=
                        shape.Notes.Length >= 3
                            ? 1 + .022 * Math.Max(0, note.Velocity - 57)
                            : 1 + .017 * Math.Max(0, note.Velocity - 75);
            }
            // Tail[0] is the RMS level of this string over the whole note.
            // A second guitarist can play a whole chord while the
            // leader is still bending. In the reduction, protect the
            // gesture even when its tail is quieter than the strum.
            if (note.Reduction && note.Tail is { } tail)
            {
                double audible = note.Velocity * tail[0] / 127d;
                if (!note.Foreground)
                    weight = Math.Max(weight, Math.Clamp((audible - 24) * .16, 0, 9));
                else if (note.Length >= 3)
                    weight = Math.Max(weight, Math.Clamp((audible - 17) * .45, 0, 13));
            }
            if (note.HeldBend && note.Length >= 4)
                weight = Math.Max(weight, 10);
            active[tone.String] = new(
                chord.Step + note.Length,
                tone.Fret,
                weight,
                note.Bend && !note.Slide,
                chord.Step,
                note.Tail,
                note.Time,
                note.Duration,
                note.SlidePath,
                note.LegatoStep,
                note.Arrival
            );
        }
        return active;
    }

    // Prefer fingerings which can actually sustain the important voices.
    // Carry the resulting hand into the next transition, not every past
    // note whose nominal duration happens to extend that far.
    static double Carry(
        Ringing[] active,
        int step,
        Fretting hand,
        double time,
        out int released,
        out Fretting result
    )
    {
        released = 0;
        int remaining = 0;
        Span<double> weights = stackalloc double[7];
        double loss = 0;
        for (int s = 1; s <= 6; s++)
        {
            var held = active[s];
            if (held.Until <= step)
                continue;
            int tail = held.Until - step;
            double value = held.Importance(step) * (Math.Min(3.45, tail * .97) + .20 * Math.Min(tail, 24));
            // Give an audible long bend time to reach its target before
            // trading its tail for the next chord in the solo arrangement.
            if (held.Arrival > time && time > held.Time)
                value += 8 * held.Weight * Math.Clamp(2 * (held.Duration - .70), 0, 1);
            // A second pick on the same fret renews part of its sound.
            // Still charge the full cost for interrupting a bend or slide.
            if (!held.Bend && held.SlidePath == null && hand.Fret(s) == held.Fret)
                value *= .57;
            // A strum can straddle a sixteenth boundary. Penalize
            // reusing the same string within the pick transient.
            if (time > 0 && time - held.Time < .04)
                value += 46;
            if (hand.Uses(s))
                loss += value;
            else
            {
                weights[s] = value;
                remaining |= 1 << s;
            }
        }
        while (remaining != 0)
        {
            int s = 0;
            for (int j = 1; j <= 6; j++)
                if ((remaining & (1 << j)) != 0 && (s == 0 || weights[j] > weights[s]))
                    s = j;
            remaining &= ~(1 << s);
            var held = active[s];
            // Reserve the new grip through the pick transient. The
            // final sweep will also check each actual fret crossing.
            var plus = hand.Add(new(s, held.At(time + .04)), held.Bend);
            if (plus.Reachable())
                hand = plus;
            else
            {
                released |= 1 << s;
                loss += weights[s] + .15;
            }
        }
        result = hand;
        return loss;
    }

    static bool IsRinging(Ringing[] strings, int step)
    {
        for (int s = 1; s <= 6; s++)
            if (strings[s].Until > step)
                return true;
        return false;
    }

    static double Interruption(Ringing[] active, int step, Shape shape)
    {
        double cost = 0;
        int mask = 0,
            low = 25,
            high = 0;
        foreach (var tone in shape.Notes)
        {
            var ringing = active[tone.String];
            mask |= 1 << tone.String;
            if (ringing.Until > step && ringing.Fret != tone.Fret)
                cost += ringing.Weight * Math.Min(6, (ringing.Until - step) * 1.3);
            if (tone.Fret > 0)
                low = Math.Min(low, tone.Fret);
            high = Math.Max(high, tone.Fret);
        }
        // Letting an open string ring costs no left-hand reach. For fretted
        // notes, prefer a release to requiring an extreme stretch.
        for (int s = 1; s <= 6; s++)
        {
            var held = active[s];
            if ((mask & (1 << s)) != 0 || held.Until <= step || held.Fret == 0)
                continue;
            int spread = Math.Max(high, held.Fret) - Math.Min(low, held.Fret);
            cost += Math.Max(0, spread - (Math.Min(low, held.Fret) < 7 ? 4 : 5)) * 1.04;
        }
        return cost;
    }

    // Probability of a note and audibility of losing it are different.
    // Value the measured dynamics of a sustained voice and protect bends.
    static double Value(Attack n) =>
        (n.Restored ? -.15 : .17)
        + n.Strength * n.Strength * .82
        + n.Velocity * (.001 + (n.Restored ? .000127 : .00019) * n.Velocity)
        + (n.Tail == null ? 0 : Math.Min(1.15, n.Length * .125) * n.Tail[0] * n.Velocity / 6300.0)
        // Losing a strong low string under a full grip thins out the
        // chord for its entire sustain. A brief tap has no such weight.
        + (
            n.Layered && n.Pitch <= 50 && n.Tail is { Length: > 0 } a && !n.Restored
                ? Math.Clamp((n.Duration - .78) * 1.25, 0, 1.5)
                    * Math.Clamp((a[0] * n.Velocity - 1250) / 1610.0, 0, 1.25)
                : 0
        )
        + (n.Bend ? .56 : 0)
        + (n.Foreground ? (n.Bend ? 1.5 : .68) + n.Velocity * .012 : 0)
        + (
            n.Foreground && n.Reduction && n.Bend && n.Pitch > Guitar.Open[2] + 24
                ? 1.94 * Math.Clamp((n.Velocity - 42) / 25d, 0, 1)
                : 0
        );

    public static List<Bar> Arrange(
        IEnumerable<Attack> source,
        int size,
        int capo = 0,
        int position = 1,
        int minimumBars = 1,
        CancellationToken cancel = default,
        bool fillGaps = false,
        bool letRing = false,
        bool playable = false,
        double secondsPerStep = 0
    )
    {
        var groups = new List<Group>();
        int melodyEnd = -1,
            sustainEnd = -1;
        foreach (
            var chord in source
                .Where(a => a.Pitch >= 40 + capo && a.Pitch <= 88 && a.Step >= 0)
                .GroupBy(a => a.Step)
                .OrderBy(g => g.Key)
        )
        {
            cancel.ThrowIfCancellationRequested();
            if (chord.Key >= Score.MaxBars * size)
                throw new InvalidDataException("曲谱太长，请分段导入。");
            bool crowded = playable && chord.Count() > 6;
            var notes = chord
                .OrderByDescending(a => crowded ? Value(a) : a.Strength)
                .ThenByDescending(a => a.Pitch)
                .DistinctBy(a => a.Preferred is Tone t ? (a.Pitch, t.String) : (a.Pitch, 0))
                // Up to two alternatives above the six-string limit. Bound
                // the subset search even with very dense layered guitars.
                .Take(playable ? 8 : 6)
                .ToList();
            var choices = new List<Shape>();
            if (playable)
            {
                // Retain a playable subset when two recorded instruments
                // demand the same string. Dropping only the quietest note
                // can unnecessarily remove the rest of a playable chord.
                var strongest = notes;
                int full = (1 << notes.Count) - 1;
                double bestSet = -1;
                List<(double Merit, Attack[] Notes, List<Shape> Shapes)>? alternatives = null;
                for (int mask = full; mask > 0; mask--)
                {
                    if (System.Numerics.BitOperations.PopCount((uint)mask) > 6)
                        continue;
                    var candidate = new List<Attack>(strongest.Count);
                    double merit = 0;
                    for (int j = 0; j < strongest.Count; j++)
                        if ((mask & (1 << j)) != 0)
                        {
                            var n = strongest[j];
                            candidate.Add(n);
                            merit += Value(n);
                        }
                    if (merit < bestSet - 1.55)
                        continue;
                    var sorted = candidate.OrderByDescending(n => n.Pitch).ToArray();
                    List<Shape> possible = [];
                    Explore(sorted, new Tone[sorted.Length], 0, 0, 25, 0, capo, position, possible, true);
                    if (possible.Count == 0)
                        continue;
                    if (mask != full)
                        (alternatives ??= []).Add((merit, sorted, possible));
                    if (merit > bestSet)
                    {
                        notes = candidate;
                        choices = possible;
                        bestSet = merit;
                    }
                    if (mask == full)
                        break;
                }
                if (choices.Count == 0)
                    continue;
                // If no complete voicing exists, adjacent chords may favor
                // a different subset. Keep a small number of close runners-up
                // in the path search, priced by audible material lost.
                if (alternatives != null && letRing)
                {
                    foreach (var option in alternatives.OrderByDescending(x => x.Merit).Take(7))
                    {
                        if (option.Shapes == choices || bestSet - option.Merit > 1.55)
                            continue;
                        double loss = (bestSet - option.Merit) * 9;
                        foreach (var shape in option.Shapes)
                            choices.Add(shape with { Cost = shape.Cost + loss, Kept = option.Notes });
                    }
                }
                // In the single-guitar reduction, weigh releasing a ringing voice
                // against leaving a soft pickup to the second player. Preserve
                // prominent lead attacks and never skip an isolated group.
                bool sustained = chord.Key < melodyEnd;
                bool light = notes[0].Reduction && notes.Any(n => !n.Bend && n.Velocity < 43);
                // A dense strum may have one more string than is available
                // under a ringing bass. Also consider omitting a chord tone
                // when an earlier note on this guitar is still audible.
                bool reserve = chord.Key < sustainEnd && notes.Count >= 3 && !notes[0].Reduction;
                bool additions = notes.Any(n => n.Restored);
                if (letRing && (sustained || light || reserve || additions))
                {
                    int all = (1 << notes.Count) - 1;
                    int required = 0;
                    for (int j = 0; j < notes.Count; j++)
                        if (
                            additions && !sustained && !light && !reserve && !notes[j].Restored
                            || reserve && (notes[j].Bend || notes[j].Velocity >= 69)
                            || notes[j].Foreground
                                && (
                                    !notes[j].Reduction
                                    || notes[j].Velocity >= 40
                                    || notes[j].Bend
                                    || notes[j].Length > 2
                                )
                        )
                            required |= 1 << j;
                    for (int mask = all - 1; mask >= required; mask--)
                    {
                        if (
                            (mask & required) != required
                            || (mask == 0 && (groups.Count == 0 || !sustained && notes.Count > 1))
                        )
                            continue;
                        if (
                            !sustained
                            && System.Numerics.BitOperations.PopCount((uint)(all ^ mask))
                                > (reserve && notes.Count == 6 ? 2 : 1)
                        )
                            continue;
                        List<Attack> keep = [];
                        double price = 0;
                        for (int j = 0; j < notes.Count; j++)
                            if ((mask & (1 << j)) != 0)
                                keep.Add(notes[j]);
                            else if (notes[j].Restored)
                                price +=
                                    3.7
                                    + .066 * notes[j].Velocity
                                    + .32 * Math.Min(7, notes[j].Length)
                                    + (notes[j].Bend ? 6 : 0)
                                    + (
                                        notes[j].Reduction && notes[j].Pitch <= 54
                                            ? Math.Max(0, notes[j].Velocity - 78)
                                                * .99
                                                * Math.Clamp(notes[j].Duration / .52, 0, 1)
                                            : 0
                                    );
                            // An audible part of the chord may deserve more
                            // of the available strings than a short pickup.
                            else if (
                                sustained
                                && notes[j].Reduction
                                && !notes[j].Foreground
                                && !notes[j].Bend
                                && notes[j].Tail is { } back
                            )
                                price +=
                                    3.25
                                    + 4.33 * notes[j].Strength
                                    + .13 * notes[j].Velocity
                                    + Math.Max(0, notes[j].Velocity - 50) * .4
                                    + back[0] * notes[j].Velocity * Math.Min(1, notes[j].Length * .22) / 710d;
                            else if (reserve && !notes[j].Foreground && !notes[j].Bend && notes[j].Tail is { } tail)
                                price +=
                                    2
                                    + 2.8 * notes[j].Strength
                                    + .055 * notes[j].Velocity
                                    + notes[j].Velocity * tail[0] * Math.Min(1, notes[j].Length * .18) / 1060d;
                            else
                                price +=
                                    3.9
                                    + 4.8 * notes[j].Strength
                                    + .11 * notes[j].Velocity
                                    + .28 * Math.Max(0, notes[j].Velocity - 60)
                                    + (notes[j].Bend ? 6 : 0)
                                    + (notes[j].Foreground ? 1.5 : 0)
                                    + (
                                        notes[j].Tail is { } e
                                            ? notes[j].Velocity * e[0] * Math.Min(1, notes[j].Length * .16) / 2400
                                            : 0
                                    );
                        var subset = keep.OrderByDescending(a => a.Pitch).ToArray();
                        if (subset.Length == 0)
                        {
                            choices.Add(new([], 0, price + 2, Kept: subset));
                            continue;
                        }
                        int begin = choices.Count;
                        Explore(subset, new Tone[subset.Length], 0, 0, 25, 0, capo, position, choices, true);
                        for (int j = begin; j < choices.Count; j++)
                            choices[j] = choices[j] with { Cost = choices[j].Cost + price, Kept = subset };
                    }
                }
                // If an upper chord tone would require a large excursion and
                // interrupt several ringing notes, consider retaining the
                // lower octave instead. Price the loss high so the full grip
                // wins whenever the player can stay in position.
                if (letRing && notes[0].Layered && notes.Count >= 3 && (reserve || !sustained && !light))
                {
                    var high = notes.MaxBy(n => n.Pitch);
                    if (
                        !high.Foreground
                        && !high.Bend
                        && (!reserve || high.Velocity >= 69)
                        && high.Pitch >= 64
                        && (
                            high.Velocity < 45
                            || high.Strength < .70 && high.Velocity < 72
                            || notes.Any(a => high.Pitch - a.Pitch is 12 or 24)
                        )
                    )
                    {
                        var keep = notes
                            .Where(n => n.Pitch != high.Pitch)
                            .OrderByDescending(n => n.Pitch)
                            .ToArray();
                        int first = choices.Count;
                        double price = 14 + .17 * high.Velocity + 5 * high.Strength + Math.Min(7, high.Length) * .8;
                        Explore(keep, new Tone[keep.Length], 0, 0, 25, 0, capo, position, choices, true);
                        for (int i = first; i < choices.Count; i++)
                            choices[i] = choices[i] with { Cost = choices[i].Cost + price, Kept = keep };
                    }
                }
                foreach (var n in notes)
                {
                    if (n.Length >= 4 && n.Tail is { } env && n.Velocity * env[0] >= 5200)
                        sustainEnd = Math.Max(sustainEnd, n.Step + n.Length - 1);
                    if (
                        (
                            n.Foreground && (n.Bend || n.Velocity >= 55)
                            || n.Reduction && n.Tail is { } t && n.Velocity * t[0] >= 5400
                        )
                        && n.Length >= 3
                    )
                        melodyEnd = Math.Max(melodyEnd, n.Step + n.Length);
                }
            }
            while (!playable && notes.Count > 0)
            {
                var sorted = notes.OrderByDescending(a => a.Pitch).ToArray();
                if (
                    sorted.All(a =>
                        a.Preferred is Tone p
                        && p.String is >= 1 and <= 6
                        && p.Fret >= 0
                        && p.Fret <= 24 - capo
                        && p.Pitch(capo) == a.Pitch
                    )
                    && sorted.Select(n => n.Preferred!.Value.String).Distinct().Count() == sorted.Length
                )
                {
                    var original = sorted.Select(n => n.Preferred!.Value).ToArray();
                    choices.Add(new(original, Hand(original), 0));
                }
                else
                    Explore(sorted, new Tone[sorted.Length], 0, 0, 25, 0, capo, position, choices);
                if (choices.Count > 0)
                    break;
                notes.RemoveAt(notes.Count - 1);
            }
            if (notes.Count == 0)
                continue;
            groups.Add(
                new(
                    chord.Key,
                    notes.Max(a => a.Length),
                    Math.Clamp(notes.Max(a => a.Velocity), 1, 127),
                    choices,
                    letRing ? notes.OrderByDescending(n => n.Pitch).ToArray() : []
                )
            );
        }

        int count = Math.Max(minimumBars, groups.Count == 0 ? 1 : groups[^1].Step / size + 1);
        if (count > Score.MaxBars)
            throw new InvalidDataException("小节过多，请分段导入。");
        var bars = Enumerable.Range(0, count).Select(_ => new Bar()).ToList();
        if (groups.Count == 0)
            return bars;

        // Keep six ringing strings per surviving fingering, including notes
        // held across intervening attacks. Never store the whole path.
        var parent = new int[groups.Count][];
        // Two paths may pick the current note at the same fret while
        // holding different strings from the preceding arpeggio. Keep a
        // bounded number of distinct hands, discarding duplicate ones.
        const int beam = 4;
        int width = playable && letRing ? beam : 1;
        var costs = Enumerable.Repeat(double.PositiveInfinity, width * groups[0].Shapes.Count).ToArray();
        Ringing[][]? active = letRing ? new Ringing[costs.Length][] : null;
        PositionRange[]? positions =
            playable && letRing && secondsPerStep > 0 ? new PositionRange[costs.Length] : null;
        for (int j = 0; j < groups[0].Shapes.Count; j++)
        {
            var shape = groups[0].Shapes[j];
            costs[j * width] = shape.Cost;
            if (active != null)
                active[j * width] = Sound(groups[0], shape, null);
            if (positions != null)
                default(PositionRange).Advance(
                    shape.Grip,
                    groups[0].Step,
                    secondsPerStep,
                    out positions[j * width]
                );
        }
        Span<Fretting> hands = stackalloc Fretting[beam];
        for (int i = 1; i < groups.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var prev = groups[i - 1];
            var cur = groups[i];
            var next = new double[cur.Shapes.Count * width];
            Array.Fill(next, double.PositiveInfinity);
            parent[i] = new int[next.Length];
            Ringing[][]? sounding = letRing ? new Ringing[next.Length][] : null;
            var moved = positions != null ? new PositionRange[next.Length] : null;
            for (int j = 0; j < next.Length; j += width)
            {
                var shape = cur.Shapes[j / width];
                double baseCost = 0;
                for (int k = 0; k < costs.Length; k++)
                {
                    if (k % width == 0)
                        baseCost =
                            shape.Cost
                            + Transition(
                                prev.Shapes[k / width],
                                shape,
                                cur.Step - prev.Step,
                                playable ? secondsPerStep : 0,
                                prev.Voices
                            ) * (active == null ? 1 : 1.23);
                    double score = costs[k] + baseCost;
                    if (score >= next[j + width - 1])
                        continue;
                    if (shape.Notes.Length == 0 && active != null && !IsRinging(active[k], cur.Step))
                        continue;
                    Fretting held = default;
                    if (active != null)
                        score += playable
                            ? Carry(active[k], cur.Step, shape.Grip, shape.Time, out _, out held)
                            : Interruption(active[k], cur.Step, shape);
                    if (score >= next[j + width - 1])
                        continue;
                    PositionRange positionAfter = default;
                    if (positions != null)
                    {
                        // A discarded stroke is not a change of grip. Preserve
                        // the time of the last actual attack so the player can
                        // prepare for the following shift.
                        if (shape.Notes.Length == 0)
                            positionAfter = positions[k];
                        else
                            score += positions[k].Advance(held, cur.Step, secondsPerStep, out positionAfter);
                        if (score >= next[j + width - 1])
                            continue;
                    }
                    int slot = 0;
                    while (
                        slot < width - 1
                        && double.IsFinite(next[j + slot])
                        && (hands[slot] != held || moved != null && moved[j + slot] != positionAfter)
                    )
                        slot++;
                    if (score >= next[j + slot])
                        continue;
                    while (slot > 0 && score < next[j + slot - 1])
                    {
                        next[j + slot] = next[j + slot - 1];
                        parent[i][j + slot] = parent[i][j + slot - 1];
                        hands[slot] = hands[slot - 1];
                        if (moved != null)
                            moved[j + slot] = moved[j + slot - 1];
                        slot--;
                    }
                    next[j + slot] = score;
                    hands[slot] = held;
                    if (moved != null)
                        moved[j + slot] = positionAfter;
                    parent[i][j + slot] = k;
                }
                if (active != null)
                    for (int z = j; z < j + width && double.IsFinite(next[z]); z++)
                        sounding![z] = Sound(cur, shape, active[parent[i][z]]);
            }
            active = sounding;
            positions = moved;
            costs = next;
        }
        int best = Array.IndexOf(costs, costs.Min());
        for (int i = groups.Count - 1; i >= 0; i--)
        {
            var g = groups[i];
            var shape = g.Shapes[best / width];
            var attack = shape.Kept;
            if (i > 0)
                best = parent[i][best];
            if (shape.Notes.Length == 0)
                continue;
            int gap = i == groups.Count - 1 ? size - g.Step % size : groups[i + 1].Step - g.Step;
            int length = Math.Min(gap, size - g.Step % size);
            // Fill very short articulation gaps. Long silent passages remain rests.
            int held = attack?.Max(n => n.Length) ?? g.Length;
            if (held < length && (!fillGaps || held < length - 1 || length > 4))
                length = Math.Max(1, held);
            bars[g.Step / size]
                .Hits.Add(new(g.Step % size, length, shape.Notes, attack?.Max(n => n.Velocity) ?? g.Velocity));
        }
        foreach (var bar in bars)
        {
            bar.Hits.Reverse();
            bar.Chord = Guitar.Harmony(bar.Hits.SelectMany(h => h.Notes));
        }
        return bars;
    }

    // A recorded pitch is not evidence for a unique string. A high solo tends
    // to sit near the middle strings, while frequent open-string notes or
    // bass notes below A2 favor first position. Use robust pitch quantiles
    // rather than the highest outlier in a noisy recording.
    public static int SuggestPosition(IEnumerable<Attack> music, int capo = 0)
    {
        var pitches = music.Select(n => n.Pitch - capo).Order().ToArray();
        if (pitches.Length < 4)
            return 1;
        int low = pitches[pitches.Length / 10],
            median = pitches[pitches.Length / 2],
            high = pitches[pitches.Length * 9 / 10];
        int open = pitches.Count(p => Guitar.Open.Contains(p));
        int chromatic = pitches.Count(p => p % 12 is 1 or 3 or 6 or 8 or 10);
        if (
            high <= 64 && open * 4 >= pitches.Length
            || open * 3 >= pitches.Length && high <= 67
            || chromatic * 7 < pitches.Length && high <= 67
            || low <= 42 && median < 55
        )
            return 1;
        int center = median - 54;
        return Math.Clamp(center, 4, Math.Clamp(low - 39, 5, 12));
    }

    static double Hand(Tone[] tones) =>
        tones.Where(t => t.Fret > 0).Select(t => t.Fret).DefaultIfEmpty(0).Average();

    static void Explore(
        Attack[] notes,
        Tone[] path,
        int i,
        int last,
        int low,
        int high,
        int capo,
        int target,
        List<Shape> choices,
        bool playable = false,
        int used = 0
    )
    {
        if (i == notes.Length)
        {
            Fretting hand = default;
            double first = notes[0].Time;
            if (playable)
            {
                for (int j = 0; j < path.Length; j++)
                {
                    first = Math.Min(first, notes[j].Time);
                    hand = hand.Add(path[j], notes[j].Bend && !notes[j].Slide);
                }
                if (!hand.Reachable())
                    return;
            }
            double pos = Hand(path);
            double spread = Math.Max(0, high - low);
            double cost = spread * spread * .17;
            if (playable && spread > 3)
            {
                double stretch = spread - 3;
                cost +=
                    stretch
                    * (
                        low < 7 ? 2.1
                        : low < 12 ? 1.45
                        : .85
                    )
                    * (hand.Bends != 0 ? 1.6 : 1);
            }
            for (int j = 0; j < path.Length; j++)
            {
                var t = path[j];
                if (playable)
                    // Two simultaneous guitars share partials in the
                    // isolated tracks. Let their hand positions resolve
                    // more of the same-pitch ambiguity.
                    cost += (notes[j].Layered ? .04 : .075) * ((notes[j].StringCosts >> ((t.String - 1) * 5)) & 31);
                // A high melody can sit above an open string. Prefer that
                // option to squeezing the thick strings onto the last frets.
                if (playable && notes[j].Layered && t.String >= 4 && t.Fret > 15)
                {
                    double above = t.Fret - 15;
                    cost += .11 * above * above + .16 * (t.String - 3) * above;
                }
                if (playable && notes[j].Bend && !notes[j].Slide)
                {
                    cost += 1.25 * Math.Max(0, t.String - 3) + .74 * Math.Max(0, 4 - t.Fret);
                    // Large bends on a wound string or next to the nut
                    // can be very stiff. Try a plain string farther up
                    // the neck without forcing a sudden change of position.
                    int peak = notes[j].BendPeak;
                    if (peak > 211)
                    {
                        double pressure = Math.Min(1, (peak - 211) / 67d);
                        if (t.String >= 4)
                            cost += 5.6 * pressure;
                        if (t.Fret < 6)
                            cost += .84 * (6 - t.Fret) * pressure;
                    }
                }
                if (t.Fret == 0)
                    cost +=
                        notes[j].Bend ? 9
                        : target <= 1 ? -.12
                        : 1.1;
                else
                    cost += .14 * Math.Abs(t.Fret - target) + .07 * Math.Max(0, t.Fret - 12);
            }
            choices.Add(new([.. path], pos, cost, hand, Time: first));
            return;
        }
        // A high position can sound over a lower, open G or D on a
        // thinner string. Only the fretted notes need to follow string
        // order. A string that was already picked cannot be reused.
        int limit = playable ? 6 : 7 - (notes.Length - i);
        for (int s = playable ? 1 : last + 1; s <= limit; s++)
        {
            int fret = notes[i].Pitch - Guitar.Open[s] - capo;
            if (playable && ((used & (1 << s)) != 0 || s <= last && fret != 0))
                continue;
            if (
                fret < 0
                || fret > 24 - capo
                || playable && fret == 0 && notes[i].Bend && notes[i].Pitch > 40 + capo
            )
                continue;
            if (notes[i].SlideLow != 0 && fret + notes[i].SlideLow <= 0 || fret + notes[i].SlideHigh > 24 - capo)
                continue;
            int min = fret > 0 ? Math.Min(fret, low) : low,
                max = Math.Max(fret, high);
            if (
                max - min
                > (
                    playable ? Fretting.SpanLimit(min)
                    : min < 7 ? 4
                    : 5
                )
            )
                continue;
            path[i] = new(s, fret);
            Explore(
                notes,
                path,
                i + 1,
                playable && fret == 0 ? last : s,
                min,
                max,
                capo,
                target,
                choices,
                playable,
                used | (1 << s)
            );
        }
    }

    static double Transition(Shape a, Shape b, int gap, double seconds, Attack[] previous)
    {
        double shift = a.Position * b.Position == 0 ? 0 : Math.Abs(a.Position - b.Position);
        double cost = .2 * shift + .52 * Math.Max(0, shift - 3);
        if (seconds > 0 && gap * seconds < .16 && shift > 5)
        {
            double far = Math.Max(0, shift - 5);
            cost += Math.Min(1, (.16 - gap * seconds) * 18) * far * far * .55;
        }
        if (a.Notes.Length == 1 && b.Notes.Length == 1)
            cost += Math.Abs(a.Notes[0].String - b.Notes[0].String) * .18;
        foreach (var old in a.Notes)
        foreach (var note in b.Notes)
            if (old.Pitch() == note.Pitch() && old != note)
                cost += .9;
        // A long held note can be re-picked immediately. Its written
        // attack may be many beats back, but the hand is still there.
        double keep = 0;
        if (
            seconds > 0
            && a.Notes.Length == 1
            && b.Notes.Length == 1
            && a.Notes[0] != b.Notes[0]
            && a.Notes[0].Pitch() == b.Notes[0].Pitch()
            && (a.Kept ?? previous) is [var prior]
            && prior.Duration > 0
            && prior.SlidePath == null
            && Math.Abs(prior.Time + prior.Duration - b.Time) < .08
        )
            keep = 2.8;
        return keep + cost * Math.Min(1, 4.0 / gap);
    }
}
