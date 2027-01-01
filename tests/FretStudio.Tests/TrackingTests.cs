using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Formats;
using FretStudio.Music;

static partial class Program
{
    static void PitchTracking()
    {
        const int valid = PickupFeatures.Valid,
            width = PluckMap.Pitches;
        var input = new float[PitchField.Heads * PickupFeatures.Frames * width];
        int Index(int head, int frame, int pitch) =>
            ((head * PickupFeatures.Frames + PickupFeatures.Context + frame) * width) + pitch - 40;
        var field = new PitchField(valid + 5);
        input[Index(PitchField.Attack, valid - 1, 69)] = 10;
        input[Index(7, valid - 1, 69)] = 10;
        input[Index(10, valid - 4, 69)] = 1;
        field.Append(0, input);
        Array.Clear(input);
        input[Index(7, 0, 69)] = -10;
        input[Index(11, 0, 69)] = 1;
        input[Index(12, 4, 69)] = 1;
        field.Append(valid, input);
        Check(
            field.Peak(valid, 69, PitchField.Attack) > .99 && field.Read(valid, 69, PitchField.Attack) < .51,
            "tracking does not overwrite the previous analysis block"
        );
        int bin = NotePath.Bin(69);
        Check(
            field.At(valid - 1, bin) > .99
                && field.At(valid, bin) < .01
                && field.At(-1, bin) == 0
                && field.At(valid + 5, bin) == 0
                && field.At(3, -1) == 0
                && field.Read(1, 39, 0) == 0,
            "pitch field padding"
        );
        int a = field.Fingering(new((valid - 4) / 50d, .08, 69, 1));
        int b = field.Fingering(new(valid / 50d, .08, 69, 1));
        int c = field.Fingering(new((valid + 4) / 50d, .04, 69, 1));
        Check(
            (a & 31) == 0 && (b & 31) > 10 && ((b >> 5) & 31) == 0 && ((c >> 5) & 31) > 10 && ((c >> 10) & 31) == 0,
            "compressed string posterior spans the last partial block"
        );
        input[Index(11, 0, 69)] = float.NaN;
        Throws<InvalidDataException>(() => field.Append(valid, input), "reject invalid string estimates");
        input[Index(PitchField.Attack, 0, 60)] = float.PositiveInfinity;
        Throws<InvalidDataException>(() => field.Append(valid, input), "reject invalid pitch estimates");

        var audio = new GuitarPreview();
        int samples = Math.Min(Transcriber.SampleRate, GuitarPreview.Chunk);
        var left = new short[samples];
        var right = new short[samples];
        for (int i = 0; i < samples; i++)
        {
            double phase = Math.Tau * 440 * i / Transcriber.SampleRate;
            left[i] = (short)(10800 * Math.Sin(phase) + 4900 * Math.Sin(2 * phase) + 2100 * Math.Sin(3 * phase));
            right[i] = (short)-left[i];
        }
        audio.Append(left, right);
        var signal = new PartialSpectrum(audio, default);
        var peak = signal.Find(12, 440, 10);
        Near(peak.Hz, 440, 1, "opposed stereo channels retain the fundamental");
        Check(
            peak.Level > .15 && signal.Level(12) > signal.Level(-1) && signal.At(signal.Frames).Length == 0,
            "stereo peaks survive cancellation"
        );
        var compare = new PerformanceReview(signal, default);
        Score Fragment(int fret, PlayedTone played) =>
            PerformedScore() with
            {
                Bars = [new() { Hits = [new(0, 8, [new(1, fret)]) { Performance = [played] }] }],
            };
        var correct = Fragment(3, new(1, 0, 8, 75, [200, 200]));
        compare.Annotate(correct, 0, default);
        Check(correct.Bars[0].Note.Length == 0, "a prepared bend explains the reference, not just the fret");
        var slid = Fragment(
            0,
            new PlayedTone(1, 0, 8, 75)
            {
                Slide = [0, 500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 500],
            }
        );
        compare.Annotate(slid, 0, default);
        Check(slid.Bars[0].Note.Length == 0, "the slide reaches and sustains the target pitch");
        var wrong = Fragment(3, new(1, 0, 8, 75));
        compare.Annotate(wrong, 0, default);
        Check(
            wrong.Bars[0].Note.StartsWith("待核对") && wrong.Count == 1,
            "review a sustained mismatch without changing the arrangement"
        );
        var gap = Fragment(5, new(1, 0, 3, 75));
        compare.Annotate(gap, .25, default);
        Check(gap.Bars[0].Note.Contains("休止"), "flag a release which audibly precedes the end of the reference");
        var quiet = new GuitarPreview();
        quiet.Append(new short[samples], new short[samples]);
        var blank = new PerformanceReview(new PartialSpectrum(quiet, default), default);
        wrong.Bars[0].Note = "";
        blank.Annotate(wrong, 0, default);
        Check(wrong.Bars[0].Note.Length == 0, "silence cannot suggest a missing note");
        Throws<OperationCanceledException>(
            () => compare.Annotate(wrong, 0, new CancellationToken(true)),
            "cancel recheck"
        );
        var ringing = new RingingPitch(signal, new PitchField(signal.Frames), true);
        var bell = ringing.Extend(new(.04, .26, 69, .94), signal.Frames);
        Check(
            bell.Duration > .85 && bell.Cents!.All(x => Math.Abs((int)x) < 8),
            "extend an uninterrupted held string"
        );
        Check(ringing.Extend(new(.04, .26, 69, .94), 27).Duration <= .5, "a new pick stops a ringing tail");
        PitchField Evidence(bool picked)
        {
            Array.Clear(input);
            for (int j = 0; j < 50; j++)
            {
                input[Index(PitchField.Sustain, j, 69)] = 8;
                input[Index(PitchField.Attack, j, 69)] = j == 25 && picked ? 8 : -8;
                input[Index(7, j, 69)] = 8;
            }
            var result = new PitchField(50);
            result.Append(0, input);
            return result;
        }
        var resonance = new StringReview(signal, Evidence(false));
        var context = new PartEvidence(new PartMap(signal.Frames, false), null);
        List<Detection> bass = [new(.5, .35, 50, .98)];
        List<Detection> octave = [new(.5, .35, 81, .98)];
        Check(
            resonance.SharedPick(bass, 0, 1, 25, 69, .96f, context),
            "a strong third harmonic of a new bass cannot repick the upper note"
        );
        Check(
            resonance.SharedPick(octave, 0, 1, 25, 69, .94f, context),
            "do not repick a sustained lower note when the octave comes in"
        );
        Check(
            !resonance.SharedPick(bass, 0, 1, 29, 69, .96f, context)
                && !resonance.SharedPick(bass, 0, 1, 25, 70, .96f, context),
            "independent or staggered attacks remain eligible"
        );
        RingingPitch Trace(bool second)
        {
            var v = Evidence(second);
            input[Index(PitchField.Attack, 9, 69)] = 8;
            v.Append(0, input);
            return new(signal, v, false);
        }
        var late = new Detection(.50, .39, 69, .84);
        var onset = Trace(false).EarlierAttack(late, 0);
        Near(onset.Time, .18, .001, "recover a slowly swelling pick from the same uninterrupted pitch");
        Near(onset.Time + onset.Duration, .89, .001, "an earlier attack leaves the original release intact");
        Check(
            Trace(true).EarlierAttack(late, 0) == late && Trace(false).EarlierAttack(late, 12) == late,
            "never erase a second pick or cross an occupied voice"
        );
        var repeated = late with { Repeated = true };
        Check(Trace(false).EarlierAttack(repeated, 0) == repeated, "preserve a confirmed repeated pulse");
        RingingPitch Masked(bool gap = false)
        {
            var lead = EvidenceTrack(
                (t, k, h) =>
                    k == 69 && !(gap && t is >= 14 and <= 19)
                        ? h switch
                        {
                            PitchField.Sustain or 7 => 6,
                            PitchField.Attack when t == 9 => -1.1f,
                            _ => -8,
                        }
                        : -8
            );
            return new(signal, lead, false);
        }
        var blended = EvidencePicks((t, k, h) => k == 69 && t == 9 && h == PluckMap.Pick ? 7 : -7);
        var solo = MockParts(50, -9, (t, k, h) =>
            k == 69 && (t == 9 && h == PartHead.Lead || t >= 9 && h == PartHead.LeadSound) ? 6 : -6
        );
        var recovered = Masked().EarlierAttack(late, 0, blended, solo);
        Near(recovered.Time, .18, 1e-6, "repair late mask opening with independent attack and role evidence");
        Near(recovered.Duration, .71, 1e-6, "correct the onset without moving the release");
        Check(
            Masked().EarlierAttack(late, 0, blended, context) == late
                && Masked(true).EarlierAttack(late, 0, blended, solo) == late,
            "context alone cannot bridge silence or borrow the rhythm player's attack"
        );
        Check(
            Trace(true).EarlierAttack(late, 0, blended, solo) == late
                && Masked().EarlierAttack(repeated, 0, blended, solo) == repeated,
            "the second attack survives an overlapping pluck on the full mix"
        );
        List<Detection> Held(bool picked = false, bool repeated = false)
        {
            var v = Evidence(picked);
            var review = new StringReview(signal, v);
            List<Detection> events =
            [
                new(.04, .27, 69, .91),
                new Detection(.50, .39, 69, .74) { Repeated = repeated },
            ];
            review.JoinTails(events, new(signal, v), default);
            return events;
        }
        var continuous = Held();
        Check(
            continuous.Count == 1 && Math.Abs(continuous[0].Duration - .85) < .001,
            "bridge a dropout only when the same string remains audible"
        );
        Check(
            Held(true).Count == 2 && Held(repeated: true).Count == 2,
            "a transient or verified pulse train prevents a false tie"
        );

        // The recording is A4. In the second half a whole-step bend from
        // G4 is briefly decoded as G#4 even though the G string keeps moving.
        List<Detection> Wheel(bool distinct)
        {
            Array.Clear(input);
            for (int j = 0; j < 50; j++)
            {
                input[Index(PitchField.Attack, j, 68)] = -6;
                input[Index(PitchField.Attack, j, 67)] = -7;
                input[Index(PitchField.Sustain, j, 67)] = 8;
                input[Index(PitchField.Sustain, j, 68)] = distinct ? 8 : -8;
                input[Index(PitchField.Motion, j, 67)] = 8;
                input[Index(PitchField.Shift, j, 67)] = 1.0245f;
                input[Index(7, j, 69)] = 8;
            }
            var v = new PitchField(50);
            v.Append(0, input);
            List<Detection> events =
            [
                new Detection(.04, .46, 67, .9) { Cents = [0, 125, 186, 198, 200] },
                new(.50, .39, 68, .74),
            ];
            new StringReview(signal, v).BendTails(events, new(signal, v), default);
            return events;
        }
        var bent = Wheel(false);
        Check(
            bent.Count == 1 && bent[0].Cents![^1] is > 188 and < 212 && bent[0].Pitch == 67,
            "keep a bend anchored across a false adjacent note"
        );
        Check(Wheel(true).Count == 2, "an independent adjacent sustain is not absorbed by a bend");

        List<Detection> held = [new(.04, .50, 69, .98)];
        HarmonicFit.Apply(held, signal, default);
        var profile = held[0].Harmonics!;
        Check(
            profile.Length % PlayedTone.Controls == 0
                && profile[0] > profile[1]
                && profile[1] > profile[2]
                && profile[2] > 0
                && held[0].Expression!.Length == profile.Length / PlayedTone.Controls,
            "measured harmonic balance on a single string"
        );
        var trimmed = Fragment(3, new PlayedTone(1, 0, 4, 31, [200, 200]) { Harmonics = TestTone() });
        var retained = trimmed.Bars[0].Hits.Single().Performance!;
        byte[] oldTone = retained[0].Harmonics!;
        compare.Annotate(trimmed, .14, default);
        Check(
            retained[0].Harmonics![0] > retained[0].Harmonics![1]
                && !ReferenceEquals(oldTone, retained[0].Harmonics)
                && retained[0].Length == 4
                && retained[0].Cents!.SequenceEqual<short>([200, 200])
                && retained[0].Velocity > 31
                && trimmed.Count == 1,
            "rebalance only the retained string without changing the pre-bend or duration"
        );
        var token = new CancellationToken(true);
        Throws<OperationCanceledException>(() => new PartialSpectrum(audio, token), "cancel spectrum analysis");
        Throws<OperationCanceledException>(() => HarmonicFit.Apply(held, signal, token), "cancel timbre analysis");
        var empty = new GuitarPreview();
        empty.Append(new short[samples], new short[samples]);
        held = [new(.04, .50, 69, .98)];
        HarmonicFit.Apply(held, new PartialSpectrum(empty, default), default);
        Check(held[0].Harmonics == null, "silence cannot supply a tone profile");
    }

    static void BendEvidence()
    {
        const int pitch = 72;
        const int rate = Transcriber.SampleRate;
        var input = new float[PitchField.Heads * PickupFeatures.Frames * PluckMap.Pitches];
        int Index(int head, int frame, int note) =>
            (head * PickupFeatures.Frames + PickupFeatures.Context + frame) * PluckMap.Pitches + note - 40;

        // Simulate the pitch head suggesting another pluck part-way through
        // a solo. The fundamental and its first two partials actually move
        // together by a tone in 100 ms. Both pitches are active in the map.
        var note = new Detection(.04, .46, pitch, .92)
        {
            Cents =
            [
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                18,
                58,
                103,
                156,
                183,
                187,
                188,
                188,
                187,
                191,
                192,
                191,
                188,
                179,
                179,
            ],
        };
        var samples = new short[rate];
        double phase = 0;
        for (int j = 0; j < samples.Length; j++)
        {
            double seconds = j / (double)rate;
            double hz = Guitar.Hertz(pitch) * Math.Pow(2, NotePath.Position(note, seconds * PluckMap.Hz) / 1200d);
            phase += Math.Tau * hz / rate;
            samples[j] = (short)(11200 * Math.Sin(phase) + 6100 * Math.Sin(2 * phase) + 5300 * Math.Sin(3 * phase));
        }
        var clip = new GuitarPreview();
        clip.Append(samples, samples);
        var spectrum = new PartialSpectrum(clip, default);
        for (int t = 0; t < 50; t++)
        {
            input[Index(PitchField.Sustain, t, pitch)] = 8;
            input[Index(PitchField.Motion, t, pitch)] = -6;
            input[Index(7, t, pitch)] = 7;
            input[Index(7, t, pitch + 2)] = t >= 11 ? 6 : -7;
        }
        input[Index(PitchField.Attack, 12, pitch + 2)] = 7;
        var field = new PitchField(50);
        field.Append(0, input);
        var path = new NotePath(spectrum, field);
        var rise = path.Follow(note, false);
        Check(
            rise is { Length: >= 20 } && rise[^2] > 165 && rise[11] is > 55 and < 155,
            "a connected upper partial trajectory can refute a spurious second attack"
        );

        // Stationary C under a B and a new chord. Do not create a pre-bend
        // from the other string's attack, even with a strong initial prior.
        Array.Clear(input);
        Array.Clear(samples);
        for (int j = 0; j < samples.Length; j++)
        {
            double t = j / (double)rate;
            samples[j] = (short)(
                6000 * Math.Sin(Math.Tau * Guitar.Hertz(pitch) * t)
                + (t < .42 ? 0 : 13500 * Math.Sin(Math.Tau * Guitar.Hertz(pitch - 1) * t))
            );
        }
        var chord = new GuitarPreview();
        chord.Append(samples, samples);
        for (int t = 0; t < 50; t++)
        {
            input[Index(PitchField.Sustain, t, pitch)] = 7;
            input[Index(PitchField.Motion, t, pitch)] = -5;
            input[Index(7, t, pitch)] = 7;
            input[Index(7, t, pitch - 1)] = t >= 21 ? 7 : -7;
        }
        input[Index(PitchField.Attack, 21, pitch - 1)] = 7;
        field.Append(0, input);
        var fall = note with
        {
            Cents = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -10, -28, -53, -73, -83, -94, -113],
        };
        var stable = new NotePath(new PartialSpectrum(chord, default), field).Follow(fall, false);
        Check(
            stable == null || stable.All(c => Math.Abs((int)c) < 60),
            "independent neighboring attack is not a release"
        );

        // Soft solo with no useful spectral peaks. The displacement head
        // follows its curve although event confidences have collapsed.
        var quiet = new GuitarPreview();
        Array.Clear(samples);
        quiet.Append(samples, samples);
        for (int t = 0; t < 50; t++)
        {
            for (int j = 0; j < 10; j++)
                input[Index(j, t, pitch)] = -6;
            double y = .5 + NotePath.Position(note, t) / 850d;
            input[Index(PitchField.Shift, t, pitch)] = (float)Math.Log(y / (1 - y));
            input[Index(7, t, pitch + 2)] = -6;
        }
        field.Append(0, input);
        rise = new NotePath(new PartialSpectrum(quiet, default), field).Follow(note, false);
        Check(rise is { Length: >= 20 } && rise[^2] > 158, "persistent pitch estimate preserves a very quiet bend");
    }

    static void ReturningChord()
    {
        const int rate = Transcriber.SampleRate;
        const int pitch = 64;
        int[] anchors = [70, 250, 430];
        var notes = new List<Detection>();
        foreach (int center in anchors)
        {
            foreach (int d in new[] { -50, -25, 0, 25, 50 })
                notes.Add(
                    new(
                        (center + d) / 50d,
                        .28,
                        d == 0 ? 59
                            : d < 0 ? 52
                            : 55,
                        .97
                    )
                );
            if (center < 430)
                notes.Add(new(center / 50d, .36, pitch, .96));
        }
        notes.Sort((a, b) => a.Time.CompareTo(b.Time));

        PhraseReview Prepare(bool sustain)
        {
            var pcm = new short[10 * rate];
            foreach (int center in anchors)
                for (int i = 0; i < rate / 2; i++)
                {
                    double seconds = i / (double)rate;
                    double phase = Math.Tau * Guitar.Hertz(pitch) * seconds;
                    int start = center * rate / 50 - (sustain && center == 430 ? rate / 5 : 0);
                    pcm[start + i] = (short)(
                        (11200 * Math.Sin(phase) + 4400 * Math.Sin(2 * phase)) * Math.Exp(-2 * seconds)
                    );
                }
            var audio = new GuitarPreview();
            for (int i = 0; i < pcm.Length; i += GuitarPreview.Chunk)
            {
                var samples = pcm[i..Math.Min(pcm.Length, i + GuitarPreview.Chunk)];
                audio.Append(samples, samples);
            }
            return new(notes, new PartialSpectrum(audio, default), new PluckMap(500), default);
        }
        var phrase = Prepare(false);
        bool Confirm(PhraseReview p, float onset) => p.Confirm(430, pitch, onset, .97f, .95f, .96f, false, false);
        Check(Confirm(phrase, .93f), "a quieter string with matching attacks and a recurring phrase");
        Check(!Confirm(phrase, .32f), "the phrase cannot supply an absent attack");
        Check(!Confirm(Prepare(true), .96f), "do not split a sustained string when its chord returns");
        notes.RemoveAll(n => n.Pitch == 59 && n.Time > 8);
        Check(!Confirm(Prepare(false), .98f), "leave a variation without the accompanying chord alone");
    }

    static void SplitOvertones()
    {
        const int width = PluckMap.Pitches;
        int Index(int head, int frame, int pitch) =>
            ((head * PickupFeatures.Frames + PickupFeatures.Context + frame) * width) + pitch - 40;
        List<Detection> Review(
            double detune = 0,
            bool upper = false,
            bool lead = false,
            bool repeated = false,
            bool lone = false,
            bool melody = false,
            bool bent = false,
            bool delayed = false,
            bool other = false
        )
        {
            var audio = new GuitarPreview();
            var pcm = new short[16384];
            for (int i = 0; i < pcm.Length; i++)
            {
                double phase = Math.Tau * 440 * i / Transcriber.SampleRate;
                pcm[i] = (short)(
                    4900 * Math.Sin(phase)
                    + 2500 * Math.Sin(3 * phase)
                    + 10000 * Math.Sin(2 * phase * Math.Pow(2, detune / 1200))
                );
            }
            for (int j = 0; j < pcm.Length; j += GuitarPreview.Chunk)
            {
                var chunk = pcm[j..Math.Min(pcm.Length, j + GuitarPreview.Chunk)];
                audio.Append(chunk, chunk);
            }
            var logits = new float[PitchField.Heads * PickupFeatures.Frames * width];
            Array.Fill(logits, -7, 0, 10 * PickupFeatures.Frames * width);
            var field = new PitchField(36);
            for (int frame = 8; frame <= 31; frame++)
            {
                logits[Index(PitchField.Sustain, frame, 69)] = 8;
                if (upper)
                    logits[Index(7, frame, 81)] = 8;
            }
            logits[Index(PitchField.Attack, 10, 69)] = 8;
            field.Append(0, logits);
            var root = new Detection(.20, .46, 69, .95);
            var high = new Detection(delayed ? .38 : .20, .22, 81, .76)
            {
                Repeated = repeated,
                Foreground = melody,
                Cents = bent ? [0, 112, 52] : null,
            };
            List<Detection> notes = [new(.02, .11, 64, .91)];
            if (!lone)
                notes.Add(root);
            notes.Add(high);
            notes.Add(new(.68, .06, 67, .8));
            var review = new StringReview(new PartialSpectrum(audio, default), field);
            var pair = new GuitarPair(new(audio, [high]), new(audio, [root]));
            var part =
                lead ? GuitarPart.Lead
                : melody ? GuitarPart.Mix
                : GuitarPart.Rhythm;
            review.UpperPartials(notes, part, melody ? pair : null, other ? [root] : null, default);
            return notes.Where(n => n.Strength >= NoteFusion.Floor).ToList();
        }
        static bool HasUpper(List<Detection> notes) => notes.Any(n => n.Pitch == 81);
        Check(!HasUpper(Review()), "remove a locked overtone with a clear lower pick");
        Check(HasUpper(Review(upper: true)), "keep the independently heard upper octave");
        Check(HasUpper(Review(detune: 18)), "different tuning reveals two strings");
        Check(HasUpper(Review(repeated: true)), "keep repeated strokes");
        Check(HasUpper(Review(melody: true)), "the isolated lead protects an apparent partial in the mix");
        Check(HasUpper(Review(bent: true)), "a separate bend is independent evidence");
        Check(
            Review(lone: true, lead: true).Single(n => n.Time == .20).Pitch == 69,
            "recover an octave in the solo with odd harmonics"
        );
        Check(HasUpper(Review(lone: true)), "keep an isolated high note on the accompaniment");
        Check(!HasUpper(Review(lone: true, other: true)), "reject a faint harmonic of the simultaneous solo");
        Check(!HasUpper(Review(delayed: true)), "do not steal multiple held strings for a weak harmonic");
    }

    static void ChordReach()
    {
        // An upper octave that costs five ringing voices and a quick
        // jump across the neck is optional in a layered arrangement.
        static Hit First(bool adjacent, bool layered, bool solo)
        {
            Attack Tone(int pc) =>
                new(0, 6, pc, 90, .81)
                {
                    Layered = layered,
                    Foreground = solo && pc == 72,
                    Tail = [113, 104],
                };
            List<Attack> notes = [Tone(53), Tone(57), Tone(60), Tone(65), Tone(72)];
            if (adjacent)
            {
                notes.Add(new(2, 6, 41, 90, .91) { Layered = layered, Tail = [100, 80] });
                notes.Add(new(2, 6, 48, 78, .91) { Layered = layered, Tail = [100, 80] });
            }
            return Fingering.Arrange(notes, 16, playable: true, letRing: true, secondsPerStep: .105)[0].Hits[0];
        }
        var low = First(true, true, false);
        Check(
            low.Notes.Length == 4 && low.Notes.All(t => t.Fret <= 4),
            "choose an F grip that sustains under the next bass"
        );
        Check(First(false, true, false).Notes.Length == 5, "a complete chord with time to move");
        Check(First(true, false, false).Notes.Length == 5, "keep the full chord on a single instrument");
        Check(First(true, true, true).Notes.Length == 5, "the melody takes precedence over a closer chord");
    }

    static void ChordCorrections()
    {
        const int width = PluckMap.Pitches;
        var input = new float[PitchField.Heads * PickupFeatures.Frames * width];
        int Index(int head, int frame, int pitch) =>
            ((head * PickupFeatures.Frames + PickupFeatures.Context + frame) * width) + pitch - 40;
        var clip = new GuitarPreview();
        var pcm = new short[Transcriber.SampleRate];
        for (int i = 0; i < pcm.Length; i++)
            pcm[i] = (short)(9000 * Math.Sin(Math.Tau * Guitar.Hertz(62) * i / Transcriber.SampleRate));
        clip.Append(pcm, pcm);
        var signal = new PartialSpectrum(clip, default);
        for (int t = 0; t < 50; t++)
        {
            input[Index(PitchField.Attack, t, 71)] = -7;
            input[Index(PitchField.Sustain, t, 71)] = -7;
            for (int q = 5; q < 10; q++)
                input[Index(q, t, 71)] = -8;
            input[Index(PitchField.Sustain, t, 62)] = t is >= 4 and < 38 ? 8 : -8;
            input[Index(7, t, 62)] = 8;
        }
        input[Index(PitchField.Attack, 4, 62)] = 8;
        input[Index(PitchField.Attack, 25, 53)] = 7;
        var field = new PitchField(50);
        field.Append(0, input);
        var review = new StringReview(signal, field);
        List<Detection> notes = [new(.08, .7, 48, .83), new(.08, .7, 55, .93)];
        review.ChordTones(notes, new(signal, field), new(new(50, true), null), default);
        Check(
            notes.Count == 3 && notes.Any(n => n.Pitch == 62 && n.Duration > .6),
            "a confirmed ringing chord tone may share partials with the bass"
        );
        notes = [new(.04, .5, 52, .99), new(.05, .43, 71, .8)];
        review.Aliases(notes, true, GuitarPart.Mix);
        Check(notes[1].Strength < NoteFusion.Floor, "unheard third harmonic cannot displace an open string");
        notes = [new(.04, .5, 52, .99), new Detection(.05, .43, 71, .8) { Repeated = true }];
        review.Aliases(notes, true, GuitarPart.Mix);
        Check(notes[1].Strength >= NoteFusion.Floor, "do not discard a verified repeat");
        var held = new Detection(.04, .72, 52, .92) { Cents = [0, 0, 0, 0, 0, 8, 91, 99, 99, 99, 99] };
        notes = [held, new(.47, .5, 48, .91), new(.49, .5, 53, .93), new(.51, .4, 57, .85)];
        review.Changes(notes, default);
        Check(
            notes[0].Duration < .47 && notes[0].Cents!.Max() < 60,
            "the next chord does not turn into a bend on the previous chord"
        );
        notes[0] = held with { Foreground = true };
        review.Changes(notes, default);
        Check(notes[0].Duration == held.Duration, "an independently verified melody may bend over the next chord");

        for (int t = 0; t < 50; t++)
        {
            input[Index(PitchField.Motion, t, 62)] = -8;
            input[Index(PitchField.Sustain, t, 61)] = t >= 18 ? 8 : -8;
        }
        input[Index(PitchField.Attack, 18, 61)] = 8;
        field.Append(0, input);
        var falling = new Detection(.08, .60, 62, .95) { Cents = [0, 2, 3, 3, 1, 0, 0, -3, -85, -99, -100] };
        notes = [falling, new(.36, .47, 61, .92)];
        review.NeighborTails(notes, default);
        Check(
            notes[0].Duration == falling.Duration && notes[0].Cents!.Min() > -35 && notes.Count == 2,
            "a second string one semitone away cannot pull a held D down to C sharp"
        );
        for (int t = 25; t < 35; t++)
        {
            input[Index(PitchField.Motion, t, 62)] = 8;
            input[Index(PitchField.Shift, t, 62)] = -.50f;
        }
        field.Append(0, input);
        notes[0] = falling;
        review.NeighborTails(notes, default);
        Check(notes[0] == falling, "an independent slide to unison is retained");

        short[] path = [0, 0, 0, 0, 0, 10, 65, 154, 193, 203, 211, 208, 199, 201, 197];
        notes =
        [
            new Detection(.12, .7, 41, .96) { Cents = path },
            new Detection(.13, .7, 48, .94) { Cents = path },
            new Detection(.14, .7, 53, .9) { Cents = path },
        ];
        var detected = new AnalysisResult(notes, 120, 2)
        {
            Separation = new(clip, false, [], null, Expressive: true, CheckedParts: true),
        };
        var song = detected.Arrange("平行滑音", 120, 4, 4)[0].Score;
        var opening = song.Bars.SelectMany(b => b.Hits).Single();
        Check(
            opening.Notes.Length == 3
                && opening.Notes.All(t => t.Fret > 0)
                && opening.Performance!.All(x => x.Slide != null && x.Length > 5),
            "keep the whole moving power chord"
        );
        Check(
            StringSlide.Identify([notes[0], notes[1] with { Time = .52 }], default).Count == 0,
            "unrelated chord changes do not imply a slide"
        );
        Check(
            StringSlide.Identify([notes[0] with { Pitch = 72 }, notes[1] with { Pitch = 81 }], default).Count == 0,
            "independent high double bends keep their notation"
        );
        foreach (string format in new[] { ".mid", ".musicxml", ".fret" })
        {
            var file = Write(song, format);
            var restored = ScoreFiles.Read(file).Single().Score;
            Check(
                restored.Count == 3
                    && restored
                        .Bars.SelectMany(b => b.Hits)
                        .SelectMany(h => h.Performance!)
                        .All(v => v.Slide != null && v.Slide.SequenceEqual(path)),
                format + " preserves a two-fret slide chord"
            );
        }
    }

    static void PreBentString()
    {
        short[] descent = [0, 7, 0, -24, -86, -131, -162, -194, -204, -209, -200];
        var picked = new Detection(.1, .48, 78, .96) { Cents = descent };
        var detected = new AnalysisResult([picked], 120, 2)
        {
            Separation = new(new GuitarPreview(), false, [], null, Expressive: true, CheckedParts: true),
        };
        var score = detected.Arrange("预推回落", 120, 4, 4)[0].Score;
        var hit = score.Bars[0].Hits.Single();
        var tone = hit.Notes.Single();
        var p = hit.Performance!.Single();
        Check(
            tone.Pitch() == 76 && tone.Fret > 0 && p.Cents?[0] == 200 && p.Slide == null,
            "pre-bend is written at the fret before pushing"
        );
        Check(
            p.Cents!.Select(x => x - 200).SequenceEqual(descent.Select(x => (int)x)) && descent[0] == 0,
            "preserve the exact sounding pitch, without mutating detections"
        );
        Check(
            new Follow(score, 0, 0).Target.Pitch == 78 && hit.AttackPitch(tone, 0) == 78,
            "listen for the actual pre-bent attack"
        );
        foreach (string format in new[] { ".mid", ".musicxml", ".fret" })
        {
            string file = Write(score, format);
            if (format == ".musicxml")
            {
                var xml = System.Xml.Linq.XDocument.Load(file);
                Check(
                    xml.Descendants("pre-bend").Count() == 1 && xml.Descendants("release").Any(),
                    "MusicXML writes the preparation and the release once"
                );
            }
            var read = ScoreFiles.Read(file).Single().Score;
            var n = PerformanceMap.Build(read)!.Notes.Single();
            Check(
                n.Pitch == 76
                    && n.Cents is { Length: >= 2 } c
                    && Math.Abs(c[0] - 200) <= 1
                    && Math.Abs((int)c[^1]) <= 1,
                format + " retains a pre-bent attack"
            );
        }
        bool slide = true;
        var paired = StringSlide.Release([picked, new(.1, .4, 76, .96)], 0, ref slide);
        Check(paired.Pitch == 78 && slide, "do not consume the other half of a double stop");

        // The moving string crosses the last reachable fret just before a
        // change of tempo. A second string must yield to the melody.
        var shifted = PerformedScore();
        shifted.Bars =
        [
            new()
            {
                Hits =
                [
                    new(14, 1, [new(3, 4)]) { Performance = [new(3, 0, 7, 40)] },
                    new(15, 1, [new(1, 8)])
                    {
                        Performance = [new PlayedTone(1, 0, 3, 112) { Slide = [0, 100, 200, 300] }],
                    },
                ],
            },
            new() { TempoRatio = 1.25 },
        ];
        HeldStrings.Apply(shifted, [0, 2, 3.6], default);
        double release = shifted.Bars[0].Hits[0].Performance![0].Length;
        // The 8th to 9th fret boundary occurs at 1/6 of the 325 ms glide.
        Near(release, 1 + .325 / (6 * .125), .002, "release a stationary finger at the fret crossing");
        shifted.Validate();
    }

    static void WideSlide()
    {
        int samples = Transcriber.SampleRate;
        var data = new short[samples];
        double phase = 0;
        for (int i = 0; i < data.Length; i++)
        {
            double t = (double)i / samples;
            double pitch = Guitar.Hertz(55) * Math.Pow(2, Math.Clamp((t - .2) * 3, 0, 1) * .75);
            phase += Math.Tau * pitch / samples;
            data[i] = (short)(11300 * Math.Sin(phase) + 4800 * Math.Sin(phase * 2) + 2700 * Math.Sin(phase * 3));
        }
        var audio = new GuitarPreview();
        audio.Append(data, data);
        var signal = new PartialSpectrum(audio, default);
        var ringing = new RingingPitch(signal, new PitchField(signal.Frames), true);
        var start = new Detection(.04, .28, 55, .92)
        {
            Cents = [0, 0, 0, 0, 0, 0, 0, 0, 0, 54, 108, 162, 216, 270, 324],
        };
        var end = ringing.Slide(start, signal.Frames);
        Check(end.Duration > .86 && end.Cents![^1] is > 883 and < 916, "connect a sustained nine-semitone slide");
        Check(ringing.Slide(start, 19) == start, "do not cross a fresh attack to invent a slide");
        short[] contour = [0, 0, 150, 320, 500, 660, 900, 895];
        var tone = new PlayedTone(5, 0, 18, 91).WithCurve(contour);
        var song = new Score
        {
            Bpm = 120,
            Bars =
            [
                new() { Hits = [new(4, 12, [new(5, 10)]) { Performance = [tone] }] },
                new() { TempoRatio = 1.15 },
            ],
        };
        song.Validate();
        var copy = song.Copy();
        var hit = copy.Bars[0].Hits.Single();
        hit.Performance![0].Slide![1] = 12;
        Check(tone.Slide![1] == 0 && tone.Cents == null, "copy the slide separately from bends");
        foreach (var invalid in new short[][] { [0], [0, 1201], [0, -1000], new short[257] })
        {
            hit.Performance[0] = tone with { Slide = invalid };
            Throws<InvalidDataException>(copy.Validate, "reject unreachable slides");
        }
        hit.Performance[0] = tone with { Cents = [0, 300] };
        Throws<InvalidDataException>(copy.Validate, "only one pitch path per tone");
        var motion = new FretMotion(song, new());
        foreach (double at in new double[] { 4, 10, 15, 16, 20, 21 })
        {
            var window = motion.At(at);
            Check(window.Left <= 9.00001 && window.Right >= 18.99999, "frame the whole slide across a bar");
        }
        foreach (string format in new[] { ".fret", ".mid", ".musicxml" })
        {
            var file = Write(song, format);
            var back = ScoreFiles.Read(file).Single().Score;
            var slide = back.Bars.SelectMany(b => b.Hits).Single().Performance!.Single();
            Check(
                back.Count == 1 && slide.String == 5 && slide.Cents == null && slide.Slide!.SequenceEqual(contour),
                format + " retains slide pitch range without a re-attack"
            );
            if (format == ".musicxml")
                Check(
                    File.ReadAllText(file).Contains("slide 10 → 19")
                        && !File.ReadAllText(file).Contains("bend-alter"),
                    "show a slide instead of an impossible bend"
                );
        }
        var down = song.Copy();
        var second = down.Bars[0].Hits.Single();
        second.Notes[0] = new(5, 17);
        second.Performance![0] = tone.WithCurve([0, -86, -735, -1200]);
        down.Validate();
        using var memory = new MemoryStream();
        Midi.WritePair(memory, song, down, default);
        var versions = Midi.Read(memory.ToArray(), "pair", default);
        Check(
            versions.Count == 2 && versions[1].Score.Bars[0].Hits[0].Performance![0].Slide![^1] == -1200,
            "each MIDI part uses its own pitch range, also on the reserved rhythm channels"
        );
    }

    static void ReachAndMelody()
    {
        static Fretting Grip(params int[] frets)
        {
            Fretting f = default;
            for (int s = 1; s <= frets.Length; s++)
                if (frets[s - 1] >= 0)
                    f = f.Add(new(s, frets[s - 1]), false);
            return f;
        }
        Check(Grip(1, 1, 2, 3, 3, 1).Reachable(), "barre across higher frets");
        Check(!Grip(1, 0, 1, 2, 3, 4).Reachable(), "open string interrupts a barre");
        Check(!Grip(1, 6).Reachable() && Grip(7, 12).Reachable() && !Grip(9, 15).Reachable(), "reachable spans");
        Check(!Grip(7, 8, 9, 10).Add(new(2, 8), true).Reachable(), "reserve a finger to bend");
        Check(Grip(17, 14, 17).Add(new(1, 17), true).Add(new(3, 17), true).Reachable(), "double bend");
        Check(!Grip(17, 14).Add(new(1, 17), true).Add(new(2, 14), true).Reachable(), "distant double bend");
        Attack[] passage =
        [
            new(0, 8, 81, 110, .96, Bend: true) { Foreground = true },
            new(2, 2, 47, 51, .81),
            new(9, 2, 47, 78, .97),
        ];
        var hits = Fingering.Arrange(passage, 16, playable: true, letRing: true)[0].Hits;
        Check(
            hits.Count == 2 && hits[0].Notes.Single().Pitch() == 81 && hits[1].Step == 9,
            "hold the solo instead of jumping to a bass note on the second guitar"
        );
        Attack[] quietPickup =
        [
            new(0, 6, 48, 82, .96) { Tail = [110, 90], Reduction = true },
            new(0, 5, 53, 57, .94) { Tail = [92, 77], Reduction = true },
            new(0, 4, 62, 39, .78) { Tail = [80, 56], Reduction = true },
            new(2, 1, 80, 37, .78)
            {
                Tail = [89, 16],
                Reduction = true,
                Foreground = true,
            },
        ];
        hits = Fingering.Arrange(quietPickup, 16, playable: true, letRing: true, secondsPerStep: .1)[0].Hits;
        Check(
            hits.Count == 1 && hits[0].Notes.Length == 3,
            "keep the resonant chord under a faint pickup on the second guitar"
        );
        Attack[] single =
        [
            quietPickup[^1],
            quietPickup[0] with
            {
                Step = 3,
                Pitch = 41,
            },
            quietPickup[^1] with
            {
                Step = 12,
                Pitch = 88,
            },
        ];
        hits = Fingering.Arrange(single, 16, playable: true, letRing: true, secondsPerStep: .1)[0].Hits;
        Check(hits.Count == 3, "soft isolated pickups still sound when there is no sustain to protect");
        var pedal = Fingering
            .Arrange([new(0, 4, 86), new(0, 4, 66), new(0, 4, 50)], 16, playable: true, letRing: true)[0]
            .Hits.Single();
        Check(
            pedal.Notes.OrderBy(n => n.String).SequenceEqual([new Tone(1, 22), new Tone(4, 0), new Tone(5, 21)]),
            "open D can ring between strings at frets 21 and 22"
        );
        // A seventh, very quiet pitch must not push a clearly audible
        // open low string out of the tab before the voicing search.
        List<Detection> crowded =
        [
            new(0, 1.5, 40, .64) { Velocity = 103, Expression = [127, 103, 82] },
            new(0, .4, 47, .96) { Velocity = 60 },
            new(0, .4, 52, .97) { Velocity = 52 },
            new(0, .4, 56, .91) { Velocity = 68 },
            new(0, .4, 59, .93) { Velocity = 75 },
            new(0, .4, 64, .97) { Velocity = 74 },
            new(0, .1, 69, .79) { Velocity = 15 },
        ];
        var recording = new AnalysisResult(crowded, 120, 2)
        {
            Separation = new(new(), false, [], null, Expressive: true, CheckedParts: true),
        };
        var full = recording.Arrange("延音与和弦", 120, 4, 4)[0].Score.Bars[0].Hits.Single();
        Check(
            full.Notes.Length == 6
                && full.Notes.Any(t => t.Pitch() == 40)
                && full.Notes.All(t => t.Pitch() != 69)
                && full.Performance!.Single(n => n.String == 6).Length == 12,
            "weigh the ringing root before imposing the six-string limit"
        );
        var competing = new[] { 41, 45, 50, 55, 59, 64 }.Select(p => new Attack(3, 2, p, p == 41 ? 17 : 61, .88)
        {
            Tail = [88, 22],
        });
        var pedalTone = new Attack(0, 11, 40, 112, .99) { Tail = [126, 120] };
        hits = Fingering.Arrange(competing.Prepend(pedalTone), 16, playable: true, letRing: true)[0].Hits;
        Check(
            hits.Count == 2 && hits[1].Notes.Length == 5 && hits[1].Notes.All(t => t.String != 6),
            "omit a quiet chord tone when an earlier ringing note needs that string"
        );
        List<Hit> AcrossOpenString(int step) =>
            Fingering
                .Arrange(
                    [new(0, 1, 60), new(1, 1, 64), new(step, 1, 74)],
                    16,
                    playable: true,
                    letRing: true,
                    secondsPerStep: .09
                )[0]
                .Hits;
        hits = AcrossOpenString(2);
        Check(
            hits.Count == 3
                && hits[1].Notes.Single().Fret == 0
                && Math.Abs(hits[0].Notes.Single().Fret - hits[2].Notes.Single().Fret) <= 4,
            "an intervening open E cannot hide a rushed jump to fret ten"
        );
        Check(AcrossOpenString(12)[0].Notes.Single().Fret == 1, "a rest leaves time to change hand position");
        var alternative = Fingering.Arrange([new(0, 2, 64, Bend: true)], 16, playable: true);
        Check(alternative.Single().Hits.Single().Notes.Single().Fret > 0, "re-fret open string bend");
        var timed = PerformedScore();
        timed.Bars =
        [
            new()
            {
                Hits =
                [
                    new(14, 2, [new(1, 17)])
                    {
                        Performance =
                        [
                            new(1, 0, 8, 82, [0, 100, 200, 300, 400], [126, 99, 72, 43, 5])
                            {
                                Harmonics = TestTone(5),
                            },
                        ],
                    },
                ],
            },
            new() { TempoRatio = 1.25, Hits = [new(1, 2, [new(6, 3)]) { Performance = [new(6, -.2, 2, 75)] }] },
        ];
        HeldStrings.Apply(timed, [0, 2, 3.6], default);
        var trimmed = timed.Bars[0].Hits[0].Performance![0];
        Near(trimmed.Length, 2.8, .001, "precise release across a tempo change");
        Near(trimmed.Cents![^1], 400 * .33 / .85, 1, "cut a bend in performed seconds");
        Check(
            trimmed.Expression![^1] > 65
                && trimmed.Harmonics!.Length == trimmed.Expression.Length * PlayedTone.Controls,
            "keep the matching envelope and timbre prefix"
        );
        timed.Validate();
    }

    static byte[] TestTone(int frames = 3)
    {
        var h = new byte[frames * PlayedTone.Controls];
        for (int i = 0; i < frames; i++)
        {
            int index = PlayedTone.Controls * i;
            h[index] = 255;
            h[index + 1] = 84;
            Array.Fill(h, (byte)128, index + PlayedTone.Partials, PlayedTone.Detuned);
        }
        return h;
    }

    static void StereoStrings()
    {
        const int n = 22050;
        short[] left = Enumerable
            .Range(0, n)
            .Select(i => (short)Math.Round(11000 * Math.Sin(440 * Math.Tau * i / n)))
            .ToArray();
        short[] right = Array.ConvertAll(left, x => (short)(x / 3));
        Detection Fit(short[] a, short[] b)
        {
            var clip = new GuitarPreview();
            clip.Append(a, b);
            List<Detection> list = [new(.06, .78, 69, .9)];
            HarmonicFit.Apply(list, new PartialSpectrum(clip, default), default);
            return list.Single();
        }
        var l = Fit(left, right);
        var r = Fit(right, left);
        var mono = Fit(left, left);
        var flipped = Fit(left, Array.ConvertAll(left, x => (short)-x));
        Check(
            Math.Abs(l.Pan + 80) <= 2 && Math.Abs(r.Pan - 80) <= 2 && l.Spread < 7,
            "recover left and right pickup power without fake ambience"
        );
        Check(mono.Pan == 0 && mono.Spread == 0, "mono input stays mono");
        Check(flipped.Pan == 0 && flipped.Spread >= 50, "retain a phase-opposed guitar without silent downmix");
        var score = PerformedScore();
        score.MatchTone = true;
        var tone = new PlayedTone(1, 0, 4, 97) { Harmonics = TestTone(), Pan = -80 };
        var hit = new Hit(0, 4, [new(1, 5)]) { Performance = [tone] };
        score.Bars = [new Bar { Hits = [hit] }];
        score.Validate();
        var path = Write(score, ".fret");
        var restored = ScoreFiles.Read(path).Single().Score;
        var player = new Player(restored);
        Check(player.Stereo, "native score preserves stereo controls");
        player.Play();
        var stereo = new float[17640];
        player.Render(stereo, true);
        var plain = new Player(restored);
        plain.Play();
        var single = new float[stereo.Length / 2];
        plain.Render(single);
        Near(player.State.Step, plain.State.Step, 1e-9, "one clock for both channels");
        double a = 0,
            b = 0;
        for (int i = 0; i < stereo.Length; i += 2)
        {
            a += stereo[i] * stereo[i];
            b += stereo[i + 1] * stereo[i + 1];
        }
        Check(a > b * 3 && b > 0 && single.Max() > .01, "asymmetric fitted playback and audible mono fallback");
        using var wav = new MemoryStream();
        Player.ExportWav(score, wav);
        var header = wav.ToArray();
        Check(
            BitConverter.ToInt16(header, 22) == 2
                && BitConverter.ToInt16(header, 32) == 4
                && wav.Length == 44 + 4 * (long)Math.Ceiling((score.Seconds + .4) * Player.Rate),
            "stereo WAV has complete frames at the unchanged tempo"
        );
        hit.Performance![0] = tone with { Pan = 105 };
        Throws<InvalidDataException>(score.Validate, "invalid pan");
        hit.Performance[0] = tone with { Spread = 127 };
        Throws<InvalidDataException>(score.Validate, "invalid stereo spread");
        hit.Performance[0] = tone with { Spread = 30 };
        player = new Player(score);
        player.AuditionHit(0, hit);
        player.Render(stereo, true);
        var twice = new float[stereo.Length];
        player.AuditionHit(0, hit);
        player.Render(twice, true);
        Check(stereo.SequenceEqual(twice), "no lingering stereo tail after restarting an audition");
        score.MatchTone = false;
        plain = new Player(score);
        plain.AuditionHit(0, hit);
        plain.Render(stereo, true);
        Check(
            Enumerable.Range(0, stereo.Length / 2).All(i => stereo[2 * i] == stereo[2 * i + 1]),
            "plain electric is centered"
        );
    }

    static void ToneAndPair()
    {
        Score Voice(int fret, int step) =>
            new()
            {
                Bpm = 120,
                Sound = GuitarSound.Clean,
                MatchTone = true,
                EnsembleGain = .63,
                Bars =
                [
                    new()
                    {
                        Hits =
                        [
                            new(step, 4, [new(1, fret)], 89)
                            {
                                Performance = [new(1, 0, 11, 97, null, [127, 110, 80]) { Harmonics = TestTone() }],
                            },
                        ],
                    },
                ],
            };
        var one = Voice(5, 0);
        var two = Voice(12, 2);
        one = one with { CompanionId = two.Id };
        two = two with { CompanionId = one.Id };
        one.Validate();
        var path = Path.Combine(root, "带音色.fret");
        Files.Save(path, one);
        var read = Files.ReadScore(path);
        Check(
            read.HasTone && read.MatchTone && read.EnsembleGain == .63 && read.CompanionId == two.Id,
            "save played tone and link"
        );
        var imported = ScoreFiles.Read(path).Single().Score;
        Check(imported.HasTone && imported.CompanionId == null, "a file does not link to another library");
        var clone = read.Copy();
        clone.Bars[0].Hits[0].Performance![0].Harmonics![0] = 77;
        Check(read.Bars[0].Hits[0].Performance![0].Harmonics![0] == 255, "tone control points deep copy");
        var hit = clone.Bars[0].Hits[0];
        var note = hit.Performance![0];
        foreach (int n in new[] { 0, 32, 63, 66, 129 * PlayedTone.Controls })
        {
            hit.Performance![0] = note with { Harmonics = new byte[n] };
            Throws<InvalidDataException>(clone.Validate, "reject malformed harmonic frames");
        }
        hit.Performance![0] = note;
        clone.EnsembleGain = double.NaN;
        Throws<InvalidDataException>(clone.Validate, "reject invalid part level");
        clone.EnsembleGain = null;
        clone.Bars[0].Hits.Add(hit with { Step = 6 });
        var merged = SustainEdit.Plan(clone, 0, hit, hit.Notes.Single());
        Check(merged?.First.Performance?.Single() is { Harmonics: null }, "joining attacks invalidates old timbre");

        var preview = one.Copy();
        var strum = new Hit(0, 4, [new(1, 5), new(2, 8)])
        {
            Performance =
            [
                new PlayedTone(1, 0, 3.3, 94, [0, 100, 192, 205, 17], [122, 116, 82]) { Harmonics = TestTone() },
                new PlayedTone(2, .24, 4, 68, Expression: [125, 82, 35])
                {
                    Slide = [0, -98, -195, -197],
                    Harmonics = TestTone(),
                },
            ],
        };
        preview.Bars[0].Hits[0] = strum;
        preview.Validate();
        foreach (bool fitted in new[] { false, true })
        {
            preview.MatchTone = fitted;
            var clicked = new Player(preview);
            var played = new Player(preview);
            var x = new float[Player.Rate];
            var y = new float[x.Length];
            clicked.Seek(2);
            clicked.AuditionHit(0, strum);
            clicked.Render(x);
            played.Play();
            played.Render(y);
            Check(
                x.All(float.IsFinite) && x.Max() > .001 && x.SequenceEqual(y),
                "click uses the same pitch contours, strum and tone as playback"
            );
            Check(
                clicked.State.Step == 2 && !clicked.State.Running && x.TakeLast(1024).All(a => a == 0),
                "audition releases at the played length without changing the paused cursor"
            );
            var only = strum.Notes.Single(t => t.String == 2);
            var alone = strum with
            {
                Notes = [only],
                Performance = [strum.Performance!.Single(n => n.String == 2)],
            };
            var isolated = new Player(preview with { Bars = [new() { Hits = [alone] }] });
            clicked.AuditionHit(0, strum, only);
            clicked.Render(x);
            isolated.AuditionHit(0, alone);
            isolated.Render(y);
            Check(
                x.Max() > .001 && x.SequenceEqual(y),
                "editor isolated string retains the measured dynamics, slide and tone without its chord"
            );
        }
        var both = PerformanceMap.Build(one, two)!;
        Check(
            both.Notes.Length == 2
                && both.Notes[0].String == 1
                && both.Notes[1].String == 7
                && both.Notes[0].End == 11,
            "second player cannot mute the first player's string"
        );
        Throws<InvalidDataException>(
            () => new Player(one, partner: two with { Bpm = 121 }),
            "mismatched pair tempo"
        );
        var other = two.Copy();
        other.Bars[0].TempoRatio = 1.05;
        Throws<InvalidDataException>(() => new Player(one, partner: other), "mismatched bar times");
        var duo = new Player(one, partner: two);
        var buffer = new float[Player.Rate / 2];
        duo.Play();
        duo.Render(buffer);
        double Power(int pitch)
        {
            double x = 0,
                y = 0;
            for (int i = Player.Rate / 3; i < buffer.Length; i++)
            {
                var (sin, cos) = Math.SinCos(Math.Tau * Guitar.Hertz(pitch) * i / Player.Rate);
                x += buffer[i] * cos;
                y += buffer[i] * sin;
            }
            return Math.Sqrt(x * x + y * y) / (buffer.Length - Player.Rate / 3);
        }
        Check(Power(69) > .008 && Power(76) > .008 && Power(64) < .004, "both voices sound at the requested pitch");
        Check(buffer.All(x => float.IsFinite(x) && Math.Abs(x) <= 1), "bounded paired playback");
        duo.Pause();
        duo.Render(buffer);
        Check(!duo.State.Audible && buffer.All(v => v == 0), "pause silences the virtual room");
        duo.Seek(5);
        duo.Play();
        duo.Render(buffer);
        Check(Power(69) > .004 && Power(76) > .004, "resume two independent sustains");
        duo.Configure(new(MuteGuitar: true));
        duo.Render(buffer);
        Check(buffer.TakeLast(1024).All(v => v == 0), "mute both voices without a reverb tail");
        using var wav = new MemoryStream();
        Player.ExportWav(one, wav, partner: two);
        Check(
            wav.Length == 44 + 2 * (long)Math.Ceiling((one.Seconds + .4) * Player.Rate),
            "ensemble keeps a single clock"
        );
    }
}
