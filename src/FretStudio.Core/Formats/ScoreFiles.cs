using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using AlphaTab.Core.EcmaScript;
using AlphaTab.Importer;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Music;

namespace FretStudio.Formats;

public sealed record TrackChoice(string Label, Score Score, string Detail)
{
    internal bool Paired { get; init; }
    internal bool Native { get; init; }
}

public static class ScoreFiles
{
    public const string AudioTypes = "*.mp3;*.wav;*.m4a;*.aac;*.flac;*.wma;*.mp4;*.aif;*.aiff";
    public const string ScoreTypes =
        "*.fret;*.zip;*.gp;*.gp3;*.gp4;*.gp5;*.gpx;*.musicxml;*.mxl;*.xml;*.mid;*.midi";

    public static bool IsAudio(string path) =>
        AudioTypes.Split(';').Contains("*" + Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static List<TrackChoice> Read(string path, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".zip")
            return GuitarBundle.ReadScores(path, cancel);
        if (ext == ".fret")
        {
            var s = Files.ReadScore(path) with { Id = Guid.NewGuid(), CompanionId = null };
            return [new(s.Title, s, "弦页曲谱") { Native = true }];
        }
        if (!ScoreTypes.Split(';').Contains("*" + ext))
            throw new InvalidDataException(
                "不支持这个文件格式。请导入音乐、Guitar Pro、MusicXML、MIDI 或弦页曲谱。"
            );
        if (new FileInfo(path).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("曲谱文件过大，请选择 16 MB 以内的曲谱。");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 8)
            throw new InvalidDataException("文件为空或不完整。");
        string title = Trim(Path.GetFileNameWithoutExtension(path), 100);
        List<TrackChoice> tracks;
        if (ext is ".mid" or ".midi")
            tracks = Midi.Read(bytes, title, cancel);
        else
        {
            // Validate ZIP sizes before passing a Guitar Pro or MXL archive to the importer.
            if (bytes[0] == 'P' && bytes[1] == 'K')
            {
                using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
                if (archive.Entries.Count > 512 || archive.Entries.Sum(e => e.Length) > 48L * 1024 * 1024)
                    throw new InvalidDataException("压缩曲谱内容过大，请单独导出吉他声部。");
            }
            cancel.ThrowIfCancellationRequested();
            if (ext is ".musicxml" or ".xml" or ".mxl" && MusicXml.ReadTab(bytes, title, cancel) is { } tab)
                return tab;
            try
            {
                tracks = ToPractice(
                    ScoreLoader.LoadScoreFromBytes(new Uint8Array(bytes), new AlphaTab.Settings()),
                    title,
                    cancel
                );
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or InvalidDataException))
            {
                throw new InvalidDataException("无法解析这份曲谱。请检查文件是否完整，或尝试另存为 MusicXML。", ex);
            }
        }
        if (tracks.Count == 0)
            throw new InvalidDataException("没有找到吉他音域内的可用音轨。");
        return tracks;
    }

    public static string Trim(string? s, int max)
    {
        string clean = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= max ? clean : clean[..(char.IsHighSurrogate(clean[max - 1]) ? max - 1 : max)];
    }

    internal static List<TrackChoice> ToPractice(
        AlphaTab.Model.Score document,
        string title,
        CancellationToken cancel
    )
    {
        if (document.MasterBars.Count > Score.MaxBars)
            throw new InvalidDataException("曲谱超过 2048 小节，请分段导入。");
        if (document.MasterBars.Count == 0)
            return [];
        var first = document.MasterBars[0];
        int beats = (int)first.TimeSignatureNumerator,
            unit = (int)first.TimeSignatureDenominator;
        if (unit is not (4 or 8) || beats < 1 || beats > 12 || beats * 16 / unit > 32)
            throw new InvalidDataException("无法读取此拍号，请使用以四分或八分音符为单位的常规拍号。");
        if (document.MasterBars.Any(b => b.TimeSignatureNumerator != beats || b.TimeSignatureDenominator != unit))
            throw new InvalidDataException("这份谱中途变换了拍号。请按拍号分成几段后分别导入。");
        var result = new List<TrackChoice>();
        int size = beats * 16 / unit;
        foreach (var track in document.Tracks)
        {
            foreach (var staff in track.Staves)
            {
                cancel.ThrowIfCancellationRequested();
                if (staff.IsPercussion || track.IsPercussion || staff.Bars.Count == 0)
                    continue;
                bool standard =
                    staff.Tuning.Count == 6
                    && Enumerable.Range(0, 6).All(i => staff.Tuning[i] == Guitar.Open[i + 1]);
                int capo = standard ? Math.Clamp((int)staff.Capo, 0, 12) : 0;
                var notes = new List<Attack>();
                var chords = new Dictionary<int, string>();
                int dropped = 0;
                for (int bar = 0; bar < staff.Bars.Count; bar++)
                {
                    cancel.ThrowIfCancellationRequested();
                    foreach (var voice in staff.Bars[bar].Voices)
                    foreach (var beat in voice.Beats)
                    {
                        int at = (int)Math.Round(beat.DisplayStart / 240.0);
                        int length = (int)Math.Round(beat.DisplayDuration / 240.0);
                        if (at < 0 || at >= size || length <= 0)
                            continue;
                        if (beat.Chord != null && !string.IsNullOrWhiteSpace(beat.Chord.Name))
                            chords.TryAdd(bar, Trim(beat.Chord.Name, 16));
                        foreach (var note in beat.Notes)
                        {
                            if (note.IsDead || note.IsPercussion)
                                continue;
                            int pitch = (int)Math.Round(note.RealValue);
                            Tone? preferred = null;
                            if (standard && note.IsStringed && note.String is >= 1 and <= 6 && note.Fret >= 0)
                            {
                                preferred = new Tone(7 - (int)note.String, (int)note.Fret);
                                pitch = preferred.Value.Pitch(capo);
                            }
                            if (pitch < 40 + capo || pitch > 88)
                            {
                                dropped++;
                                continue;
                            }
                            notes.Add(new(bar * size + at, length, pitch, Preferred: preferred));
                        }
                    }
                }
                if (notes.Count == 0)
                    continue;
                var song = new Score
                {
                    Title = string.IsNullOrWhiteSpace(document.Title) ? title : Trim(document.Title, 100),
                    Artist = Trim(document.Artist, 100),
                    Category = "导入曲谱",
                    Bpm = (int)Math.Clamp(Math.Round(document.Tempo), 30, 260),
                    Numerator = beats,
                    Denominator = unit,
                    Capo = capo,
                    Artwork = 6,
                    Bars = Fingering.Arrange(notes, size, capo, 1, staff.Bars.Count, cancel),
                };
                foreach (var pair in chords)
                    song.Bars[pair.Key].Chord = pair.Value;
                song.Validate();
                string name = string.IsNullOrWhiteSpace(track.Name)
                    ? $"声部 {result.Count + 1}"
                    : Trim(track.Name, 60);
                int omitted = notes.Count - song.Count + dropped;
                var detail =
                    (standard ? "标准调弦" : "按标准调弦配指") + (omitted > 0 ? $" · 省略 {omitted} 个音" : "");
                result.Add(new(name, song, detail));
                if (result.Count >= 48)
                    return result;
            }
        }
        return result;
    }

    // The player stores one tempo per measure. Integrate any MIDI tempo
    // events inside a measure so that downbeats round-trip at the same time.
    internal static void ApplyTempo(Score score, Dictionary<int, double> changes)
    {
        if (changes.Count < 2 || changes.Values.Any(v => !double.IsFinite(v) || v <= 0))
            return;
        double current = score.Bpm;
        double[] ratios = new double[score.Bars.Count];
        for (int i = 0; i < score.Bars.Count; i++)
        {
            double length = 0;
            for (int j = 0; j < score.BarSize; j++)
            {
                current = changes.GetValueOrDefault(i * score.BarSize + j, current);
                length += score.Bpm / current;
            }
            double speed = score.BarSize / length;
            if (speed is < .75 or > 1.35)
                return;
            ratios[i] = speed;
        }
        for (int i = 0; i < ratios.Length; i++)
            score.Bars[i].TempoRatio = ratios[i];
    }

    public static void Write(Score s, Stream output, string ext, CancellationToken cancel = default)
    {
        s.Validate();
        switch (ext.ToLowerInvariant())
        {
            case ".fret":
                System.Text.Json.JsonSerializer.Serialize(output, s, Files.Json);
                break;
            case ".mid":
            case ".midi":
                Midi.Write(output, s, cancel);
                break;
            case ".xml":
            case ".musicxml":
                WriteXml(output, s);
                break;
            case ".wav":
                Audio.Player.ExportWav(s, output, cancel);
                break;
            default:
                throw new InvalidDataException("请选择 .fret、.musicxml、.mid 或 .wav 扩展名。");
        }
    }

    static XElement Pitch(int midi)
    {
        var names = "CCDDEFFGGAAB";
        int i = midi % 12;
        return new XElement(
            "pitch",
            new XElement("step", names[i]),
            i is 1 or 3 or 6 or 8 or 10 ? new XElement("alter", 1) : null,
            new XElement("octave", midi / 12 - 1)
        );
    }

    static void WriteXml(Stream stream, Score song)
    {
        var part = new XElement("part", new XAttribute("id", "P1"));
        var xml = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(
                "score-partwise",
                new XAttribute("version", "4.0"),
                new XElement("work", new XElement("work-title", song.Title)),
                new XElement("movement-title", song.Title),
                new XElement(
                    "identification",
                    new XElement("creator", new XAttribute("type", "composer"), song.Artist)
                ),
                new XElement(
                    "part-list",
                    new XElement(
                        "score-part",
                        new XAttribute("id", "P1"),
                        new XElement("part-name", song.Sound == GuitarSound.Nylon ? "Guitar" : "Electric Guitar"),
                        new XElement(
                            "score-instrument",
                            new XAttribute("id", "P1-I1"),
                            new XElement(
                                "instrument-name",
                                song.Sound == GuitarSound.Nylon ? "Acoustic Guitar" : "Electric Guitar"
                            )
                        ),
                        new XElement(
                            "midi-instrument",
                            new XAttribute("id", "P1-I1"),
                            new XElement("midi-channel", 1),
                            new XElement("midi-program", song.ProgramNumber + 1)
                        )
                    )
                ),
                part
            )
        );
        var performance = PerformanceMap.Build(song);
        var written = WrittenPart.Engrave(song, performance, true);
        var bends = new WrittenBends(performance);
        var playing = new (double Start, double End)[7];
        int next = 0;
        for (int i = 0; i < song.Bars.Count; i++)
        {
            var bar = song.Bars[i];
            var measure = new XElement("measure", new XAttribute("number", i + 1));
            if (i == 0)
            {
                measure.Add(
                    new XElement(
                        "attributes",
                        new XElement("divisions", 4),
                        new XElement(
                            "time",
                            new XElement("beats", song.Numerator),
                            new XElement("beat-type", song.Denominator)
                        ),
                        new XElement(
                            "clef",
                            new XElement("sign", "G"),
                            new XElement("line", 2),
                            new XElement("clef-octave-change", -1)
                        ),
                        song.Capo > 0 ? new XElement("staff-details", new XElement("capo", song.Capo)) : null
                    )
                );
                measure.Add(
                    new XElement(
                        "direction",
                        new XElement(
                            "direction-type",
                            new XElement(
                                "metronome",
                                new XElement("beat-unit", "quarter"),
                                new XElement("per-minute", song.Bpm)
                            )
                        ),
                        new XElement("sound", new XAttribute("tempo", song.BpmAt(i)))
                    )
                );
            }
            else if (song.BpmAt(i) != song.BpmAt(i - 1))
                measure.Add(new XElement("sound", new XAttribute("tempo", song.BpmAt(i))));
            if (bar.Chord.Length > 0)
                measure.Add(
                    new XElement("direction", new XElement("direction-type", new XElement("words", bar.Chord)))
                );
            foreach (var glyph in written[i])
            {
                int step = i * song.BarSize + glyph.Step;
                while (
                    performance != null
                    && next < performance.Notes.Length
                    && performance.Notes[next].Written <= step
                )
                {
                    ref readonly var note = ref performance.Notes[next++];
                    playing[note.String] = (note.Start, note.End);
                }
                var notes = glyph.Notes ?? [default];
                for (int j = 0; j < notes.Length; j++)
                {
                    var tone = notes[j];
                    string type = glyph.Length switch
                    {
                        >= 16 => "whole",
                        >= 8 => "half",
                        >= 4 => "quarter",
                        >= 2 => "eighth",
                        _ => "16th",
                    };
                    var n = new XElement(
                        "note",
                        j > 0 ? new XElement("chord") : null,
                        glyph.Rest ? new XElement("rest") : Pitch(tone.Pitch(song.Capo)),
                        new XElement("duration", glyph.Length)
                    );
                    bool tieIn = glyph.From(tone.String),
                        tieOut = glyph.To(tone.String);
                    if (tieIn)
                        n.Add(new XElement("tie", new XAttribute("type", "stop")));
                    if (tieOut)
                        n.Add(new XElement("tie", new XAttribute("type", "start")));
                    n.Add(new XElement("type", type));
                    if (glyph.Dotted)
                        n.Add(new XElement("dot"));
                    if (!glyph.Rest)
                    {
                        // MusicXML offsets are independent of the written
                        // divisions. Apply each only at its end of a tie.
                        if (performance != null)
                        {
                            var (start, end) = playing[tone.String];
                            if (!tieIn && Math.Abs(start - step) > 1e-8)
                                n.SetAttributeValue("attack", (decimal)Math.Round(start - step, 8));
                            if (!tieOut && Math.Abs(end - step - glyph.Length) > 1e-8)
                                n.SetAttributeValue("release", (decimal)Math.Round(end - step - glyph.Length, 8));
                        }
                        n.Add(
                            new XElement(
                                "notations",
                                tieIn ? new XElement("tied", new XAttribute("type", "stop")) : null,
                                tieOut ? new XElement("tied", new XAttribute("type", "start")) : null,
                                new XElement(
                                    "technical",
                                    new XElement("string", tone.String),
                                    new XElement("fret", tone.Fret),
                                    bends.At(step, glyph.Length, tone.String, tieIn, tone.Fret)
                                )
                            )
                        );
                        if (!tieIn)
                            n.Add(bends.Play(step, tone.String));
                    }
                    measure.Add(n);
                }
            }
            part.Add(measure);
        }
        xml.Save(stream);
    }
}
