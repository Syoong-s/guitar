using FretStudio.Audio;
using FretStudio.Music;

static partial class Program
{
    static void PreviewTiming()
    {
        var song = Studies.Create()[0];
        int size = song.BarSize;
        var options = new PlayOptions(LoopFrom: 1, LoopTo: 2, PlaysPerBar: 2);
        Span<VisibleMeasure> queue = stackalloc VisibleMeasure[6];
        var n = VisibleMeasure.Fill(queue, song, options, 2 * size - .25, 1, 0, 4 * size + 1);
        Check(
            n == 6
                && queue[0] == new VisibleMeasure(1, 1, -size + .25)
                && queue[1] == new VisibleMeasure(1, 2, .25)
                && queue[2] == new VisibleMeasure(2, 1, size + .25)
                && queue[4] == new VisibleMeasure(1, 1, size * 3 + .25),
            "bounded preview across repeated bars"
        );
        Check(VisibleMeasure.Fill(queue, song, new(), song.TotalSteps, 1, 0, 24) == 0, "no phantom end attack");
        Check(VisibleMeasure.Fill(queue, song, new(), song.TotalSteps - 1, 1, 0, 24) == 1, "end of staff preview");
        var countIn = new Player(song, new(CountIn: true));
        countIn.Play();
        Near(countIn.State.LeadSteps, size, .001, "full bar count-in");
        countIn.Render(new float[Player.Rate / 3]);
        Near(countIn.State.LeadSteps, size - song.Bpm / 45.0, .001, "fractional countdown");
        Check(
            VisibleMeasure.Fill(queue, song, new(), 0, 1, countIn.State.LeadSteps, 16) == 1
                && queue[0].Start == countIn.State.LeadSteps,
            "first head falls with count-in"
        );
        countIn.Pause();
        Near(countIn.State.LeadSteps, 0, .001, "cancel countdown");
        Check(
            VisibleMeasure.Fill(queue, song, new(), size - 2, 1, -1.5, 8) == 2 && queue[1].Start == .5,
            "fractional live playhead"
        );
    }

    static void PauseReview()
    {
        var stats = new PracticeStats(12);
        stats.Add(0, 80, 0, 5);
        stats.Add(1, 80, 4, 4.5);
        stats.Add(2, 80, 6, 7.5);
        Check(stats.Snapshot() == null, "no report for isolated sounds");
        stats.Add(3, 80, 0, 100);
        var quiet = stats.Snapshot()!;
        Check(quiet.Pauses.Length == 0 && quiet.Measures == 4, "written rests and manual seeks are not pauses");
        stats.Add(9, 80, .42, 3.42);
        stats.Add(10, 80, .38, 7.38);
        stats.Add(1, 80, .5, 3.5);
        stats.Add(9, 80, .4, 2.4);
        stats.Add(4, 80, .3, 2.3);
        var review = stats.Snapshot()!;
        Check(review.Matched == 9 && review.Measures == 7 && review.LastBar == 4, "distinct measures");
        Check(
            review.Pauses.Length == 3
                && review.Pauses[0].Bar == 9
                && review.Pauses[0].Count == 2
                && review.Pauses[1].Bar == 10
                && review.Pauses[2].Bar == 1,
            "priority by pause count then duration"
        );
        Check(
            review.PracticeSpeed(100) == .65 && review.PracticeSpeed(40) == 1 && review.PracticeSpeed(260) == .25,
            "review practice speed limits"
        );
    }

    static void TempoChanges()
    {
        var song = Studies.Create()[0];
        var player = new Player(song, new(Speed: .72));
        var follower = new ScoreFollower(song, new());
        var block = new float[882];
        var mic = new float[441];
        player.Play();
        int correct = 0,
            checkedCount = 0;
        var speeds = new[] { .72, .77, .82, .89, .95, 1.06, 1.15, 1.04, .93, .80 };
        for (int i = 0; i < speeds.Length; i++)
        {
            player.Configure(new(Speed: speeds[i]));
            for (int j = 0; j < 170; j++)
            {
                player.Render(block);
                for (int k = 0; k < 441; k++)
                    mic[k] = (block[k * 2] + block[k * 2 + 1]) * .14f;
                follower.Push(mic);
                if (i == 0 && j < 12 || j % 5 != 0)
                    continue;
                var at = follower.Position;
                checkedCount++;
                if (Math.Abs(player.State.Step - at.Step) <= 4 && at.Matched > 0)
                    correct++;
            }
        }
        Console.WriteLine($"  rubato alignment {correct}/{checkedCount}");
        Check(correct > .94 * checkedCount, "track accelerando and ritardando");
        Check(follower.Review()!.Pauses.Length == 0, "tempo changes do not create practice pauses");
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 250; i++)
        {
            follower.Push(mic);
            _ = follower.Position;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"  warm streaming allocations {allocated} bytes for 250 blocks");
        Check(allocated < 8192, "bounded allocation in live audio loop");
    }

    static void RealTimeTracking()
    {
        var song = new Score { Bpm = 120, Capo = 2 };
        var sequence = new[]
        {
            40,
            43,
            45,
            42,
            44,
            41,
            46,
            47,
            48,
            49,
            50,
            51,
            52,
            53,
            54,
            55,
            56,
            57,
            58,
            59,
            60,
            61,
            62,
            63,
        };
        for (int i = 0; i < sequence.Length; i++)
        {
            if (i % 4 == 0)
                song.Bars.Add(new Bar());
            var tone = Guitar.Positions(sequence[i] + 2, 2).First();
            song.Bars[^1].Hits.Add(new Hit(i % 4 * 4, 4, [tone]));
        }
        song.Validate();
        void Note(ScoreFollower m, int index, double time)
        {
            var weights = new float[49];
            weights[sequence[index] + 2 - 40] = 1;
            m.Accept(time, weights);
        }
        var tracker = new ScoreFollower(song, new());
        Check(tracker.Position.State == TrackingState.Listening && tracker.HasNotes, "waiting for first sound");
        for (int i = 0; i < 12; i++)
        {
            if (i == 3)
                continue;
            if (i == 6)
                Note(tracker, 18, i * .54 - .19);
            Note(tracker, i, i * .54);
            Check(Math.Abs(tracker.Position.Step - i * 4) <= 4, "recover a skipped beat and ignore a stray note");
        }
        Check(tracker.Position.Step == 44, "anchored at third measure");
        Note(tracker, 12, 13);
        Check(tracker.Position.Step == 48, "resume after pause");
        Check(tracker.Review() is { Pauses: [{ Bar: 3, Count: 1 }] }, "review includes delayed restart");
        tracker.Locate(72);
        Note(tracker, 18, 18);
        Check(tracker.Position.Step == 72, "manual anchor");
        Check(tracker.Review()!.Pauses.Length == 1, "manual correction is not a pause");
        var fragment = new ScoreFollower(song, new());
        for (int i = 0; i < 8; i++)
            Note(fragment, i + 14, i * .65);
        Check(
            fragment.Position.Step == 84 && fragment.Position.Relocations == 1,
            "start a distinct phrase midway through the piece"
        );
        var local = new ScoreFollower(song, new(), autoLocate: false);
        for (int i = 0; i < 8; i++)
            Note(local, i + 14, i * .65);
        Check(local.Position.Step == 0 && local.Position.Relocations == 0, "local-only practice");
        var loop = new ScoreFollower(song, new(LoopFrom: 2, LoopTo: 3, PlaysPerBar: 2), 32);
        for (int i = 0; i < 19; i++)
        {
            int at = 8 + (i / 8 % 2) * 4 + i % 4;
            Note(loop, at, i * .5);
            Check(
                loop.Position.Step == at * 4
                    && loop.Position.Pass == (i / 4 % 2) + 1
                    && loop.Position.Round == i / 16,
                "bar drill and loop wrap"
            );
        }
        Check(!new ScoreFollower(new Score { Bars = [new()] }, new()).HasNotes, "empty performance range");
        var rests = song.Copy();
        rests.Bars[1].Hits.Clear();
        rests.Bars[2].Hits.Clear();
        var sparse = new ScoreFollower(rests, new());
        for (int i = 0; i < 4; i++)
            Note(sparse, i, i * .5);
        Note(sparse, 12, 6);
        Check(sparse.Position.Step == 48 && sparse.Review()!.Pauses.Length == 0, "play through two written rests");
        var tied = song.Copy();
        tied.Bars[2].Hits.RemoveRange(0, 3);
        var entrance = new ScoreFollower(tied, new());
        for (int i = 0; i < 7; i++)
            Note(entrance, i, i * .5);
        // Player misses cue 7 before three beats of rest. The next
        // entrance should still be recognized at the original tempo.
        Note(entrance, 11, 5.5);
        Check(
            entrance.Position.Step == 44 && entrance.Review()!.Pauses.Length == 0,
            "missed last pick before a rest"
        );
        var extremes = new Score { Capo = 12, Bars = [new() { Hits = [new(0, 4, [new Tone(1, 12)])] }] };
        extremes.Validate();
        var top = new ScoreFollower(extremes, new());
        float[] frequency = new float[49];
        frequency[^1] = 1;
        top.Accept(.1, frequency);
        Check(top.Position.Heard == 88 && top.Position.Matched == 1, "highest allowed fret and capo");
        var largest = new Score { Numerator = 8 };
        var full = new Bar
        {
            Hits = Enumerable.Range(0, 32).Select(i => new Hit(i, 1, [new Tone(1, i % 8)])).ToList(),
        };
        for (int i = 0; i < Score.MaxBars; i++)
            largest.Bars.Add(full);
        var longFollower = new ScoreFollower(largest, new());
        Check(longFollower.Count == 65536 && longFollower.HasNotes, "large scores keep indexing and local follow");
        longFollower.Locate(65535);
        Check(longFollower.Position.Step == 65535, "re-anchor at last possible step");
    }

    static void LiveAudio()
    {
        var repeated = new Score
        {
            Bpm = 96,
            Bars = Enumerable
                .Range(0, 8)
                .Select(_ => new Bar
                {
                    Hits = Enumerable.Range(0, 4).Select(i => new Hit(i * 4, 4, [new Tone(5, 0)])).ToList(),
                })
                .ToList(),
        };
        var steady = new ScoreFollower(repeated, new());
        float[] hum = new float[ScoreFollower.Rate * 3];
        for (int i = 0; i < hum.Length; i++)
            hum[i] =
                .15f * (float)(Math.Sin(i * Math.Tau * 110 / 22050) + .35 * Math.Sin(i * Math.Tau * 220 / 22050));
        steady.Push(hum);
        Check(
            steady.Attacks == 1 && steady.Position.Step == 0 && steady.Position.Matched == 1,
            "sustain cannot turn pages"
        );
        float[] silence = new float[ScoreFollower.Rate * 2];
        steady.Push(silence);
        Check(steady.Position.State == TrackingState.Paused && steady.Position.Step == 0, "silent pause");
        for (int i = 1; i <= 6; i++)
        {
            steady.Push(hum.AsSpan(0, ScoreFollower.Rate / 3));
            steady.Push(silence.AsSpan(0, ScoreFollower.Rate / 4));
            Check(steady.Position.Step == i * 4, "articulated unison");
        }
        var noise = new ScoreFollower(Studies.Create()[0], new());
        var rng = new Random(118);
        for (int i = 0; i < hum.Length; i++)
            hum[i] = (float)(rng.NextDouble() - .5) * .036f;
        for (int j = 0; j < 3; j++)
            noise.Push(hum);
        Check(noise.Position.Matched == 0 && noise.Position.Step == 0, "do not follow broadband noise");
        foreach (var song in Studies.Create())
        {
            foreach (double speed in new[] { 1.0, .5, .72, 1.5 })
            {
                var player = new Player(song, new(Speed: speed));
                var recorder = new ScoreFollower(song, new());
                var block = new float[882];
                var input = new float[441];
                int correct = 0,
                    total = 0;
                player.Play();
                for (int i = 0; i < song.Seconds * 50 / speed; i++)
                {
                    player.Render(block);
                    for (int j = 0; j < input.Length; j++)
                        input[j] = (block[2 * j] + block[2 * j + 1]) * .16f;
                    recorder.Push(input);
                    if (i % 5 != 0 || i < 8)
                        continue;
                    int step = (int)Math.Max(0, (i - 4) * .02 * speed * song.Bpm / 15);
                    var state = recorder.Position;
                    if (Math.Abs(step - state.Step) <= 4 && state.Matched > 0)
                        correct++;
                    total++;
                }
                var end = recorder.Position;
                Console.WriteLine(
                    $"  {song.Title} ×{speed} {(double)correct / total:P1} aligned, attacks {recorder.Attacks}/{end.Matched}/{recorder.Count}, step {end.Step}/{song.TotalSteps}, tempo {end.Bpm:0.0}, jumps {end.Relocations}"
                );
                Check(end.Matched > 0 && (double)correct / total > .9, "track guitar at varied tempo");
                Check(
                    end.Step / song.BarSize == song.Bars.Count - 1 && end.Relocations == 0,
                    "finish without false jump"
                );
                Near(end.Bpm, speed * song.Bpm, 3, "track tempo");
            }
        }
    }
}
