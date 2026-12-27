using System.Numerics;
using FretStudio.Audio;
using FretStudio.Music;

// Controlled edits of real microphone takes. Times come only from the annotated
// 4/4 grid and the splice positions. No part of the expected path is sent to
// the follower after construction.
internal static class PhraseBench
{
    const int Rate = ScoreFollower.Rate;

    // Recur every four bars. Bars 1–3 are identical on each pass and the
    // endings use bars 4, 5, 4, 6. The song stays linear and has no jumps.
    internal static (Score, float[]) Repeated(Score song, float[] take)
    {
        int[] form = [0, 1, 2, 3, 0, 1, 2, 4, 0, 1, 2, 3, 0, 1, 2, 5];
        double bar = Rate * 240.0 / song.Bpm;
        int Sample(int n) => (int)Math.Round(n * bar);
        if (song.Bars.Count < 6 || take.Length < Sample(6))
            throw new InvalidDataException("A six-bar recording is required.");
        var audio = new float[Sample(form.Length) + Rate / 2];
        for (int i = 0; i < form.Length; i++)
        {
            int a = Sample(form[i]);
            int dest = Sample(i);
            int n = Math.Min(Sample(i + 1) - dest, Sample(form[i] + 1) - a);
            take.AsSpan(a, n).CopyTo(audio.AsSpan(dest));
            for (int j = 0; j < 88; j++)
            {
                if (i != 0 && form[i] != form[i - 1] + 1)
                    audio[dest + j] *= j / 88f;
                if (i + 1 == form.Length || form[i] + 1 != form[i + 1])
                    audio[dest + n - 1 - j] *= j / 88f;
            }
        }
        return (song with { Bars = form.Select(i => song.Bars[i].Copy()).ToList() }, audio);
    }

    // Stop between real attacks three times, then resume the same phrase.
    // Shift the external ground truth by the exact duration of the edits.
    internal static float[] InsertRests(float[] take, Dictionary<int, double> times)
    {
        var keys = times.Keys.Order().ToArray();
        if (keys.Length < 8)
            throw new InvalidDataException("Eight attacks are required.");
        int[] gaps = [Rate * 7 / 10, Rate * 19 / 10, Rate * 11 / 10];
        var result = new float[take.Length + gaps.Sum()];
        int source = 0,
            shift = 0;
        for (int k = 0; k < gaps.Length; k++)
        {
            int i = keys.Length * (k + 1) / 4;
            double t = times[keys[i]] - shift / (double)Rate;
            double previous = times[keys[i - 1]] - shift / (double)Rate;
            double lead = Math.Min(.175, (t - previous) * .5);
            int cut = (int)Math.Round(Rate * (t - lead));
            int fadeOut = (int)(Rate * Math.Min(.035, lead * .38));
            int fadeIn = (int)(Rate * Math.Max(.01, lead - .056));
            if (cut < source + fadeOut || cut + fadeIn > take.Length)
                throw new InvalidDataException("Invalid pause boundary.");
            take.AsSpan(source, cut - source).CopyTo(result.AsSpan(source + shift));
            for (int j = 0; j < fadeOut; j++)
                result[cut + shift - 1 - j] *= (float)j / fadeOut;
            for (int j = 0; j < fadeIn; j++)
                take[cut + j] *= (float)j / fadeIn;
            source = cut;
            shift += gaps[k];
            for (int j = i; j < keys.Length; j++)
                times[keys[j]] += gaps[k] / (double)Rate;
        }
        take.AsSpan(source).CopyTo(result.AsSpan(source + shift));
        return result;
    }

    static int Variant(string name)
    {
        // Use the same case across runtimes and regardless of directory order.
        uint code = 0;
        foreach (char c in name)
            code = unchecked(code * 31 + c);
        return (int)(code % 10007);
    }

    // An optional room change with a soft, delayed reflection. Test only.
    static void ChangeRoom(Span<float> samples, int variant)
    {
        int delay = Rate * (28 + variant % 46) / 1000;
        for (int i = samples.Length - 1; i >= 0; i--)
        {
            float direct = samples[i];
            float echo = i >= delay ? samples[i - delay] * .18f : 0;
            float bright = i >= 1 ? (samples[i] - samples[i - 1]) * .55f : 0;
            samples[i] = Math.Clamp(.58f * (direct + echo + bright), -1, 1);
        }
    }

    // The second pass has a different sound, timing and tempo from the first.
    // Play the score through the built-in nylon-string samples, with jitter,
    // rolled chords, occasional omissions and a weak reflection.
    static float[] NewTake(Score song, int entry, int duration, double bar, int variant)
    {
        var data = new float[duration];
        var random = new Random(2571 + variant);
        for (int b = entry / 16; b < song.Bars.Count && b * 16 < entry + 64; b++)
        {
            foreach (var hit in song.Bars[b].Hits)
            {
                int s = b * 16 + hit.Step - entry;
                if (s < 0 || s >= 64 || s > 0 && s % 4 != 0 && random.NextDouble() < .065)
                    continue;
                double when = s * bar / 16 + .012 + .015 * Math.Sin(s * .24) + .022 * (random.NextDouble() - .5);
                double roll = .006 + .008 * random.NextDouble();
                for (int i = 0; i < hit.Notes.Length; i++)
                {
                    if (i > 0 && random.NextDouble() < .12)
                        continue;
                    int from = Math.Max(0, (int)((when + i * roll) * Rate));
                    int n = Math.Min(duration - from, (int)(Rate * (.20 + .20 * random.NextDouble())));
                    var voice = new Instrument.Voice();
                    voice.Start(hit.Notes[i].Pitch(), .08 + .065 * random.NextDouble(), 2 * n, 0);
                    for (int j = 0; j < n; j++)
                        data[from + j] += (voice.Next() + voice.Next()) * .5f;
                }
            }
        }
        ChangeRoom(data, variant);
        return data;
    }

    // Require eight correct samples during a second, including the first,
    // to credit a return. Also measure the entire second half independently.
    public static void Restarts(string directory, bool resume, bool varied = false, bool retake = false)
    {
        var delays = new List<double>();
        int count = 0,
            early = 0,
            aligned = 0,
            total = 0;
        Console.WriteLine(
            "clip,pre_jump_relocations,return_ms,last_half_samples,last_half_hits,post_jump_relocations"
        );
        foreach (var file in Directory.GetFiles(directory, "*.jams").Order())
        {
            var song = FollowingBench.ScoreFromAnnotation(file);
            var clip = song.Title;
            var source = Benchmark.Pcm(Path.Combine(directory, clip + "_mic.wav"));
            double bar = 240.0 / song.Bpm;
            int variant = Variant(clip);
            int beat = varied ? variant % 4 : 0;
            int cut = varied ? Math.Min(5 + variant / 4 % 3, Math.Max(2, song.Bars.Count - 5)) : 6;
            int from =
                resume ? cut
                : varied ? variant / 12 % (cut - 1)
                : 1;
            int entry = from * 16 + beat * 4;
            int pause = varied ? Rate * (55 + variant / 17 % 190) / 100 : Rate * 3 / 4;
            int start = (int)Math.Round(entry / 16.0 * bar * Rate),
                intro = (int)Math.Round((cut + beat / 4.0) * bar * Rate);
            if (retake)
                bar /= 1 + (variant % 25 - 12) * .01;
            int duration = (int)Math.Round(4 * bar * Rate);
            if (
                song.Bars.Count * 16 < entry + 64
                || source.Length < (retake ? intro : Math.Max(intro, start + duration))
            )
                throw new InvalidDataException("The recording does not cover this practice range.");
            var steps = song
                .Bars.SelectMany((b, i) => b.Hits.Select(h => 16 * i + h.Step))
                .Where(s => s >= entry && s < entry + 64)
                .ToArray();
            if (steps.Length == 0)
                continue;
            var follower = new ScoreFollower(song, new());
            follower.Push(source.AsSpan(0, intro));
            follower.Push(new float[pause]);
            if (retake)
            {
                source = NewTake(song, entry, duration, bar, variant);
                start = 0;
            }
            else if (varied)
                ChangeRoom(source.AsSpan(start, duration), variant);
            int before = follower.Position.Relocations;
            var (delay, k, right) = Measure(
                follower,
                source.AsSpan(start, duration),
                steps,
                (steps[0] - entry) * bar / 16,
                2 * bar,
                (step, time) => step <= entry + time * 16 / bar
            );
            if (delay >= 0)
                delays.Add(delay);
            int ms = delay < 0 ? -1 : (int)Math.Round(delay * 1000);
            total += k;
            aligned += right;
            count++;
            early += before;
            Console.WriteLine($"{clip},{before},{ms},{k},{right},{follower.Position.Relocations - before}");
        }
        if (count == 0 || total == 0)
            throw new InvalidDataException("No paired recordings");
        delays.Sort();
        string median = delays.Count == 0 ? "NA" : $"{delays[delays.Count / 2]:F2}s";
        Console.Error.WriteLine(
            $"Recovered {delays.Count}/{count}, median among returns {median}. Final two bars {aligned}/{total} ({(double)aligned / total:P2}) within a beat, {early} relocations before restart."
        );
    }

    static (double Delay, int Samples, int Hits) Measure(
        ScoreFollower follower,
        ReadOnlySpan<float> audio,
        int[] steps,
        double first,
        double midpoint,
        Func<int, double, bool> sounded
    )
    {
        var pos = follower.Position;
        int initial = pos.Matched,
            index = -1,
            right = 0,
            samples = 0;
        double delay = -1;
        uint recent = 0;
        for (int off = 0; off + 441 <= audio.Length; off += 441)
        {
            if (pos.State != TrackingState.Finished)
            {
                follower.Push(audio.Slice(off, 441));
                pos = follower.Position;
            }
            if (off % 2205 != 0)
                continue;
            double elapsed = (off + 441) / (double)Rate;
            while (index + 1 < steps.Length && sounded(steps[index + 1], elapsed - .10))
                index++;
            if (index < 0)
                continue;
            bool ok = pos.Matched > initial && Math.Abs(steps[index] - pos.Step) <= 4;
            recent = ((recent << 1) | (ok ? 1u : 0u)) & 1023;
            if (delay < 0 && (recent & 512) != 0 && BitOperations.PopCount(recent) >= 8)
                delay = (off + 441 - 9 * 2205) / (double)Rate - first;
            if (elapsed >= midpoint)
            {
                samples++;
                if (ok)
                    right++;
            }
        }
        return (delay, samples, right);
    }

    // All recordings in this directory must follow the same written notes.
    // A different guitarist plays the second part, with separate timing marks.
    public static void AlternateTakes(string directory)
    {
        var files = Directory.GetFiles(directory, "*.grid").Order().ToArray();
        if (files.Length < 2)
            throw new InvalidDataException("At least two takes are required.");
        var times = new Dictionary<int, double>();
        var song = GridReference.Read(files[0], times);
        var keys = times.Keys.Order().ToArray();
        int size = song.BarSize;
        static IEnumerable<string> Notes(string file) =>
            File.ReadLines(file)
                .Where(s => !string.IsNullOrWhiteSpace(s) && !s.StartsWith('#'))
                .Skip(1)
                .Select(line =>
                    string.Join(" ", line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where((_, i) => i != 1))
                );
        int Boundary(int bar) => keys.First(s => s >= bar * size);
        if (keys[^1] < 12 * size)
            throw new InvalidDataException("At least twelve bars and the next attack are required.");
        var marks = new List<Dictionary<int, double>>();
        var sound = new List<float[]>();
        foreach (string file in files)
        {
            var stamps = new Dictionary<int, double>();
            var take = GridReference.Read(file, stamps);
            if (song.BarSize != take.BarSize || !Notes(files[0]).SequenceEqual(Notes(file)))
                throw new InvalidDataException($"Different scores in {files[0]} and {file}");
            marks.Add(stamps);
            sound.Add(Benchmark.Pcm(Path.ChangeExtension(file, ".wav")));
        }

        Console.WriteLine(
            "clip,second,scenario,pre_jump_relocations,return_ms,last_half_samples,last_half_hits,post_jump_relocations"
        );
        int Cut(int take, int bar) => (int)Math.Round((marks[take][Boundary(bar)] - .055) * Rate);
        var silence = new float[Rate * 9 / 10];
        for (int a = 0; a < files.Length; a++)
        {
            var intro = sound[a].AsSpan(0, Cut(a, 8)).ToArray();
            int fade = Rate / 50;
            for (int j = 0; j < fade; j++)
                intro[^(j + 1)] *= (float)j / fade;
            for (int b = 0; b < files.Length; b++)
            {
                if (a == b)
                    continue;
                foreach (int bar in new[] { 2, 8 })
                {
                    int start = Cut(b, bar);
                    double origin = start / (double)Rate;
                    var audio = sound[b].AsSpan(start, Cut(b, bar + 4) - start).ToArray();
                    for (int j = 0; j < fade; j++)
                        audio[j] *= (float)j / fade;
                    var steps = keys.Where(s => s >= size * bar && s < (bar + 4) * size).ToArray();
                    var follower = new ScoreFollower(song, new());
                    follower.Push(intro);
                    follower.Push(silence);
                    int before = follower.Position.Relocations;
                    var (delay, samples, hits) = Measure(
                        follower,
                        audio,
                        steps,
                        marks[b][steps[0]] - origin,
                        marks[b][Boundary(bar + 2)] - origin,
                        (s, time) => marks[b][s] <= time + origin
                    );
                    var from = Path.GetFileNameWithoutExtension(files[a]);
                    var to = Path.GetFileNameWithoutExtension(files[b]);
                    string scenario = bar == 2 ? "back" : "resume";
                    int ms = delay < 0 ? -1 : (int)Math.Round(delay * 1000);
                    Console.WriteLine(
                        $"{from},{to},{scenario},{before},{ms},{samples},{hits},{follower.Position.Relocations - before}"
                    );
                }
            }
        }
    }
}
