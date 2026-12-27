using System.Diagnostics;
using FretStudio.Audio;
using FretStudio.Music;

// No microphone or external files are needed. All recordings, timing arrays
// and scores are prepared outside the measured intervals.
internal static class FollowingProfile
{
    static long Created(Score song)
    {
        var options = new PlayOptions();
        long previous = GC.GetAllocatedBytesForCurrentThread();
        var follower = new ScoreFollower(song, options);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - previous;
        GC.KeepAlive(follower);
        return bytes;
    }

    internal static (long allocated, long ticks) Blocks(ScoreFollower tracker, float[] sound, Span<long> times)
    {
        long sum = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            tracker.Push(sound.AsSpan(i * 441, 441));
            _ = tracker.Position;
            times[i] = Stopwatch.GetTimestamp() - start;
            sum += times[i];
        }
        return (GC.GetAllocatedBytesForCurrentThread() - before, sum);
    }

    // Leave the opening phrase silent. About 370 far-away targets fit
    // equally well. This exercises a costly failed search without I/O.
    internal static Score Ambiguous(bool dense)
    {
        var song = new Score { Bpm = 120, Numerator = 8 };
        var intro = new Bar
        {
            Hits = Enumerable.Range(0, 32).Select(i => new Hit(i, 1, [new Tone(1, 7)])).ToList(),
        };
        var phrase = intro.Copy();
        for (int j = 0; j < 32; j += (dense ? 1 : 32))
            phrase.Hits[j] = new Hit(j, 1, [new Tone(5, 0), new Tone(4, 2), new Tone(3, 2)]);
        song.Bars.Add(intro);
        if (dense)
        {
            for (int i = 0; i < 11; i++)
                song.Bars.Add(phrase);
        }
        else
        {
            for (int i = 0; i < 1472; i++)
                song.Bars.Add(i % 4 == 0 ? phrase : intro);
        }
        song.Validate();
        return song;
    }

    internal static long AmbiguousAttacks(ScoreFollower tracker, Span<long> elapsed)
    {
        Span<float> spectrum = stackalloc float[49];
        spectrum.Clear();
        spectrum[5] = spectrum[12] = spectrum[17] = 1;
        int first = tracker.Attacks;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < elapsed.Length; i++)
        {
            // Change the set of loud notes so the single-shape fast
            // path cannot bypass a search through hundreds of ties.
            spectrum[14] = i % 2 == 0 ? .8f : 0;
            long start = Stopwatch.GetTimestamp();
            tracker.Accept((i + first) * .19, spectrum);
            elapsed[i] = Stopwatch.GetTimestamp() - start;
        }
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    static void Stats(string name, long[] durations, long bytes)
    {
        Array.Sort(durations);
        double unit = 1000000.0 / Stopwatch.Frequency;
        Console.WriteLine(
            FormattableString.Invariant(
                $"{name},{durations.Length},{bytes},{durations.Average() * unit:F2},{durations[durations.Length * 95 / 100] * unit:F2},{durations[durations.Length * 99 / 100] * unit:F2},{durations[^1] * unit:F2},{durations.Sum() * unit / 1e6:F4}"
            )
        );
    }

    public static void Run()
    {
        var (song, _, sound) = StrummingBench.Render(1, 158, 1, 8139);
        int n = sound.Length / 441;
        const int rounds = 8;
        var times = new long[n * rounds];
        for (int j = 0; j < 3; j++)
            Blocks(new ScoreFollower(song, new()), sound, times.AsSpan(0, n));
        Console.WriteLine($"managed construction, {song.Bars.Count} bars, {Created(song)} bytes");
        Console.WriteLine("case,observations,allocated_bytes,mean_us,p95_us,p99_us,max_us,total_s");
        long bytes = 0;
        int matches = 0;
        for (int r = 0; r < rounds; r++)
        {
            var tracker = new ScoreFollower(song, new());
            var result = Blocks(tracker, sound, times.AsSpan(r * n, n));
            bytes += result.allocated;
            matches += tracker.Position.Matched;
        }
        Stats("20ms", times, bytes);
        Console.WriteLine(
            FormattableString.Invariant($"processed {times.Length * .02:F2} s, {matches} confirmed events")
        );
        foreach (bool dense in new[] { true, false })
        {
            var ambiguous = Ambiguous(dense);
            var tracker = new ScoreFollower(ambiguous, new());
            var elapsed = new long[192];
            AmbiguousAttacks(tracker, elapsed.AsSpan(0, 50));
            bytes = AmbiguousAttacks(tracker, elapsed);
            Stats(dense ? "ambiguous" : "long", elapsed, bytes);
            Console.WriteLine(
                $"managed construction, {tracker.Count} events, {Created(ambiguous)} bytes, {tracker.Position.Relocations} jumps"
            );
        }
    }
}
