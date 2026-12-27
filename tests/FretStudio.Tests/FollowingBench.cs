using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Music;

// Use a supplied, quantized reference or the default automatic arrangement.
// Only feed the follower PCM available so far. Generated tabs test round-trip
// timing against that arrangement, not its agreement with human annotation.
internal static class FollowingBench
{
    internal static Score ScoreFromAnnotation(string file)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
        var tracks = doc.RootElement.GetProperty("annotations");
        int tempo = (int)
            tracks
                .EnumerateArray()
                .Single(t => t.GetProperty("namespace").GetString() == "tempo")
                .GetProperty("data")[0]
                .GetProperty("value")
                .GetDouble();
        var song = new Score { Title = Path.GetFileNameWithoutExtension(file), Bpm = tempo };
        var all = new List<(double Time, Tone Tone)>();
        foreach (var track in tracks.EnumerateArray())
        {
            if (track.GetProperty("namespace").GetString() != "note_midi")
                continue;
            int s = 6 - int.Parse(track.GetProperty("annotation_metadata").GetProperty("data_source").GetString()!);
            foreach (var note in track.GetProperty("data").EnumerateArray())
            {
                double t = note.GetProperty("time").GetDouble();
                int pitch = (int)Math.Round(note.GetProperty("value").GetDouble());
                if (pitch - Guitar.Open[s] is >= 0 and <= 24)
                    all.Add((t, new(s, pitch - Guitar.Open[s])));
            }
        }
        double onset = -1;
        foreach (var a in all.OrderBy(v => v.Time))
        {
            if (a.Time - onset > Math.Min(.06, 7.2 / tempo))
                onset = a.Time;
            int step = Math.Max(0, (int)Math.Round(onset * tempo / 15));
            while (song.Bars.Count <= step / 16)
                song.Bars.Add(new Bar());
            var bar = song.Bars[step / 16];
            var last = bar.At(step % 16);
            if (last == null)
                bar.Hits.Add(new(step % 16, 1, [a.Tone]));
            else if (!last.Notes.Any(n => n.String == a.Tone.String))
                bar.Hits[^1] = last with { Notes = [.. last.Notes, a.Tone] };
        }
        song.Validate();
        return song;
    }

    static Score AutoTab(string title, float[] pcm, out double origin)
    {
        int read = 0;
        var result = Transcriber.Listen(
            (buf, i, n) =>
            {
                n = Math.Min(n, pcm.Length - read);
                Array.Copy(pcm, read, buf, i, n);
                read += n;
                return n;
            },
            pcm.Length / (double)ScoreFollower.Rate
        );
        var meter = result.SuggestMeter();
        origin = result.Origin;
        return result.Arrange(title, result.Tempo, meter.Beats, meter.Unit)[0].Score;
    }

    public static void Run(
        string directory,
        bool generated,
        bool repeated = false,
        bool grid = false,
        bool pauses = false
    )
    {
        var startPace = Environment.GetEnvironmentVariable("FRET_FOLLOW_SPEED");
        var settings = new PlayOptions(
            Speed: startPace == null ? 1 : double.Parse(startPace, CultureInfo.InvariantCulture)
        );
        int total = 0,
            correct = 0,
            rightBar = 0,
            pages = 0,
            onTime = 0,
            count = 0;
        int overlapping = 0,
            earlyOnTime = 0,
            missing = 0;
        int premature = 0,
            late = 0;
        var output = Environment.GetEnvironmentVariable("FRET_FOLLOW_CSV");
        using var report = string.IsNullOrEmpty(output) ? null : new StreamWriter(output);
        report?.WriteLine(
            "clip,bpm,cues,chords,attacks,matched,relocations,samples,within_beat,same_bar,exact_cue,longest_miss_ms,plain_total,plain_ok,turns,on_time,early,late,missing,turn_deltas_ms,confirmed,near_onset,correct_onset"
        );
        var errors = new List<double>();
        double seconds = 0;
        var timer = new Stopwatch();
        Console.WriteLine(
            "Record                  +-beat  bar    plain  overlap  hits/in/matched final/last  jumps"
        );
        string[] inputs = Directory.GetFiles(directory, grid ? "*.grid" : "*.jams");
        bool audioOnly = generated && inputs.Length == 0;
        if (audioOnly)
            inputs = Directory.GetFiles(directory, "*.wav");
        foreach (string f in inputs.Order())
        {
            string title = Path.GetFileNameWithoutExtension(f);
            var wav = audioOnly ? f : Path.Combine(directory, title + (grid ? ".wav" : "_mic.wav"));
            var stamps = new Dictionary<int, double>();
            var samples = Benchmark.Pcm(wav);
            double origin = 0;
            var song =
                grid ? GridReference.Read(f, stamps)
                : generated ? AutoTab(title, samples, out origin)
                : ScoreFromAnnotation(f);
            if (grid && stamps.Values.Max() >= samples.Length / (double)ScoreFollower.Rate)
                throw new InvalidDataException($"A reference timestamp is outside {wav}");
            if (pauses)
                samples = PhraseBench.InsertRests(samples, stamps);
            if (repeated)
                (song, samples) = PhraseBench.Repeated(song, samples);
            double Expected(int step) => grid ? stamps[step] : origin + step * 15.0 / song.Bpm;
            int measure = song.BarSize;
            count++;
            var follower = new ScoreFollower(song, settings);
            var steps = song.Bars.SelectMany((b, i) => b.Hits.Select(h => i * measure + h.Step)).ToArray();
            int index = -1,
                k = 0,
                hits = 0,
                barHits = 0;
            int turns = 0,
                good = 0;
            var nexts = steps.GroupBy(x => x / (measure * 4)).Skip(1).Select(g => g.First()).ToArray();
            var flips = new Dictionary<int, double>();
            int maxPage = Math.Max(0, (song.Bars.Count - 4 + 2) / 3);
            int Page(int pos) => Math.Min(maxPage, pos / (measure * 3));
            var early = steps.GroupBy(Page).Skip(1).Select(g => g.First()).ToArray();
            var turnsAt = new Dictionary<int, double>();
            int exact = 0,
                streak = 0,
                longest = 0;
            var position = follower.Position;
            int observedMatches = 0,
                confirmed = 0,
                paired = 0,
                placed = 0,
                nextStamp = 0;
            var placedSteps = new HashSet<int>();
            bool trace = Environment.GetEnvironmentVariable("FRET_TRACE") == song.Title;
            double whole = 0;
            for (int off = 0; off + 441 <= samples.Length; off += 441)
            {
                timer.Start();
                if (position.State != TrackingState.Finished)
                {
                    follower.Push(samples.AsSpan(off, 441));
                    position = follower.Position;
                }
                timer.Stop();
                double now = (off + 441) / (double)ScoreFollower.Rate;
                whole = now;
                double reference = (now - origin - .10) * song.Bpm / 15;
                while (
                    index + 1 < steps.Length
                    && (grid ? stamps[steps[index + 1]] <= now - .10 : steps[index + 1] <= reference)
                )
                    index++;
                if (grid && now > stamps[steps[^1]] + .1 + 60.0 / song.Bpm)
                    break;
                if (position.Matched > observedMatches)
                {
                    observedMatches = position.Matched;
                    confirmed++;
                    // One-to-one events. Subtract the same 100 ms analysis
                    // allowance used by the positional metric. A signed
                    // page error still uses actual confirmation time.
                    double sounded = now - .10;
                    while (nextStamp < steps.Length && Expected(steps[nextStamp]) < sounded - .10)
                        nextStamp++;
                    if (nextStamp < steps.Length && Expected(steps[nextStamp]) <= sounded + .10)
                    {
                        paired++;
                        nextStamp++;
                    }
                    if (Math.Abs(Expected(position.Step) - sounded) <= .10 && placedSteps.Add(position.Step))
                        placed++;
                }
                if (position.Matched > 0)
                {
                    flips.TryAdd(position.Step / (measure * 4), now);
                    turnsAt.TryAdd(Page(position.Step), now);
                }
                if (index < 0 || off % 2205 != 0)
                    continue;
                k++;
                if (position.Matched > 0 && Math.Abs(steps[index] - position.Step) <= 4)
                {
                    hits++;
                    streak = 0;
                    if (steps[index] == position.Step)
                        exact++;
                }
                else
                    longest = Math.Max(longest, ++streak);
                if (position.Matched > 0 && steps[index] / measure == position.Step / measure)
                    barHits++;
                if (trace)
                    Console.WriteLine(
                        $"{now:F2} {steps[index], 3} {position.Step, 3} {position.Bpm:F1} {position.Heard} {position.State} {position.Matched}"
                    );
            }
            foreach (int s in nexts)
            {
                turns++;
                if (flips.TryGetValue(s / (measure * 4), out var when) && Math.Abs(when - Expected(s)) <= .50)
                    good++;
            }
            int inTime = 0,
                tooSoon = 0,
                tooLate = 0,
                absent = 0;
            var delays = new List<string>();
            foreach (int s in early)
            {
                if (turnsAt.TryGetValue(Page(s), out var when))
                {
                    double delta = when - Expected(s);
                    if (delta < -.50)
                        tooSoon++;
                    else if (delta > .50)
                        tooLate++;
                    else
                        inTime++;
                    delays.Add(Math.Round(1000 * delta).ToString(CultureInfo.InvariantCulture));
                    errors.Add(Math.Abs(delta));
                }
                else
                {
                    absent++;
                    delays.Add("NA");
                }
            }
            premature += tooSoon;
            late += tooLate;
            missing += absent;
            overlapping += early.Length;
            earlyOnTime += inTime;
            var final = follower.Position;
            if (report != null)
            {
                int chords = song.Bars.Sum(b => b.Hits.Count(h => h.Notes.Length >= 2));
                report.WriteLine(
                    string.Join(
                        ',',
                        title,
                        song.Bpm,
                        steps.Length,
                        chords,
                        follower.Attacks,
                        final.Matched,
                        final.Relocations,
                        k,
                        hits,
                        barHits,
                        exact,
                        100 * longest,
                        turns,
                        good,
                        early.Length,
                        inTime,
                        tooSoon,
                        tooLate,
                        absent,
                        string.Join(' ', delays),
                        confirmed,
                        paired,
                        placed
                    )
                );
            }
            total += k;
            correct += hits;
            rightBar += barHits;
            pages += turns;
            onTime += good;
            seconds += whole;
            Console.WriteLine(
                $"{song.Title, -23} {(double)hits / k:F3}  {(double)barHits / k:F3}   {good}/{turns}     {inTime}/{early.Length}      {steps.Length}/{follower.Attacks}/{final.Matched}     {final.Step}/{steps[^1]}    {final.Relocations}"
            );
        }
        if (total == 0)
            throw new InvalidDataException("No paired recordings");
        if (errors.Count > 0)
        {
            errors.Sort();
            Console.WriteLine(
                $"4 bars with 1-bar overlap: {earlyOnTime}/{overlapping} turns within 500ms, {premature} early, {late} late, {missing} missing. Absolute error among detected turns: median {1000 * errors[errors.Count / 2]:0} ms, p90 {1000 * errors[errors.Count * 9 / 10]:0} ms."
            );
        }
        Console.WriteLine(
            $"{count} clips, {total} samples, {(double)correct / total:P2} within a quarter note, {(double)rightBar / total:P2} in correct bar, {onTime}/{pages} non-overlapping turns within 500ms. Processing {timer.Elapsed.TotalSeconds:F3}s for {seconds:F1}s."
        );
    }
}
