using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Formats;
using FretStudio.Music;
using FretStudio.Services;

internal static partial class Program
{
    static void CheckPlaybackClock()
    {
        // One deliberately long callback crosses several boundaries. Values
        // are computed from seconds, independently of the engine snapshots.
        var score = new Score { Bpm = 120, Bars = [new Bar(), new Bar { TempoRatio = .5 }] };
        PlayerOutput Read(PlayOptions options, double seconds)
        {
            var player = new Player(score, options) { Volume = 0 };
            player.Play();
            var output = new PlayerOutput(player);
            var b = new byte[(int)(Player.Rate * seconds) * output.WaveFormat.BlockAlign];
            Check(output.Read(b, 0, b.Length) == b.Length, "clock test buffer");
            return output;
        }

        PlayState At(PlayerOutput provider, double t) => provider.At((long)(t * Player.Rate), default);
        static bool Near(double actual, double expected) => Math.Abs(actual - expected) < .001;
        var tempo = Read(new(), 6.25);
        Check(Near(At(tempo, 1).Step, 8) && Near(At(tempo, 3).Step, 20), "in-buffer tempo change");
        Check(At(tempo, 5.75).Running && Near(At(tempo, 5.75).Step, 31), "final note clock");
        Check(At(tempo, 6.125) is { Finished: true, Running: false, Step: 32 }, "end before buffer tail");

        var loop = Read(new(.75, CountIn: true, LoopFrom: 0, LoopTo: 0, Increase: 20, PlaysPerBar: 2), 8.25);
        Check(At(loop, .25).CountDown == 4 && Near(At(loop, .25).LeadSteps, 14.5), "count-in lead");
        Check(At(loop, 2.125).CountDown == 1 && Near(At(loop, 2.125).LeadSteps, 3.25), "last count");
        Check(At(loop, 3).CountDown == 0 && Near(At(loop, 3).Step, 2), "attack after count-in");
        Check(At(loop, 5.5).BarPass == 2 && Near(At(loop, 5.5).Step, 1), "bar repeat boundary");
        Check(
            At(loop, 8.125) is { BarPass: 1, Repeats: 1, Speed: .95 } && Near(At(loop, 8.125).Step, .95),
            "new tempo after two passes"
        );
        var bytes = new byte[256];
        for (int i = 0; i < 7; i++)
            loop.Read(bytes, 0, bytes.Length);
        Check(Near(At(loop, 3).Step, 2), "retained playback buffer");
        loop.Read(bytes, 0, bytes.Length);
        Check(At(loop, 3) == default, "discarded playback buffer");
        // Disabling tone matching preserves spatial controls in the
        // editable score, but a dry mono WAV uses just one copy.
        var harmonic = new byte[2 * PlayedTone.Controls];
        harmonic[0] = harmonic[PlayedTone.Controls] = 220;
        var note = new PlayedTone(2, 0, 4, 83) { Pan = -30, Harmonics = harmonic };
        score.Bars[0].Hits.Add(new Hit(0, 4, [new(2, 7)]) { Performance = [note] });
        foreach (bool fitted in new[] { false, true })
        {
            score.MatchTone = fitted;
            using var stream = new MemoryStream();
            Player.ExportWav(score, stream);
            stream.Position = 0;
            CheckPlayerOutput(score, stream);
        }
        Console.WriteLine("PASS playback clock / tempo / ending / count-in / bar repeat / progressive loop");
    }

    // Exercise the actual Windows provider. A second render via ExportWav
    // alone would miss channel, buffer boundary and playback clock errors.
    static object CheckPlayerOutput(Score score, Stream wave, Score? partner = null)
    {
        var player = new Player(score, partner: partner) { Volume = .92 };
        var output = new PlayerOutput(player);
        var format = output.WaveFormat;
        bool dualMono = format.Channels == 2 && !score.MatchTone && partner?.MatchTone != true;
        int fileChannels = dualMono ? 1 : format.Channels;
        int fileAlign = 2 * fileChannels;
        int frames = Player.WaveFrames(score);
        int align = format.BlockAlign;
        var header = new byte[44];
        wave.ReadExactly(header);
        int Int32(int at) => BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(at));
        int Int16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(at));
        Check(
            header.AsSpan(0, 4).SequenceEqual("RIFF"u8)
                && header.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8)
                && Int32(16) == 16
                && Int16(20) == 1
                && Int16(22) == fileChannels
                && Int32(24) == format.SampleRate
                && Int32(28) == format.SampleRate * fileAlign
                && Int16(32) == fileAlign
                && Int16(34) == 16
                && header.AsSpan(36, 4).SequenceEqual("data"u8)
                && Int32(40) == frames * fileAlign
                && Int32(4) == 36 + frames * fileAlign,
            "需要同一版客户端按原谱生成的未修改 WAV。"
        );
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        // Include short, unaligned and ordinary callbacks at nonzero offsets.
        int[] sizes = [37, 128, 441, 480, 882, 1024, 1103, 2205];
        const int offset = 16;
        byte[] actual = new byte[offset + sizes.Max() * align + offset];
        byte[] expected = new byte[sizes.Max() * align];
        int blocks = 0;
        double worst = 0;
        double duration = score.Seconds;
        int worstAt = 0;
        player.Play();
        for (int start = 0; start < frames; )
        {
            int take = Math.Min(sizes[blocks++ % sizes.Length], frames - start);
            int length = take * align;
            actual[offset - 1] = actual[offset + length] = 0xa5;
            Check(output.Read(actual, offset, length) == length, "播放缓冲区长度异常");
            Check(actual[offset - 1] == 0xa5 && actual[offset + length] == 0xa5, "播放缓冲区越界");
            var data = actual.AsSpan(offset, length);
            if (dualMono)
            {
                var pcm = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(data);
                for (int i = 0; i < take; i++)
                {
                    if (pcm[2 * i] != pcm[2 * i + 1])
                        throw new InvalidDataException($"第 {start + i} 帧的两个清音声道不符。");
                    pcm[i] = pcm[2 * i];
                }
                length = take * fileAlign;
                data = data[..length];
            }
            wave.ReadExactly(expected.AsSpan(0, length));
            if (!data.SequenceEqual(expected.AsSpan(0, length)))
            {
                int i = 0;
                while (data[i] == expected[i])
                    i++;
                throw new InvalidDataException($"第 {start + i / fileAlign} 帧的播放数据与文件不符。");
            }
            hash.AppendData(data);
            var queued = player.State;
            for (int i = 0; i < 3; i++)
            {
                int frame = start + (i == 2 ? take - 1 : i * (take / 2));
                double played = score.TimeAt(output.At(frame, queued).Step);
                double error = Math.Abs(played - Math.Min(duration, frame / (double)Player.Rate));
                if (error <= worst)
                    continue;
                worst = error;
                worstAt = frame;
            }
            start += take;
        }
        Check(wave.ReadByte() == -1, "WAV 末尾存在多余采样");
        return new
        {
            Frames = frames,
            format.SampleRate,
            Channels = fileChannels,
            Blocks = blocks,
            ClockSamples = blocks * 3,
            MaxClockErrorMs = Math.Round(worst * 1000, 6),
            WorstFrame = worstAt,
            WavSha256 = Convert.ToHexStringLower(hash.GetHashAndReset()),
        };
    }

    // <output> verify-collection <zip> [zero-based partition] [partition count]
    // Work on a single score at a time. Never extract archive paths to disk.
    static void VerifyCollection(string file, int index, int count)
    {
        if (index < 0 || count < 1 || index >= count)
            throw new ArgumentOutOfRangeException(nameof(index));
        using var archive = ZipFile.OpenRead(file);
        using var buffer = new MemoryStream();
        using var json = new StreamWriter(Path.Combine(destination, $"collection-{index}.jsonl"));
        int seen = 0,
            checkedScores = 0;
        foreach (var entry in archive.Entries)
        {
            if (!entry.Name.EndsWith(".fret", StringComparison.OrdinalIgnoreCase) || seen++ % count != index)
                continue;
            if (entry.Length > 48 * 1024 * 1024)
                throw new InvalidDataException(entry.FullName);
            try
            {
                var data = new byte[(int)entry.Length];
                using (var input = entry.Open())
                {
                    input.ReadExactly(data);
                    Check(input.ReadByte() == -1, "unexpected data after score");
                }
                var score = JsonSerializer.Deserialize<Score>(data, Files.Json)
                    ?? throw new InvalidDataException("empty score");
                score.Validate();
                // A typical short exercise stays in a small reusable buffer.
                // Spill only the current long recording and close it immediately.
                int frames = Player.WaveFrames(score);
                using var temp =
                    frames > 90 * Player.Rate
                        ? new FileStream(
                            Path.Combine(destination, Path.GetRandomFileName()),
                            FileMode.CreateNew,
                            FileAccess.ReadWrite,
                            FileShare.None,
                            65536,
                            FileOptions.DeleteOnClose
                        )
                        : null;
                Stream wave = temp == null ? buffer : temp;
                wave.SetLength(0);
                wave.Position = 0;
                Player.ExportWav(score, wave);
                wave.Position = 0;
                var result = new
                {
                    entry.FullName,
                    ScoreSha256 = Convert.ToHexStringLower(SHA256.HashData(data)),
                    Notes = score.Count,
                    Playback = CheckPlayerOutput(score, wave),
                };
                json.WriteLine(JsonSerializer.Serialize(result, Files.Json));
                if (++checkedScores % 20 == 0)
                {
                    json.Flush();
                    Console.WriteLine($"{checkedScores} scores");
                }
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"Playback comparison failed for {entry.FullName}", ex);
            }
        }
        Check(checkedScores > 0, "no .fret files in this partition");
        Console.WriteLine($"PASS {checkedScores} score exports and playback streams");
    }

    // <output> verify-playback <score.fret> [solo.wav]
    // <output> verify-playback <rendered.zip> [duet.wav]
    static void VerifyPlayback(string input, string? wave)
    {
        var parts = ScoreFiles.Read(input);
        var results = new Dictionary<string, object>();
        if (Path.GetExtension(input).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            Check(parts.Count == 2, "请选择按谱生成的双轨包。");
            using var zip = ZipFile.OpenRead(input);
            foreach (var (index, label) in new[] { (0, "主音吉他"), (1, "节奏吉他") })
            {
                var entry = zip.GetEntry(label + ".wav") ?? throw new InvalidDataException("包内缺少 WAV。");
                using var track = entry.Open();
                results[label] = CheckPlayerOutput(parts[index].Score, track);
            }
            if (wave != null)
            {
                using var duet = File.OpenRead(wave);
                results["双谱合奏"] = CheckPlayerOutput(parts[0].Score, duet, parts[1].Score);
            }
        }
        else
        {
            Check(
                parts.Count == 1 && Path.GetExtension(input).Equals(".fret", StringComparison.OrdinalIgnoreCase),
                "请选择一份原生谱。"
            );
            using var solo = File.OpenRead(wave ?? Path.ChangeExtension(input, ".wav"));
            results["单人谱"] = CheckPlayerOutput(parts[0].Score, solo);
        }
        string file = Path.Combine(destination, "playback-check.json");
        File.WriteAllText(file, JsonSerializer.Serialize(results, Files.Json));
        Console.WriteLine($"PASS {results.Count} Windows playback streams");
    }
}
