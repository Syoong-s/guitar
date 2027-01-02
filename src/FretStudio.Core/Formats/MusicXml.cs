using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using FretStudio.Music;

namespace FretStudio.Formats;

// MusicXML G-clef scores often carry their guitar fingering in <technical> even
// without a separate TAB staff. Preserve that data, including capo and ties, by
// reading one measure at a time. alphaTab handles the other MusicXML layouts.
internal static class MusicXml
{
    static XmlReader Reader(Stream stream) =>
        XmlReader.Create(
            stream,
            new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersInDocument = 48 * 1024 * 1024,
                IgnoreComments = true,
                IgnoreWhitespace = true,
            }
        );

    public static List<TrackChoice>? ReadTab(byte[] bytes, string title, CancellationToken cancel)
    {
        try
        {
            using var input = new MemoryStream(bytes, false);
            if (bytes[0] != 'P' || bytes[1] != 'K')
                return Read(input, title, cancel);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            var container = zip.GetEntry("META-INF/container.xml");
            if (container == null || container.Length > 65536)
                return null;
            using var xml = container.Open();
            using var reader = Reader(xml);
            var file = XDocument
                .Load(reader)
                .Descendants()
                .FirstOrDefault(n => n.Name.LocalName == "rootfile")
                ?.Attribute("full-path")
                ?.Value;
            if (file == null || zip.GetEntry(file) is not ZipArchiveEntry sheet)
                return null;
            using var compressed = sheet.Open();
            return Read(compressed, title, cancel);
        }
        catch (XmlException e)
        {
            throw new InvalidDataException("无法读取 MusicXML 内容，请检查文件是否完整。", e);
        }
    }

    static List<TrackChoice>? Read(Stream stream, string title, CancellationToken cancel)
    {
        using var xml = Reader(stream);
        if (
            xml.MoveToContent() != XmlNodeType.Element
            || xml.LocalName != "score-partwise"
            || xml.NamespaceURI != ""
        )
            return null;
        var labels = new Dictionary<string, string>();
        var sounds = new Dictionary<string, GuitarSound>();
        var parts = new List<Part>();
        var part = new Part();
        string artist = "";
        int tempo = 0;
        Dictionary<int, double> tempos = [];
        bool explicitTab = false;
        while (xml.Read())
        {
            cancel.ThrowIfCancellationRequested();
            if (xml.NodeType != XmlNodeType.Element)
                continue;
            var key = xml.GetAttribute("id") ?? "";
            if (xml is { Depth: 1, LocalName: "part" })
            {
                part = new Part
                {
                    Label = labels.GetValueOrDefault(key, $"声部 {parts.Count + 1}"),
                    Sound = sounds.GetValueOrDefault(key),
                };
                parts.Add(part);
                if (parts.Count > 48)
                    throw new InvalidDataException("声部过多，请单独导出吉他声部。");
                continue;
            }
            if (
                xml.Depth > 2
                || xml.LocalName is not ("work-title" or "movement-title" or "creator" or "score-part" or "measure")
            )
                continue;
            using var fragment = xml.ReadSubtree();
            var item = XElement.Load(fragment);
            switch (item.Name.LocalName)
            {
                case "work-title":
                case "movement-title":
                    if (!string.IsNullOrWhiteSpace(item.Value))
                        title = ScoreFiles.Trim(item.Value, 100);
                    break;
                case "creator" when artist == "" || (string?)item.Attribute("type") == "composer":
                    artist = ScoreFiles.Trim(item.Value, 100);
                    break;
                case "score-part":
                    labels[key] = ScoreFiles.Trim(item.Element("part-name")?.Value, 60);
                    sounds[key] = Value(item.Descendants("midi-program").FirstOrDefault()) switch
                    {
                        25 => GuitarSound.Nylon,
                        30 or 31 => GuitarSound.Overdrive,
                        _ => GuitarSound.Clean,
                    };
                    break;
                case "measure":
                    if (
                        double.TryParse(
                            (string?)
                                item.Descendants("sound")
                                    .FirstOrDefault(s => s.Attribute("tempo") != null)
                                    ?.Attribute("tempo"),
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out double bpm
                        ) && double.IsFinite(bpm)
                    )
                    {
                        tempos.TryAdd(part.Bars, bpm);
                        if (tempo == 0)
                            tempo = (int)Math.Clamp(Math.Round(bpm), 30, 260);
                    }
                    if (!part.Measure(item))
                        return null;
                    explicitTab |= part.HasTab;
                    break;
            }
        }
        if (!explicitTab)
            return null;
        var tracks = new List<TrackChoice>();
        foreach (var p in parts)
        foreach (var (staff, notes) in p.Notes)
        {
            if (notes.Count == 0)
                continue;
            var bars = Fingering.Arrange(notes, p.Size, p.Capo, minimumBars: p.Bars, cancel: cancel);
            RestoreTies(notes, bars, p, staff);
            foreach (var (index, chord) in p.Chords)
                bars[index].Chord = chord;
            var song = new Score
            {
                Title = title,
                Artist = artist,
                Bpm = tempo == 0 ? 120 : tempo,
                Capo = p.Capo,
                Sound = p.Sound,
                Artwork = 6,
                Category = "导入曲谱",
                Numerator = p.Beats,
                Denominator = p.Unit,
                Bars = bars,
            };
            ScoreFiles.ApplyTempo(song, tempos.ToDictionary(p => p.Key * song.BarSize, p => p.Value));
            song.Validate();
            int omitted = notes.Count - song.Count;
            string label = p.Notes.Count > 1 ? $"{p.Label} · 谱表 {staff}" : p.Label;
            string detail = notes.All(a => a.Preferred != null) ? "保留原谱弦位" : "按标准调弦配指";
            if (omitted > 0)
                detail += $" · 省略 {omitted} 个音";
            tracks.Add(new(label, song, detail));
            if (tracks.Count >= 48)
                return tracks;
        }
        return tracks.Count > 0 ? tracks : null;
    }

    // Arrange clips a written hit at the next attack or bar boundary.
    // Restore sounding lengths from the merged, string-specific ties.
    static void RestoreTies(List<Attack> attacks, List<Bar> bars, Part part, int staff)
    {
        int size = part.Size,
            capo = part.Capo;
        var bends = part.Bends;
        var durations =
            new Dictionary<(int Step, int String, int Pitch), (double Offset, double Length, short[]? Curve)>();
        foreach (var a in attacks)
            if (a.Preferred is { } t)
            {
                int length = Math.Min(128, a.Length);
                var (offset, release) = part.Timing.GetValueOrDefault((staff, a.Step, t.String));
                double played = length + release - offset;
                if (played is <= 0 or > 128)
                    (offset, played) = (0, length);
                durations[(a.Step, t.String, a.Pitch)] = (
                    offset,
                    played,
                    bends.Curve(staff, a.Step, t.String, length)
                );
            }
        if (durations.Count == 0)
            return;
        for (int i = 0; i < bars.Count; i++)
        {
            var hits = bars[i].Hits;
            for (int j = 0; j < hits.Count; j++)
            {
                var h = hits[j];
                (double Offset, double Length, short[]? Curve) Detail(Tone t) =>
                    durations.TryGetValue((i * size + h.Step, t.String, t.Pitch(capo)), out var info)
                        ? info
                        : (0, h.Length, null);
                if (h.Notes.Any(t => Detail(t) != (0d, (double)h.Length, null)))
                    hits[j] = h with
                    {
                        Performance = h
                            .Notes.Select(t =>
                            {
                                var (offset, duration, curve) = Detail(t);
                                return new PlayedTone(t.String, offset, duration, h.Velocity)
                                {
                                    TremoloBar = bends.UsesArm(staff, i * size + h.Step, t.String),
                                }.WithCurve(curve, bends.IsSlide(staff, i * size + h.Step, t.String));
                            })
                            .ToArray(),
                    };
            }
        }
    }

    static int Value(XElement? element, int fallback = 0) =>
        int.TryParse(element?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : fallback;

    sealed class Part
    {
        public readonly Dictionary<int, List<Attack>> Notes = [];
        public readonly Dictionary<int, string> Chords = [];
        public string Label = "";
        public GuitarSound Sound;
        public readonly ImportedBends Bends = new();
        public readonly Dictionary<(int Staff, int Step, int String), (double Offset, double Release)> Timing = [];
        readonly Dictionary<(int Staff, string Voice, int Midi, int String), int> ties = [];
        public bool HasTab;
        public int Capo,
            Beats = 4,
            Unit = 4,
            Bars;
        public int Size => Beats * 16 / Unit;
        double divisions = 1;
        int transpose;
        bool standard = true;

        double TimingOffset(XAttribute? attribute, double min, double max)
        {
            if (
                attribute == null
                || !double.TryParse(attribute.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            )
                return 0;
            double steps = d * 4 / divisions;
            return steps >= min && steps <= max ? steps : 0;
        }

        public bool Measure(XElement measure)
        {
            if (Bars >= Score.MaxBars)
                throw new InvalidDataException("曲谱超过 2048 小节，请分段导入。");
            double cursor = 0,
                previous = 0;
            foreach (var item in measure.Elements())
            {
                if (item.Name.LocalName == "attributes")
                {
                    if (item.Element("divisions") is XElement unit)
                        divisions = Value(unit);
                    if (divisions <= 0)
                        return false;
                    if (item.Element("time") is XElement meter)
                    {
                        int b = Value(meter.Element("beats")),
                            u = Value(meter.Element("beat-type"));
                        if (u is not (4 or 8) || b is < 1 or > 12 || b * 16 / u > 32)
                            return false;
                        if (Bars > 0 && (b != Beats || u != Unit))
                            return false;
                        Beats = b;
                        Unit = u;
                    }
                    if (item.Element("transpose") is XElement tr)
                        transpose = Value(tr.Element("octave-change")) * 12 + Value(tr.Element("chromatic"));
                    if (item.Descendants("capo").FirstOrDefault() is XElement clamp)
                    {
                        int n = Value(clamp);
                        if (n is < 0 or > 12 || Bars > 0 && n != Capo)
                            return false;
                        Capo = n;
                    }
                    foreach (var tuning in item.Descendants("staff-tuning"))
                    {
                        if (!int.TryParse((string?)tuning.Attribute("line"), out int line) || line is < 1 or > 6)
                            return false;
                        standard &= Midi(tuning, "tuning-") == Guitar.Open[7 - line];
                    }
                    if (!standard)
                        return false;
                    continue;
                }
                if (
                    item.Name.LocalName == "direction"
                    && item.Descendants("words").FirstOrDefault() is XElement words
                    && words.Value.Length is > 0 and <= 16
                    && words.Value[0] is >= 'A' and <= 'G'
                )
                    Chords.TryAdd(Bars, ScoreFiles.Trim(words.Value, 16));
                if (item.Name.LocalName == "harmony" && item.Element("root") is XElement root)
                {
                    var kind = item.Element("kind");
                    var label = (string?)kind?.Attribute("text");
                    string? suffix = !string.IsNullOrWhiteSpace(label)
                        ? label
                        : kind?.Value switch
                        {
                            "major" => "",
                            "minor" => "m",
                            "major-seventh" => "maj7",
                            "minor-seventh" => "m7",
                            "dominant" => "7",
                            "diminished" => "dim",
                            "augmented" => "aug",
                            "suspended-fourth" => "sus4",
                            "suspended-second" => "sus2",
                            _ => null,
                        };
                    static string Name(XElement pitch, string type) =>
                        pitch.Element(type + "-step")?.Value
                        + (
                            Value(pitch.Element(type + "-alter")) switch
                            {
                                1 => "♯",
                                -1 => "♭",
                                _ => "",
                            }
                        );
                    string inversion = item.Element("bass") is XElement bass ? "/" + Name(bass, "bass") : "";
                    if (suffix != null)
                        Chords.TryAdd(Bars, ScoreFiles.Trim(Name(root, "root") + suffix + inversion, 16));
                }
                if (item.Name.LocalName is not ("note" or "forward" or "backup"))
                    continue;
                if (item.Element("grace") != null)
                    continue;
                double duration = Value(item.Element("duration")) * 4 / divisions;
                if (duration <= 0 || duration > 128)
                    return false;
                if (item.Name.LocalName == "backup")
                {
                    cursor -= duration;
                    continue;
                }
                if (item.Name.LocalName == "forward")
                {
                    cursor += duration;
                    continue;
                }
                if (item.Element("chord") == null)
                {
                    previous = cursor;
                    cursor += duration;
                }
                if (item.Element("pitch") is not XElement pitch)
                    continue;
                int start = (int)Math.Round(previous);
                if (start < 0 || start >= Size)
                    continue;
                int length = Math.Clamp((int)Math.Round(previous + duration) - start, 1, Size - start);
                int midi = Midi(pitch, "") + transpose;
                Tone? preferred = null;
                var tech = item.Descendants("technical").FirstOrDefault();
                if (tech != null)
                {
                    int str = Value(tech.Element("string")),
                        fret = Value(tech.Element("fret"), -1);
                    if (str is >= 1 and <= 6 && fret >= 0 && fret <= 24 - Capo)
                    {
                        var tone = new Tone(str, fret);
                        preferred = tone;
                        midi = tone.Pitch(Capo);
                        HasTab = true;
                    }
                }
                if (midi < 40 + Capo || midi > 88)
                    continue;
                int staff = Value(item.Element("staff"), 1);
                if (!Notes.TryGetValue(staff, out var attacks))
                    Notes[staff] = attacks = [];
                if (Notes.Count > 12 || attacks.Count > Score.MaxBars * 32 * 6)
                    return false;
                var key = (staff, item.Element("voice")?.Value ?? "", midi, preferred?.String ?? 0);
                bool Tie(string which) =>
                    item.Descendants()
                        .Any(n => n.Name.LocalName is "tie" or "tied" && (string?)n.Attribute("type") == which);
                int absolute = Bars * Size + start;
                if (
                    Tie("stop")
                    && ties.Remove(key, out int index)
                    && attacks[index].Step + attacks[index].Length == absolute
                )
                    attacks[index] = attacks[index] with { Length = attacks[index].Length + length };
                else
                {
                    index = attacks.Count;
                    attacks.Add(new(absolute, length, midi, Preferred: preferred));
                }
                bool tieOut = Tie("start");
                if (tieOut)
                    ties[key] = index;
                if (preferred is { } finger && tech != null)
                {
                    int origin = attacks[index].Step;
                    var place = (staff, origin, finger.String);
                    if (absolute == origin)
                    {
                        double offset = TimingOffset(item.Attribute("attack"), -.49, .49);
                        if (offset != 0)
                            Timing[place] = (offset, 0);
                        Bends.ReadTechnique(item, staff, absolute, finger.String);
                    }
                    if (!tieOut)
                    {
                        double release = TimingOffset(item.Attribute("release"), -1.49, .5);
                        if (release != 0)
                            Timing[place] = (Timing.GetValueOrDefault(place).Offset, release);
                    }
                    Bends.Include(tech, staff, origin, finger.String, absolute - origin, length);
                }
            }
            Bars++;
            return true;
        }

        static int Midi(XElement node, string prefix)
        {
            int note = node.Element(prefix + "step")?.Value switch
            {
                "C" => 0,
                "D" => 2,
                "E" => 4,
                "F" => 5,
                "G" => 7,
                "A" => 9,
                "B" => 11,
                _ => -1000,
            };
            int octave = Value(node.Element(prefix + "octave"), -1000);
            return octave is >= 0 and < 9 ? (octave + 1) * 12 + note + Value(node.Element(prefix + "alter")) : -1;
        }
    }
}
