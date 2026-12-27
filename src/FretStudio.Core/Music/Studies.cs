namespace FretStudio.Music;

/// <summary>Short original studies built from chord shapes, numbered from low E to high E.</summary>
public static class Studies
{
    static readonly Dictionary<string, string> Shapes = new()
    {
        ["C"] = "x32010",
        ["Cmaj7"] = "x32000",
        ["Cadd9"] = "x32033",
        ["G"] = "320003",
        ["G/B"] = "x20003",
        ["Am"] = "x02210",
        ["Am7"] = "x02010",
        ["Fmaj7"] = "xx3210",
        ["F"] = "xx3211",
        ["G7"] = "320001",
        ["Em"] = "022000",
        ["Em7"] = "022033",
        ["Dm"] = "xx0231",
        ["D"] = "xx0232",
        ["Dsus4"] = "xx0233",
        ["A7"] = "x02020",
        ["E7"] = "020100",
    };

    public static Score[] Create()
    {
        var dawn = Study(
            0,
            "海岸晨光",
            "指弹入门",
            88,
            4,
            "C G/B Am7 Fmaj7 C Em Dm G7 Cmaj7 G Am Em Fmaj7 C G7 C",
            ["b21 3 2 3 1 2 3 2", "b1 3 2 3 1 2 3 2", "b2 3 1 2 3 2 1 3", "b1 3 2 3 12:4 3 2"]
        );
        dawn.Bars[0].Note = "先按好 C 和弦。拇指拨 5 弦，中指和无名指同时拨 2、1 弦，让高音自然延续。";
        dawn.Bars[1].Note = "换到 G/B 时保留共同音，先放稳 5 弦 2 品，再移动高音指。";
        dawn.Bars[3].Note = "高音双弦同时发声，保持均匀的八分音符。";
        dawn.Bars[15] = Pattern("C", "b321:8 3 2 1:4");
        var rain = Study(
            1,
            "雨夜圆舞曲",
            "三拍子",
            76,
            3,
            "Am Dm E7 Am Fmaj7 C Dm E7 Am G Fmaj7 E7 Am Dm E7 Am",
            ["b 3 21:4 32:4", "b:4 32 1 2 3", "b1 2 3 1 2 3", "b21:6 3 21:4"]
        );
        rain.Bars[0].Note = "第一拍稍重，第 2、3 拍放轻。先用节拍器慢练低音与双弦的切换。";
        var pulse = Study(
            2,
            "橘色列车",
            "和弦切换",
            104,
            4,
            "G D Em Cadd9 G D Cadd9 D G D Em C G Dsus4 D G",
            ["b321:4 321 21 321:4 32 21", "b:4 321 21 b 21 321:4", "b32:4 321:4 b21:4 321:4"]
        );
        pulse.Bars[0].Note = "用手腕带动扫弦。每小节先练低音，稳定后再加上高音弦。";
        var moon = Study(
            3,
            "月光小径",
            "分解和弦",
            96,
            6,
            "Em Cmaj7 G D Em C G Dsus4 Am Em C D G C D Em",
            ["b 3 2 1 2 3", "b1 2 3 12 3 2", "b 2 1 32:4 1"],
            8
        );
        moon.Bars[0].Note = "每小节两组，每组三个八分音符。把重心放在第 1、4 个音上。";
        var steps = Study(4, "拾级而上", "单音跟练", 80, 4, "C C Am C C G C C", ["b 4 3 2 1 2 3 4"]);
        string[] lines =
        [
            "53 40 42 43 30 32 20 21",
            "23 10 11 13 15 13 11 10",
            "23 21 20 32 30 43 42 40",
            "53:4 42:4 30:4 21:4",
            "21 20 21 23 10 11 13 15",
            "17 15 13 11 10 23 21 20",
            "32 30 43 42 40 53 52 50",
            "53:8 21:8",
        ];
        for (int i = 0; i < lines.Length; i++)
        {
            var bar = new Bar();
            int step = 0;
            foreach (string term in lines[i].Split(' '))
            {
                int len = term.Length == 2 ? 2 : term[3] - '0';
                bar.Hits.Add(new(step, len, [new(term[0] - '0', term[1] - '0')]));
                step += len;
            }
            steps.Bars[i] = bar;
        }
        steps.Bars[0].Note = "打开跟弹练习，逐音弹奏 C 大调音阶。手指尽量贴近品丝，保持声音干净。";
        return [dawn, rain, pulse, moon, steps];
    }

    static Score Study(
        int art,
        string title,
        string type,
        int tempo,
        int beats,
        string chords,
        string[] rhythms,
        int unit = 4
    )
    {
        var song = new Score
        {
            Id = Guid.Parse($"a9bf6940-6631-4586-913b-549dac72e0{art:00}"),
            Title = title,
            Artist = "弦页练习曲",
            Category = type,
            Artwork = art,
            Bpm = tempo,
            Numerator = beats,
            Denominator = unit,
        };
        foreach (string chord in chords.Split(' '))
            song.Bars.Add(Pattern(chord, rhythms[song.Bars.Count % rhythms.Length]));
        return song;
    }

    static Bar Pattern(string name, string rhythm)
    {
        string shape = Shapes[name];
        int bass = 6 - shape.TakeWhile(c => c == 'x').Count();
        var bar = new Bar { Chord = name };
        int step = 0;
        foreach (string term in rhythm.Replace("b", bass.ToString()).Split(' '))
        {
            var parts = term.Split(':');
            int length = parts.Length == 1 ? 2 : int.Parse(parts[1]);
            var notes = parts[0].Select(c => new Tone(c - '0', shape[6 - (c - '0')] - '0')).ToArray();
            bar.Hits.Add(
                new(
                    step,
                    length,
                    notes,
                    step == 0 ? 98
                        : step % 4 == 0 ? 88
                        : 77
                )
            );
            step += length;
        }
        return bar;
    }
}
