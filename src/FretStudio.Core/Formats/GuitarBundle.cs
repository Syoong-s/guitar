using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Music;

namespace FretStudio.Formats;

internal enum BundleAudio
{
    Recording,
    Score,
}

internal sealed record GuitarBundle(Score Lead, Score Rhythm, GuitarPair Parts, double Origin)
{
    internal static GuitarBundle Create(AnalysisResult result, Candidate[] versions, string title)
    {
        if (result.Separation?.Parts is not { } parts)
            throw new InvalidDataException("未找到可分别保存的主音和节奏吉他。");
        Score Select(GuitarPart part)
        {
            var version = versions.Single(v => v.Part == part);
            return version.Score with { Title = TitleFor(title, part), Id = Guid.NewGuid() };
        }
        return new GuitarBundle(Select(GuitarPart.Lead), Select(GuitarPart.Rhythm), parts, result.Origin);
    }

    internal static string TitleFor(string title, GuitarPart part)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidDataException("请先输入曲名。");
        string suffix = part switch
        {
            GuitarPart.Lead => " · 主音吉他",
            GuitarPart.Rhythm => " · 节奏吉他",
            _ => "",
        };
        return ScoreFiles.Trim(title, 100 - suffix.Length) + suffix;
    }

    // Import only the two known scores. Never extract paths from the
    // archive or inflate the much larger audio files to play a score.
    internal static List<TrackChoice> ReadScores(string path, CancellationToken cancel)
    {
        using var source = File.OpenRead(path);
        // Two 20-minute stereo WAVs at 44.1 kHz already occupy 404 MiB.
        // Only the two scores are inflated, each with its own limit below.
        if (source.Length > 640L * 1024 * 1024)
            throw new InvalidDataException("双轨压缩包过大。");
        using var archive = new ZipArchive(source, ZipArchiveMode.Read);
        if (archive.Entries.Count > 64)
            throw new InvalidDataException("请选择从弦页导出的双轨 ZIP。");
        TrackChoice Read(string label)
        {
            cancel.ThrowIfCancellationRequested();
            var entries = archive.Entries.Where(e => e.FullName == label + ".fret").ToArray();
            if (entries.Length != 1)
                throw new InvalidDataException($"双轨 ZIP 中应有且仅有一份「{label}.fret」。");
            var entry = entries[0];
            if (entry.Length is < 2 or > 48 * 1024 * 1024)
                throw new InvalidDataException("声部曲谱大小异常，上限为 48 MB。");
            using var input = entry.Open();
            byte[] bytes = GC.AllocateUninitializedArray<byte>((int)entry.Length);
            for (int pos = 0; pos < bytes.Length; )
            {
                cancel.ThrowIfCancellationRequested();
                int received = input.Read(bytes, pos, Math.Min(65536, bytes.Length - pos));
                if (received == 0)
                    throw new InvalidDataException("双轨压缩包内的曲谱不完整。");
                pos += received;
            }
            if (input.ReadByte() != -1)
                throw new InvalidDataException("声部曲谱长度不正确。");
            var original = JsonSerializer.Deserialize<Score>(bytes, Files.Json)
                ?? throw new InvalidDataException("声部曲谱为空。");
            var score = original with { Id = Guid.NewGuid(), CompanionId = null };
            score.Validate();
            if (score.Count == 0)
                throw new InvalidDataException("请选择含有两份演奏谱的双轨 ZIP。");
            return new(label, score, $"{score.Count} 个音") { Paired = true, Native = true };
        }
        var lead = Read("主音吉他");
        var rhythm = Read("节奏吉他");
        if (!lead.Score.SharesClock(rhythm.Score))
            throw new InvalidDataException("两份谱的小节、速度或拍号不一致，请分别导入。");
        return [lead, rhythm];
    }

    internal void Save(
        string file,
        CancellationToken cancel = default,
        IProgress<int>? progress = null,
        BundleAudio source = BundleAudio.Recording
    )
    {
        cancel.ThrowIfCancellationRequested();
        Files.Write(file, s => Write(s, cancel, progress, source), cancel: cancel);
    }

    internal void Write(
        Stream output,
        CancellationToken cancel,
        IProgress<int>? progress,
        BundleAudio source = BundleAudio.Recording
    )
    {
        cancel.ThrowIfCancellationRequested();
        Lead.Validate();
        Rhythm.Validate();
        if (
            Parts.Lead.Audio.Samples != Parts.Rhythm.Audio.Samples
            || !Lead.SharesClock(Rhythm)
            || !double.IsFinite(Origin)
            || Origin < 0
            || Origin >= Parts.Lead.Audio.Seconds
        )
            throw new InvalidDataException("两个吉他声部的时间轴不一致。");
        bool render = source == BundleAudio.Score;
        int rate = render ? Player.Rate : Transcriber.SampleRate;
        int frames = render ? Player.WaveFrames(Lead) : Parts.Lead.Audio.Samples;
        if (render && frames != Player.WaveFrames(Rhythm))
            throw new InvalidDataException("两份曲谱的演奏时长不一致。");
        double startTime = render ? 0 : Origin;
        using var zip = new ZipArchive(
            output,
            ZipArchiveMode.Create,
            leaveOpen: true,
            entryNameEncoding: Encoding.UTF8
        );
        Stream Open(string name, CompressionLevel level = CompressionLevel.Fastest)
        {
            cancel.ThrowIfCancellationRequested();
            return zip.CreateEntry(name, level).Open();
        }

        void Part(string label, Score song, GuitarPreview clip, int start)
        {
            foreach (string ext in new[] { ".fret", ".mid", ".musicxml" })
            {
                using var file = Open(label + ext);
                ScoreFiles.Write(song, file, ext, cancel);
            }
            using var audio = Open(label + ".wav", CompressionLevel.NoCompression);
            void Report(int p) => progress?.Report(start + p * 45 / 100);
            if (render)
                Player.RenderWave(song, audio, cancel, null, Report);
            else
                WriteWave(audio, clip, cancel, Report);
        }
        Part("主音吉他", Lead, Parts.Lead.Audio, 0);
        Part("节奏吉他", Rhythm, Parts.Rhythm.Audio, 45);
        using (var midi = Open("双轨.mid"))
            Midi.WritePair(midi, Lead, Rhythm, cancel);
        using (var data = Open("同步.json"))
            JsonSerializer.Serialize(
                data,
                new
                {
                    version = render ? 2 : 1,
                    audioSource = render ? "score" : "recording",
                    sampleRate = rate,
                    samples = frames,
                    scoreStartSeconds = startTime,
                    scoreStartSample = (int)Math.Round(startTime * rate),
                    sourceOffsetSeconds = Origin,
                    Lead.Bpm,
                    Lead.Meter,
                    bars = Lead.Bars.Count,
                    lead = Lead.Title,
                    rhythm = Rhythm.Title,
                },
                Files.Json
            );
        using (var text = new StreamWriter(Open("使用说明.txt"), Encoding.UTF8))
        {
            if (render)
            {
                text.WriteLine(
                    "两条 WAV 分别由同名弦页谱演奏，使用各自的指法、时值、推弦和音色。音频中未混入分离录音。"
                );
                text.WriteLine(
                    $"两条 WAV 和 MIDI 均从曲谱零点开始，对应原录音 {Origin:F3} 秒。请将三个文件的起点对齐。"
                );
                text.WriteLine("两条 WAV 保留各自独奏音量。弦页的双谱合奏会另外平衡两把吉他的音量。");
            }
            else
            {
                text.WriteLine(
                    "两条 WAV 是从吉他录音中估计的主音、节奏声部，可能有串音。两轨等长，保留原录音起点。"
                );
                text.WriteLine(
                    $"两份谱共用速度、小节线和休止。导入编曲软件时，将双轨 MIDI 的开头对齐到 WAV 的 {Origin:F3} 秒处。"
                );
            }
            text.WriteLine("将整个 ZIP 拖入弦页即可同步试听、保存两份谱。合奏由两份谱生成。");
            text.WriteLine("双轨.mid 包含两个乐器轨。单独的 .mid 可分别使用，无需重复导入。");
            text.WriteLine(
                "用弦页打开 .fret 查看六线谱、五线谱和指位并保留演奏细节。MusicXML 供其他制谱软件使用，连续推弦以 .fret 和 MIDI 为准。"
            );
        }
        cancel.ThrowIfCancellationRequested();
        progress?.Report(100);
    }

    // The header is known up front, so this also works on non-seekable ZIP
    // entries. Stream PCM in bounded blocks without a scratch audio file.
    internal static void WriteWave(
        Stream output,
        GuitarPreview clip,
        CancellationToken cancel,
        Action<int>? progress = null
    )
    {
        const int rate = Transcriber.SampleRate;
        using var file = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        int bytes = checked(4 * clip.Samples);
        file.Write("RIFF"u8);
        file.Write(bytes + 36);
        file.Write("WAVEfmt "u8);
        file.Write(16);
        file.Write((short)1);
        file.Write((short)2);
        file.Write(rate);
        file.Write(rate * 4);
        file.Write((short)4);
        file.Write((short)16);
        file.Write("data"u8);
        file.Write(bytes);
        var buffer = new float[16384];
        var pcm = new short[buffer.Length];
        int previous = -1;
        for (int i = 0; i < clip.Samples; )
        {
            cancel.ThrowIfCancellationRequested();
            int count = clip.ReadStereo(i, buffer);
            if (count <= 0)
                throw new InvalidDataException("吉他音轨不完整。");
            for (int j = 0; j < 2 * count; j++)
                pcm[j] = checked((short)(buffer[j] * 32768));
            file.Write(MemoryMarshal.AsBytes(pcm.AsSpan(0, 2 * count)));
            i += count;
            int percent = (int)(100L * i / clip.Samples);
            if (percent > previous)
                progress?.Invoke(previous = percent);
        }
    }
}
