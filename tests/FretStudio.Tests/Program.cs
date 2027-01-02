using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using AlphaTab.Core.EcmaScript;
using AlphaTab.Exporter;
using AlphaTab.Importer;
using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Formats;
using FretStudio.Music;

static partial class Program
{
    static readonly string root = Path.Combine(Path.GetTempPath(), "弦页 核心测试 " + Guid.NewGuid().ToString("N"));
    static int checks;

    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args is ["--fit-22", _] or ["--fit-22", _, _])
            return Fit22(args[1], args.ElementAtOrDefault(2));
        if (args is ["--verify-board", var filePath])
            return VerifyBoard(filePath);
        if (args is ["--verify-hand", var tabPath])
            return VerifyHand(tabPath);
        if (args is ["--gestures", var scorePath])
            return ReportGestures(scorePath);
        if (args is ["--follow-profile"])
        {
            FollowingProfile.Run();
            return 0;
        }
        if (args is ["--following" or "--follow-generated", var clips])
        {
            FollowingBench.Run(clips, args[0] == "--follow-generated");
            return 0;
        }
        if (args is ["--follow-grid" or "--follow-pauses", var marked])
        {
            FollowingBench.Run(marked, false, grid: true, pauses: args[0] == "--follow-pauses");
            return 0;
        }
        if (args is ["--follow-alternate", var alternates])
        {
            PhraseBench.AlternateTakes(alternates);
            return 0;
        }
        if (args is ["--follow-repeat", var takes])
        {
            FollowingBench.Run(takes, false, true);
            return 0;
        }
        if (
            args
            is [
                "--follow-restart"
                or "--follow-resume"
                or "--follow-retry"
                or "--follow-continue"
                or "--follow-retake"
                or "--follow-next",
                var pieces,
            ]
        )
        {
            PhraseBench.Restarts(
                pieces,
                args[0] is "--follow-resume" or "--follow-continue" or "--follow-next",
                args[0] is not ("--follow-restart" or "--follow-resume"),
                args[0] is "--follow-retake" or "--follow-next"
            );
            return 0;
        }
        if (args is ["--strums"] or ["--strums", _])
        {
            if (args.Length == 1)
                StrummingBench.Run();
            else
                StrummingBench.Run(int.Parse(args[1]));
            return 0;
        }
        if (args is ["--guitarset", var directory])
        {
            Benchmark.Run(directory);
            return 0;
        }
        if (args is ["--samples", var output])
        {
            Directory.CreateDirectory(output);
            var song = Studies.Create()[0];
            foreach (string ext in new[] { ".wav", ".fret", ".musicxml", ".mid" })
                Files.Write(Path.Combine(output, song.Title + ext), stream => ScoreFiles.Write(song, stream, ext));
            return 0;
        }
        // Partition 0 runs all tests except the slow round-trip studies.
        // Each positive partition runs just the corresponding study.
        int partition = -1;
        if (
            args is ["--partition", var requested]
            && (!int.TryParse(requested, out partition) || partition < 0 || partition > Studies.Create().Count())
        )
            throw new ArgumentOutOfRangeException(nameof(requested));
        Directory.CreateDirectory(root);
        int errors = 0;
        try
        {
            foreach (
                Action test in new Action[]
                {
                    Scores,
                    FingeringTests,
                    AlternateFrets,
                    StudyHints,
                    FilesAndBackups,
                    Migration,
                    Exports,
                    GuitarPro,
                    CompressedMusicXml,
                    ComplexRhythm,
                    MidiTracks,
                    BadInputs,
                    PlayerTiming,
                    Tuning,
                    Following,
                    RealTimeTracking,
                    RepeatedPhrases,
                    AttackBoundaries,
                    DelayedEnding,
                    BoundedSearch,
                    StrumPractice,
                    PreviewTiming,
                    FretCueTiming,
                    PerformedPositions,
                    FretMotionTiming,
                    BoardPreferences,
                    PauseReview,
                    TempoChanges,
                    LiveAudio,
                    NetworkParity,
                    HybridTransform,
                    OverlapAndTail,
                    SeparationLimits,
                    StereoParts,
                    BendContours,
                    PitchTracking,
                    RecoveryChannels,
                    StagePhase,
                    AttackWindows,
                    WeakRepick,
                    CoveredRepick,
                    SustainedUnison,
                    RepeatedChord,
                    PartialOrPluck,
                    UpperStringAttack,
                    ContinuationAfterFingering,
                    RestedString,
                    PreparingShift,
                    SamePitchNewPosition,
                    FrettingDuringSlides,
                    ContinuousVibrato,
                    SeparateBends,
                    BassAndBends,
                    StableStereo,
                    CoincidentStereo,
                    NarrowStereo,
                    StringMute,
                    ChordReturn,
                    FallingSlide,
                    MissingStrings,
                    FollowMovement,
                    SlidingOrPicked,
                    ShortSlideAndRelease,
                    WoundStringShift,
                    ShortRhythmAttack,
                    SweepAcrossBeat,
                    RecoverHeldChord,
                    IndependentTails,
                    WrongBus,
                    BendEvidence,
                    ReturningChord,
                    SplitOvertones,
                    ChordReach,
                    ChordCorrections,
                    PreBentString,
                    BendContinuity,
                    SameFretOnTwoGuitars,
                    RingingOctave,
                    OctaveEvidence,
                    OctavesAcrossParts,
                    LeadAfterSamePitch,
                    MissingPassage,
                    WideSlide,
                    ReachAndMelody,
                    StereoStrings,
                    ChordFundamentals,
                    ChordChanges,
                    ToneAndPair,
                    GuitarPartFiles,
                    FusionRules,
                    VariableTempo,
                    ElectricPerformance,
                    StablePickDirection,
                    CorrectHeldNote,
                    ElectricRoundTrip,
                    PairedSeparation,
                    SustainedDuet,
                    SoftChordVoice,
                    PitchGestures,
                    ConnectedFrets,
                    CommonDip,
                    LeadRetakes,
                    ParallelParts,
                    StereoIntervals,
                    PluckDecoding,
                    NonGuitarSounds,
                    DelayRecognition,
                    Transcription,
                    AnalysisLimits,
                }
            )
            {
                if (args is ["--no-inference"] && (test == Transcription || test == NetworkParity))
                    continue;
                if (partition >= 0 && (test == Transcription) != (partition > 0))
                    continue;
                var time = Stopwatch.StartNew();
                try
                {
                    if (partition > 0)
                        TestTranscription(partition);
                    else
                        test();
                    Console.WriteLine($"PASS {test.Method.Name, -24} {time.Elapsed.TotalMilliseconds, 6:F0} ms");
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"FAIL {test.Method.Name}: {e}");
                    errors++;
                }
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
        Console.WriteLine($"{checks} checks, {errors} failures.");
        return errors == 0 ? 0 : 1;
    }

    static void Check(bool ok, string name)
    {
        checks++;
        if (!ok)
            throw new InvalidOperationException(name);
    }

    static void Throws<T>(Action test, string name)
        where T : Exception
    {
        try
        {
            test();
        }
        catch (T)
        {
            checks++;
            return;
        }
        throw new InvalidOperationException("Expected " + typeof(T).Name + " for " + name);
    }

    static void Near(double actual, double expected, double tolerance, string name) =>
        Check(Math.Abs(actual - expected) <= tolerance, $"{name}: expected {expected}, got {actual}");

    static void Scores()
    {
        var all = Studies.Create();
        Check(all.Length >= 5 && all.DistinctBy(s => s.Id).Count() == all.Length, "study ids");
        foreach (var s in all)
        {
            s.Validate();
            foreach (var bar in s.Bars)
            {
                Check(bar.Hits.Sum(h => h.Length) == s.BarSize, "study time");
                Check(GlyphEvent.Build(bar, s.BarSize).Sum(e => e.Length) == s.BarSize, "engraved time");
            }
        }
        var b = new Bar();
        b.Set(new Hit(4, 14, [new Tone(2, 2)]), 16);
        b.Set(new Hit(0, 10, [new Tone(1, 1)]), 16);
        b.Set(new Hit(9, 5, [new Tone(6, 0)]), 16);
        Check(b.Hits.Select(h => h.Length).SequenceEqual([4, 5, 5]), "editor clips at next attack");
        var events = GlyphEvent.Build(b, 16).ToArray();
        Check(
            events.Where(e => e.TieIn).Count() == 2 && events.Sum(e => e.Length) == 16,
            "tied durations and rests"
        );
        b.Set(new Hit(4, 2, []), 16);
        Check(b.At(5) == null && b.At(9) != null, "hit deletion");
        var c = all[0].Copy();
        c.Bars[0].Hits[0].Notes[0] = new(1, 34);
        Throws<InvalidDataException>(c.Validate, "beyond fret 24");
        all[0].Validate();
        c.Bars[0].Hits[0] = new(0, 3, [new(1, 2), new(1, 1)]);
        Throws<InvalidDataException>(c.Validate, "duplicate string");
        c.Bars[0].Hits[0] = new(0, 4, [new(4, 2)]);
        Throws<InvalidDataException>(c.Validate, "overlap");
        Check(Guitar.Harmony([new(5, 3), new(3, 0), new(1, 0)]) == "C", "basic chord label");
        Check(
            Guitar.Name(40) == "E2" && Guitar.Name(64) == "E4" && Guitar.Clock(122) == "02:02",
            "guitar orientation"
        );
    }

    static void FingeringTests()
    {
        foreach (int capo in new[] { 0, 2, 9, 12 })
        {
            var attacks = Enumerable
                .Range(40 + capo, 49 - capo)
                .Select((m, i) => new Attack(i * 2, 2, m))
                .ToArray();
            var score = new Score { Bars = Fingering.Arrange(attacks, 16, capo), Capo = capo };
            score.Validate();
            Check(
                score.Count == attacks.Length
                    && score
                        .Bars.SelectMany(b => b.Hits)
                        .Select(h => h.Notes[0].Pitch(capo))
                        .SequenceEqual(attacks.Select(a => a.Pitch)),
                "all reachable pitches"
            );
        }
        var preferred = new Tone(4, 14);
        var actual = Fingering.Arrange([new(0, 2, 64, Preferred: preferred)], 16)[0].Hits[0];
        Check(actual.Notes[0] == preferred, "tab positions retained");
        var rng = new Random(22);
        var events = Enumerable
            .Range(0, 540)
            .SelectMany(n =>
                Enumerable
                    .Range(0, rng.Next(1, 9))
                    .Select(_ => new Attack(n, rng.Next(1, 8), rng.Next(36, 92), Strength: rng.NextDouble()))
            )
            .ToList();
        var result = new Score { Bars = Fingering.Arrange(events, 16) };
        result.Validate();
        foreach (var hit in result.Bars.SelectMany(b => b.Hits))
        {
            var frets = hit.Notes.Select(x => x.Fret).Where(n => n > 0).ToArray();
            if (frets.Length > 1)
                Check(frets.Max() - frets.Min() <= (frets.Min() < 7 ? 4 : 5), "reachable stretch");
        }
        Throws<OperationCanceledException>(
            () => Fingering.Arrange(events, 16, cancel: new(true)),
            "cancel fingering"
        );
    }

    static void StudyHints()
    {
        var song = Studies.Create()[0];
        var first = song.Bars[0];
        var fingers = PracticeGuide.Fingers(first.Hits[0].Notes, first);
        Check(fingers[2] == 1 && fingers[5] == 3 && fingers[1] == 0, "C chord fingers");
        var barre = PracticeGuide.Fingers([new(6, 1), new(5, 3), new(4, 3), new(3, 2), new(2, 1), new(1, 1)]);
        Check(barre[6] == 1 && barre[1] == 1 && barre[5] == 3 && barre[4] == 4, "F barre");
        Check(
            PracticeGuide.Next(song, 0, 1) == first.Hits[1].Notes
                && PracticeGuide.Next(song, 0, 15) == song.Bars[1].Hits[0].Notes,
            "next hint"
        );
        Check(
            PracticeGuide.Next(song, 0, 15, 0, 0) == first.Hits[0].Notes
                && PracticeGuide.Next(song, 15, 15).Length == 0,
            "hint loop boundaries"
        );
        foreach (var study in Studies.Create())
        foreach (var bar in study.Bars)
        foreach (var hit in bar.Hits)
        {
            var advice = PracticeGuide.Fingers(hit.Notes, bar);
            Check(
                hit.Notes.All(t => t.Fret == 0 ? advice[t.String] == 0 : advice[t.String] is >= 1 and <= 4),
                "valid finger hint"
            );
        }
    }

    static void FilesAndBackups()
    {
        string dir = Path.Combine(root, "备份");
        Guid id;
        string file;
        using (var library = new Library(dir))
        {
            Throws<IOException>(() => new Library(dir).Dispose(), "simultaneous access");
            var item = library.Current!;
            id = item.Id;
            file = library.ScoreFile(id);
            var orig = library.Read(id);
            item.Starred = true;
            item.Marks.Add(3);
            library.Settings.DailyGoal = 42;
            library.Data.Account(orig, 8.7, 2);
            library.Data.Account(orig, 1.3, 1);
            var updated = orig with { Title = "更名 🎸" };
            library.Store(updated);
            library.Flush();
            Check(library.Data.Today == 10 && library.Data.History.Single().Rounds == 3, "history aggregation");
            Check(File.Exists(file + ".bak"), "score backup");
            Throws<IOException>(() => Files.Write(file, st =>
                    {
                        st.WriteByte(0);
                        throw new IOException();
                    }), "failed save");
            Check(
                Files.ReadScore(file).Title == updated.Title
                    && Directory.GetFiles(dir, "*.tmp", SearchOption.AllDirectories).Length == 0,
                "atomic write"
            );
        }
        using (var library = new Library(dir))
        {
            Check(
                library.Settings.DailyGoal == 42 && library.Current!.Marks.Contains(3) && library.Current.Starred,
                "persist preferences"
            );
            Check(library.Read(id).Title == "更名 🎸", "unicode");
        }
        File.WriteAllText(file, "{");
        var index = Path.Combine(dir, "FretStudio.library.json");
        File.WriteAllText(index, "oops");
        using (var restored = new Library(dir))
        {
            Check(restored.RecoveryMessage != null, "catalog recovery warning");
            var score = restored.Read(id);
            Check(
                score.Title == "海岸晨光" && restored.Current!.Title == score.Title,
                "score recovery and index repair"
            );
            Check(
                Directory.GetFiles(dir, "*.damaged", SearchOption.AllDirectories).Length == 2,
                "damaged originals retained"
            );
            restored.Flush();
        }
        File.Delete(index);
        using (var restored = new Library(dir, requireExisting: true))
            Check(restored.Data.Items.Count == 5, "deleted index");
        File.WriteAllText(index, "{\"version\":42}");
        Throws<NotSupportedException>(() => new Library(dir).Dispose(), "future catalog");
        Check(File.ReadAllText(index).Contains("42"), "never roll back a future version");
    }

    static void Migration()
    {
        string dir = Path.Combine(root, "原始", "Library"),
            other = Path.Combine(root, "移动 盘");
        string config = Path.Combine(root, "原始", "location.json");
        Check(Library.Locate(config) == dir, "portable default");
        using var library = new Library(dir);
        var first = library.Current!;
        var last = library.Data.Items[^1];
        var song = library.Read(first.Id);
        library.Archive(library.Data.Items[1]);
        library.Settings.LeftHanded = true;
        library.Data.Account(song, 27.5);
        string broken = library.ScoreFile(last.Id);
        var saved = File.ReadAllBytes(broken);
        File.WriteAllText(broken, "{}");
        Throws<InvalidDataException>(() => library.Switch(other, config).Dispose(), "bad source");
        Check(
            !Library.Exists(other)
                && !Directory.GetFiles(other, "*.fret", SearchOption.AllDirectories).Any()
                && !File.Exists(config),
            "rollback partial copy"
        );
        File.WriteAllBytes(broken, saved);
        using (var migrated = library.Switch(other, config))
        {
            Check(
                migrated.Settings.LeftHanded && migrated.Data.Today == 27.5 && Library.Locate(config) == other,
                "migration"
            );
            Check(Directory.GetFiles(Path.Combine(other, "archive"), "*.fret").Length == 1, "archives migrated");
            Check(library.Read(last.Id).Count > 0, "old library preserved");
        }
        using var secondary = new Library(Path.Combine(root, "其他"));
        using var attached = secondary.Switch(other, config);
        Check(
            attached.Current!.Id == first.Id && attached.Data.Items.Count == 4,
            "existing database is not merged"
        );
        Throws<IOException>(
            () => new Library(Path.Combine(root, "missing"), requireExisting: true).Dispose(),
            "offline directory"
        );
    }

    static (int Step, int Key, int String, int Length)[] Notes(Score s) =>
        s
            .Bars.SelectMany(
                (bar, i) =>
                    bar.Hits.SelectMany(h =>
                        h.Notes.Select(t =>
                            (Step: i * s.BarSize + h.Step, Key: t.Pitch(s.Capo), String: t.String, Length: h.Length)
                        )
                    )
            )
            .OrderBy(n => n.Step)
            .ThenBy(n => n.Key)
            .ToArray();

    static string Write(Score s, string ext)
    {
        var path = Path.Combine(root, s.Title + ext);
        Files.Write(path, st => ScoreFiles.Write(s, st, ext));
        return path;
    }

    static void Exports()
    {
        foreach (var s in Studies.Create())
        foreach (var ext in new[] { ".fret", ".musicxml", ".mid" })
        {
            var copy = ScoreFiles.Read(Write(s, ext)).Single().Score;
            Check(copy.Id != s.Id && copy.Bpm == s.Bpm && copy.Meter == s.Meter, "id/tempo/meter " + s.Title + ext);
            var same = Notes(s)
                .Select(n => (n.Step, n.Key))
                .SequenceEqual(Notes(copy).Select(n => (n.Step, n.Key)));
            Check(same, $"roundtrip {s.Title}{ext}, got {copy.Count}/{s.Count}");
            if (ext != ".mid")
                Check(Notes(s).SequenceEqual(Notes(copy)), "string and duration " + s.Title + ext);
        }
    }

    static void GuitarPro()
    {
        var cfg = new AlphaTab.Settings();
        var document = ScoreLoader.LoadAlphaTex(
            @"\title ""Guitar test"" \tempo 107 . 3.6.4 2.5.4 0.4.4 0.3.4 | (1.2 0.1).2 3.1.2",
            cfg
        );
        var bytes = new Gp7Exporter().Export(document, cfg);
        var path = Path.Combine(root, "测试.gp");
        File.WriteAllBytes(path, [.. bytes]);
        var track = ScoreFiles.Read(path).First().Score;
        Check(track.Bpm == 107 && track.Bars.Count == 2 && track.Count == 7, "GP7 count");
        Check(
            track.Bars[0].Hits[0].Notes[0] == new Tone(6, 3) && track.Bars[1].Hits[0].Notes.Contains(new(2, 1)),
            "GP fret mapping"
        );
    }

    static void CompressedMusicXml()
    {
        var s = Studies.Create()[1];
        var file = Path.Combine(root, "压缩曲谱.mxl");
        using (var z = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(z.CreateEntry("META-INF/container.xml").Open()))
                w.Write(
                    """<?xml version="1.0" encoding="UTF-8"?><container><rootfiles><rootfile full-path="score.xml" media-type="application/vnd.recordare.musicxml+xml"/></rootfiles></container>"""
                );
            using var output = z.CreateEntry("score.xml").Open();
            ScoreFiles.Write(s, output, ".musicxml");
        }
        Check(Notes(s).SequenceEqual(Notes(ScoreFiles.Read(file).Single().Score)), "MXL import");
    }

    static void ComplexRhythm()
    {
        var s = new Score
        {
            Capo = 2,
            Bpm = 115,
            Bars = [new Bar { Hits = [new(2, 5, [new(4, 5)]), new(8, 3, [new(3, 2), new(2, 0)])] }],
        };
        var score = ScoreFiles.Read(Write(s, ".musicxml")).Single().Score;
        Check(
            score.Capo == s.Capo && Notes(s).SequenceEqual(Notes(score)),
            $"capo, tied and dotted notes, capo {score.Capo}: {string.Join("; ", Notes(score))}"
        );
        var file = Write(s, ".musicxml");
        var xml = XDocument.Load(file);
        xml.Descendants("measure")
            .First()
            .AddFirst(
                XElement.Parse("<harmony><root><root-step>D</root-step></root><kind>minor-seventh</kind></harmony>")
            );
        xml.Save(file);
        var chord = ScoreFiles.Read(file).Single().Score;
        Check(
            chord.Capo == 2 && chord.Bars[0].Chord == "Dm7" && Notes(s).SequenceEqual(Notes(chord)),
            "preserve harmony and capo"
        );
    }

    static void MidiTracks()
    {
        // Format 1. Track 0 has tempo. Track 1 includes running status and a percussion channel.
        var bytes = Convert.FromHexString(
            "4D546864000000060001000201E0"
                + "4D54726B0000000B00FF510307A12000FF2F00"
                + "4D54726B0000001E00903C5000405083603C0000400000992D5000892D00009145407881450000FF2F00"
        );
        bytes[40] = (byte)(bytes.Length - 41);
        var tracks = Midi.Read(bytes, "双轨", default);
        Check(
            tracks.Count == 2 && tracks[0].Score.Count == 2 && tracks[1].Score.Count == 1,
            "MIDI channel separation"
        );
        Check(tracks[0].Score.Bpm == 120 && tracks[0].Score.Bars[0].Hits[0].Length == 4, "MIDI timebase");
    }

    static void BadInputs()
    {
        Check(ScoreFiles.Trim("abc🎸", 4) == "abc", "surrogate pair boundary");
        Throws<InvalidDataException>(() => ScoreFiles.Read("x.invalid"), "unknown type");
        var bad = Path.Combine(root, "bad.MID");
        foreach (
            string data in new[] { "", "4D546864000000060001", "4D546864000000060001000101E04D54726BFFFFFFFF" }
        )
        {
            File.WriteAllBytes(bad, Convert.FromHexString(data));
            Throws<InvalidDataException>(() => ScoreFiles.Read(bad), "truncated MIDI");
        }
        var native = Path.Combine(root, "invalid.fret");
        File.WriteAllText(native, "{\"bars\":[null]}");
        Throws<InvalidDataException>(() => ScoreFiles.Read(native), "null bar");
        Check(ScoreFiles.IsAudio("音轨.Mp3") && !ScoreFiles.IsAudio("音轨.Mp3.fret"), "audio extension");
    }
}
