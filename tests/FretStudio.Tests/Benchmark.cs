using System.Buffers.Binary;
using System.Text.Json;
using FretStudio.Analysis;
using FretStudio.Music;

static class Benchmark
{
    readonly record struct Observation(double Time, int Pitch, int String);

    readonly record struct Measurement(int Reference, int Detected, int Correct, int Strings)
    {
        public double Precision => (double)Correct / Math.Max(1, Detected);
        public double Recall => (double)Correct / Math.Max(1, Reference);
        public double F1 => 2.0 * Correct / Math.Max(1, Detected + Reference);
        public double Positions => (double)Strings / Math.Max(1, Correct);

        public static Measurement operator +(Measurement a, Measurement b) =>
            new(a.Reference + b.Reference, a.Detected + b.Detected, a.Correct + b.Correct, a.Strings + b.Strings);
    }

    static Measurement Measure(IEnumerable<Observation> actual, List<Observation> truth, double tolerance)
    {
        var remaining = truth.OrderBy(x => x.Time).ToList();
        int notes = 0,
            hits = 0,
            strings = 0;
        foreach (var n in actual)
        {
            notes++;
            int index = remaining.FindIndex(r => r.Pitch == n.Pitch && Math.Abs(n.Time - r.Time) <= tolerance);
            if (index < 0)
                continue;
            hits++;
            if (n.String == remaining[index].String)
                strings++;
            remaining.RemoveAt(index);
        }
        return new(truth.Count, notes, hits, strings);
    }

    static IEnumerable<Observation> Tab(Score score, double origin)
    {
        for (int i = 0; i < score.Bars.Count; i++)
            foreach (var h in score.Bars[i].Hits)
            foreach (var t in h.Notes)
                yield return new(
                    origin + (i * score.BarSize + h.Step) * 15.0 / score.Bpm,
                    t.Pitch(score.Capo),
                    t.String
                );
    }

    // GuitarSet, DOI 10.5281/zenodo.3371780. Read standard microphone WAV + matching JAMS pairs.
    public static void Run(string path)
    {
        int count = 0,
            exact = 0,
            close = 0,
            click = 0;
        Measurement total = default,
            best = default,
            raw = default;
        Console.WriteLine(
            "Clip                    BPM/GT  P      R      F1     string  best   reference/predicted/hits/strings"
        );
        foreach (var file in Directory.GetFiles(path, "*.jams").Order())
        {
            string name = Path.GetFileNameWithoutExtension(file);
            string wave = Path.Combine(path, name + "_mic.wav");
            if (!File.Exists(wave))
                continue;
            using var j = JsonDocument.Parse(File.ReadAllBytes(file));
            var truth = new List<Observation>();
            int expected = 0;
            foreach (var track in j.RootElement.GetProperty("annotations").EnumerateArray())
            {
                var data = track.GetProperty("data");
                if (track.GetProperty("namespace").GetString() == "tempo")
                    expected = (int)data[0].GetProperty("value").GetDouble();
                if (track.GetProperty("namespace").GetString() != "note_midi")
                    continue;
                int number =
                    6 - int.Parse(track.GetProperty("annotation_metadata").GetProperty("data_source").GetString()!);
                foreach (var n in data.EnumerateArray())
                    truth.Add(
                        new(
                            n.GetProperty("time").GetDouble(),
                            (int)Math.Round(n.GetProperty("value").GetDouble()),
                            number
                        )
                    );
            }
            var samples = Pcm(wave);
            int cursor = 0;
            var result = Transcriber.Listen(
                (b, o, n) =>
                {
                    int k = Math.Min(n, samples.Length - cursor);
                    Array.Copy(samples, cursor, b, o, k);
                    cursor += k;
                    return k;
                },
                samples.Length / 22050.0
            );
            count++;
            if (result.Tempo == expected)
                exact++;
            if (Math.Abs(result.Tempo - expected) <= 2)
                close++;
            raw += Measure(result.Detections.Select(d => new Observation(d.Time, d.Pitch, 0)), truth, .05);
            var meter = result.SuggestMeter();
            var versions = result.Arrange("Track", result.Tempo, meter.Beats, meter.Unit);
            if (Math.Abs(versions[0].Score.ClickBpm - expected) < .01)
                click++;
            var scores = versions.Select(v => Measure(Tab(v.Score, result.Origin), truth, .08)).ToArray();
            var main = scores[0];
            var alternate = scores.MaxBy(s => s.Strings);
            total += main;
            best += alternate;
            Console.WriteLine(
                $"{name, -22} {result.Tempo, 3}/{expected, -3}  {main.Precision:F3}  {main.Recall:F3}  {main.F1:F3}  {main.Positions:F3}   {alternate.Positions:F3}  "
                    + $"{main.Reference}/{main.Detected}/{main.Correct}/{main.Strings} {versions.First().Label} {versions[0].Score.Meter}"
            );
        }
        if (count == 0)
            throw new InvalidDataException("No paired microphone WAV/JAMS files");
        Console.WriteLine(
            $"Overall ({count}) {exact} exact BPM, {close} within 2, {click} identical click rates. Unquantized F1@50ms {raw.F1:F3}."
        );
        Console.WriteLine(
            $"Tab@80ms P {total.Precision:F3} R {total.Recall:F3} F1 {total.F1:F3} strings {total.Positions:F3} best available {best.Positions:F3} "
                + $"({total.Reference}/{total.Detected}/{total.Correct}/{total.Strings})"
        );
    }

    internal static float[] Pcm(string wave)
    {
        byte[] bytes = File.ReadAllBytes(wave);
        if (
            bytes.Length < 12
            || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8)
        )
            throw new InvalidDataException($"Invalid WAV header in {wave}");
        bool pcm = false;
        int pos = 12,
            n = 0;
        while (pos <= bytes.Length - 8)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos + 4));
            if (size < 0 || size > bytes.Length - pos - 8)
                throw new InvalidDataException($"Truncated WAV chunk in {wave}");
            var kind = bytes.AsSpan(pos, 4);
            var payload = bytes.AsSpan(pos + 8, size);
            if (kind.SequenceEqual("fmt "u8))
            {
                pcm =
                    size >= 16
                    && BinaryPrimitives.ReadInt16LittleEndian(payload) == 1
                    && BinaryPrimitives.ReadInt16LittleEndian(payload[2..]) == 1
                    && BinaryPrimitives.ReadInt32LittleEndian(payload[4..]) == 44100
                    && BinaryPrimitives.ReadInt16LittleEndian(payload[12..]) == 2
                    && BinaryPrimitives.ReadInt16LittleEndian(payload[14..]) == 16;
            }
            if (kind.SequenceEqual("data"u8))
            {
                n = size / 4;
                break;
            }
            pos += 8 + size + (size & 1);
        }
        if (!pcm || n == 0)
            throw new InvalidDataException($"Expected mono 16-bit PCM at 44100 Hz in {wave}");
        float[] samples = new float[n];
        for (int i = 0; i < n; i++)
        {
            int j = pos + 8 + i * 4;
            samples[i] =
                (
                    BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(j))
                    + BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(j + 2))
                ) / 65536f;
        }
        return samples;
    }
}
