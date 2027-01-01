using System.Numerics;
using FretStudio.Audio;

namespace FretStudio.Music;

/// <summary>Continuous fret-wire coordinates. (0, 8) shows frets 1–8.
/// The open-string column lives outside this window.</summary>
public readonly record struct FretWindow(double Left, double Right)
{
    public double Width => Right - Left;
}

/// <summary>
/// Plan once per passage, then sample by audible score position. A frame
/// dropped by the host, a pause or a seek cannot accumulate camera lag.
/// </summary>
public sealed class FretMotion
{
    // Two bytes per sixteenth, including any extra passes through a bar.
    readonly record struct Grip(byte Left, byte Right)
    {
        public int Width => Right - Left;

        public Grip Include(Grip other) => new(Math.Min(Left, other.Left), Math.Max(Right, other.Right));

        public Grip Fit(int limit)
        {
            int width = Math.Min(limit, Width > 9 ? Width + 2 : Math.Max(8, Width));
            if (Left <= 1 && Right <= 9)
                return new(0, (byte)Math.Max(width, Right));
            int from = Math.Clamp((Left + Right - width) / 2, 0, limit - width);
            return new((byte)from, (byte)(from + width));
        }

        public int Budget => Width <= 9 ? 9 : Width + 4;
    }

    readonly Grip[] poses;
    readonly int start,
        size,
        passes;
    readonly bool loop;
    readonly double speed,
        radius;
    FretMotion? previousTempo;
    double changedAt;
    double lastAudio = -1,
        lastStep,
        lag,
        velocity;

    public FretMotion(Score song, PlayOptions options)
        : this(song, options, PerformanceMap.Build(song)) { }

    internal FretMotion(Score song, PlayOptions options, PerformanceMap? timeline)
    {
        options = options.For(song);
        loop = options.Loop;
        passes = options.PlaysPerBar;
        size = song.BarSize;
        int first = loop ? options.LoopFrom : 0;
        int last = loop ? options.LoopTo : song.Bars.Count - 1;
        start = first * size;
        int length = (last - first + 1) * size;
        poses = new Grip[length * passes];

        // Frame the fastest round of a progressive loop identically on
        // every pass. Otherwise each increase would move its seam.
        speed = Tempo(options);
        double stepsPerSecond = song.Bpm * speed / 15;
        radius = stepsPerSecond * .58;
        int ahead = (int)Math.Ceiling(radius + Math.Clamp(song.Pulse, stepsPerSecond * .42, stepsPerSecond * .8));
        int behind = (int)Math.Ceiling(radius + stepsPerSecond * .14);

        // The time window is wider than the smoothing kernel on both
        // sides. Thus every pose contributing to a frame already contains
        // the sounding grip and the approaching change, including sustains.
        var notes = new uint[length];
        if (timeline != null)
        {
            // Keep a ringing string in frame after a new chord or bar.
            // Re-fretting stops the old tone at exactly the playback cutoff.
            foreach (var note in timeline.Notes)
            {
                if (note.Written < start || note.Written >= start + length)
                    continue;
                int fret = note.Pitch - Guitar.Open[note.String] - song.Capo;
                if (fret == 0)
                    continue;
                uint mask = 1u << fret;
                if (note.Slide && note.Cents != null)
                    foreach (int delta in note.Cents)
                        mask |= 1u << Math.Clamp(fret + (int)Math.Round(delta / 100d), 1, 24 - song.Capo);
                int from = Math.Max(0, (int)Math.Floor(note.Start) - start);
                int until = Math.Min(length, (int)Math.Ceiling(note.End) - start);
                for (int k = from; k < until; k++)
                    notes[k] |= mask;
            }
        }
        else
            for (int bar = first; bar <= last; bar++)
                foreach (var hit in song.Bars[bar].Hits)
                {
                    uint mask = 0;
                    int at = (bar - first) * size + hit.Step;
                    foreach (var tone in hit.Notes)
                        if (tone.Fret != 0)
                            mask |= 1u << tone.Fret;
                    for (int k = at; k < at + hit.Length; k++)
                        notes[k] |= mask;
                }
        Plan(notes, behind, ahead);
        BridgeRests((int)Math.Ceiling(radius));
        Stabilize(24 - song.Capo, (int)Math.Ceiling(2 * radius + stepsPerSecond * .6));
    }

    // A long rest (including an open-string passage) can separate two
    // distant hands so neither appears in the other's time window. Give
    // that change a wide intermediate view instead of panning a close-up
    // across the entire neck. Preserve the loop seam in either direction.
    void BridgeRests(int half)
    {
        for (int i = loop ? 0 : 1; i < poses.Length; i++)
        {
            var before = poses[i == 0 ? poses.Length - 1 : i - 1];
            var after = poses[i];
            if (after.Left - before.Right < 8 && before.Left - after.Right < 8)
                continue;
            var bridge = before.Include(after);
            for (int j = i - half; j < i + half; j++)
            {
                if (!loop && (uint)j >= poses.Length)
                    continue;
                int at = loop ? Wrap(j) : j;
                poses[at] = poses[at].Include(bridge);
            }
        }
    }

    int Wrap(int i) => (i % poses.Length + poses.Length) % poses.Length;

    void Plan(uint[] notes, int behind, int ahead)
    {
        // Maintain fret occupancy in a sliding window. Scanning a long
        // score takes linear time even with dense chords at double speed.
        uint Read(int i)
        {
            if ((uint)i >= poses.Length)
            {
                if (!loop)
                    return 0;
                i = Wrap(i);
            }
            return notes[i / size / passes * size + i % size];
        }
        Span<int> counts = stackalloc int[25];
        counts.Clear();
        uint present = 0;
        int first = -1;
        Grip held = default;
        for (int i = -behind - ahead; i < poses.Length; i++)
        {
            uint add = Read(i + ahead);
            uint remove = i <= 0 ? 0 : Read(i - behind - 1);
            uint changed = add ^ remove;
            while (changed != 0)
            {
                int fret = BitOperations.TrailingZeroCount(changed);
                uint bit = 1u << fret;
                if ((add & bit) != 0)
                {
                    counts[fret]++;
                    present |= bit;
                }
                else if (--counts[fret] == 0)
                    present &= ~bit;
                changed &= changed - 1;
            }
            if (i < 0)
                continue;
            if (present != 0)
            {
                held = new((byte)(BitOperations.TrailingZeroCount(present) - 1), (byte)BitOperations.Log2(present));
                if (first < 0)
                    first = i;
            }
            poses[i] = held;
        }
        // A rest or open string alone should never pull the neck back to the nut.
        if (first > 0)
            poses.AsSpan(0, first).Fill(loop ? held : poses[first]);
    }

    void Stabilize(int limit, int dwell)
    {
        // Share one position across as much of a phrase as fits. A wide
        // transition may absorb neighbouring grips of similar width, but
        // must not force the whole passage to stay zoomed out.
        for (int i = 0; i < poses.Length; )
        {
            int begin = i;
            Grip group = poses[i++];
            int budget = group.Budget;
            while (i < poses.Length)
            {
                var union = group.Include(poses[i]);
                budget = Math.Min(budget, poses[i].Budget);
                if (union.Width > budget)
                    break;
                group = union;
                i++;
            }
            poses.AsSpan(begin, i - begin).Fill(group);
        }
        if (loop && poses[0] != poses[^1])
        {
            var first = poses[0];
            var last = poses[^1];
            var seam = first.Include(last);
            if (seam.Width <= Math.Min(first.Budget, last.Budget))
            {
                for (int i = 0; i < poses.Length && poses[i] == first; i++)
                    poses[i] = seam;
                for (int i = poses.Length - 1; i >= 0 && poses[i] == last; i--)
                    poses[i] = seam;
            }
        }

        // Allow enough time to finish both transitions AND read the new
        // position. For shorter gaps retain the common range on both sides.
        for (int i = 0; i < poses.Length; )
        {
            int begin = i;
            var middle = poses[i++];
            while (i < poses.Length && poses[i] == middle)
                i++;
            if (i - begin >= dwell || !loop && (begin == 0 || i == poses.Length))
                continue;
            var before = poses[Wrap(begin - 1)];
            var after = poses[Wrap(i)];
            byte left = Math.Max(before.Left, after.Left),
                right = Math.Min(before.Right, after.Right);
            if (left < right && before.Width > middle.Width && after.Width > middle.Width)
                poses.AsSpan(begin, i - begin).Fill(middle.Include(new(left, right)));
        }

        for (int i = 0; i < poses.Length; i++)
            poses[i] = poses[i].Fit(limit);
    }

    Grip Pose(int i) => poses[loop ? Wrap(i) : Math.Clamp(i, 0, poses.Length - 1)];

    // A smooth acceleration, a short cruise and a symmetric deceleration.
    // Position, speed and acceleration are continuous at the joins. The
    // cruise spreads a big move over time instead of a burst at mid-zoom.
    static double Ease(double t)
    {
        if (t is >= 1.0 / 3 and <= 2.0 / 3)
            return 1.5 * t - .25;
        double u = 3 * Math.Min(t, 1 - t);
        double d = .25 * u * u * u * (2 - u);
        return t < .5 ? d : 1 - d;
    }

    // A microphone attack can correct the tracker by a fraction of a
    // beat. Apply critical damping to the camera only. The limit keeps
    // the current chord inside the plan's look-ahead at all times.
    double Follow(double step, double seconds)
    {
        double dt = seconds - lastAudio;
        double delta = step - lastStep;
        if (loop && delta < -poses.Length * .5)
            delta += poses.Length;
        lastAudio = seconds;
        lastStep = step;
        if (dt is < 0 or > .2 || delta < 0 || delta > radius || dt == 0 && delta != 0)
            lag = velocity = 0;
        else if (dt > 0 && (lag > 0 || delta > 0))
        {
            const double omega = 16;
            double decay = Math.Exp(-omega * dt);
            double gap = lag + delta;
            double adjust = (velocity - omega * gap) * dt;
            lag = Math.Min(.4 * radius, (gap - adjust) * decay);
            velocity = (velocity - omega * adjust) * decay;
            if (lag < .0001)
                lag = velocity = 0;
        }
        return step - lag;
    }

    static double Tempo(PlayOptions options) =>
        options.Loop && options.Increase > 0 ? Math.Max(1, options.Speed) : options.Speed;

    // Match the two plans at the same musical instant. Coalesce repeated
    // hotkeys during a transition so there is at most one outgoing plan.
    public FretMotion AtTempo(Score song, PlayOptions options, double position, int pass, bool playing)
    {
        if (speed == Tempo(options) || playing && previousTempo != null)
            return this;
        var next = new FretMotion(song, options);
        if (playing)
        {
            next.previousTempo = this;
            next.changedAt = Unfold(position, pass);
        }
        return next;
    }

    double Unfold(double position, int pass)
    {
        double local = Math.Max(0, position - start);
        int bar = (int)local / size;
        return local + (bar * (passes - 1) + Math.Clamp(pass, 1, passes) - 1) * size;
    }

    public FretWindow At(double position, int pass = 1, double fraction = 0, double? audioTime = null)
    {
        // Live following can coast into the rest before the next onset,
        // even across a bar line. Apply that offset after unfolding passes.
        double t = Unfold(position, pass) + fraction;
        if (audioTime.HasValue)
            t = Follow(t, audioTime.Value);
        else
            lastAudio = -1;
        var view = Sample(t);
        if (previousTempo == null)
            return view;
        double elapsed = t - changedAt;
        if (loop && elapsed < -poses.Length * .5)
            elapsed += poses.Length;
        if (elapsed >= 0 && elapsed < radius && !audioTime.HasValue)
        {
            var old = previousTempo.Sample(t);
            if (old != view)
            {
                double k = Ease(elapsed / radius);
                return new(old.Left + k * (view.Left - old.Left), old.Right + k * (view.Right - old.Right));
            }
        }
        previousTempo = null;
        return view;
    }

    FretWindow Sample(double t)
    {
        int from = (int)Math.Floor(t - radius);
        int to = (int)Math.Floor(t + radius);
        var prev = Pose(from);
        // Integrate the easing kernel over each constant interval. Inverse
        // square-root weighting gives the geometric mean width at the
        // midpoint. It balances the speed of the two ends of a large zoom.
        double sum = 0,
            left = 0,
            right = 0,
            remaining = 1;
        void Add(Grip grip, double portion)
        {
            double weight = portion / Math.Sqrt(grip.Width);
            sum += weight;
            left += weight * grip.Left;
            right += weight * grip.Right;
        }
        for (int i = from + 1; i <= to; i++)
        {
            var next = Pose(i);
            if (next == prev)
                continue;
            double tail = Ease((t + radius - i) / (2 * radius));
            Add(prev, remaining - tail);
            remaining = tail;
            prev = next;
        }
        if (remaining == 1)
            return new(prev.Left, prev.Right);
        Add(prev, remaining);
        return new(left / sum, right / sum);
    }
}
