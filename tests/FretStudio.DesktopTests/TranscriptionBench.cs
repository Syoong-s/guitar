using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Formats;
using FretStudio.Services;

internal static partial class Program
{
    // Read only the two scores from the archive and render them a
    // second time. Hash the WAV streams to avoid holding a second pair
    // of long stereo recordings in memory or on disk.
    static void CompareRenderedBundle(string prefix)
    {
        string path = prefix + "-按谱生成.zip";
        var voices = ScoreFiles.Read(path);
        using var zip = ZipFile.OpenRead(path);
        var hashes = new Dictionary<string, string>();
        foreach (var (song, label) in new[] { (voices[0].Score, "主音吉他"), (voices[1].Score, "节奏吉他") })
        {
            using var wave = zip.GetEntry(label + ".wav")!.Open();
            var original = SHA256.HashData(wave);
            using var hash = SHA256.Create();
            using (var writer = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            {
                ScoreFiles.Write(song, writer, ".wav");
                writer.FlushFinalBlock();
                Check(hash.Hash!.AsSpan().SequenceEqual(original), label + " 的 WAV 与重载曲谱回放不一致");
            }
            hashes.Add(label, Convert.ToHexStringLower(original));
        }
        File.WriteAllText(prefix + "-按谱重放.json", JsonSerializer.Serialize(hashes, Files.Json));
    }

    // Opt in with <output> compare <recording> [cpu] [audio|scores] [render] [quick|standard|professional|channels].
    // Keep benchmarks separate from the user's library. Never write PCM
    // unless explicitly requested. Timings exclude all exports.
    static void CompareRecording(string input, bool cpu, bool audio, bool scores, bool render, string? only)
    {
        // A silent guitar intro must be silent on both channels of each
        // part. Inspect the residual via ReadStereo instead of reading
        // the underlying mix buffers directly.
        static double? FirstSignal(GuitarPreview? track)
        {
            if (track == null)
                return null;
            var samples = new float[8192];
            for (int pos = 0; pos < track.Samples; )
            {
                int read = track.ReadStereo(pos, samples);
                int index = samples.AsSpan(0, 2 * read).IndexOfAnyExcept(0f);
                if (index >= 0)
                    return (pos + index / 2) / (double)Transcriber.SampleRate;
                pos += read;
            }
            return null;
        }
        string name = ScoreFiles.Trim(Path.GetFileNameWithoutExtension(input), 100);
        Directory.CreateDirectory(destination);
        using var process = Process.GetCurrentProcess();
        string[] modes = only switch
        {
            "channels" => ["left", "right", "side"],
            null => ["quick", "standard", "professional"],
            _ => [only],
        };
        foreach (string mode in modes)
        {
            bool deep = mode is "standard" or "professional",
                pro = mode == "professional";
            var channel = mode switch
            {
                "left" => SourceChannel.Left,
                "right" => SourceChannel.Right,
                "side" => SourceChannel.Side,
                _ => SourceChannel.Mix,
            };
            string prefix = Path.Combine(destination, mode == "standard" ? "separated" : mode);
            var cpuStart = process.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            try
            {
                var analysis = deep
                    ? GuitarSeparator.Listen(input, null, default, !cpu, pro)
                    : AudioFiles.Listen(input, null, default, channel);
                var (beats, unit) = analysis.SuggestMeter();
                var candidates = analysis.Arrange(name, analysis.Tempo, beats, unit);
                timer.Stop();
                var cpuTime = process.TotalProcessorTime - cpuStart;
                process.Refresh();
                var song = candidates[0].Score;
                var details = new
                {
                    Mode = mode,
                    analysis.Duration,
                    analysis.Origin,
                    analysis.Tempo,
                    song.Meter,
                    Seconds = timer.Elapsed.TotalSeconds,
                    CpuSeconds = cpuTime.TotalSeconds,
                    PeakMiB = process.PeakWorkingSet64 >> 20,
                    Device = analysis.GpuName != null ? "DirectML" : "CPU",
                    analysis.GpuName,
                    Solo = deep && analysis.Separation is { Audio: null },
                    analysis.PitchOnly,
                    Recovered = analysis.Separation?.Recovered.Count ?? 0,
                    Fallback = analysis.Separation?.UsedOriginal ?? false,
                    Held = analysis.Separation?.Held ?? 0,
                    Curves = analysis.Separation?.Articulated ?? 0,
                    FirstSignalSeconds = FirstSignal(analysis.Separation?.Audio),
                    Stems = analysis.Separation?.Parts is { } parts
                        ? new
                        {
                            Lead = parts.Lead.Notes.Count,
                            Rhythm = parts.Rhythm.Notes.Count,
                            LeadSignalSeconds = FirstSignal(parts.Lead.Audio),
                            RhythmSignalSeconds = FirstSignal(parts.Rhythm.Audio),
                        }
                        : null,
                    Chosen = candidates[0].Label,
                    Performed = PerformanceMap
                        .Build(song)
                        ?.Notes.Select(n => new
                        {
                            n.Pitch,
                            At = analysis.Origin + song.TimeAt(n.Start),
                            Duration = n.Seconds,
                            n.String,
                            n.Velocity,
                        }),
                    Candidates = candidates.Select(c => new
                    {
                        c.Label,
                        Part = c.Part.ToString(),
                        c.Fit,
                        c.Score.Count,
                        Bars = c.Score.Bars.Count,
                        FirstAttackSeconds = PerformanceMap.Build(c.Score)?.Notes is [var first, ..]
                            ? analysis.Origin + c.Score.TimeAt(first.Start)
                            : (double?)null,
                    }),
                    analysis.Detections,
                };
                File.WriteAllText(prefix + ".json", JsonSerializer.Serialize(details, Files.Json));
                Console.WriteLine(
                    $"{Path.GetFileName(prefix)} {details.Device} {timer.Elapsed.TotalSeconds:F2}s {details.PeakMiB} MiB {song.Count} notes {song.Bpm} BPM {song.Meter} {song.Bars.Count} bars"
                );
                foreach (string ext in audio ? new[] { ".fret", ".musicxml", ".mid", ".wav" } : new[] { ".fret" })
                {
                    using var output = File.Create(prefix + ext);
                    ScoreFiles.Write(song, output, ext);
                }
                var copy = Files.ReadScore(prefix + ".fret");
                Check(copy.Count == song.Count && Math.Abs(copy.Seconds - song.Seconds) < 1e-7, "score round trip");
                if ((audio || scores || render) && pro)
                {
                    foreach (var alternative in candidates.Skip(1))
                    {
                        using var export = File.Create(prefix + "-" + alternative.Label + ".fret");
                        ScoreFiles.Write(alternative.Score, export, ".fret");
                        if (audio && alternative.Part != GuitarPart.Mix)
                        {
                            using var demo = File.Create(prefix + "-" + alternative.Label + ".wav");
                            ScoreFiles.Write(alternative.Score, demo, ".wav");
                        }
                    }
                    if (analysis.Separation?.Parts != null && (audio || render))
                    {
                        var pair = GuitarBundle.Create(analysis, candidates, name);
                        if (audio)
                            pair.Save(prefix + "-双轨.zip");
                        if (render)
                        {
                            pair.Save(prefix + "-按谱生成.zip", source: BundleAudio.Score);
                            CompareRenderedBundle(prefix);
                        }
                    }
                }
                if (audio && analysis.Separation?.Audio is { } clip)
                {
                    using var writer = File.Create(
                        Path.Combine(destination, pro ? "professional-guitar.wav" : "guitar.wav")
                    );
                    GuitarBundle.WriteWave(writer, clip, default);
                }
            }
            catch (InvalidDataException ex)
                when (ex.Message.StartsWith("没有找到可信", StringComparison.Ordinal)
                    || ex.Message.StartsWith("检测到持续的背景声", StringComparison.Ordinal)
                    || ex.Message.StartsWith("未检测到清晰音高", StringComparison.Ordinal)
                )
            {
                Console.WriteLine("No guitar detected.");
                File.WriteAllText(
                    prefix + ".json",
                    JsonSerializer.Serialize(new { Error = ex.Message }, Files.Json)
                );
            }
        }
    }
}
