using FretStudio.Audio;
using FretStudio.Music;

static partial class Program
{
    static Score Melody(params int[][] parts)
    {
        var score = new Score { Bpm = 120 };
        foreach (var phrase in parts)
            for (int i = 0; i < phrase.Length; i++)
            {
                if (i % 8 == 0)
                    score.Bars.Add(new Bar());
                score.Bars[^1].Hits.Add(new Hit(i % 8 * 2, 2, [Guitar.Positions(phrase[i], 0).First()]));
            }
        score.Validate();
        return score;
    }

    static void RepeatedPhrases()
    {
        int[] intro = [71, 72, 74, 76, 77, 79, 81, 83];
        int[] motif = [48, 50, 52, 55, 57, 59, 55, 52, 48, 52, 55, 59, 60, 57, 55, 53];
        int[] first = [47, 49, 51, 54, 56, 58, 54, 51];
        int[] last = [45, 48, 53, 60, 65, 60, 57, 53];
        var score = Melody(intro, motif, first, intro, motif, last);
        var follower = new ScoreFollower(score, new());
        var local = new ScoreFollower(score, new(), autoLocate: false);
        var spectrum = new float[49];
        void Play(int note, double when)
        {
            Array.Clear(spectrum);
            spectrum[note - 40] = 1;
            follower.Accept(when, spectrum);
            local.Accept(when, spectrum);
        }
        for (int i = 0; i < motif.Length; i++)
        {
            if (i == 5)
                continue;
            if (i == 9)
                Play(63, i * .25 - .11);
            Play(motif[i], i * .25);
            Check(
                follower.Position.Relocations == 0 && follower.Position.Step == 0,
                "two identical passages must not cause an arbitrary page jump"
            );
        }
        for (int i = 0; i < last.Length; i++)
            Play(last[i], (motif.Length + i) * .25);
        Check(
            follower.Position.Step == score.TotalSteps - 2 && follower.Position.Relocations == 1,
            "locate the distinct ending after missing and extra notes"
        );
        Check(
            local.Position.Step == 0 && local.Position.Relocations == 0,
            "local-only mode suppresses distant matches"
        );

        var manual = new ScoreFollower(score, new());
        for (int i = 0; i < 5; i++)
        {
            Array.Clear(spectrum);
            spectrum[last[i] - 40] = 1;
            manual.Accept(.25 * i, spectrum);
        }
        // The previous phrase may already have been identified before
        // the seek. Preserve cumulative statistics, discard search history.
        var prior = manual.Position;
        Check(prior.Relocations == 1, "recognize the earlier fragment before seeking");
        manual.Locate(16);
        Check(
            manual.Position.Step == 16
                && manual.Position.Matched == prior.Matched
                && manual.Position.Relocations == prior.Relocations,
            "manual seek preserves practice counts"
        );
        for (int i = 0; i < motif.Length; i++)
        {
            Array.Clear(spectrum);
            spectrum[motif[i] - 40] = 1;
            manual.Accept(3 + .25 * i, spectrum);
            Check(
                manual.Position.Step == 16 + 2 * i && manual.Position.Relocations == prior.Relocations,
                $"manual position overrides the old phrase {i}, {manual.Position}"
            );
        }
    }

    static void AttackBoundaries()
    {
        const int rate = ScoreFollower.Rate;
        var song = new Score { Bpm = 120 };
        for (int b = 0; b < 12; b++)
            song.Bars.Add(
                new Bar
                {
                    Hits = Enumerable
                        .Range(0, 8)
                        .Select(i => new Hit(i * 2, 1, [new Tone(5, 0), new Tone(4, 2), new Tone(3, 2)]))
                        .ToList(),
                }
            );
        song.Validate();
        var sustained = new float[8 * rate];
        var silence = new float[rate];
        for (int i = 0; i < sustained.Length; i++)
        {
            double t = (double)i / rate;
            sustained[i] = (float)(.11 * Math.Sin(Math.Tau * 110 * t) + .06 * Math.Sin(Math.Tau * 220 * t));
        }
        var atSeek = new ScoreFollower(song, new());
        atSeek.Push(sustained.AsSpan(0, 882));
        atSeek.Locate(64);
        atSeek.Push(sustained.AsSpan(882, rate));
        Check(
            atSeek.Position.Step == 64
                && atSeek.Position.Matched == 0
                && atSeek.Position.State == TrackingState.Listening,
            "an attack already in flight cannot confirm a newly selected bar"
        );
        atSeek.Push(silence);
        atSeek.Push(sustained);
        Check(atSeek.Position.Step == 64 && atSeek.Position.Matched == 1, "a sustained tone is one event");
        var unison = new ScoreFollower(song, new());
        for (int i = 0; i < sustained.Length; i++)
        {
            double t = (double)i / rate;
            double fundamental = 110 * Math.Tau * t + .49 * Math.Sin(5.1 * Math.Tau * t);
            double tone = Math.Sin(fundamental) + .46 * Math.Sin(fundamental * 2) + .34 * Math.Sin(fundamental * 3);
            sustained[i] = (float)(.12 * (1 + .09 * Math.Sin(7 * t)) * tone);
        }
        unison.Push(sustained);
        Console.WriteLine($"  vibrato {unison.Attacks} attacks, {unison.Position.Matched} matched");
        Check(unison.Position.Step == 0 && unison.Position.Matched <= 1, "vibrato cannot turn the page");
        var before = unison.Position;
        for (int j = 0; j < 30; j++)
            unison.Push(silence);
        Check(
            unison.Position.State == TrackingState.Paused
                && before.Step == unison.Position.Step
                && before.Events == unison.Position.Events,
            "no progress from silence or elapsed time"
        );
        var attack = new float[49];
        foreach (int pitch in new[] { 45, 52, 57 })
            attack[pitch - 40] = 1;
        var pulse = new ScoreFollower(song, new());
        for (int i = 0; i < 30; i++)
        {
            if (i == 14)
                continue;
            pulse.Accept(i * .25, attack);
            if (i % 3 == 0)
                pulse.Accept(i * .25 + .072, attack);
            Check(Math.Abs(pulse.Position.Step - i * 2) <= 2, "rolled strings do not double-count");
        }
        Check(pulse.Position.Step == 58 && pulse.Position.Relocations == 0, "recover on the next downbeat");
    }

    static void DelayedEnding()
    {
        int[] line = [55, 59, 62, 60, 57, 58, 60, 56, 58, 61, 62, 63, 65, 62, 55, 48];
        var song = Melody(line);
        var tracker = new ScoreFollower(song, new());
        var attack = new float[49];
        void Pick(int note, double time)
        {
            Array.Clear(attack);
            attack[note - 40] = 1;
            tracker.Accept(time, attack);
        }
        for (int i = 0; i < line.Length - 1; i++)
            Pick(line[i], i * .25);
        int previous = tracker.Position.Step;
        Pick(76, 3.91);
        Check(previous == 28 && tracker.Position.Step == previous, "a late wrong note cannot finish the piece");
        Pick(line[^1], 4.1);
        Check(tracker.Position.Step == 30, "allow a rallentando on the last note");
    }

    static void BoundedSearch()
    {
        foreach (bool dense in new[] { true, false })
        {
            var score = FollowingProfile.Ambiguous(dense);
            var tracker = new ScoreFollower(score, new());
            var timings = new long[16];
            FollowingProfile.AmbiguousAttacks(tracker, timings);
            long bytes = FollowingProfile.AmbiguousAttacks(tracker, timings);
            Check(bytes == 0, "phrase search must not allocate in steady state");
            Check(
                tracker.Position.Relocations == 0 && tracker.Position.Step == 0,
                "hundreds of equally good matches must not select a page"
            );
        }
        var (song, _, samples) = StrummingBench.Render(1, 158, 1, 8139);
        var blocks = new long[samples.Length / 441];
        FollowingProfile.Blocks(new ScoreFollower(song, new()), samples, blocks);
        var active = new ScoreFollower(song, new());
        var (allocated, _) = FollowingProfile.Blocks(active, samples, blocks);
        Check(
            allocated == 0 && active.Position.Matched > 0 && active.Position.Step >= song.TotalSteps - 4,
            $"no per-hop allocation during live audio, got {allocated} bytes and {active.Position.Matched} matches, step {active.Position.Step}"
        );
    }

    static void StrumPractice()
    {
        foreach (
            var (pattern, bpm, speed, seed) in new[]
            {
                (0, 88, .72, 8123),
                (0, 122, .72, 8126),
                (1, 158, 1.0, 8139),
                (2, 158, 1.18, 8149),
                (3, 122, .72, 8153),
            }
        )
        {
            var result = StrummingBench.Test(pattern, bpm, speed, seed);
            Check(
                result.Hits >= result.Samples * .93 && result.OnTime >= 3 && result.Early == 0 && result.Jumps == 0,
                $"live strums {pattern}, {bpm} x{speed}, {result}"
            );
        }
        foreach (int pattern in new[] { 0, 1, 2, 3 })
        {
            var result = StrummingBench.Test(pattern, 122, 1, 8142 + pattern, pauses: true);
            Console.WriteLine($"  pauses {pattern}: {result}");
            Check(
                result.Hits >= result.Samples * .93 && result.OnTime >= 3 && result.Jumps == 0,
                $"strumming after pauses {pattern}, {result}"
            );
        }
    }
}
