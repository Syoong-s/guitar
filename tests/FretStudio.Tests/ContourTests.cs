using FretStudio.Analysis;
using static FretStudio.Analysis.HybridBlock;

static partial class Program
{
    static void ShortSlideAndRelease()
    {
        static List<Detection> Run(bool glide, bool strike)
        {
            double Shift(double t) => glide ? Math.Clamp((t - .155) / .16, 0, 1) : (t >= .315 ? 1 : 0);
            var signal = SoundingString(
                t => 62 + 6 * Shift(t),
                t => !glide && t is > .20 and < .315 || strike && t is > .56 and < .62 ? 0 : 1
            );
            var motion = new FretTravel(new(signal, default), signal);
            List<Detection> notes =
            [
                new(.08, .12, 62, .98) { Cents = [0, 0, 5, 34, 94, 181] },
                new(.32, .23, 68, .72),
            ];
            if (strike)
                notes.Add(new(.62, .6, 68, .97));
            motion.Review(notes, default);
            return notes;
        }
        var connected = Run(true, true);
        Check(
            connected.Count == 2
                && connected[0].Slide
                && connected[0].Cents![^1] is >= 565 and <= 635
                && connected[1].Pitch == 68
                && connected[1].Time == .62
                && connected[0].Time + connected[0].Duration <= .62,
            "preserve the pick after a short launch and a six-fret slide"
        );
        var separate = Run(false, false);
        Check(separate.Count == 2 && !separate[0].Slide, "a gap between two pitches prevents a false launch");

        var tone = SoundingString(t => 67 - Math.Clamp((t - .73) * 14, 0, 2.2), t => t <= .92 ? 1 : 0);
        var travel = new FretTravel(new(tone, default), tone);
        List<Detection> ending = [new(.08, .78, 67, .96), new(1.02, .29, 60, .87)];
        travel.Review(ending, default);
        Check(
            ending.Count == 2
                && ending[0].Slide
                && ending[0].Cents![^1] < -140
                && ending[0].Duration < .94
                && ending[1].Time == 1.02,
            "trace a final, short downward motion even if the initial pitch estimate was flat"
        );

        static bool Moved(int key, short[] points) =>
            StringSlide.Identify([new Detection(.05, .55, key, .9) { Cents = points }], default).Contains(0);
        short[] rise = [0, 0, 15, 61, 114, 203, 259, 300, 305, 296, 296];
        Check(
            Moved(50, rise)
                && !Moved(70, rise)
                && !Moved(50, [.. rise, 201, 89, 2])
                && !Moved(50, [110, 145, 179, 226, 288, 291]),
            "distinguish a low shift from a high bend, a release or a pre-bent string"
        );
    }

    static void ShortRhythmAttack()
    {
        const int pitch = 54;
        var parts = MockParts(78, .14f, (_, key, head) =>
            key == pitch && head is PartHead.Rhythm or PartHead.RhythmSound ? 6 : -6
        );
        static List<Detection> Restore(PartEvidence parts, double from, double until, float attack)
        {
            var signal = new PartialSpectrum(
                SoundingString(_ => pitch, t => t >= from && t < until ? 1 : 0),
                default
            );
            var field = EvidenceTrack(
                (t, key, h) =>
                    h is PitchField.Shift or PitchField.Offset ? 0
                    : key != pitch || t < 21 || t >= until * 50 ? -8
                    : h switch
                    {
                        PitchField.Attack when t == 21 => attack,
                        PitchField.Sustain => .9f, // 71%, just below the usual sustain threshold
                        7 => 7,
                        _ => -8,
                    }
            );
            var reader = new Unplayed(signal, field, [], default);
            var notes = new List<Detection>();
            reader.Restore(notes, parts, GuitarPart.Rhythm, false, new NotePath(signal, field), null, default);
            return notes;
        }
        Check(
            Restore(parts, .42, .94, 3) is [{ Pitch: pitch, Duration: > .40 and < .60 }],
            "a clear exposed low attack can outweigh a slightly weaker sustain vote"
        );
        Check(Restore(parts, 0, .94, 3).Count == 0, "continuing sound cannot request an extra pluck");
        Check(Restore(parts, .42, 1.46, 3).Count == 0, "a long bass tone still needs sustained agreement");
        Check(
            Restore(parts, .42, .94, 1.5f).Count == 0,
            "a weak transient cannot receive the low-string exception"
        );
    }

    static void WoundStringShift()
    {
        short[] rise = [0, 0, 8, 48, 74, 180, 266, 285, 288, 292];
        Check(
            StringSlide.ShiftOnString(new(4, 9), rise)
                && !StringSlide.ShiftOnString(new(3, 4), rise)
                && !StringSlide.ShiftOnString(new(5, 22), rise)
                && !StringSlide.ShiftOnString(new(4, 9), [200, 233, 255, 288]),
            "consider the chosen string and available frets before marking a large bend as a shift"
        );
        short[] path = [0, 13, 20, 0, -95, -179, -198, -200, -54, 1, 35, 68];
        var d = new Detection(.1, .49, 59, .97) { Cents = path };
        bool shift = false;
        var written = StringSlide.Release([d], 0, ref shift);
        Check(
            shift && written.Pitch == d.Pitch && written.Cents!.SequenceEqual(path),
            "retain the original start and pitch path instead of adding a large low pre-bend"
        );
        var source = new AnalysisResult([d], 120, 2)
        {
            Separation = new(new GuitarPreview(), false, [], null, Expressive: true, CheckedParts: true),
        };
        var score = source.Arrange("滑动与回位", 120, 4, 4)[0].Score;
        var hit = score.Bars[0].Hits.Single();
        var fret = hit.Notes.Single();
        var pos = hit.Performance!.Single();
        Check(
            pos.Slide!.SequenceEqual(path) && fret.Pitch() == d.Pitch && fret.Fret > 2 && fret.Fret < 24,
            "both extremes of a written return slide are on the fretboard"
        );
    }

    static void IndependentTails()
    {
        var voice = SoundingString(t => 66);
        var signal = new PartialSpectrum(voice, default);
        static Detection High() =>
            new(.08, 1, 66, .96)
            {
                Cents = [0, 4, 8, 10, 11, 10, 9, 5, 0, 0, 0, 100, 200, 201, 202, 199, 199, 199, 199, 199, 199],
                Expression = [92, 89, 86, 86, 84, 81, 80, 77, 73, 69, 58, 54, 52, 51, 48, 47, 47, 47, 46, 42, 40],
            };
        Detection Measure(bool held, int low)
        {
            var reviewer = new StringReview(
                signal,
                EvidenceTrack(
                    (frame, key, head) => key == 66 && (frame < 17 || held) && head == PitchField.Sustain ? 5 : -5
                )
            );
            List<Detection> events = [High(), new(.34, .32, 54, .95), new(.68, .41, low, .85)];
            Throws<OperationCanceledException>(
                () => reviewer.OvertoneTails(events, new(true)),
                "cancel tail review"
            );
            reviewer.OvertoneTails(events, default);
            return events[0];
        }
        var trimmed = Measure(false, 56);
        Check(
            Math.Abs(trimmed.Duration - .26) < .001
                && (trimmed.Cents?.Max() ?? 0) < 35
                && trimmed.Expression![^1] >= 75,
            "follow the original release instead of two lower strings' overtones"
        );
        Check(
            Measure(true, 56).Duration == 1 && Measure(false, 58).Duration == 1,
            "preserve independent sustain or a coincidental single octave"
        );

        var echo = High() with
        {
            Cents = [0, 0, 58, 130, 147, 146, 147, 146, 141, 139, 107, 28, 4, 0, 0, 0, 125, 140, 128, 121, 10],
            Expression = [90, 89, 88, 87, 86, 85, 84, 82, 82, 80, 80, 79, 75, 73, 74, 10, 11, 10, 9, 8, 8],
        };
        var cut = StringReview.ReleaseTail(echo);
        Check(
            cut.Duration is >= .62 and <= .78 && cut.Cents![^1] < 45 && cut.Cents.Max() > 120,
            "trim a faint delayed bend without damaging the main bend"
        );
        Check(
            StringReview.ReleaseTail(echo with { Expression = High().Expression }).Duration == 1,
            "keep a second excursion at normal level"
        );
    }

    static void WrongBus()
    {
        const int frames = PickupFeatures.Valid * 2;
        int left = 2 * frames * (Rate / PluckMap.Hz);
        int Read(float[] a, int first, int count)
        {
            int n = Math.Min(left, count);
            Array.Fill(a, .1f, first, n);
            left -= n;
            return n;
        }
        var stems = GuitarStems.Extract(
            Read,
            frames / (double)PluckMap.Hz,
            (block, _) =>
            {
                Array.Fill(block.Wave, .032f, 2 * HybridBlock.Guitar * Length, 2 * Length);
                Array.Fill(block.Wave, .095f, 2 * Piano * Length, 2 * Length);
            },
            null,
            default,
            detail: true
        );
        static PluckMap Map(bool missing, bool bend)
        {
            var result = new PluckMap(frames);
            for (int chunk = 0; chunk < frames; chunk += PickupFeatures.Valid)
                result.Append(chunk, EvidenceGrid(PluckMap.Heads, (time, pitch, head) =>
                    {
                        int t = time + chunk;
                        if (pitch != 60 || missing && t > 60)
                            return -5;
                        bool vote = head switch
                        {
                            PluckMap.Pick => t % 6 == 0 && (t is >= 6 and <= 42 or >= 114 and <= 150),
                            PluckMap.Ring => true,
                            PluckMap.Bend => bend && t is >= 104 and <= 125,
                            _ => false,
                        };
                        return vote ? 5 : -5;
                    }));
            return result;
        }
        static PluckConsensus Estimate(bool missing, bool bend)
        {
            var views = new Dictionary<PitchView, PluckMap>
            {
                [PitchView.Combined] = Map(missing, bend),
                [PitchView.Original] = Map(false, bend),
                [PitchView.Instruments] = Map(false, bend),
            };
            return new PluckConsensus(views, views, false, views);
        }
        const int here = 120 * (Transcriber.SampleRate / PluckMap.Hz);
        short original = stems.Preview.Left[0][here];
        Estimate(false, true).RecoverInstrument(stems, default);
        Estimate(true, false).RecoverInstrument(stems, default);
        Check(
            original > 0 && stems.Preview.Left[0][here] == original,
            "do not add a strong keyboard to an intact part or to uncorroborated gaps"
        );
        var consensus = Estimate(true, true);
        Throws<OperationCanceledException>(() => consensus.RecoverInstrument(stems, new(true)), "cancel transfer");
        consensus.RecoverInstrument(stems, default);
        Check(
            stems.Preview.Left[0][here] == original + stems.Keys[0][here]
                && stems.Preview.Right[0][here] == stems.Preview.Left[0][here]
                && stems.Preview.Left[0][1000] == original
                && stems.Preview.Left[0][here] > original * 2,
            "restore a corroborated run once and leave the earlier guitar unchanged"
        );
    }
}
