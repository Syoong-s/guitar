using System.Xml.Linq;
using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Formats;
using FretStudio.Music;

static partial class Program
{
    static Score PerformedScore() =>
        new()
        {
            Title = "电吉他单音测试",
            Bpm = 120,
            Sound = GuitarSound.Overdrive,
            Bars =
            [
                new()
                {
                    Hits =
                    [
                        new(0, 4, [new(6, 0), new(1, 5)], 85)
                        {
                            Performance =
                            [
                                new(6, 0, 23, 84, null, [127, 100, 92, 82, 76, 65]),
                                new(
                                    1,
                                    .24,
                                    8,
                                    107,
                                    [0, 36, 92, 135, 199, 200, 186, 77, 2],
                                    [121, 111, 99, 73, 110, 127]
                                ),
                            ],
                        },
                        new(4, 4, [new(2, 6)]) { Performance = [new(2, -.2, 5.5, 93)] },
                        new(10, 5, [new(2, 3)])
                        {
                            Performance = [new(2, 0, 11, 101, [0, 12, 32, 70, 95, 102, 122, 189, 205])],
                        },
                    ],
                },
                new() { TempoRatio = .9, Hits = [new(0, 4, [new(2, 5)]) { Performance = [new(2, -.32, 18, 86)] }] },
                new() { TempoRatio = .9 },
            ],
        };

    static void StablePickDirection()
    {
        foreach (bool fitted in new[] { false, true })
        {
            var second = new Hit(8, 2, [new(1, 8)])
            {
                Performance = [new PlayedTone(1, 0, 2, 97) { Harmonics = TestTone() }],
            };
            var song = new Score
            {
                Title = "拨弦顺序",
                MatchTone = fitted,
                Sound = GuitarSound.Overdrive,
                Bpm = 120,
                Bars = [new() { Hits = [new(0, 1, [new(1, 4)]) { Performance = [new(1, 0, 1, 92)] }, second] }],
            };
            song.Validate();
            Check(
                PerformanceMap
                    .Build(song, song.Copy())!
                    .Notes.Select(n => n.Alternate)
                    .SequenceEqual([false, false, true, true]),
                "separate picking history per guitar"
            );
            var reference = new float[Player.Rate + 4096];
            var played = new Player(song);
            played.Play();
            played.Render(reference);
            var clicked = new Player(song);
            var segment = new float[4096];
            clicked.AuditionHit(0, second);
            clicked.Render(segment);
            Check(
                segment.Max() > .001f && reference.AsSpan(Player.Rate).SequenceEqual(segment),
                "audition uses the same second pick as continuous playback"
            );
            var fromHere = new Player(song);
            fromHere.Seek(8);
            fromHere.Play();
            fromHere.Render(segment);
            Check(
                reference.AsSpan(Player.Rate).SequenceEqual(segment),
                "seek uses the same second pick as continuous playback"
            );
        }
    }

    static void ElectricPerformance()
    {
        var song = PerformedScore();
        song.Validate();
        var m = PerformanceMap.Build(song)!;
        Check(m.Notes.Length == 5, "no repeated plucks for ringing strings");
        Near(m.Notes[0].End, 23, 1e-6, "bass outlasts the next three attacks");
        Near(m.Notes[0].Seconds, song.TimeAt(23), 1e-6, "sustain follows bar tempo");
        Near(m.Notes[3].End, 15.68, 1e-6, "stop on refret, even ahead of bar line");
        Check(m.Notes[3].Cents is { Length: >= 2 and < 9 } c && c.Max() < 150, "cut rather than compress bend");
        Check(m.Locate(3.8) == 2 && m.Locate(3.81) == 3, "locate precise attack");
        var playing = new List<PerformanceMap.Note>();
        m.Resume(16, m.Locate(16), 0, playing.Add);
        Check(playing.Count == 2 && playing.Any(n => n.Pitch == 40), "seek across bar retains held string");
        playing.Clear();
        m.Resume(16, m.Locate(16), 16, playing.Add);
        Check(playing.Count == 1 && playing[0].String == 2, "seek in loop excludes pre-loop voices");
        var player = new Player(song);
        player.Seek(17);
        player.Play();
        float[] buffer = new float[Player.Rate / 8];
        player.Render(buffer);
        Check(buffer.Any(v => Math.Abs(v) > .001f), "cross-bar seek has sound");
        player.Pause();
        player.Render(buffer);
        Check(buffer.All(v => v == 0), "pause silences all strings");
        player.Configure(new(1, LoopFrom: 1, LoopTo: 1));
        player.Seek(16);
        player.Play();
        player.Render(new float[(int)Math.Ceiling((song.TimeAt(32) - song.TimeAt(16)) * Player.Rate) + 3]);
        player.Render(buffer);
        Check(
            player.State.Step is > 16 and < 18 && buffer.Any(x => Math.Abs(x) > .001f),
            "loop replays early strum"
        );
        player.Configure(new(1, MuteGuitar: true));
        player.Render(buffer);
        Check(buffer.Skip(1600).All(x => x == 0), "mute clears long voices");
        var clone = song.Copy();
        clone.Bars[0].Hits[0].Performance![1].Cents![1] = 144;
        clone.Bars[0].Hits[0].Performance![0].Expression![1] = 12;
        Check(song.Bars[0].Hits[0].Performance![0].Expression![1] == 100, "copy loudness contour");
        Check(song.Bars[0].Hits[0].Performance![1].Cents![1] == 36, "copy pitch envelope");
        foreach (
            var invalid in new PlayedTone[]
            {
                new(1, .5, 1, 56),
                new(1, 0, double.PositiveInfinity, 88),
                new(1, 0, 0, 99),
                new(6, 0, 4, 88),
                new(1, 0, 4, 0),
                new(1, 0, 2, 77, [0, 500]),
                new(1, 0, 2, 77, new short[257]),
                new(1, 0, 2, 77, null, [128, 1]),
                new(1, 0, 2, 77, null, [100]),
                new(1, 0, 2, 77, null, new byte[129]),
            }
        )
        {
            clone.Bars[0].Hits[0].Performance![1] = invalid;
            Throws<InvalidDataException>(clone.Validate, "invalid performance");
        }
        Throws<InvalidDataException>((song with { Sound = (GuitarSound)172 }).Validate, "invalid tone");
        Check(new Score().Sound == GuitarSound.Clean, "default playback is electric");
        var voices = new List<float[]>();
        foreach (var kind in Enum.GetValues<GuitarSound>())
        {
            var instrument = new Player(song with { Sound = kind });
            instrument.Play();
            var snd = new float[Player.Rate / 2];
            instrument.Render(snd);
            Check(
                snd.All(a => float.IsFinite(a) && Math.Abs(a) <= 1) && snd.Any(a => Math.Abs(a) > .03),
                "playable bank " + kind
            );
            Check(voices.All(x => !x.SequenceEqual(snd)), "different bank " + kind);
            voices.Add(snd);
        }
        foreach (var sound in new[] { GuitarSound.Clean, GuitarSound.Overdrive })
        {
            var slow = new Player(song with { Sound = sound }, new(Speed: .25));
            slow.Play();
            slow.Render(new float[8 * Player.Rate]);
            slow.Render(buffer);
            Check(buffer.Any(x => Math.Abs(x) > .003), "quarter speed sustains past sample end " + sound);
            slow.Seek(19);
            slow.Render(buffer);
            Check(buffer.Any(x => Math.Abs(x) > .003), "seek into sustain " + sound);
            slow.Pause();
            slow.Render(buffer);
            Check(buffer.All(x => x == 0), "silence after long sustain " + sound);
            // Isolate each register to ensure a second string cannot mask
            // an early release. Seek beyond several loops, then stop on time.
            foreach (int key in new[] { 40, 49, 59, 64, 73, 80, 88 })
            foreach (bool alternate in new[] { true, false })
            {
                var v = new Instrument.Voice();
                v.Start(key, 1, 6400, 0, sound, alternate, [0, 100, 200, 170], Player.Rate * 17);
                float peak = 0;
                for (int j = 0; j < 6400; j++)
                    peak = Math.Max(peak, Math.Abs(v.Next()));
                Check(peak is > .005f and <= 1, $"long electric sustain {sound} {key} {alternate}");
                Check(v.Next() == 0 && !v.Active, "sustained voice stops at written release");
            }
        }
    }

    static void CorrectHeldNote()
    {
        var song = PerformedScore();
        Tone pitch = new(1, 5);
        var initial = song.Bars[0].Hits[0];
        var duplicate = new Hit(5, 1, [new(2, 10)]);
        song.Bars[0].Set(duplicate, 16);
        var inside = SustainEdit.Plan(song, 0, initial, pitch)!;
        Check(inside.First.Performance![1] == initial.Performance![1], "nested unison keeps original sustain");
        song.Bars[0].Set(duplicate with { Length = 9 }, 16);
        var clipped = SustainEdit.Plan(song, 0, initial, pitch)!;
        Near(clipped.First.Performance![1].Length, 9.76, .001, "merge respects next attack on second string");
        song.Bars[0].Set(duplicate with { Notes = [] }, 16);
        var next = new Hit(8, 2, [pitch, new(3, 4)])
        {
            Performance = [new(1, -.2, 3.1, 76, [0, 90, 0], [90, 100, 30]), new(3, .2, 5, 88)],
        };
        song.Bars[0].Set(next, 16);
        var plan = SustainEdit.Plan(song, 0, initial, pitch)!;
        Near(SustainEdit.Limit(song, 0, initial, 1), 7.56, .001, "same-string early attack limits hold");
        var joined = plan.First.Performance!.Single(p => p.String == 1);
        Near(joined.Length, 10.66, .001, "merge includes the second tail");
        Check(joined.Cents is { Length: >= 2 } && joined.Cents.Max() > 170, "preserve bend during correction");
        Check(joined.Expression is { Length: >= 2 } && joined.Expression[^1] < 60, "preserve final fade");
        Check(
            plan.Second.Notes.SequenceEqual([new Tone(3, 4)]) && plan.Second.Performance!.Single().Length == 5,
            "merge removes only the repeated pitch"
        );
        Check(plan.First.Performance![0] == initial.Performance![0], "sustained bass stays untouched");
        song.Bars[0].Set(plan.Second, 16);
        song.Bars[0].Set(plan.First, 16);
        song.Validate();
        Check(PerformanceMap.Build(song)!.Notes.Count(n => n.String == 1) == 1, "one attack after joining");
        Check(SustainEdit.Plan(song, 0, plan.First, pitch) == null, "do not remove a different pitch");
        var before = song.Bars[0].Hits[^1];
        var after = song.Bars[1].Hits[0];
        Check(SustainEdit.Plan(song, 0, before, before.Notes[0]) == null, "different second fret cannot merge");
        song.Bars[1].Set(after with { Notes = before.Notes }, 16);
        var across = SustainEdit.Plan(song, 0, before, before.Notes[0])!;
        Check(across.OtherBar == 1 && across.Second.Notes.Length == 0, "join across a tempo change");
        song.Bars[1].Set(across.Second, 16);
        song.Bars[0].Set(across.First, 16);
        song.Validate();
        Near(
            PerformanceMap.Build(song)!.Notes.Last(n => n.String == 2).End,
            33.68,
            .001,
            "sounding end after correction"
        );
    }

    static void ElectricRoundTrip()
    {
        var source = PerformedScore();
        foreach (var ext in new[] { ".fret", ".mid" })
        {
            var song = ScoreFiles.Read(Write(source, ext)).Single().Score;
            Check(song.Sound == source.Sound && song.Bars.Count == 3, "tone and tail " + ext);
            var a = PerformanceMap.Build(source)!.Notes;
            var b = PerformanceMap.Build(song)!.Notes;
            Check(a.Length == b.Length && b.Length == source.Count, "one MIDI guitar " + ext);
            for (int i = 0; i < a.Length; i++)
            {
                Check(
                    a[i].String == b[i].String && a[i].Pitch == b[i].Pitch && a[i].Velocity == b[i].Velocity,
                    "string and attack " + ext
                );
                Near(a[i].Start, b[i].Start, .005, "performed offset " + ext);
                Near(a[i].End, b[i].End, .005, "performed end " + ext);
                Near(a[i].Seconds, b[i].Seconds, .002, "performed time " + ext);
                Check((a[i].Cents ?? []).SequenceEqual(b[i].Cents ?? []), "independent pitch " + ext);
                Check((a[i].Expression ?? []).SequenceEqual(b[i].Expression ?? []), "independent dynamics " + ext);
            }
        }
        var early = PerformedScore();
        early.Bars[0].Hits[1].Performance![0] = new(2, -.49, 5.49, 91);
        var rounded = PerformanceMap.Build(ScoreFiles.Read(Write(early, ".mid")).Single().Score)!;
        Near(rounded.Notes.Single(n => n.Written == 4).End, 9, 1e-6, "MIDI note-off independent of attack clamp");
        var xml = XDocument.Load(Write(source, ".musicxml"));
        Check(xml.Descendants("midi-program").Single().Value == "30", "XML overdrive");
        Check(xml.Descendants("bend-alter").Any(x => x.Value == "2"), "XML bend");
        var imported = ScoreFiles.Read(Write(source, ".musicxml")).Single().Score;
        Check(imported.Sound == source.Sound && imported.Count == source.Count, "XML ties are not new attacks");
        var held = PerformanceMap.Build(imported)!.Notes;
        Near(held.Single(x => x.String == 6).End, 23, 1e-6, "MusicXML independent bass across bars");
        Near(held.Single(x => x.String == 1).Start, .24, 1e-6, "MusicXML upper voice has its own attack");
        Near(held.Single(x => x.String == 1).End, 8.24, 1e-6, "MusicXML upper voice has its own release");
        Near(held.Single(x => x.Written == 4).Start, 3.8, 1e-6, "MusicXML negative attack");
        Near(held.Single(x => x.Written == 10).End, 15.68, 1e-6, "MusicXML early release on refret");
        Check(
            xml.Descendants("note")
                .All(n =>
                    n.Elements("tie")
                        .All(t =>
                            n.Attribute((string?)t.Attribute("type") == "start" ? "release" : "attack") == null
                        )
                ),
            "only outer ends of MusicXML ties carry attack and release"
        );
        var info = new AnalysisResult(
            [new(0, .2, 40, 1), new(1.88, 1.75, 64, .9) { Cents = [0, 70, 177, 210] }],
            120,
            3.7
        )
        {
            Separation = new(null, false, [], null, true),
        };
        var s = info.Arrange("跨小节", 120, 4, 4)[0].Score;
        Check(s.Bars.Count == 2 && s.Count == 2, "held ending does not create another written attack");
        Check(s.Bars[0].Hits.Last().Notes[0].Fret > 0, "prefer a fretted string for a bend");
        Near(PerformanceMap.Build(s)!.Notes.Last().Seconds, 1.75, .001, "final sustain");
        var staff = WrittenPart.Engrave(s, PerformanceMap.Build(s));
        Check(staff.All(bar => bar.Sum(h => h.Length) == s.BarSize), "engraved time across bars");
        Check(staff[0].Last().TieOut && staff[1][0].TieIn && !staff[1][0].Rest, "held note across line break");
        Check(staff.SelectMany(b => b).Count(h => !h.Rest && !h.TieIn) == 2, "one TAB digit per attack");
    }
}
