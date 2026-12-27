using FretStudio.Audio;
using FretStudio.Music;

static partial class Program
{
    static void FretMotionTiming()
    {
        static Bar Held(params int[] frets) =>
            new() { Hits = [new Hit(0, 16, frets.Select((f, i) => new Tone(i + 1, f)).ToArray())] };
        static bool Fits(FretWindow view, int fret) =>
            fret == 0 || view.Left <= fret - 1 + 1e-7 && view.Right >= fret - 1e-7;
        static bool Same(FretWindow a, FretWindow b) =>
            Math.Abs(a.Left - b.Left) + Math.Abs(a.Right - b.Right) < 1e-6;
        var tune = new Score
        {
            Bpm = 96,
            Bars = [Held(1, 3), Held(2), Held(17, 19, 0), Held(15, 18), Held(2, 4), Held(3)],
        };
        var plan = new FretMotion(tune, new());
        Check(plan.At(0) == new FretWindow(0, 8), "starts close to the nut");
        Check(plan.At(0) == plan.At(16), "no motion on ordinary changes or page boundaries");
        var transition = plan.At(25);
        Check(transition.Width is > 8 and < 19, "gradual anticipation");
        Check(Fits(plan.At(28), 19) && Fits(plan.At(28), 2), "both hands in frame a beat ahead");
        Check(plan.At(32).Width >= 18, "keep old and new positions through arrival");
        Check(plan.At(45).Left > 9 && plan.At(45).Width <= 9, "settle at high frets");
        Check(plan.At(45) == plan.At(52), "a new grip inside a phrase needs no reframe");
        Check(plan.At(82) == plan.At(0), "returns to the open position");
        Check(plan.At(15, 1, 10) == transition, "interpolated live time");
        Check(plan.At(25) == transition, "seek is independent of sampling history");

        double peak = 0;
        var prior = plan.At(0);
        for (int i = 1; i <= tune.Seconds * 60; i++)
        {
            var frame = plan.At(i * tune.Bpm / 900.0);
            peak = Math.Max(peak, Math.Max(Math.Abs(frame.Left - prior.Left), Math.Abs(frame.Right - prior.Right)));
            prior = frame;
        }
        Check(peak is > .01 and < .65, "no single-frame pan or zoom jump");

        // A short excursion and fast alternating notes must not produce
        // a zoom-in followed immediately by the reverse move.
        var excursion = new FretMotion(
            new Score { Bpm = 96, Bars = [Held(2), Held(2), Held(18), Held(2), Held(2)] },
            new()
        );
        Check(excursion.At(32).Width >= 17 && excursion.At(32) == excursion.At(48), "bridge a short return");
        var leaps = new Bar
        {
            Hits = Enumerable.Range(0, 16).Select(i => new Hit(i, 1, [new(1, i % 2 == 0 ? 1 : 24)])).ToList(),
        };
        var alternating = new FretMotion(new Score { Bars = [leaps, leaps, leaps] }, new(LoopFrom: 0, LoopTo: 2));
        Check(
            Enumerable.Range(0, 480).All(i => alternating.At(i / 10d) == new FretWindow(0, 24)),
            "fast wide alternation holds the neck still"
        );
        var open = new FretMotion(new Score { Bars = [Held(22), Held(0), new(), Held(21)] }, new());
        Check(open.At(1) == open.At(34) && open.At(34).Right == 24, "open strings and rests retain the high hand");
        var distant = new FretMotion(
            new Score { Bpm = 96, Bars = [Held(1), Held(1), Held(0), Held(24), Held(24)] },
            new()
        );
        Check(distant.At(40) == new FretWindow(0, 24), "bridge distant hands during open strings");
        Check(distant.At(48) == new FretWindow(16, 24), "arrive before the first high note");
        var seamSong = new Score
        {
            Bpm = 96,
            Bars = [Held(1), Held(2), Held(9), Held(11), Held(9), Held(5), Held(3), Held(1)],
        };
        var joined = new FretMotion(seamSong, new(LoopFrom: 0, LoopTo: 7));
        Check(joined.At(119) == joined.At(0) && joined.At(0) == joined.At(8), "no small shift at a loop seam");

        var repeat = new PlayOptions(LoopFrom: 1, LoopTo: 3, PlaysPerBar: 3);
        var cycle = new FretMotion(tune, repeat);
        Check(cycle.At(31, 1).Right <= 9 && cycle.At(31, 3).Right >= 19, "respect remaining bar passes");
        Check(Same(cycle.At(31.99999999, 1), cycle.At(16, 2)), "per-bar repeat is continuous");
        Check(Same(cycle.At(63.99999999, 3), cycle.At(16, 1)), "A-B seam is continuous");
        Check(Same(cycle.At(31, 1, 2), cycle.At(17, 2)), "live interpolation across a repeat");
        var slow = new FretMotion(tune, repeat with { Speed = .55, Increase = 5 });
        Check(slow.At(29, 3) == cycle.At(29, 3), "progressive loops keep identical framing");
        var live = new FretMotion(tune, new());
        live.At(24, audioTime: 1);
        var eased = live.At(25, audioTime: 1.03);
        Check(eased.Width > plan.At(24).Width && eased.Width < transition.Width, "ease an onset correction");
        Check(eased == live.At(25, audioTime: 1.03), "no drift while microphone clock is held");
        Check(live.At(25, audioTime: 2) == transition, "reset after interrupted input");
        Check(live.At(85, audioTime: 2.03) == plan.At(85), "manual calibration overrides smoothing");
        Check(live.At(25) == transition, "playback clock is independent of live tracking");

        var faster = new PlayOptions(Speed: 1.5);
        var changed = plan.AtTempo(tune, faster, 24, 1, true);
        var expectedSpeed = new FretMotion(tune, faster);
        Check(
            changed.At(24) == plan.At(24) && changed.At(24) != expectedSpeed.At(24),
            "no zoom jump on tempo change"
        );
        Check(ReferenceEquals(changed, changed.AtTempo(tune, new(), 24, 1, true)), "coalesce rapid tempo keys");
        Check(changed.At(30) == expectedSpeed.At(30), "settle at requested speed");
        Check(
            ReferenceEquals(cycle, cycle.AtTempo(tune, repeat with { Speed = .7, Increase = 5 }, 25, 1, true)),
            "no new plans during progressive practice"
        );

        // Exercise a real sample boundary, including the moment between
        // a bar's last output buffer and the next buffer's first attack.
        var drill = tune with { Bars = [Held(1), Held(19), Held(1), Held(23)] };
        var settingsDrill = new PlayOptions(LoopFrom: 0, LoopTo: 3, PlaysPerBar: 2, MuteGuitar: true);
        float[] block = new float[Player.Rate / 60];
        foreach (int tempo in new[] { 60, 80, 90, 96, 120, 160, 240 })
        {
            drill.Bpm = tempo;
            var player = new Player(drill, settingsDrill);
            var path = new FretMotion(drill, settingsDrill);
            var last = path.At(0);
            double jump = 0;
            player.Play();
            for (int i = 0; i <= drill.Seconds * 2 * 60; i++)
            {
                player.Render(block);
                var state = player.State;
                var frame = path.At(state.Step, state.BarPass);
                jump = Math.Max(
                    jump,
                    Math.Max(Math.Abs(last.Left - frame.Left), Math.Abs(last.Right - frame.Right))
                );
                last = frame;
            }
            Check(player.State.Repeats == 1 && jump < .65, $"continuous player clock at {tempo} BPM");
        }

        var random = new Random(20261227);
        int probes = 0;
        foreach (var (n, d, bpm, capo) in new[] { (1, 8, 30, 0), (6, 8, 92, 4), (4, 4, 135, 12), (8, 4, 260, 0) })
        {
            var s = new Score
            {
                Numerator = n,
                Denominator = d,
                Bpm = bpm,
                Capo = capo,
            };
            for (int b = 0; b < 18; b++)
            {
                var bar = new Bar();
                for (int i = 0; i < s.BarSize; )
                {
                    int duration = Math.Min(s.BarSize - i, random.Next(1, 7));
                    if (random.Next(4) > 0)
                    {
                        var chord = Enumerable
                            .Range(1, random.Next(1, 7))
                            .Select(k => new Tone(k, random.Next(0, 25 - capo)))
                            .ToArray();
                        bar.Hits.Add(new Hit(i, duration, chord));
                    }
                    i += duration;
                }
                s.Bars.Add(bar);
            }
            s.Validate();
            foreach (double speed in new[] { .25, 1, 2 })
            foreach (
                var settings in new[]
                {
                    new PlayOptions(Speed: speed),
                    new PlayOptions(Speed: speed, LoopFrom: 1, LoopTo: 16, PlaysPerBar: 4),
                    new PlayOptions(Speed: speed, LoopFrom: 1, LoopTo: 1),
                }
            )
            {
                var path = new FretMotion(s, settings);
                int lo = settings.Loop ? settings.LoopFrom : 0,
                    hi = settings.Loop ? settings.LoopTo : s.Bars.Count - 1;
                int passes = settings.PlaysPerBar;
                var cues = new FretCues();
                int missed = 0;
                for (int b = lo; b <= hi; b++)
                for (int pass = 1; pass <= passes; pass++)
                {
                    for (double local = 0; local < s.BarSize; local += .25)
                    {
                        double t = b * s.BarSize + local;
                        var window = path.At(t, pass);
                        if (window.Left < -1e-7 || window.Right > 24 - capo + 1e-7 || window.Width < 8 - 1e-7)
                            missed++;
                        cues.Update(s, settings, t, pass, 0, 2, true);
                        foreach (var cue in cues.Visible)
                        {
                            if (cue.Due > bpm * speed / 15 * .40)
                                break;
                            foreach (var tone in cue.Hit.Notes)
                                if (!Fits(window, tone.Fret))
                                    missed++;
                        }
                        probes++;
                    }
                    if (pass < passes || b < hi || settings.Loop)
                    {
                        int nextBar =
                            pass < passes ? b
                            : b == hi ? lo
                            : b + 1;
                        int nextPass = pass < passes ? pass + 1 : 1;
                        if (
                            !Same(path.At((b + 1) * s.BarSize - 1e-9, pass), path.At(nextBar * s.BarSize, nextPass))
                        )
                            missed++;
                    }
                }
                Check(missed == 0, $"coverage and continuity {n}/{d} {speed}x {passes} passes, missed {missed}");
            }
        }
        double Sample()
        {
            double sum = 0;
            for (int i = 0; i < 16384; i++)
                sum += cycle.At(16 + (i % 480) / 10d, i % 3 + 1).Width;
            return sum;
        }
        double expected = Sample();
        var before = GC.GetAllocatedBytesForCurrentThread();
        double actual = Sample();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(actual == expected && bytes == 0, "no allocations in camera sampling");
        Console.WriteLine($"  {probes} frames, peak change {peak:F3} frets/frame, {bytes} B per 16,384 samples");
    }
}
