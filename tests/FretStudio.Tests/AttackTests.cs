using FretStudio.Analysis;
using FretStudio.Music;

static partial class Program
{
    static void SweepAcrossBeat()
    {
        static Bar Arrange(Tone first, double length, int velocity = 24)
        {
            // Two attacks just 25 ms apart on either side of a written
            // sixteenth. Both positions are easy to play in isolation.
            var song = new Score
            {
                Title = "跨拍扫弦",
                Bpm = 120,
                Bars =
                [
                    new()
                    {
                        Hits =
                        [
                            new(1, 1, [first], velocity)
                            {
                                Performance = [new(first.String, .4, length, velocity, null, [127, 80, 44])],
                            },
                            new(2, 2, [new(6, 3)], 84) { Performance = [new(6, -.4, 2, 84)] },
                        ],
                    },
                ],
            };
            var bar = song.Bars.Single();
            HeldStrings.Apply(song, [0, 2], default, revoice: true);
            song.Validate();
            return bar;
        }
        var sound = Arrange(new(4, 9), 3);
        Check(
            sound.Hits is [{ Notes: [{ String: 2, Fret: 0 }] }, { Notes: [{ String: 6, Fret: 3 }] }],
            "recover an open B over a low bass without crossing six frets"
        );
        Check(
            sound.Hits[0].Performance
                is [{ String: 2, Offset: .4, Length: 3, Velocity: 24, Expression: [127, 80, 44] }],
            "recover the original timing, touch and decay, not the clipped prefix"
        );
        Check(
            sound.Hits[1].Performance is [{ Offset: -.4, Length: 2, Velocity: 84 }],
            "leave the stronger bass untouched"
        );
        Check(
            Arrange(new(6, 4), 3).Hits is [{ Step: 2 }],
            "discard a weak clipped click requiring the same low string"
        );
        Check(
            Arrange(new(6, 4), .14).Hits is [{ Step: 1, Performance: [{ Length: .14 }] }, { }],
            "retain a measured short mute even under a stronger pick"
        );
        Check(Arrange(new(6, 4), 3, 89).Hits.Count == 2, "strong attacks are never erased by weak-note repair");
    }

    static void StagePhase()
    {
        var clip = new GuitarStems();
        var note = new short[44000];
        for (int i = 0; i < note.Length; i++)
            note[i] = (short)Math.Round(8000 * Math.Sin(Math.Tau * 440 * i / 22050));
        var silence = new short[note.Length];
        clip.Preview.Append(note, note);
        clip.Original.Add(note);
        clip.Effects.Add(silence);
        clip.Side.Add(silence);
        const int bins = PickupFeatures.Bins,
            plane = PickupFeatures.Frames * bins;
        var frames = new float[PickupFeatures.StageChannels * plane];
        Array.Fill(frames, float.NaN);
        var view = new PickupFeatures();
        Check(view.PrepareStage(clip, 0, frames, default), "phase-aware stereo features");
        // Concert A is 2.5 Hz above bin 56 at 16 kHz. Over 20 ms its
        // extra rotation is one twentieth of a turn, in both windows.
        const int index = 55 * bins + 123;
        foreach (int h in new[] { 10, 11, 14 })
            Near(frames[h * plane + index], Math.Cos(Math.PI / 10), .002, "in-phase advance and normalization");
        foreach (int h in new[] { 12, 13, 15 })
            Near(frames[h * plane + index], Math.Sin(Math.PI / 10), .002, "quadrature sign and window order");
        for (int k = 10; k < PickupFeatures.StageChannels; k++)
            Check(frames.AsSpan(k * plane, bins).IndexOfAnyExcept(0f) < 0, "first frame has no predecessor");
        Check(
            frames.Skip(10 * plane).All(v => float.IsFinite(v) && Math.Abs(v) <= 1.0001),
            "phase confidence bounded even at silence"
        );
        clip.Original[0] = silence;
        Check(
            view.PrepareStage(clip, 0, frames, default)
                && frames.AsSpan(8 * plane, 2 * plane).IndexOfAnyExcept(-1f) < 0
                && frames.AsSpan(14 * plane).IndexOfAnyExcept(0f) < 0,
            "a silent full mix cannot reuse the previous window"
        );
        clip.Preview.Right[0] = clip.Preview.Left[0] = silence;
        Check(!view.PrepareStage(clip, 0, frames, default), "empty stereo window");
    }

    static void AttackWindows()
    {
        const int frames = PickupFeatures.Valid,
            pad = PickupFeatures.Context,
            p = PluckMap.Pitches;
        var stage = new PartMap(frames, false);
        var bare = new PartMap(frames, false);
        stage.Append(0, EvidenceGrid(PartMap.Heads, (_, _, h) => h - 6), []);
        bare.Append(0, EvidenceGrid(PartMap.Heads, (_, _, h) => h - 5), []);
        var models = new PartEvidence(stage, bare) { Recovery = EvidencePicks((_, _, h) => h - 4) };
        var pickups = new Dictionary<PitchView, PluckMap>
        {
            [PitchView.Combined] = EvidencePicks((_, _, h) => h - 3),
            [PitchView.Center] = EvidencePicks((_, _, h) => h - 2),
            [PitchView.Instruments] = EvidencePicks((_, _, h) => h - 1),
            [PitchView.Original] = EvidencePicks((_, _, h) => h),
        };
        var consensus = new PluckConsensus(pickups, null, false, pickups);
        var x = new float[PartSupport.Inputs * PartSupport.Plane];
        Array.Fill(x, float.NaN);
        PartSupport.Gather(models, consensus, 0, x);
        int[] starts = [0, 8, 16, 20, 24, 28, 32];
        for (int k = 0; k < starts.Length; k++)
        {
            int n = starts[k] * PartSupport.Plane;
            Near(x[n + pad * p], 1 / (1 + Math.Exp(6 - k)), .002, "pickup view order matches training");
            Check(x[n + pad * p - 1] == 0 && x[n + (pad + frames) * p] == 0, "window padding cleared on reuse");
        }

        // The final window must retain real frames from both sides of
        // the block boundary and discard padding left in the buffer.
        var boundary = new PluckMap(frames + 3);
        boundary.Append(0, EvidenceGrid(4, (t, n, h) => n == 88 && h == 0 && t == frames - 1 ? 20 : -20));
        boundary.Append(frames, EvidenceGrid(4, (t, n, h) => n == 40 && h == 0 && t == 2 ? 20 : -20));
        boundary.Window(frames, x.AsSpan(0, 4 * PartSupport.Plane));
        Check(
            x[pad * p - 1] == 1 && x[(pad + 2) * p] == 1 && x[(pad + 3) * p] == 0,
            "context and last partial block"
        );

        var agreement = new PartSupport(frames + 3);
        var logits = new float[PartSupport.Outputs * PartSupport.Plane];
        Array.Fill(logits, -20);
        logits[(int)PartHead.Lead * PartSupport.Plane + pad * p + 48] = 20;
        logits[10 * PartSupport.Plane + (pad + 2) * p] = 20;
        agreement.Append(frames, logits);
        Check(
            agreement.Peak(frames, 88, PartHead.Lead) == 1 && agreement.Peak(frames, 88, PartHead.Rhythm) == 0,
            "separate guitar attack heads"
        );
        Check(
            agreement.Likelihood(frames + 2, 40, GuitarPart.Rhythm) == 1
                && agreement.Likelihood(frames, 40, GuitarPart.Rhythm) == 0
                && agreement.Likelihood(frames, 40, GuitarPart.Rhythm, 2) == 1
                && agreement.Likelihood(frames + 2, 40) == 0,
            "keep neighbourhood and centre heads distinct"
        );
        Check(
            agreement.Likelihood(-1, 60) == 0
                && agreement.Likelihood(frames + 3, 40) == 0
                && agreement.Likelihood(0, 39) == 0,
            "confidence map bounds"
        );
        logits[10 * PartSupport.Plane + pad * p] = float.NaN;
        Throws<InvalidDataException>(() => agreement.Append(frames, logits), "invalid confidence head");
    }

    static void FrettingDuringSlides()
    {
        static (double Old, double Fresh) Crossing(int volume)
        {
            // The bass string is about to move away by a fret. The
            // initial grip works but there is a conflict 10 ms later.
            PlayedTone[] falling = [new(3, 0, 4, 54) { Slide = [0, 0, -100, -100, -100] }];
            PlayedTone[] high = [new(2, .4, 3, volume)];
            var song = new Score
            {
                Bars =
                [
                    new()
                    {
                        Hits =
                        [
                            new(0, 1, [new(3, 10)]) { Performance = falling },
                            new(1, 3, [new(2, 15)]) { Performance = high },
                        ],
                    },
                ],
            };
            HeldStrings.Apply(song, [0, 1.6], default);
            song.Validate();
            return (falling[0].Length, high[0].Length);
        }
        var strong = Crossing(85);
        Check(
            strong.Old is > 1.48 and < 1.51 && strong.Fresh == 3,
            "a fresh prominent note survives a slide crossing just after its attack"
        );
        var faint = Crossing(15);
        Check(faint.Old == 4 && faint.Fresh < .11, "a very weak attack cannot force an audible slide to release");

        var first = new Detection(0, .7, 63, .97) { Cents = [0, 95, 102, 102, 100], Foreground = true };
        var echo = new Detection(.45, .22, 64, .88) { Foreground = true };
        Attack[] picked = [new(0, 7, 63, Bend: true), new(5, 2, 64)];
        bool Separate(Detection next) =>
            ExpressiveTab.Solo(picked, new() { [(0, 63)] = first, [(5, 64)] = next })[1].Foreground;
        Check(!Separate(echo), "a very short doubled unison can be left to the other guitar");
        Check(
            Separate(echo with { Duration = 1.5 }),
            "the note which continues beyond the bend has its own attack"
        );
    }

    static void SamePitchNewPosition()
    {
        static Score Sequence(bool occupied)
        {
            Tone[] chord = occupied
                ? [new(1, 12), new(2, 14), new(3, 11), new(5, 13)]
                : [new(1, 12), new(3, 11), new(5, 13)];
            var first = new Hit(0, 1, chord)
            {
                Performance = chord.Select(p => new PlayedTone(p.String, 0, p.String == 2 ? 4.5 : 1, 84)).ToArray(),
            };
            var connector = new Hit(3, 1, [new(1, 10)])
            {
                Performance = [new(1, -.11, .98, 70, [2, 8, -4], [123, 120, 75])],
            };
            var next = new Hit(4, 2, [new(1, 13)]) { Performance = [new(1, 0, 1.9, 84, [0, 100, 0])] };
            var last = new Hit(6, 3, [new(2, 17), new(3, 16)])
            {
                Performance = [new(2, 0, 3, 84, [0, 100, 40]), new(3, 0, 3, 92)],
            };
            return new Score { Bpm = 150, Bars = [new Bar { Hits = [first, connector, next, last] }] };
        }
        var song = Sequence(false);
        var note = song.Bars[0].Hits[1].Performance![0];
        PrepareShift.Apply(song, [0, 1.6], default);
        var played = song.Bars[0].Hits[1];
        Check(
            played.Notes[0] == new Tone(2, 15) && played.Performance![0] == (note with { String = 2 }),
            "use a connecting single note to prepare the higher position without changing its sound"
        );
        var other = Sequence(true);
        var original = other.Bars[0].Hits[0].Performance![1];
        PrepareShift.Apply(other, [0, 1.6], default);
        Check(
            other.Bars[0].Hits[1].Notes[0] == new Tone(1, 10) && other.Bars[0].Hits[0].Performance![1] == original,
            "an earlier ringing string cannot be shortened to simplify the next shift"
        );
        Throws<OperationCanceledException>(
            () => PrepareShift.Apply(other, [0, 1.6], new(true)),
            "cancel hand preparation"
        );
    }

    static void PreparingShift()
    {
        var bass = new Attack(0, 4, 42, 91, .96) { Reduction = true, Tail = [116, 86, 58, 23] };
        var repeat = new Attack(2, 2, 42, 57, .81) { Reduction = true, Tail = [95, 84] };
        var solo = new Attack(4, 3, 82, 105, .95)
        {
            Reduction = true,
            Foreground = true,
            Tail = [116, 83, 62],
        };

        List<Hit> Arrange(Attack n) =>
            Fingering.Arrange([bass, repeat, n], 16, letRing: true, playable: true, secondsPerStep: .1)[0].Hits;
        var high = Arrange(solo);
        Check(
            high.Count == 2 && high[0].Step == 0 && high[1].Step == 4 && high[1].Notes.Single().Pitch() == 82,
            "a skipped backing attack leaves time to change position before the high note"
        );
        var close = Arrange(solo with { Pitch = 65 });
        Check(close.Count == 3 && close[1].Step == 2, "keep the backing attack when the next grip is within reach");
    }

    static void WeakRepick()
    {
        const int pitch = 69,
            frame = 32;
        int Count(
            double change = 2.17,
            double volume = .31,
            bool regular = true,
            bool confirm = true,
            bool bend = false
        )
        {
            var clip = SoundingString(_ => pitch, t => t >= .64 ? volume : 1, t => t >= .64 ? change : 0);
            var signal = new PartialSpectrum(clip, default);
            var field = EvidenceTrack(
                (t, p, h) =>
                    p == pitch && (h == PitchField.Sustain || h >= 5 || t == frame && h == PitchField.Attack)
                        ? 10
                        : -10
            );
            var stage = new PartMap(PickupFeatures.Valid, false);
            stage.Append(
                0,
                EvidenceGrid(PartMap.Heads, (t, p, h) =>
                    p == pitch && t == frame && h == (int)PartHead.Lead && confirm ? 10 : -10
                ),
                []
            );
            var run = new List<Detection>
            {
                new(regular ? .16 : .04, .15, pitch, .96),
                new(regular ? .32 : .22, .15, pitch, .96),
                new(.48, .32, pitch, .96) { Cents = bend ? [0, 95, 0] : null },
                new(.80, .15, pitch, .96),
            };
            new StringReview(signal, field).LightRepicks(
                run,
                new PartEvidence(stage, null),
                new Intonation(clip, signal),
                default
            );
            if (run.Count == 5)
                Check(
                    run[3].Repeated
                        && run[3].PhaseReset
                        && Math.Abs(run[3].Time - .64) < .03
                        && Math.Abs(run[2].Time + run[2].Duration - run[3].Time) < .001,
                    "light stroke ends the previous note at the attack"
                );
            return run.Count;
        }
        Check(Count() == 5, "a light repick can interrupt a louder attack");
        Check(Count(0) == 4, "a gain change without a phase reset is a held note");
        Check(Count(volume: 0) == 4, "a mute without fresh pitched energy is a release");
        Check(Count(regular: false) == 4, "no rhythm inferred from an isolated gap");
        Check(Count(confirm: false) == 4, "a second view must confirm the light pick");
        Check(Count(bend: true) == 4, "a pitch excursion remains a single note");
        // A volume cut and a short room reflection alter both stereo
        // channels. A smooth carrier should still explain the tail.
        foreach (int note in new[] { 49, 59, 64, 71, 76, 85 })
        {
            double freq = 440 * Math.Pow(2, (note + .13 - 69) / 12);
            double Gain(double t) => Math.Clamp(1 - (t - .634) * 73, .19, 1);
            var fading = SoundingString(
                _ => note + .13,
                Gain,
                extra: t => .09 * Gain(t - .037) * Math.Sin(Math.Tau * freq * (t - .037))
            );
            var inspect = new Intonation(fading, new PartialSpectrum(fading, default));
            Check(
                !inspect.Interrupted(note, .64),
                $"a detuned held string at {note} survives a volume cut with reflections"
            );
            Check(
                !inspect.Interrupted(note, .01) && !inspect.Interrupted(note, 1.48),
                "repick review needs complete windows"
            );
        }
    }

    static void CoveredRepick()
    {
        const int frame = 32,
            pitch = 68;
        var stage = new PartMap(PickupFeatures.Valid, false);
        stage.Append(
            0,
            EvidenceGrid(PartMap.Heads, (t, n, h) =>
                t == frame && n == pitch && h == (int)PartHead.Lead ? 10 : -10
            ),
            []
        );
        var support = new PartSupport(PickupFeatures.Valid);
        support.Append(
            0,
            EvidenceGrid(PartSupport.Outputs, (t, n, h) =>
                t == frame && n == pitch && (h == (int)PartHead.Lead || h == 9) ? 10 : -10
            )
        );
        var evidence = new PartEvidence(stage, null)
        {
            Support = support,
            Recovery = EvidencePicks((t, n, h) => t == frame && n == pitch && h == PluckMap.Pick ? 10 : -10),
        };

        int Count(int carrier, PartEvidence views, bool attack, bool reset = false)
        {
            var field = EvidenceTrack(
                (t, n, h) => attack && t == frame && n == pitch && h == PitchField.Attack ? 10 : -10
            );
            var clip = SoundingString(_ => carrier, phaseJump: t => t >= .64 ? 2.17 : 0);
            var signal = new PartialSpectrum(clip, default);
            List<Detection> merged = [new(.1, 1.05, carrier, .94)];
            var n = new Detection(.64, .12, pitch, .64)
            {
                PhaseReset = reset,
                Repeated = reset,
                Velocity = 74,
                Harmonics = new byte[3 * PlayedTone.Controls],
            };
            var remainder = new Unplayed(signal, field, merged, default);
            var voice = new GuitarVoice(clip, [n]);
            remainder.Confirm(merged, voice, true, views, default);
            return merged.Count;
        }

        Check(Count(pitch, evidence, false, true) == 2, "a confirmed phase reset may reuse a sounding pitch");
        Check(Count(pitch + 12, evidence, false, true) == 1, "a phase reset cannot supply a missing fundamental");
        Check(Count(pitch, evidence, true) == 2, "a short new pick can reuse the preceding note's harmonics");
        Check(Count(pitch, evidence, false) == 1, "the isolated attack must be present on the mix");
        Check(Count(pitch, evidence with { Support = null }, true) == 1, "no repick from one model alone");
        Check(
            Count(pitch + 12, evidence, true) == 1,
            "an octave alone does not establish a second underlying note"
        );
    }

    static void ContinuousVibrato()
    {
        static double Pitch(double t) => 69 + .74 * Math.Sin(Math.Tau * 5 * (t - .67));
        static short[] Curve(double t) =>
            Enumerable.Range(0, 31).Select(j => (short)Math.Round((Pitch(t + j * .02) - 69) * 100)).ToArray();
        var a = new Detection(.12, .6, 69, .87) { Cents = Curve(.12) };
        var b = new Detection(.72, .6, 69, .87) { Cents = Curve(.72) };
        static Intonation Detail(GuitarPreview clip) => new(clip, new PartialSpectrum(clip, default));
        var full = Detail(SoundingString(Pitch));
        var damped = Detail(SoundingString(Pitch, t => t > .69 && t < .74 ? 0 : 1));
        var fresh = Detail(SoundingString(Pitch, phaseJump: t => t >= .72 ? 2.5 : 0));
        Check(full.Connected(a, b), "vibrato retains its carrier across an ambiguous attack");
        Check(!damped.Connected(a, b), "a mute between same-pitch plucks breaks phase continuity");
        Check(!fresh.Connected(a, b), "a new excitation disrupts phase during vibrato");
        Check(!full.Connected(a, b with { Time = .025 }), "no extrapolation before the recording");
        Check(full.Refine(a with { Slide = true }).Cents == a.Cents, "do not rewrite a slide as vibrato");
        var wide = a with { Cents = [0, 230, 640, 720] };
        Check(full.Refine(wide).Cents == wide.Cents, "preserve wide slide data");
        var rough = a with { Cents = a.Cents!.Select(x => (short)(x * .78)).ToArray() };
        var revised = full.Refine(rough);
        double Error(Detection n) =>
            Enumerable
                .Range(5, 50)
                .Average(j =>
                    Math.Abs(NotePath.Position(n, 50 * (a.Time + .01 * j)) - 100 * (Pitch(a.Time + .01 * j) - 69))
                );
        Check(
            Error(revised) < Error(rough) * .8 && revised.Duration == rough.Duration,
            "refine vibrato depth without changing the timing"
        );
    }

    static void SeparateBends()
    {
        var clip = SoundingString(t => t < .52 ? 69 : 67, t => t < .52 ? .08 : 1);
        var signal = new PartialSpectrum(clip, default);
        var field = EvidenceTrack(
            (t, n, h) =>
                n == 67 && ((h == PitchField.Sustain && t >= 26) || (h == PitchField.Attack && t == 26)) ? 10 : -10
        );
        var review = new StringReview(signal, field);
        var picks = EvidencePicks((t, n, h) => t == 26 && n == 67 && h == PluckMap.Pick ? 10 : -10);
        var old = new Detection(.12, 1.02, 69, .92)
        {
            Cents = Enumerable.Range(0, 52).Select(i => (short)(i > 20 ? -200 : 0)).ToArray(),
        };
        var next = new Detection(.52, .66, 67, .88);
        List<Detection> notes = [old, next];
        review.PairedBends(notes, picks, default);
        Check(
            notes.Count == 2 && Math.Abs(notes[0].Duration - .4) < .021 && notes[1] == next,
            "a new down-step cannot drag the tail of the old pitch"
        );
        notes = [old, next];
        review.PairedBends(notes, null, default);
        Check(notes[0].Duration == old.Duration, "ambiguous bend remains without independent attack evidence");
        var first = new Detection(.12, .88, 67, .92) { Cents = [0, 30, 105, 182, 202, 200, 200, 202, 200, 200] };
        var second = new Detection(.13, .88, 71, .91)
        {
            Cents = [0, -20, -104, -188, -202, -200, -200, -198, -200, -201],
        };
        notes = [first, second];
        review.PairedBends(notes, picks, default);
        Check(notes.SequenceEqual([first, second]), "keep separately struck double stops that converge in pitch");
    }
}
