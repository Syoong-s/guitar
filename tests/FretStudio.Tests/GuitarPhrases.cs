using System.Text.Json;
using System.Xml.Linq;
using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Formats;
using FretStudio.Music;

static partial class Program
{
    // Exercise the same classifier as TAB and the board after saving and
    // reopening a score. No audio, model or UI is needed for this step.
    static int ReportGestures(string path)
    {
        var song = Files.ReadScore(path);
        var map = PerformanceMap.Build(song) ?? throw new InvalidDataException("需要含分弦演奏时间的弦页谱。");
        var guides = map.Guides;
        Console.WriteLine(
            JsonSerializer.Serialize(
                map.Notes.Select(
                    (n, i) =>
                        new
                        {
                            at = song.TimeAt(n.Start),
                            pitch = n.Pitch,
                            line = n.String,
                            action = guides[i]?.Action.ToString(),
                            amount = guides[i]?.Amount,
                            mark = guides[i]?.Mark,
                        }
                )
            )
        );
        return 0;
    }

    static void ConnectedFrets()
    {
        static List<Detection> Read(
            int delta,
            double ramp = .014,
            bool mute = false,
            bool reset = false,
            int pitch = 66
        )
        {
            var clip = SoundingString(
                t => pitch + delta * Math.Clamp(.5 + (t - .52) / ramp, 0, 1),
                t => mute && Math.Abs(t - .52) <= .004 ? 0 : 1
            );
            List<Detection> detections =
            [
                new(.20, .34, pitch, .9),
                new(.52, .46, pitch + delta, .8) { PhaseReset = reset },
                new(1.1, .13, pitch + 1, .89),
            ];
            Legato.Join(detections, clip, default);
            return detections;
        }
        foreach (int delta in new[] { -2, 2 })
        {
            var result = Read(delta);
            Check(
                result.Count == 2
                    && result[1].Time == 1.1
                    && result[0].Slide
                    && StringGesture.LegatoStep(result[0].Cents, result[0].Duration) == delta,
                "continuous change of fret"
            );
            Near(result[0].Time + result[0].Duration, .98, 1e-8, "preserve the end of a legato note");
            Check(Read(delta, mute: true).Count == 3, "preserve the pick after a short stop");
            Check(Read(delta, reset: true).Count == 3, "preserve a confirmed phase reset");
            Check(Read(delta, .145).Count == 3, "do not relabel a smooth slide as an abrupt switch");
        }
        Check(
            Read(4).Count == 3 && Read(0).Count == 3,
            "no automatic link across four frets or between repeated picks"
        );
        Check(Read(2, pitch: 47).Count >= 2 && Read(-1, pitch: 88).Count >= 2, "low and high pitch limits");
        static List<Detection> Mixed(bool unison, double duration = .34)
        {
            var clip = SoundingString(t => 66 + 2 * Math.Clamp(.5 + (t - .52) / .014, 0, 1));
            List<Detection> lead = [new(.20, .34, 66, .9), new(.52, .46, 68, .8)];
            List<Detection> mix =
            [
                new(.20, duration, 66, .9) { Foreground = true },
                new(.38, .37, 50, .87),
                new(.52, .46, 68, .8) { Foreground = true },
            ];
            Legato.Join(lead, clip, default, new Legato.Arrangement(mix, unison ? [new(.52, .42, 68, .86)] : []));
            return mix;
        }
        Check(Mixed(false) is [{ Slide: true }, { Pitch: 50 }], "keep lead gesture and accompaniment");
        Check(Mixed(true).Count == 3, "retain a doubled attack in the single-player arrangement");
        Check(Mixed(false, .12).Count == 3, "do not join across a rest in the arrangement");

        var crossing = SoundingString(t => 66 + 2 * Math.Clamp(.5 + (t - .52) / .014, 0, 1));
        var ringing = new Detection(.20, .44, 66, .93) { Pan = -38, Foreground = true };
        var arrival = new Detection(.52, .46, 68, .89) { Pan = -40, Foreground = true };
        var traced = ringing with
        {
            Duration = .78,
            Cents = [.. new short[16], 100, .. Enumerable.Repeat((short)200, 23)],
        };
        bool Joins(Detection a, Detection b, GuitarPreview? clip = null)
        {
            List<Detection> lead = [a, b];
            List<Detection> mix = [a, b];
            Legato.Join(lead, clip ?? crossing, default, new Legato.Arrangement(mix, []));
            return lead.Count == 1
                && mix.Count == 1
                && StringGesture.LegatoStep(lead[0].Cents, lead[0].Duration) == 2;
        }
        Check(Joins(ringing, arrival), "one vibrating string across overlapping detector windows");
        Check(Joins(traced, arrival), "same landing observed in pitch and onset networks");
        Check(!Joins(traced, arrival with { Pan = 37 }), "separate guitar at a hammer-on landing");
        Check(!Joins(traced, arrival with { IndependentFundamental = true }), "independent note at landing");
        Check(!Joins(traced, arrival with { Repeated = true }), "intentional repick at landing");
        Check(!Joins(traced, arrival with { PhaseReset = true }), "new excitation at landing");
        Check(!Joins(traced, arrival with { Duration = .23 }), "shorter note with its own release");
        Check(!Joins(ringing with { Duration = .76 }, arrival), "overlap alone cannot prove a handoff");
        var two = SoundingString(
            t => 66 + 2 * Math.Clamp(.5 + (t - .52) / .014, 0, 1),
            extra: t => .85 * Math.Sin(Math.Tau * Guitar.Hertz(66) * t)
        );
        Check(!Joins(ringing, arrival, two), "another string sustains the original pitch");

        // A pull-off from 10 to 8 jumps directly past fret 9. A second
        // string at 14 becomes unreachable the instant we release 10.
        short[] step = [.. new short[9], -200, -200, -200, -200, -200, -200, -200, -200];
        PlayedTone[] pulled = [new(3, 0, 4, 103) { Slide = step }];
        PlayedTone[] high = [new(2, 0, 3, 32)];
        var score = new Score
        {
            Bpm = 150,
            Bars =
            [
                new()
                {
                    Hits =
                    [
                        new(0, 1, [new(3, 10)]) { Performance = pulled },
                        new(1, 3, [new(2, 14)]) { Performance = high },
                    ],
                },
            ],
        };
        HeldStrings.Apply(score, [0, 1.6], default);
        score.Validate();
        Near(high[0].Length, 1.125, .002, "stop a conflicting held note at exact pull-off time");
        var held = new Detection(.2, .4, 65, .96)
        {
            Cents = step,
            Velocity = 82,
            Pan = -51,
        };
        var soft = new Detection(.404, .19, 63, .69) { Velocity = 16, Pan = -35 };
        bool Shadow(Detection n) => Legato.DoublesLanding([held, n], 1);
        Check(Shadow(soft), "ignore a second detection of the landing");
        Check(!Shadow(soft with { PhaseReset = true }), "preserve an independent attack on the same pitch");
        Check(!Shadow(soft with { Pan = 51 }), "keep the other guitar on a wide stereo pair");
        Check(!Shadow(soft with { Duration = .5 }), "retain a unison with an independent tail");
        Check(!Shadow(soft with { Time = .31 }), "retain a weak note heard before the change of fret");
        Check(!Shadow(soft with { IndependentFundamental = true }), "retain a separate fundamental");
    }

    static void PairedSeparation()
    {
        const int size = HybridBlock.Length;
        var block = new HybridBlock();
        var pass = new SeparationPass();
        for (int i = 0; i < size; i++)
        {
            block.Mix[i] = i % 997 / 2048f;
            block.Mix[size + i] = -(i % 491 / 1024f);
        }
        float[] input = [.. block.Mix];
        input.CopyTo(block.Wave, 0);
        int views = 0;
        pass.Combine(
            block,
            size,
            (b, _) =>
            {
                int offset = Array.FindIndex(b.Mix, x => x != 0) - 1;
                Check(offset > 0 && offset < size / 8, "decorrelated second view");
                Check(
                    b.Mix[offset + 5] == input[size + 5] && b.Mix[size + offset + 5] == input[5],
                    "shifted stereo input"
                );
                views++;
                b.Mix.CopyTo(b.Wave, 0);
                for (int i = 0; i < 2 * size; i++)
                    b.Wave[i] *= 3;
            },
            default
        );
        Check(views == 1 && block.Mix.AsSpan().SequenceEqual(input), "original input after the second view");
        Near(block.Wave[1984], 2 * input[1984], 1e-7, "aligned left stem");
        Near(block.Wave[size + 1012], 2 * input[size + 1012], 1e-7, "aligned right stem");
        Near(block.Wave[size - 1], input[size - 1], 1e-7, "unseen tail preserved");
        Throws<OperationCanceledException>(
            () => pass.Combine(block, size, (_, _) => throw new OperationCanceledException(), default),
            "cancel second view"
        );
        Check(block.Mix.AsSpan().SequenceEqual(input), "restore input after exception");
        pass.Combine(block, size, (b, _) => Array.Clear(b.Wave), default);
        Check(block.Wave.AsSpan().IndexOfAnyExcept(0f) < 0, "DI fallback clears both passes");
        pass.Combine(block, size, (_, _) => throw new Exception("silent bank re-entered"), default);
        Throws<OperationCanceledException>(
            () => pass.Combine(block, 0, (_, _) => { }, new(true)),
            "cancel silent input"
        );
    }

    static void PitchGestures()
    {
        short[] rise = [0, 0, 5, 24, 50, 89, 130, 167, 202, 205, 195, 200];
        short[] returning = [.. rise, 176, 122, 65, 30, 5, 0];
        short[] hammer = [0, 0, 0, 0, 5, 198, 200, 196, 202, 199, 200];
        short[] pull = Array.ConvertAll(hammer, v => (short)-v);
        short[] arm = [0, 0, -18, -48, -87, -115, -122, -119, -111, -83, -49, -24, -9, 0, 0];
        StringGesture? Read(short[] path, bool slide = false) => StringGesture.Read(path, slide, 7, .28);
        Check(
            Read(rise) is { Action: StringAction.Bend, Amount: 200, Target: 7, Mark: "↑2" },
            "push stays on starting fret"
        );
        Check(Read(returning) is { Action: StringAction.Bend, Mark: "↑2↓" }, "return indicated");
        short[] sustained =
        [
            0,
            10,
            51,
            110,
            168,
            196,
            207,
            228,
            214,
            204,
            195,
            202,
            218,
            226,
            202,
            194,
            181,
            129,
            75,
            22,
            3,
            1,
            0,
            1,
            4,
            78,
        ];
        Check(
            StringGesture.Read(sustained, false, 8, .54) is { Mark: "↑2↓" } && sustained.Max() == 228,
            "held pitch center and return survive vibrato and damping noise"
        );
        short[] micro = [0, 1, 0, 0, 10, 22, 37, 50, 54, 53, 50, 54, 51, 48, 36, 16, 10, 4, 2, 0, 0, 0];
        Check(StringGesture.Read(micro, false, 9, .42) is { Mark: "↑0.5↓" }, "quarter bend and release");
        Check(
            StringGesture.Read([0, 6, 55, 102, 138, 146, 150, 149, 157, 156, 155, 150, 145], false, 8, .50)
                is { Mark: "↑1.5" },
            "a held three-quarter bend stays between semitones"
        );
        Check(
            Read([200, 200, 200, 160, 100, 45, 0, 0]) is { Action: StringAction.PreBend, Target: 7 },
            "pre-bent attack"
        );
        Check(
            Read([0, 2, 5, 15, 28, 40, 50, 50, 50, 48]) is { Amount: 50, Action: StringAction.Bend },
            "held quarter bend"
        );
        Check(Read([20, 26, 39, 36, 55, 51, 48, 49]) == null, "tuning offset is not a bend");
        Check(Read(rise, true) is { Action: StringAction.Slide, Target: 9 }, "continuous slide travels");
        static bool LateFall(params short[] ending)
        {
            short[] curve = [.. new short[66], -14, -51, -88, -126, -165, .. ending];
            var detected = new Detection(.1, .01 * (curve.Length - 1), 64, .95) { Cents = curve };
            bool slide = false;
            var note = StringSlide.Release([detected], 0, ref slide);
            return slide && note.Pitch == 64 && note.Cents == curve;
        }
        Check(LateFall(-192, -202, -205, -200, -196, -183, -161, -112, -79), "ignore damper after slide landing");
        short[] oneFret = [.. new short[66], -14, -51, -86, -98, -99, -102, -103, -96, -78, -55];
        bool moved = false;
        StringSlide.Release([new(.1, .75, 64, .95) { Cents = oneFret }], 0, ref moved);
        Check(moved, "ignore a short rebound after a settled semitone descent");
        Check(!LateFall(-186, -203, -190, -144, -112, -93), "do not extrapolate a brief low point");
        Check(!LateFall(-192, -200, -204, -199, -196, -164, -112, -98, -76, -79), "keep a longer return");
        Check(
            Read(returning, true) is { Action: StringAction.Slide, Mark: "↗9↘", Route.Frets: "7 → 9 → 7" },
            "same-string slide back"
        );
        short[] both = [0, -30, -89, -194, -201, -180, -85, -20, 109, 190, 287, 302, 199, 88, 12];
        Check(
            Read(both, true)
                is { Action: StringAction.Slide, Target: 5, Route.Across: 10, Route.Frets: "7 → 5 → 10 → 7" },
            "slide past the starting fret"
        );
        Check(Read(hammer, true) is { Action: StringAction.HammerOn, Target: 9 }, "hammer has two stable frets");
        Check(Read(pull, true) is { Action: StringAction.PullOff, Target: 5 }, "pull-off destination");
        short[] descent =
        [
            .. new short[12],
            -5,
            -12,
            -25,
            -44,
            -62,
            -78,
            -91,
            -97,
            -100,
            -98,
            -99,
            -99,
            -99,
            -99,
            -99,
            -99,
            -99,
        ];
        Check(
            Read(descent, true) is { Action: StringAction.Slide, Target: 6 },
            "a short smooth semitone is a slide"
        );
        short[] snap = [.. new short[12], -7, -22, -65, -93, .. Enumerable.Repeat((short)-100, 13)];
        Check(
            Read(snap, true) is { Action: StringAction.PullOff, Target: 6 },
            "an abrupt semitone can be a pull-off"
        );
        Check(
            Read(hammer, true)!.Travel(85) == 0 && Read(hammer, true)!.Travel(110) == 2,
            "hammer has no intermediate touch"
        );
        Check(
            Read(pull, true)!.Travel(-82) == 0 && Read(pull, true)!.Travel(-105) == -2,
            "pull releases directly to the lower fret"
        );
        Near(Read(rise, true)!.Travel(135), 1.35, 1e-6, "slide follows fractional motion");
        Check(StringGesture.LegatoStep(hammer, 1) == 0, "sparse points do not imply a legato jump");
        Check(Read([1, -25, 31, -26, 30, -25, 24, -23, -2]) is { Action: StringAction.Vibrato }, "vibrato");
        var cycle = new short[85];
        for (int i = 0; i < cycle.Length; i++)
            cycle[i] = (short)Math.Round(30 - 30 * Math.Cos(i * Math.Tau / 30));
        foreach (double duration in new[] { .83950, .84, .84005 })
            Check(
                StringGesture.Read(cycle, false, 7, duration) is { Action: StringAction.Vibrato },
                "rounding the MIDI tick preserves a 300 ms vibrato"
            );
        Check(
            StringGesture.Read(cycle, false, 7, 1.12)?.Action != StringAction.Vibrato,
            "slow pitch changes do not qualify as vibrato"
        );
        Check(
            StringGesture.Read(arm, false, 6, .3, true) is { Action: StringAction.TremoloBar, Target: 6 },
            "arm leaves frets intact"
        );
        Near(StringGesture.Sample([0, 100, 200], .75), 150, 1e-6, "interpolated displacement");
        var score = new Score
        {
            Bpm = 120,
            Bars =
            [
                new Bar
                {
                    Hits =
                    [
                        new Hit(0, 4, [new(2, 7)]) { Performance = [new(2, 0, 4, 96, returning)] },
                        new Hit(6, 4, [new(3, 6)])
                        {
                            Performance = [new PlayedTone(3, 0, 4, 82, arm) { TremoloBar = true }],
                        },
                    ],
                },
            ],
        };
        score.Validate();
        string file = Path.Combine(root, "movements.fret");
        Files.Save(file, score);
        var reloaded = Files.ReadScore(file);
        var window = PerformanceWindow.Create(reloaded)!;
        Check(window.UpdateGrip(new(), 2, 1) && window.Guide(2)?.Action == StringAction.Bend, "active neck guide");
        Check(window.Displacement(2, 2) > 185 && window.Grip[0].Fret == 7, "no horizontal fake bend");
        Check(
            window.UpdateGrip(new(), 7.8, 1) && window.Guide(3)?.Action == StringAction.TremoloBar,
            "arm round trip"
        );
        Check(window.Guide(2) == null && window.Displacement(3, 7.8) < -110, "expired guide removed");
        Check(window.UpdateGrip(new(), 13, 1) && window.Guide(3) == null, "rest clears neck");
        short[] vibrato = [0, 30, -27, 31, -26, 33, -28, 0];
        short[] small = [0, 2, 5, 15, 28, 40, 50, 50, 50, 48];
        score.Bars.Add(
            new Bar
            {
                Hits =
                [
                    new Hit(0, 3, [new(3, 8)]) { Performance = [new(3, 0, 3, 80, vibrato)] },
                    new Hit(4, 3, [new(2, 9)]) { Performance = [new(2, 0, 3, 76, small)] },
                    new Hit(8, 2, [new(1, 5)]) { Performance = [new PlayedTone(1, 0, 2, 81) { Slide = hammer }] },
                    new Hit(11, 2, [new(1, 7)]) { Performance = [new PlayedTone(1, 0, 2, 78) { Slide = pull }] },
                ],
            }
        );
        score.Validate();
        var midi = PerformanceMap.Build(ScoreFiles.Read(Write(score, ".mid")).Single().Score)!;
        Check(
            midi.Guides[1]?.Action == StringAction.TremoloBar && midi.Notes.Count(n => n.TremoloBar) == 1,
            "MIDI bridge motion belongs only to the marked attack"
        );
        Check(
            midi.Guides.Select(g => g?.Mark)
                .SequenceEqual(PerformanceMap.Build(score)!.Guides.Select(g => g?.Mark)),
            "MIDI keeps bend, bridge, vibrato and legato instructions separate"
        );
        var path = Write(score, ".musicxml");
        var doc = XDocument.Load(path);
        var labels = doc.Descendants("other-technical").Select(x => x.Value).ToArray();
        Check(labels.Contains("tremolo bar") && labels.Contains("vibrato"), "mark arm and vibrato in MusicXML");
        Check(
            labels.Any(s => s.StartsWith("hammer-on")) && labels.Any(s => s.StartsWith("pull-off")),
            "label legato"
        );
        Check(doc.Descendants("bend-alter").Any(e => (double)e == .5), "export quarter bend");
        var map = PerformanceMap.Build(ScoreFiles.Read(path).Single().Score)!;
        Check(
            map.Notes.Length == 6 && map.Notes[1].TremoloBar && map.Notes[1].Cents!.SequenceEqual(arm),
            "arm curve round trip"
        );
        Check(
            map.Notes[2].Cents!.SequenceEqual(vibrato) && map.Guides[2]?.Action == StringAction.Vibrato,
            "vibrato round trip"
        );
        Check(map.Notes[3].Cents!.SequenceEqual(small) && map.Guides[3]?.Mark == "↑0.5", "quarter bend round trip");
        Check(map.Notes[0].Cents!.SequenceEqual(returning), "continuous bend return under the written intervals");
        Check(
            map.Guides[4]?.Action == StringAction.HammerOn && map.Guides[5]?.Action == StringAction.PullOff,
            "legato round trip"
        );
        var quarter = doc.Descendants("bend-alter").Single(e => (double)e == .5);
        quarter.Value = "1";
        doc.Save(path);
        map = PerformanceMap.Build(ScoreFiles.Read(path).Single().Score)!;
        Check(map.Notes[3].Cents?.Max() == 100, "a written bend edit supersedes the original performance");
        quarter.Parent!.Remove();
        doc.Save(path);
        map = PerformanceMap.Build(ScoreFiles.Read(path).Single().Score)!;
        Check(map.Notes[3].Cents == null, "a deleted bend stays deleted");
        foreach (var item in doc.Descendants("other-play"))
            item.Value = (string?)item.Attribute("type") == WrittenBends.ArmType ? "0 -850 0" : "bad";
        doc.Save(path);
        map = PerformanceMap.Build(ScoreFiles.Read(path).Single().Score)!;
        Check(map.Notes.All(n => !n.TremoloBar && !n.Slide), "ignore invalid technique curves");
        Check(
            StringGesture.NeedsFinger(small, .28) && !StringGesture.NeedsFinger(vibrato, .28),
            "reserve a finger for quarter bends only"
        );
        var detected = new Detection(.1, .28, 64, .9) { Velocity = 94, Cents = small };
        var analysis = new AnalysisResult([detected], 120, .9)
        {
            Separation = new(new GuitarPreview(), true, [], null, Expressive: true, CheckedParts: true),
        };
        var tone = analysis.Arrange("test", 120, 4, 4)[0].Score.Bars[0].Hits.Single().Notes.Single();
        Check(tone.Fret > 0 && tone.Pitch() == 64, "quarter bend cannot use an open string");
        var lowest = analysis with { Detections = [detected with { Pitch = Guitar.Open[6] }] };
        var bass = PerformanceMap.Build(lowest.Arrange("test", 120, 4, 4)[0].Score)!;
        Check(
            bass.Notes[0].String == 6 && bass.Guides[0] == null && bass.Notes[0].Cents!.Max() < 40,
            "open low E cannot require a quarter bend"
        );
        Check(
            small[^1] == 48 && StringGesture.Read(small, false, 0, .28) == null,
            "preserve raw contour and suppress open bend cue"
        );
        Check(
            StringGesture.Read(hammer, false, 0, .28)?.Action == StringAction.HammerOn,
            "a legato change can start on the open string"
        );
    }

    static void CommonDip()
    {
        short[] path = [0, 0, -14, -44, -89, -104, -128, -143, -150, -149, -137, -111, -90, -70, -30, -15, 0, 0];
        Detection Play(int pitch) => new(.12, .36, pitch, .9) { Cents = path };
        var triad = new List<Detection> { Play(55), Play(59), Play(62) };
        Check(TremoloBar.Identify(triad, default)?.SetEquals([0, 1, 2]) == true, "coherent dip");
        Check(
            TremoloBar.Identify([Play(55), Play(67), Play(79)], default) == null,
            "octave aliases cannot move a bridge"
        );
        Check(TremoloBar.Identify([Play(55), Play(59)], default) == null, "ambiguous double stop");
        Check(
            TremoloBar.Identify([Play(55), Play(59), Play(62) with { Time = .212 }], default) == null,
            "independent entrances"
        );
        Check(
            TremoloBar.Identify(
                [Play(55), Play(59), Play(62) with { Cents = [.. path[..^4], -100, -110, -118, -120] }],
                default
            ) == null,
            "no return"
        );
        var analysis = new AnalysisResult(triad, 120, 1)
        {
            Separation = new(new GuitarPreview(), true, [], null, Expressive: true, CheckedParts: true),
        };
        Score score = analysis.Arrange("common", 120, 4, 4)[0].Score;
        score.Validate();
        var hit = score.Bars[0].Hits[0];
        Check(
            hit.Notes.Length == 3 && hit.Performance!.All(n => n.TremoloBar && n.Slide == null),
            "one arm supports three fretted strings"
        );
        Check(hit.Notes.Select(n => n.Pitch()).Order().SequenceEqual([55, 59, 62]), "no pre-bend rebasing");
    }

    static PartMap StageFor(Func<int, int, PartHead, bool> active)
    {
        var map = new PartMap(PickupFeatures.Valid, false);
        map.Append(0, EvidenceGrid(PartMap.Heads, (t, p, h) => active(t, p, (PartHead)h) ? 5 : -6), []);
        return map;
    }

    static void SustainedDuet()
    {
        // The same three attacks are heard in both networks. The isolated
        // guitar loses only a quiet tail. A solo, a chord with ambiguous
        // roles or two non-overlapping players must not open the return.
        PartMap View(bool isolated, bool solo = false, bool ambiguous = false, bool successive = false) =>
            StageFor(
                (t, p, h) =>
                {
                    bool high = p == 67 && (!successive || t < 56);
                    bool low = p == 52 && !solo && (!successive || t >= 56);
                    if (!high && !low)
                        return false;
                    return h switch
                    {
                        PartHead.Sound => !(isolated && high && t is >= 30 and < 50),
                        PartHead.LeadSound => high || ambiguous,
                        PartHead.RhythmSound => low || ambiguous,
                        PartHead.Attack => t is 4 or 16 or 26,
                        _ => false,
                    };
                }
            );
        var stage = View(false);
        var mask = new float[stage.Frames * 2];
        void Blend(PartMap full, PartMap? isolated)
        {
            Array.Clear(mask);
            EffectBlend.Extend(mask, new(full, isolated), default);
        }
        Blend(stage, View(true));
        Check(mask[76] > .9f && mask[^1] == 0, "recover the sustained duet within an active phrase");
        Blend(stage, stage);
        Check(mask.All(v => v == 0), "an intact tail needs no effects");
        Blend(View(false, solo: true), View(true, solo: true));
        Check(mask.All(v => v == 0), "solo cannot open the duet return");
        Blend(View(false, ambiguous: true), View(true, ambiguous: true));
        Check(mask.All(v => v == 0), "uncertain roles cannot open the duet return");
        Blend(View(false, successive: true), View(true, successive: true));
        Check(mask.All(v => v == 0), "players must actually overlap");
        Blend(stage, null);
        Check(mask.All(v => v == 0), "missing comparison cannot trigger recovery");
        Throws<OperationCanceledException>(
            () => EffectBlend.Extend(mask, new(stage, stage), new(true)),
            "cancel recovery"
        );
    }

    static void SoftChordVoice()
    {
        const int start = 20,
            pitch = 64;
        var stage = StageFor(
            (t, p, h) =>
                h switch
                {
                    PartHead.Attack or PartHead.Rhythm => t == start && p is 48 or 52 or 55 or 64,
                    PartHead.Sound or PartHead.RhythmSound => t is >= start and < 35 && p == pitch,
                    _ => false,
                }
        );
        var votes = new PartSupport(PickupFeatures.Valid);
        var logits = EvidenceGrid(PartSupport.Outputs, (_, _, _) => -6);
        Array.Fill(logits, 5, 10 * PartSupport.Plane, PartSupport.Plane);
        votes.Append(0, logits);
        var recovery = EvidencePicks(
            (t, p, h) => p == pitch && t is >= start and < 35 && h == PluckMap.Ring ? 5 : -6
        );
        var evidence = new PartEvidence(stage, stage) { Recovery = recovery, Support = votes };
        var field = EvidenceTrack(
            (t, p, h) =>
                p == pitch && (h == PitchField.Attack && t == start || t is >= start and < 35 && h is 1 or 7)
                    ? 5
                    : -6
        );
        Detection String(int p) => new(.4, .3, p, .92) { Velocity = 80 };
        List<Detection> Hear(bool ringing = false, bool doubled = false, int bass = 48, bool cancel = false)
        {
            var signal = new PartialSpectrum(
                SoundingString(_ => pitch, t => t < .4 && !ringing || t >= .70 ? 0 : .2),
                default
            );
            var review = new StringReview(signal, field);
            List<Detection> chord = [String(bass), String(55)];
            review.QuietStrings(chord, doubled ? [String(pitch)] : [], evidence, new(signal, field), new(cancel));
            return chord;
        }
        var fresh = Hear();
        Check(
            fresh.Count == 3 && fresh[^1] is { Pitch: pitch, Restored: true },
            "restore a separately picked quiet chord voice"
        );
        Check(Hear(true).Count == 2, "never split a sustained string on a strum alone");
        Check(Hear(doubled: true).Count == 2, "do not copy the lead onto a chord");
        Check(Hear(bass: 52).Count == 2, "reject a potential octave alias");
        Throws<OperationCanceledException>(() => Hear(cancel: true), "cancel soft voice review");
    }

    static void LeadRetakes()
    {
        var stage = StageFor((t, p, _) => t == 35 && p == 65);
        var parts = new PartEvidence(stage, null);
        Detection first = new(.12, .93, 65, .9)
        {
            Velocity = 95,
            Cents = [0, 55, 120, 190, 120, 30, 0, 0, 0, 0, 0, 0],
        };
        Detection next = new(.70, .37, 65, .9) { Velocity = 97 };
        List<Detection> lead = [first, next];
        StringReview.LeadRepicks(lead, parts, default);
        Near(lead[0].Duration, .58, 1e-6, "new pluck releases earlier pitch");
        Check(lead[0].Cents is { Length: 8 } && lead[0].Cents!.Max() == 190, "crop without flattening bend");
        Check(lead[1] == next, "keep fresh attack");
        lead = [first, next with { IndependentFundamental = true }];
        StringReview.LeadRepicks(lead, parts, default);
        Check(lead[0] == first, "do not cut a verified unison");
        lead = [first, next with { Cents = [0, 35, 70, 115, 130, 130, 132] }];
        StringReview.LeadRepicks(lead, parts, default);
        Check(lead[0] == first, "do not cut independent movement");
        var moving = first with { Cents = [0, 44, 115, 121, 118, 119, 117, 123, 120, 122, 120, 119, 120, 120] };
        var shortTake = moving with { Duration = .56 };
        List<Detection> reduced = [shortTake];
        StringReview.PreserveLead(reduced, [moving], default);
        Check(
            reduced[0].Duration == moving.Duration && reduced[0].Foreground,
            "two agreeing tracks retain a lead sustain"
        );
        reduced = [shortTake, next];
        StringReview.PreserveLead(reduced, [moving], default);
        Check(
            reduced[0].Duration == shortTake.Duration && reduced[0].Foreground,
            "a later attack bounds the sustain"
        );
        reduced = [shortTake];
        StringReview.PreserveLead(reduced, [moving with { Cents = [0, -78, -109, -128, -115, -110] }], default);
        Check(reduced[0] == shortTake, "an opposing bend cannot take over the reduction");
        var sustained = SoundingString(t =>
            t < .26 ? 65
            : t < .49 ? 65 + 2 * (t - .26) / .23
            : 67
        );
        var line = StringRidges.Trace(new(sustained, default), default);
        Check(
            Math.Abs(line[8] - 6500) <= 22 && Math.Abs(line[32] - 6700) <= 22,
            "track same-string pitch in stereo opposition"
        );
        Check(line[19] is > 6550 and < 6660, "track intermediate pitch");
        Throws<OperationCanceledException>(
            () => StringRidges.Trace(new(sustained, default), new(true)),
            "cancel pitch path"
        );
        var silence = new GuitarPreview();
        silence.Append(new short[4410], new short[4410]);
        Check(SoloLine.Find(parts, new(silence, default), null, default) == null, "no solo in silence");
        Check(
            !SoloLine.OverChords(parts, [first, next], () => throw new Exception("unexpected FFT"), default),
            "no spectral pass for two isolated picks"
        );
    }

    static void StereoIntervals()
    {
        const int count = 11,
            spacing = 8,
            frames = PickupFeatures.Valid;
        int[] pitches = [71, 76, 69, 77, 70, 73, 77, 74, 71, 75, 69];
        (PartEvidence Evidence, List<Detection> Hits) Input(
            float first,
            float second,
            bool fixedPitch = false,
            bool alternate = false
        )
        {
            var events = new List<Detection>();
            var bank = new float[4 * PickupFeatures.Frames * PickupFeatures.Bins];
            Array.Fill(bank, -1f);
            var starts = new HashSet<(int, int)>();
            void Add(int t, int p, float position)
            {
                starts.Add((t, p));
                events.Add(new(t / 50d, .12, p, .94));
                for (int j = 1; j <= 5; j++)
                {
                    int offset = (PickupFeatures.Context + t + j) * PickupFeatures.Bins + (p - 28) * 3;
                    bank[offset] = 1;
                    bank[offset + 2 * PickupFeatures.Frames * PickupFeatures.Bins] = position;
                }
            }
            for (int i = 0; i < count; i++)
            {
                int t = 4 + spacing * i,
                    pitch = fixedPitch ? 73 : pitches[i];
                bool reverse = alternate && (i & 1) == 1;
                Add(t, pitch, reverse ? second : first);
                if (i != 5)
                    Add(t, pitch - 4, reverse ? first : second);
            }
            var stage = StageFor(
                (t, p, h) =>
                    h switch
                    {
                        PartHead.Attack => starts.Contains((t, p)),
                        PartHead.Sound => starts.Contains((t - 2, p)),
                        _ => false,
                    }
            );
            var pan = new PartPan(frames);
            pan.Append(0, stage, bank);
            return (new PartEvidence(stage, stage) { Pan = pan }, events);
        }
        foreach (int sign in new[] { 1, -1 })
        {
            var (parts, hits) = Input(.25f * sign, -.28f * sign);
            var pan = parts.Pan!;
            Check(pan.FindIntervals(hits, parts, default), "separated parallel attacks");
            Check(
                pan.Player(20, pitches[2]) == 1 && pan.Player(20, pitches[2] - 4) == -1,
                "stereo image does not name a role"
            );
            Check(
                pan.Player(44, pitches[5]) == 1 && pan.Player(44, pitches[5] - 4) == 0,
                "silent partner remains silent"
            );
            var stage = new StageDirection(frames);
            stage.Align(pan.Intervals);
            Check(stage.Separates(50) && Math.Sign(stage.Focus(50).Lead) == sign, "orient the projection");
            Detection clear = new(.4, .22, pitches[2] - 4, .91) { Velocity = 97 };
            var shadow = clear with { Velocity = 12, Time = .41 };
            var previous = clear with { Time = .15 };
            List<Detection> voice = [previous, shadow];
            List<Detection> second = [clear];
            pan.RemoveEchoes(voice, second, default);
            Check(
                voice.SequenceEqual([previous]) && second.Single() == clear,
                "reject the quieter copy on the wrong side"
            );
            voice = [previous, shadow];
            pan.RemoveEchoes(voice, [clear with { Cents = [0, 80, 120, 180] }], default);
            Check(voice.Count == 2, "a stationary string can accompany a bent unison");
            var carrier = hits.Where(h => pan.Player((int)Math.Round(50 * h.Time), h.Pitch) == 1).ToList();
            List<Detection> backing = [];
            pan.KeepPartner(hits, carrier, backing, parts, default);
            Check(backing.Count == 10 && backing.All(n => n.Foreground), "protect the independent lower voice");
            Check(backing.All(n => n.Time != .88), "no inferred string on a silent beat");
            pan.KeepPartner(hits, carrier, backing, parts, default);
            Check(backing.Count == 10, "one confirmed attack per voice");
            foreach (
                var independent in new[]
                {
                    clear,
                    shadow with
                    {
                        Cents = [0, 70, 99, 100],
                    },
                    shadow with
                    {
                        PhaseReset = true,
                    },
                    shadow with
                    {
                        Time = .48,
                    },
                }
            )
            {
                voice = [previous, independent];
                pan.RemoveEchoes(voice, second, default);
                Check(voice.Count == 2, "preserve independent attacks and moving unisons");
            }
            Check(
                !pan.FindIntervals(hits[..12], parts, default) && pan.Intervals == null,
                "short passage cannot reuse a previous split"
            );
            Throws<OperationCanceledException>(
                () => pan.FindIntervals(hits, parts, new(true)),
                "cancel stereo review"
            );
        }
        var (close, duet) = Input(.057f, -.052f);
        Check(
            close.Pan!.FindIntervals(duet, close, default) && close.Pan.Player(20, pitches[2] - 4) == -1,
            "different strings sharing a small stereo field"
        );
        foreach (
            var (parts, hits) in new[]
            {
                Input(.32f, .32f),
                Input(.02f, -.02f),
                Input(-.25f, .31f, true),
                Input(-.28f, .34f, alternate: true),
            }
        )
            Check(
                !parts.Pan!.FindIntervals(hits, parts, default),
                "reject one player, static dyads and unstable directions"
            );
    }

    static void ParallelParts()
    {
        const int count = 10,
            spacing = 8;
        int[] upper = [74, 77, 72, 79, 75, 72, 76, 73, 78, 74];
        var stereo = new short[441 * PickupFeatures.Valid];
        for (int n = 0; n < count; n++)
        {
            int start = (n * spacing + 4) * 441;
            for (int j = 0; j < spacing * 441; j++)
            {
                double Wave(int pitch)
                {
                    double x = j * Math.Tau * Guitar.Hertz(pitch) / Transcriber.SampleRate;
                    return .21 * Math.Sin(x)
                        + .27 * Math.Sin(x * 2)
                        + Math.Sin(x * 3)
                        + .62 * Math.Sin(x * 4)
                        + .48 * Math.Sin(x * 5);
                }
                stereo[start + j] = (short)(5100 * (Wave(upper[n]) + .82 * Wave(upper[n] - 3)));
            }
        }
        var clip = new GuitarPreview();
        clip.Append(stereo, stereo);
        var signal = new PartialSpectrum(clip, default);
        PartEvidence Source(bool parallel)
        {
            var stage = StageFor(
                (t, p, h) =>
                {
                    if (t < 4 || t >= 4 + spacing * count)
                        return false;
                    int slot = (t - 4) / spacing;
                    int at = (t - 4) % spacing;
                    int top = upper[slot];
                    bool available = p == top || p == top - 3 || p is 41 or 48 or 55 or 59;
                    return available
                        && h switch
                        {
                            PartHead.Sound => true,
                            PartHead.Attack => at == 0,
                            PartHead.Rhythm => parallel,
                            PartHead.Lead => !parallel,
                            _ => false,
                        };
                }
            );
            return new PartEvidence(stage, stage) { Track = (_, _, _) => throw new InvalidOperationException() };
        }
        var separated = Source(true);
        var phrase = HarmonyLine.Find(separated, signal, default);
        Check(
            phrase != null && phrase.Picks.Length == count,
            "same-direction motion survives conflicting role votes"
        );
        List<Detection> high = [],
            low = [];
        for (int i = 0; i < count; i++)
            foreach (int p in new[] { 41, 48, 55, 59, upper[i], upper[i] - 3 })
                low.Add(new((i * spacing + 4) * .02, .28, p, .88) { Velocity = 77 });
        phrase!.Assign(high, low, separated, default);
        Check(high.Select(x => x.Pitch).SequenceEqual(upper), "top line recovered");
        Check(low.Select(x => x.Pitch).SequenceEqual(upper.Select(x => x - 3)), "lower partner preserved");
        Check(high.All(n => n.Duration <= .165 || n == high[^1]), "stop before next attack");
        List<Detection> reduced = [];
        phrase.Combine(reduced, new(new(clip, high), new(clip, low)), default);
        Check(
            reduced.Count == 2 * count && reduced.Count(n => n.Foreground) == count,
            "one player hears the two recorded lines"
        );
        Check(HarmonyLine.Find(Source(false), signal, default) == null, "do not override a confident solo");
        Check(
            HarmonyLine.Find(separated, new(new GuitarPreview(), default), default) == null,
            "a silent bus cannot create a harmony"
        );
        Throws<OperationCanceledException>(
            () => HarmonyLine.Find(separated, signal, new(true)),
            "cancel harmony scan"
        );
        var mask = new float[1025];
        phrase.Guide(5, mask, 2048);
        Check(
            mask.Max() > .75 && mask[0] == 0 && mask.Count(x => x > 0) < 295,
            "mask stays local to upper partials"
        );
        Array.Fill(mask, 1f);
        phrase.Guide(5, mask, 2048);
        int lower = (int)Math.Round(Guitar.Hertz(upper[0] - 3) * 2048 / Transcriber.SampleRate);
        Check(mask[lower] < .15f && mask[0] == 1, "keep the lower fundamental on the partner track");
    }
}
