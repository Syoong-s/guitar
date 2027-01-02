using System.Text.Json.Serialization;

namespace FretStudio.Music;

// String numbers are the ones a guitarist sees on a tab (1 is high E).
// Frets are relative to the capo. Positions and lengths use one sixteenth as unit.
public readonly record struct Tone(int String, int Fret)
{
    public int Pitch(int capo = 0) => Guitar.Open[String] + Fret + capo;

    public override string ToString() => $"{String} 弦 · " + (Fret == 0 ? "空弦" : $"{Fret} 品");
}

public enum GuitarSound
{
    Clean,
    Overdrive,
    Nylon,
}

// The written grid and the performed notes are distinct. Values are in
// sixteenths, relative to the written attack, so tempo changes still work.
// Cents, when present, are evenly spaced over the sounding duration.
public sealed record PlayedTone(
    int String,
    double Offset,
    double Length,
    int Velocity,
    short[]? Cents = null,
    byte[]? Expression = null
)
{
    // Per control point: 20 harmonic gains, six small tuning corrections
    // and six noise-band gains. No waveform samples or oscillator phases.
    public byte[]? Harmonics { get; init; }

    // Percent right-minus-left power and decorrelated amplitude. Stereo
    // rendering is optional, a single mono pickup leaves both at zero.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public sbyte Pan { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public byte Spread { get; init; }

    // A re-fingering can use a different string or a pre-bend. Preserve
    // the alternating pick samples and the tuning centre of the sound.
    // The latter is subtracted from the bend when added to the sample key.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public byte PickString { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public byte SampleShift { get; init; }

    // A wide, descending or parallel movement can use a same-string slide.
    // Keep these separate from the four-semitone bend format so older
    // readers can still open the score and play the starting pitch.
    public short[]? Slide { get; init; }

    // A synchronized dip moves all strings together. The curve plays
    // normally without reserving individual bending fingers.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TremoloBar { get; init; }

    [JsonIgnore]
    internal short[]? Curve => Slide ?? Cents;
    internal const int SlideLimit = 1200;

    internal static int PreBend(short[]? cents) => cents is [>= 65, ..] ? (int)Math.Round(cents[0] / 100d) : 0;

    internal static bool Wide(short[]? curve)
    {
        if (curve != null)
            foreach (short x in curve)
                if (x is > 400 or < -400)
                    return true;
        return false;
    }

    internal static int Destination(short[] slide, int fret)
    {
        int far = 0;
        foreach (int c in slide)
            if (Math.Abs(c) > Math.Abs(far))
                far = c;
        return fret + (int)Math.Round(far / 100d);
    }

    internal (int Low, int High) SlideRange(int fret)
    {
        int lo = 0,
            hi = 0;
        if (Slide != null)
            foreach (int c in Slide)
            {
                lo = Math.Min(lo, c);
                hi = Math.Max(hi, c);
            }
        return (fret + (int)Math.Round(lo / 100d), fret + (int)Math.Round(hi / 100d));
    }

    internal PlayedTone WithCurve(short[]? curve, bool slide = false) =>
        Wide(curve) || slide && curve?.Any(c => Math.Abs((int)c) >= 65) == true
            ? this with
            {
                Cents = null,
                Slide = curve,
                TremoloBar = false,
            }
            : this with
            {
                Cents = curve,
                Slide = null,
                TremoloBar = TremoloBar && curve != null,
            };

    internal const int Partials = 20,
        Detuned = 6,
        Bands = 6,
        Controls = Partials + Detuned + Bands;
}

// The fret is the place for the finger. A pre-bent string already
// sounds higher at the attack. Store six small offsets without an array
// per chord, including when a tied note crosses the bar line.
internal readonly record struct PreBends(int Bits)
{
    internal int this[int line] => (Bits >> (line * 3)) & 7;

    internal PreBends With(int line, int steps) => new((Bits & ~(7 << (line * 3))) | (steps << (line * 3)));

    internal int Pitch(Tone tone, int capo) => tone.Pitch(capo) + this[tone.String];
}

public sealed record Hit(int Step, int Length, Tone[] Notes, int Velocity = 90)
{
    [JsonIgnore]
    public int End => Step + Length;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlayedTone[]? Performance { get; init; }

    // The tablature names the physical fret. Listening exercises expect
    // the note heard when that already-bent string is picked.
    internal int AttackPitch(Tone tone, int capo)
    {
        int pitch = tone.Pitch(capo);
        if (Performance != null)
            foreach (var p in Performance)
                if (p.String == tone.String)
                    return Math.Min(88, pitch + PlayedTone.PreBend(p.Cents));
        return pitch;
    }

    internal PlayedTone? SlideOn(int line)
    {
        if (Performance != null)
            foreach (var n in Performance)
                if (n.String == line && n.Slide != null)
                    return n;
        return null;
    }
}

public sealed record Bar
{
    public string Chord { get; set; } = "";
    public string Note { get; set; } = "";
    public List<Hit> Hits { get; set; } = [];

    // Relative to the score BPM so editing the overall speed preserves
    // local timing. Omitted on constant-tempo scores, including v1.4 files.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TempoRatio { get; set; }

    public Bar Copy() =>
        this with
        {
            Hits = Hits.Select(h =>
                    h with
                    {
                        Notes = [.. h.Notes],
                        Performance = h
                            .Performance?.Select(a =>
                                a with
                                {
                                    Cents = a.Cents == null ? null : [.. a.Cents],
                                    Slide = a.Slide == null ? null : [.. a.Slide],
                                    Expression = a.Expression == null ? null : [.. a.Expression],
                                    Harmonics = a.Harmonics == null ? null : [.. a.Harmonics],
                                }
                            )
                            .ToArray(),
                    }
                )
                .ToList(),
        };

    public Hit? At(int step) => Hits.FindLast(h => h.Step <= step && step < h.End);

    public void Set(Hit entry, int size)
    {
        Hits.RemoveAll(h => h.Step == entry.Step);
        if (entry.Notes.Length == 0)
            return;
        int end = Hits.FirstOrDefault(h => h.Step > entry.Step)?.Step ?? size;
        int i = Hits.FindLastIndex(h => h.Step < entry.Step);
        if (i >= 0 && Hits[i].End > entry.Step)
            Hits[i] = Hits[i] with { Length = entry.Step - Hits[i].Step };
        Hits.Insert(i + 1, entry with { Length = Math.Clamp(entry.Length, 1, end - entry.Step) });
    }
}

public sealed record Score
{
    public const int MaxBars = 2048;
    public int Version { get; init; } = 1;
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; set; } = "未命名曲谱";
    public string Artist { get; set; } = "";
    public string Category { get; set; } = "自编曲谱";
    public int Artwork { get; set; } = 0;
    public int Bpm { get; set; } = 88;
    public int Numerator { get; set; } = 4;
    public int Denominator { get; set; } = 4;
    public int Capo { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public GuitarSound Sound { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MatchTone { get; set; }

    // Links are local library IDs. Neither score embeds the other.
    public Guid? CompanionId { get; init; }
    public double? EnsembleGain { get; set; }

    [JsonIgnore]
    public bool HasTone => Bars.Any(b => b.Hits.Any(h => h.Performance?.Any(p => p.Harmonics != null) == true));

    [JsonIgnore]
    internal int ProgramNumber =>
        Sound switch
        {
            GuitarSound.Nylon => 24,
            GuitarSound.Overdrive => 29,
            _ => 27,
        };
    public List<Bar> Bars { get; set; } = [];

    [JsonIgnore]
    public string Meter => $"{Numerator}/{Denominator}";

    [JsonIgnore]
    public int BarSize => Numerator * 16 / Denominator;

    [JsonIgnore]
    public int TotalSteps => BarSize * Bars.Count;

    [JsonIgnore]
    public double Seconds => TimeAt(TotalSteps);

    [JsonIgnore]
    public bool VariableTempo => Bars.Any(b => b.TempoRatio.HasValue);

    public double BpmAt(int bar) => Bpm * (Bars[Math.Clamp(bar, 0, Bars.Count - 1)].TempoRatio ?? 1);

    public double TimeAt(double step)
    {
        if (Bars.Count == 0 || step <= 0)
            return 0;
        int size = BarSize,
            count = Math.Min(Bars.Count, (int)(step / size));
        double total = 0;
        for (int i = 0; i < count; i++)
            total += size / (Bars[i].TempoRatio ?? 1);
        if (count < Bars.Count)
            total += (step - size * count) / (Bars[count].TempoRatio ?? 1);
        return total * 15 / Bpm;
    }

    public double StepAt(double seconds)
    {
        double remaining = Math.Max(0, seconds) * Bpm / 15;
        int size = BarSize;
        for (int i = 0; i < Bars.Count; i++)
        {
            double ratio = Bars[i].TempoRatio ?? 1;
            if (remaining * ratio < size)
                return i * size + remaining * ratio;
            remaining -= size / ratio;
        }
        return TotalSteps;
    }

    [JsonIgnore]
    public int Pulse => Denominator == 8 && Numerator % 3 == 0 ? 6 : 16 / Denominator;

    [JsonIgnore]
    public double ClickBpm => Bpm * 4.0 / Pulse;

    [JsonIgnore]
    public int Count => Bars.Sum(b => b.Hits.Sum(h => h.Notes.Length));

    internal bool SharesClock(Score other) =>
        Bars.Count == other.Bars.Count
        && Numerator == other.Numerator
        && Denominator == other.Denominator
        && Bpm == other.Bpm
        && Bars.Select(b => b.TempoRatio).SequenceEqual(other.Bars.Select(b => b.TempoRatio));

    public Score Copy() => this with { Bars = Bars.Select(b => b.Copy()).ToList() };

    static bool ValidSlide(PlayedTone note, Hit hit, int capo)
    {
        if (note.Cents != null || note.Slide is not { Length: >= 2 and <= 256 } curve)
            return false;
        int fret = hit.Notes.First(t => t.String == note.String).Fret;
        return fret > 0
            && curve.All(c =>
            {
                int target = fret + (int)Math.Round(c / 100d);
                return Math.Abs((int)c) <= PlayedTone.SlideLimit && target >= 1 && target <= 24 - capo;
            });
    }

    public void Validate()
    {
        if (Version > 1)
            throw new NotSupportedException("曲谱由更新版本创建，请升级弦页后再打开。");
        if (Version != 1 || Id == Guid.Empty)
            throw new InvalidDataException("此版本无法读取这份曲谱。");
        if (
            string.IsNullOrWhiteSpace(Title)
            || Title.Length > 100
            || Artist is null or { Length: > 100 }
            || Category is null or { Length: > 40 }
            || Artwork is < 0 or > 7
        )
            throw new InvalidDataException("请检查曲名与作者，最长各 100 个字。");
        if (
            Bpm is < 30 or > 260
            || Numerator is < 1 or > 12
            || Denominator is not (4 or 8)
            || BarSize > 32
            || Capo is < 0 or > 12
            || !Enum.IsDefined(Sound)
            || EnsembleGain is double level && (!double.IsFinite(level) || level is <= 0 or > 1)
        )
            throw new InvalidDataException("速度、拍号或变调夹位置超出范围。");
        if (Bars is null || Bars.Count is < 1 or > MaxBars)
            throw new InvalidDataException($"曲谱需包含 1–{MaxBars} 个小节。");
        foreach (var bar in Bars)
        {
            if (
                bar == null
                || bar.Hits == null
                || bar.TempoRatio is double ratio && (!double.IsFinite(ratio) || ratio is < .75 or > 1.35)
                || bar.Chord is null or { Length: > 16 }
                || bar.Note is null or { Length: > 300 }
            )
                throw new InvalidDataException("小节数据不完整或备注过长。");
            int last = 0;
            foreach (var h in bar.Hits)
            {
                if (
                    h == null
                    || h.Step < last
                    || h.Step >= BarSize
                    || h.Length < 1
                    || h.Length > BarSize - h.Step
                    || h.Velocity is < 1 or > 127
                    || h.Notes is not { Length: >= 1 and <= 6 }
                )
                    throw new InvalidDataException("小节内有重复、重叠或超出范围的音符。");
                int used = 0;
                foreach (var tone in h.Notes)
                {
                    if (
                        tone.String is < 1 or > 6
                        || tone.Fret < 0
                        || tone.Fret > 24 - Capo
                        || (used & (1 << tone.String)) != 0
                    )
                        throw new InvalidDataException("弦号或品位无效，同一弦不能同时发出两个音。");
                    used |= 1 << tone.String;
                }
                if (h.Performance is { } performance)
                {
                    if (performance.Length != h.Notes.Length)
                        throw new InvalidDataException("每根发声的弦都需要对应的演奏数据。");
                    foreach (var note in performance)
                    {
                        if (
                            note is null
                            || note.String is < 1 or > 6
                            || (used & (1 << note.String)) == 0
                            || !double.IsFinite(note.Offset)
                            || Math.Abs(note.Offset) > .49
                            || !double.IsFinite(note.Length)
                            || note.Length is <= 0 or > 128
                            || note.Velocity is < 1 or > 127
                            || note.Cents is { Length: < 2 or > 256 }
                            || note.Expression is { Length: < 2 or > 128 }
                            || note.Expression?.Any(v => v > 127) == true
                            || note.PickString > 6
                            || note.SampleShift > 2
                            || note.SampleShift != 0
                                && (note.Cents == null || note.Cents.Any(c => c - 100 * note.SampleShift < -400))
                            || note.Pan is < -100 or > 100
                            || note.Spread > 100
                            || note.Harmonics is { } profile
                                && (
                                    profile.Length < 2 * PlayedTone.Controls
                                    || profile.Length > 128 * PlayedTone.Controls
                                    || profile.Length % PlayedTone.Controls != 0
                                )
                            || note.Cents?.Any(c => Math.Abs((int)c) > 400) == true
                            || note.TremoloBar && note.Cents == null
                            || note.Slide != null && !ValidSlide(note, h, Capo)
                        )
                            throw new InvalidDataException("弦号、起音、延音或音高变化超出范围。");
                        used &= ~(1 << note.String);
                    }
                }
                last = h.End;
            }
        }
    }
}

public static class Guitar
{
    public static ReadOnlySpan<int> Open => [0, 64, 59, 55, 50, 45, 40];
    public static readonly string[] Names = ["C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B"];
    public static readonly string[] Meters = ["4/4", "3/4", "2/4", "6/8", "3/8", "5/4", "7/8", "12/8"];

    public static string Name(int midi, bool octave = true) =>
        Names[midi % 12] + (octave ? (midi / 12 - 1).ToString() : "");

    public static double Hertz(int midi) => 440 * Math.Pow(2, (midi - 69) / 12.0);

    public static IEnumerable<Tone> Positions(int midi, int capo = 0)
    {
        for (int s = 1; s <= 6; s++)
        {
            int fret = midi - Open[s] - capo;
            if (fret >= 0 && fret <= 24 - capo)
                yield return new(s, fret);
        }
    }

    // A conservative chord label for arpeggios. A two-note interval alone
    // does not establish a chord. Retain the bass when naming inversions.
    public static string Harmony(IEnumerable<Tone> source)
    {
        var tones = source.Select(t => t.Pitch()).ToArray();
        if (tones.Length < 3)
            return "";
        int bass = tones.Min() % 12;
        var classes = tones.Select(t => t % 12).Distinct().ToArray();
        if (classes.Length is < 3 or > 5)
            return "";
        (int[] Notes, string Suffix)[] patterns =
        [
            ([0, 4, 7], ""),
            ([0, 3, 7], "m"),
            ([0, 4, 7, 10], "7"),
            ([0, 3, 7, 10], "m7"),
            ([0, 4, 7, 11], "maj7"),
            ([0, 5, 7], "sus4"),
            ([0, 2, 7], "sus2"),
            ([0, 3, 6], "dim"),
            ([0, 4, 7, 2], "add9"),
        ];
        foreach (int root in classes.OrderBy(n => n != bass))
        foreach (var pattern in patterns)
            if (classes.Length == pattern.Notes.Length && pattern.Notes.All(n => classes.Contains((root + n) % 12)))
                return Names[root] + pattern.Suffix + (root == bass ? "" : "/" + Names[bass]);
        return "";
    }

    public static string Clock(double seconds)
    {
        int t = Math.Max(0, (int)seconds);
        return $"{t / 60:00}:{t % 60:00}";
    }
}

public readonly record struct GlyphEvent(int Step, int Length, Tone[]? Notes, bool TieIn, bool TieOut)
{
    public bool Rest => Notes is null;
    public bool Dotted => Length is 3 or 6 or 12 or 24;

    // A MusicXML chord can combine a new attack with one or more strings
    // held over from the previous event. Only the latter receive ties.
    internal int FromStrings { get; init; }
    internal int ToStrings { get; init; }
    internal PreBends Bends { get; init; }

    internal bool From(int line) => TieIn || (FromStrings & (1 << line)) != 0;

    internal bool To(int line) => TieOut || (ToStrings & (1 << line)) != 0;

    // Split non-standard lengths and fill gaps so the displayed rhythm always
    // adds up to the time signature. Tied fragments are never re-attacked.
    public static IEnumerable<GlyphEvent> Build(Bar bar, int size)
    {
        int cursor = 0;
        foreach (var hit in bar.Hits)
        {
            foreach (var part in Parts(cursor, hit.Step, null))
                yield return part;
            foreach (var part in Parts(hit.Step, hit.End, hit.Notes))
                yield return part;
            cursor = hit.End;
        }
        foreach (var part in Parts(cursor, size, null))
            yield return part;
    }

    internal static IEnumerable<GlyphEvent> Parts(int start, int end, Tone[]? notes)
    {
        for (int pos = start; pos < end; )
        {
            int remaining = end - pos;
            int len = remaining switch
            {
                >= 16 => 16,
                >= 12 => 12,
                >= 8 => 8,
                >= 6 => 6,
                >= 4 => 4,
                _ => remaining,
            };
            yield return new(pos, len, notes, notes != null && pos > start, notes != null && pos + len < end);
            pos += len;
        }
    }
}
