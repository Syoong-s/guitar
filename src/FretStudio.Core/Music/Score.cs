using System.Text.Json.Serialization;

namespace FretStudio.Music;

// String numbers are the ones a guitarist sees on a tab (1 is high E).
// Frets are relative to the capo. Positions and lengths use one sixteenth as unit.
public readonly record struct Tone(int String, int Fret)
{
    public int Pitch(int capo = 0) => Guitar.Open[String] + Fret + capo;

    public override string ToString() => $"{String} 弦 · " + (Fret == 0 ? "空弦" : $"{Fret} 品");
}

public sealed record Hit(int Step, int Length, Tone[] Notes, int Velocity = 90)
{
    [JsonIgnore]
    public int End => Step + Length;
}

public sealed record Bar
{
    public string Chord { get; set; } = "";
    public string Note { get; set; } = "";
    public List<Hit> Hits { get; set; } = [];

    public Bar Copy() => this with { Hits = Hits.Select(h => h with { Notes = [.. h.Notes] }).ToList() };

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
    public List<Bar> Bars { get; set; } = [];

    [JsonIgnore]
    public string Meter => $"{Numerator}/{Denominator}";

    [JsonIgnore]
    public int BarSize => Numerator * 16 / Denominator;

    [JsonIgnore]
    public int TotalSteps => BarSize * Bars.Count;

    [JsonIgnore]
    public double Seconds => TotalSteps * 15.0 / Bpm;

    [JsonIgnore]
    public int Pulse => Denominator == 8 && Numerator % 3 == 0 ? 6 : 16 / Denominator;

    [JsonIgnore]
    public double ClickBpm => Bpm * 4.0 / Pulse;

    [JsonIgnore]
    public int Count => Bars.Sum(b => b.Hits.Sum(h => h.Notes.Length));

    public Score Copy() => this with { Bars = Bars.Select(b => b.Copy()).ToList() };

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
        )
            throw new InvalidDataException("速度、拍号或变调夹位置超出范围。");
        if (Bars is null || Bars.Count is < 1 or > MaxBars)
            throw new InvalidDataException($"曲谱需包含 1–{MaxBars} 个小节。");
        foreach (var bar in Bars)
        {
            if (
                bar == null
                || bar.Hits == null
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

    static IEnumerable<GlyphEvent> Parts(int start, int end, Tone[]? notes)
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
