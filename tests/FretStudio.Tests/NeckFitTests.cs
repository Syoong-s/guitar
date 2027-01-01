using System.Text.Json;
using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Formats;
using FretStudio.Music;

static partial class Program
{
    static int Fit22(string path, string? folder)
    {
        var source = Files.ReadScore(path);
        var fit = NeckFit.Arrange(source);
        var result = fit.Copy;
        Console.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    bar = fit.Bar + 1,
                    fits = result != null || fit.Bar < 0,
                    moves = fit.Moved,
                    preBends = fit.PreBends,
                    peakCents = fit.PeakCents,
                    notes = source.Count,
                }
            )
        );
        if (result == null)
            return fit.Bar < 0 ? 0 : 1;
        if (NeckFit.Needed(result) || result.Count != source.Count || !result.SharesClock(source))
            throw new InvalidDataException("The new fingering changed the score.");
        if (folder != null)
        {
            Directory.CreateDirectory(folder);
            foreach (string ext in new[] { ".fret", ".mid", ".musicxml", ".wav" })
            {
                using var output = new FileStream(Path.Combine(folder, "22" + ext), FileMode.CreateNew);
                ScoreFiles.Write(result, output, ext);
            }
        }
        return 0;
    }

    static void AlternateFrets()
    {
        static Score Line(params Hit[] hits) => new() { Bars = [new Bar { Hits = [.. hits] }] };
        static Hit Pluck(int step, int line, int fret, short[]? contour = null, double length = 1) =>
            new Hit(step, 1, [new(line, fret)])
            {
                Performance = [new PlayedTone(line, -.09, length, 74, contour, [87, 119, 77]) { Pan = -15 }],
            };
        static byte[] Wav(Score song)
        {
            using var output = new MemoryStream();
            ScoreFiles.Write(song, output, ".wav");
            return output.ToArray();
        }

        var plain = Line(new(0, 2, [new(2, 22)]), new(3, 2, [new(1, 17)]));
        Check(!NeckFit.Needed(plain) && NeckFit.Arrange(plain).Bar == -1, "22-fret board needs no change");
        var manual = plain with { Capo = 2 };
        var copy = NeckFit.Arrange(manual);
        Check(
            copy is { Moved: 1, PreBends: 0, Copy: { } c }
                && c.Bars[0].Hits[0].Notes[0] == new Tone(1, 17)
                && c.Bars[0].Hits[0].Performance == null
                && c.Capo == 2
                && !NeckFit.Needed(c),
            "physical frets include capo without adding timing to grid notes"
        );
        var phrase = Line(Pluck(0, 2, 22), Pluck(3, 2, 24, [0, 48, 5]), Pluck(7, 2, 21));
        var moved = NeckFit.Arrange(phrase);
        Check(
            moved is { Moved: 1, PreBends: 0 } && moved.Copy!.Bars[0].Hits[1].Notes.Single() == new Tone(1, 19),
            "prefer the same note on the adjacent string"
        );
        Check(Wav(phrase).SequenceEqual(Wav(moved.Copy!)), "keep the alternating strokes after changing strings");
        var held = Line(Pluck(0, 1, 0, null, 6), Pluck(3, 2, 24, [0, 70, 90, 36], 4), Pluck(9, 1, 20)) with
        {
            CompanionId = Guid.NewGuid(),
            EnsembleGain = .63,
            MatchTone = true,
        };
        var fit = NeckFit.Arrange(held);
        var result = fit.Copy!;
        var replacement = result.Bars[0].Hits[1].Performance!.Single();
        Check(
            fit is { Moved: 0, PreBends: 1, PeakCents: 290, Bar: 0 }
                && result.Bars[0].Hits[1].Notes.Single() == new Tone(2, 22)
                && replacement.Cents!.SequenceEqual<short>([200, 270, 290, 236])
                && result.Id != held.Id
                && result.CompanionId == null
                && result.EnsembleGain == null,
            "cannot mute an adjacent string to reach a note"
        );
        Check(
            !NeckFit.Needed(result)
                && result.Count == held.Count
                && result.SharesClock(held)
                && held.Bars[0].Hits[1].Performance![0].Cents![0] == 0,
            "source and timing unchanged"
        );
        var physical = PerformanceMap.Build(result)!.Notes[1];
        Check(
            physical.Pitch == 81
                && physical.Cents![0] == 200
                && result.Bars[0].Hits[1].AttackPitch(new(2, 22), 0) == 83,
            "pre-bend is visible and scored at its sounding pitch"
        );
        var ties = Line(Pluck(14, 2, 22, [200, 250, 220], 6));
        ties.Bars.Add(new Bar { Hits = [Pluck(6, 2, 22)] });
        var timeline = PerformanceMap.Build(ties)!;
        var glyphs = WrittenPart.Engrave(ties, timeline);
        var tied = glyphs[1][0];
        Check(
            tied.TieIn
                && tied.Bends.Pitch(tied.Notes!.Single(), 0) == 83
                && tied.Notes!.Single().Fret == 22
                && glyphs[1].Last(g => !g.Rest).Bends[2] == 0,
            "staff shows the pre-bent pitch through a tie, TAB keeps the fret"
        );
        var window = PerformanceWindow.Create(ties)!;
        var options = new PlayOptions();
        Check(
            window.UpdateGrip(options, 16.2, 1) && window.Grip[0].Fret == 22 && window.Bends[2] == 2,
            "mark a held pre-bend on the board"
        );
        Check(
            window.UpdateGrip(options, 22.1, 1) && window.Grip[0].Fret == 22 && window.Bends[2] == 0,
            "next pick at the same fret clears the pre-bend"
        );
        var multiple = PerformanceWindow.Create(result)!;
        Check(
            multiple.UpdateGrip(options, 3.1, 1)
                && multiple.Bends[2] == 2
                && multiple.Bends[1] == 0
                && multiple.Grip.Length == 2,
            "only the bent string in a sounding chord changes pitch"
        );
        var original = Wav(held);
        var stored = JsonSerializer.SerializeToUtf8Bytes(result, Files.Json);
        var restored = JsonSerializer.Deserialize<Score>(stored, Files.Json)!;
        Check(original.SequenceEqual(Wav(restored)), "same sample stream after saving a pre-bent note");
        replacement.Expression![0] = 0;
        Check(held.Bars[0].Hits[1].Performance![0].Expression![0] == 87, "standalone copy owns its curves");
        var reordered = new Hit(4, 2, [new(2, 24), new(1, 0)])
        {
            Performance = [new(1, .2, 3, 55), new(2, -.1, 2, 89)],
        };
        var corrected = NeckFit.Arrange(Line(reordered));
        Check(
            corrected.Copy!.Bars[0].Hits[0].Performance!.Single(p => p.String == 2)
                is { Velocity: 89, SampleShift: 2 },
            "match unordered performance rows by string"
        );
        var shifting = new Hit(4, 2, [new(3, 20)])
        {
            Performance = [new PlayedTone(3, 0, 2, 80) { Slide = [0, 400, 200] }],
        };
        var shifted = NeckFit.Arrange(Line(shifting));
        Check(
            shifted is { Moved: 1, PreBends: 0 }
                && shifted.Copy!.Bars[0].Hits[0].Notes[0] == new Tone(2, 16)
                && !NeckFit.Needed(shifted.Copy),
            "visit the entire slide, including its turn"
        );
        var stop = Line(Pluck(1, 2, 24));
        stop.Bars.Add(new Bar { Hits = [Pluck(0, 1, 24, [0, 101, 0])] });
        var blocked = NeckFit.Arrange(stop);
        Check(
            blocked is { Copy: null, Bar: 1, Moved: 0 } && stop.Bars[0].Hits[0].Notes[0].Fret == 24,
            "return no partial score when a bend exceeds three semitones"
        );
        var barred = Line(Pluck(2, 1, 24)) with { Sound = GuitarSound.Nylon };
        Check(NeckFit.Arrange(barred).Copy == null, "no automatic whole-step pre-bend on nylon");
        var collision = Line(Pluck(1, 2, 24, [0, 142], 8));
        collision.Bars[0].Hits.Add(new(4, 2, [new(1, 0)]));
        Check(NeckFit.Arrange(collision).Copy == null, "later grid note cannot shorten the changed string");
        var low = Line(Pluck(1, 1, 23, [-70, 34]));
        Check(NeckFit.Arrange(low).Copy == null, "a pre-bend needs an audible pre-bent attack");
        foreach (
            var bad in new PlayedTone[]
            {
                replacement with
                {
                    PickString = 7,
                },
                replacement with
                {
                    SampleShift = 3,
                },
                replacement with
                {
                    Cents = null,
                },
                replacement with
                {
                    Cents = [-300, 0],
                },
            }
        )
        {
            result.Bars[0].Hits[1].Performance![0] = bad;
            Throws<InvalidDataException>(result.Validate, "invalid pick sample settings");
        }
        Throws<OperationCanceledException>(
            () => NeckFit.Arrange(held, new CancellationToken(true)),
            "cancel adaptation"
        );
    }
}
