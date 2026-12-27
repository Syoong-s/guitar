using FretStudio.Audio;
using FretStudio.Music;

// Causal PCM stress test. The rendered guitar and the alignment reference share
// a schedule, but only the printed (constant-tempo) score goes to the follower.
internal static class StrummingBench
{
    const int Rate = ScoreFollower.Rate;
    static readonly string[] shapes =
    [
        "x32010",
        "320003",
        "x02210",
        "133211",
        "022000",
        "xx0231",
        "x21202",
        "xx0232",
    ];
    static readonly int[][] rhythms =
    [
        [0, 2, 4, 6, 8, 10, 12, 14],
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
        [0, 3, 5, 6, 8, 11, 13, 14],
        [0, 2, 3, 5, 7, 8, 10, 11, 13, 15],
    ];

    static Tone[] Fingering(int chord) =>
        shapes[chord].Select((f, i) => new Tone(6 - i, f - '0')).Where(t => t.Fret <= 4).ToArray();

    internal record struct Result(
        int Samples,
        int Hits,
        int Exact,
        int Turns,
        int OnTime,
        int Early,
        int Late,
        int Missing,
        int Jumps,
        int Longest
    );

    internal static (Score score, double[] times, float[] sound) Render(
        int pattern,
        int bpm,
        double speed,
        int seed
    )
    {
        var rng = new Random(seed);
        var song = new Score { Bpm = bpm };
        int[] phrase = [0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 4, 5, 6, 7, 0];
        for (int i = 0; i < phrase.Length; i++)
        {
            var bar = new Bar();
            foreach (int k in rhythms[pattern])
            {
                int chord = phrase[i];
                // Repeat two bars almost verbatim, changing only their endings.
                if (pattern == 3 && i < 12)
                    chord =
                        k < 8 ? (i % 2 == 0 ? 0 : 2)
                        : k < 13 ? 1
                        : (i < 8 ? 3 : 4);
                bar.Hits.Add(new Hit(k, 1, Fingering(chord)));
            }
            song.Bars.Add(bar);
        }
        song.Validate();
        double[] times = new double[song.TotalSteps + 1];
        double time = .36;
        for (int s = 0; s < times.Length; s++)
        {
            times[s] = time + .008 * (2 * rng.NextDouble() - 1);
            double push = 1 + .055 * Math.Sin(s * .052) + .027 * Math.Sin(s * .135);
            time += 15.0 / (bpm * speed * push);
        }
        var data = new float[(int)((time + .8) * Rate)];
        void Pluck(Tone tone, double when, double length, double gain)
        {
            int start = (int)(when * Rate);
            int n = Math.Min(data.Length - start, (int)(length * Rate));
            var voice = new Instrument.Voice();
            voice.Start(tone.Pitch(), gain, 2 * n, 0);
            for (int j = 0; j < n; j++)
                data[start + j] += (voice.Next() + voice.Next()) * .5f;
        }
        int ordinal = 0;
        for (int b = 0; b < phrase.Length; b++)
            foreach (var hit in song.Bars[b].Hits)
            {
                int s = b * 16 + hit.Step;
                bool up = ordinal++ % 2 == 1;
                if (s % 4 != 0 && rng.NextDouble() < .075)
                    continue;
                double gap = times[s + 1] - times[s];
                double width = Math.Min(gap * .70, (pattern == 0 ? .115 : .061) * (.62 + .38 * rng.NextDouble()));
                double volume =
                    (
                        s % 4 == 0 ? .122
                        : up ? .062
                        : .087
                    ) * (.64 + .50 * rng.NextDouble());
                for (int j = 0; j < hit.Notes.Length; j++)
                {
                    if (j > 1 && rng.NextDouble() < (up ? .28 : .12))
                        continue;
                    var tone = hit.Notes[up ? hit.Notes.Length - 1 - j : j];
                    double at = times[s] + width * j / (hit.Notes.Length - 1);
                    Pluck(
                        tone,
                        at,
                        Math.Min(.43, gap * (1.05 + rng.NextDouble())),
                        volume * (.45 + .55 * rng.NextDouble())
                    );
                }
                if (s % 4 != 0 && rng.NextDouble() < .10)
                    Pluck(hit.Notes[0], times[s] + gap * .68, .064, volume * .5);
            }
        int delay = (int)(Rate * .043);
        for (int j = 0; j < data.Length; j++)
            data[j] += (float)(.0025 * (rng.NextDouble() - .5)) + (j >= delay ? data[j - delay] * .14f : 0);
        return (song, times, data);
    }

    internal static Result Test(int pattern, int bpm, double speed, int seed, bool pauses = false)
    {
        var (score, times, data) = Render(pattern, bpm, speed, seed);
        var follow = new ScoreFollower(score, new());
        int[] steps = score.Bars.SelectMany((bar, i) => bar.Hits.Select(h => i * 16 + h.Step)).ToArray();
        if (pauses)
        {
            var stamps = steps.ToDictionary(i => i, i => times[i]);
            int originalLength = data.Length;
            data = PhraseBench.InsertRests(data, stamps);
            foreach (int step in steps)
                times[step] = stamps[step];
            times[^1] += (data.Length - originalLength) / (double)Rate;
        }
        double[] turns = new double[4]; // 16 bars at 4 per page, retain one bar
        int index = -1,
            total = 0,
            aligned = 0,
            exact = 0,
            streak = 0,
            longest = 0;
        var state = follow.Position;
        bool trace = Environment.GetEnvironmentVariable("FRET_TRACE") == $"{pattern}-{bpm}-{speed}";
        for (int off = 0; off + 441 <= data.Length; off += 441)
        {
            if (state.State != TrackingState.Finished)
            {
                follow.Push(data.AsSpan(off, 441));
                state = follow.Position;
            }
            double now = (off + 441) / (double)Rate;
            int page = Math.Min(turns.Length, state.Step / 48);
            if (state.Matched > 0 && page > 0 && turns[page - 1] == 0)
                turns[page - 1] = now;
            while (index + 1 < steps.Length && times[steps[index + 1]] <= now - .10)
                index++;
            if (index < 0 || off % 2205 != 0 || now > times[^1] + .10)
                continue;
            int reference = steps[index];
            if (trace)
                Console.WriteLine(
                    $"T {now:F2} {reference} {state.Step} {state.Bpm:F1} {state.Matched} {follow.Attacks} {state.State}"
                );
            total++;
            if (state.Matched > 0 && Math.Abs(state.Step - reference) <= 4)
            {
                aligned++;
                if (reference == state.Step)
                    exact++;
                streak = 0;
            }
            else
                longest = Math.Max(longest, ++streak);
        }
        int early = 0,
            late = 0,
            missing = 0;
        for (int i = 0; i < turns.Length; i++)
        {
            double dt = turns[i] - times[48 * (i + 1)];
            if (turns[i] == 0)
                missing++;
            else if (dt < -.50)
                early++;
            else if (dt > .50)
                late++;
        }
        return new(
            total,
            aligned,
            exact,
            turns.Length,
            turns.Length - early - late - missing,
            early,
            late,
            missing,
            state.Relocations,
            100 * longest
        );
    }

    internal static void Run(int seed = 8123)
    {
        int samples = 0,
            hits = 0,
            turns = 0,
            onTime = 0,
            before = 0,
            after = 0,
            missing = 0,
            jumps = 0;
        Console.WriteLine(
            "pattern,bpm,speed,samples,within_beat,exact,turns,on_time,early,late,missing,relocations,longest_miss_ms"
        );
        for (int pattern = 0; pattern < 4; pattern++)
            foreach (int bpm in new[] { 88, 122, 158 })
            foreach (double speed in new[] { .72, 1.0, 1.18 })
            {
                var r = Test(pattern, bpm, speed, seed++);
                Console.WriteLine(
                    FormattableString.Invariant(
                        $"{pattern},{bpm},{speed},{r.Samples},{r.Hits},{r.Exact},{r.Turns},{r.OnTime},{r.Early},{r.Late},{r.Missing},{r.Jumps},{r.Longest}"
                    )
                );
                samples += r.Samples;
                hits += r.Hits;
                turns += r.Turns;
                onTime += r.OnTime;
                before += r.Early;
                after += r.Late;
                missing += r.Missing;
                jumps += r.Jumps;
            }
        Console.Error.WriteLine(
            $"{hits}/{samples} ({(double)hits / samples:P2}) within one beat, {onTime}/{turns} turns within 500ms, {before} early, {after} late, {missing} missing, {jumps} jumps."
        );
    }
}
