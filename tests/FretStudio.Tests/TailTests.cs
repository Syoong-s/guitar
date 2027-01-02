using FretStudio.Analysis;
using FretStudio.Music;

static partial class Program
{
    // The same fundamental with an independently controlled attack,
    // phase and pitch contour. Use opposing channels to catch mono folds.
    static GuitarPreview SoundingString(
        Func<double, double> pitch,
        Func<double, double>? envelope = null,
        Func<double, double>? phaseJump = null,
        Func<double, double>? extra = null
    )
    {
        const int rate = Transcriber.SampleRate;
        var left = new short[rate * 3 / 2];
        var right = new short[left.Length];
        double phase = 0;
        for (int i = 0; i < left.Length; i++)
        {
            double t = i / (double)rate;
            phase += Math.Tau * 440 * Math.Pow(2, (pitch(t) - 69) / 12) / rate;
            double a = phase + (phaseJump?.Invoke(t) ?? 0);
            double wave =
                (envelope?.Invoke(t) ?? 1) * (Math.Sin(a) + .48 * Math.Sin(2 * a) + .28 * Math.Sin(3 * a));
            left[i] = (short)Math.Round(10000 * (wave + (extra?.Invoke(t) ?? 0)));
            right[i] = (short)-left[i];
        }
        var clip = new GuitarPreview();
        clip.Append(left, right);
        return clip;
    }

    static float[] EvidenceGrid(int heads, Func<int, int, int, float> read)
    {
        var block = new float[heads * PickupFeatures.Frames * PluckMap.Pitches];
        for (int head = 0; head < heads; head++)
        for (int t = 0; t < PickupFeatures.Valid; t++)
        for (int p = 40; p <= 88; p++)
            block[((head * PickupFeatures.Frames + PickupFeatures.Context + t) * PluckMap.Pitches) + p - 40] =
                head < 10 ? read(t, p, head) : 0;
        return block;
    }

    static PitchField EvidenceTrack(Func<int, int, int, float> value)
    {
        var field = new PitchField(PickupFeatures.Valid);
        field.Append(0, EvidenceGrid(PitchField.Heads, value));
        return field;
    }

    static PluckMap EvidencePicks(Func<int, int, int, float> value)
    {
        var map = new PluckMap(PickupFeatures.Valid);
        map.Append(0, EvidenceGrid(PluckMap.Heads, value));
        return map;
    }

    static void ChordFundamentals()
    {
        const double onset = .42;
        const int rate = Transcriber.SampleRate;
        const int low = 45;
        List<Detection> Review(
            double duration,
            Detection? prior = null,
            bool octave = false,
            bool separate = false,
            bool second = false,
            bool reversed = false,
            bool sounding = false,
            int shift = 0,
            bool cancel = false,
            bool upperOnly = false
        )
        {
            int p = octave ? 52 : low;
            int[] chord = octave ? [40, 59, 64] : [52, 57, 64];
            var notes = chord.Select(f => new Detection(onset, 1.64, f, .91)).ToList();
            if (prior is { } old)
                notes.Add(old);
            if (second)
                notes.AddRange(chord.Select(f => new Detection(onset + .32, 1.2, f, .91)));
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
            var left = new short[rate * 3];
            var right = new short[left.Length];
            for (int i = 0; i < left.Length; i++)
            {
                double t = i / (double)rate - onset;
                double fundamental = Math.Tau * Guitar.Hertz(p + shift) * t;
                double target =
                    (sounding || t >= 0) && t < duration
                        ? 4250
                            * (
                                Math.Sin(fundamental)
                                + .17 * Math.Sin(5 * fundamental)
                                + .11 * Math.Sin(7 * fundamental)
                            )
                        : 0;
                double held = 0;
                if (t >= 0 && t < 1.64)
                    foreach (int note in chord)
                        held += 4600 * Math.Sin(Math.Tau * Guitar.Hertz(note) * t);
                if (upperOnly)
                    target = 0;
                left[i] = (short)(held + (separate ? .07 : 1) * target);
                right[i] = (short)((separate ? .08 : 1) * held + (reversed ? -1 : 1) * target);
            }
            var clip = new GuitarPreview();
            clip.Append(left, right);
            var signal = new PartialSpectrum(clip, default);
            ChordSustain.Apply(notes, clip, signal, new CancellationToken(cancel));
            Check(
                notes.Select(n => n.Time).SequenceEqual(notes.Select(n => n.Time).Order()),
                "chord analysis keeps time order"
            );
            return notes.Where(n => n.Pitch == p).ToList();
        }
        var bass = Review(1.6);
        Check(
            bass is [{ Duration: > 1.45 and < 1.8, IndependentFundamental: true }],
            "restore a ringing lower octave"
        );
        var soft = new Detection(onset - .02, .12, low, .42) { StringCosts = 7 };
        var restored = Review(1.6, soft, reversed: true);
        Check(
            restored is [{ Duration: > 1.4, Strength: >= NoteFusion.Floor, StringCosts: 7 }]
                && restored[0].Time == soft.Time,
            "promote rather than duplicate a weak attack across opposite phases"
        );
        var muted = Review(.22);
        Check(
            muted is [{ Duration: > .15 and < .31, IndependentFundamental: true }],
            "bass is muted while the higher strings keep ringing"
        );
        var early = Review(.22, new Detection(onset, .58, low, .92));
        Check(early is [{ Duration: > .15 and < .31 }], "vanishing odd partials confirm a short release");
        Check(Review(1.6, upperOnly: true).Count == 0, "an open fifth without its bass cannot invent the root");
        Check(Review(1.6, shift: 1).Count == 0, "a note one fret away is not the missing root");
        Check(Review(.05).Count == 0, "a short thump is not enough to add a bass string");
        Check(Review(1.6, sounding: true).Count == 0, "an earlier pedal tone is not a new pick");
        Check(Review(1.6, new(.02, 1, low, .88)) is [{ Time: .02 }], "do not duplicate a previous held string");
        Check(Review(1.6, second: true).Count == 0, "another strum bounds the observation");
        Check(Review(1.6, octave: true).Count == 0, "a second partial is not an independent voice");
        Check(
            Review(1.6, octave: true, separate: true) is [{ Duration: > 1.45 }],
            "opposite stereo directions distinguish a real octave"
        );
        Throws<OperationCanceledException>(() => Review(1.6, cancel: true), "cancel chord analysis");
    }

    static void ChordChanges()
    {
        static Hit Strike(int step, double length, params Tone[] tones) =>
            new(step, 1, tones)
            {
                Performance = tones.Select(n => new PlayedTone(n.String, 0, length, 76)).ToArray(),
            };
        static Score Trial(double stop)
        {
            var first = Strike(0, stop, new Tone(6, 2));
            var grip = Strike(4, 2, new Tone(5, 2), new Tone(4, 4), new Tone(3, 4), new Tone(2, 4), new Tone(1, 2));
            var peak = Strike(6, 2, new Tone(5, 9), new Tone(1, 14));
            var last = Strike(8, 2, new Tone(6, 7), new Tone(5, 9), new Tone(4, 9));
            var test = new Score { Bars = [new Bar { Hits = [first, grip, peak, last] }] };
            PrepareShift.Apply(test, [0, 1.6], default);
            return test;
        }
        var result = Trial(4.16);
        var moved = result.Bars[0].Hits[1];
        Check(
            moved.Notes.Select(n => n.Pitch()).SequenceEqual([47, 54, 59, 63, 66])
                && moved.Notes.Min(n => n.Fret) >= 7
                && moved.Notes.Select(n => n.String).SequenceEqual(moved.Performance!.Select(p => p.String))
                && result.Bars[0].Hits[0].Performance![0].Length == 4,
            "prepare a chord change without losing its pitches or changing the strum"
        );
        var fixedGrip = Trial(5);
        Check(
            fixedGrip.Bars[0].Hits[1].Notes[0].String == 5 && fixedGrip.Bars[0].Hits[0].Performance![0].Length == 5,
            "a revoicing cannot steal a long-held bass"
        );
    }

    static void RecoveryChannels()
    {
        var audio = new GuitarStems();
        var sample = SoundingString(_ => 69).Left[0];
        var blank = new short[sample.Length];
        audio.Preview.Append(blank, blank);
        audio.Effects.Add(sample);
        audio.Original.Add(sample);
        var features = new PickupFeatures();
        const int view = 2 * PickupFeatures.Frames * PickupFeatures.Bins;
        float[] buffer = new float[PickupFeatures.RecoveryChannels * view / 2];
        Array.Fill(buffer, float.NaN);
        Check(
            features.PrepareRecovery(audio, 0, buffer, default),
            "a note lost from the guitar mask remains available to the verifier"
        );
        Check(
            buffer.All(float.IsFinite) && buffer.AsSpan(0, view).IndexOfAnyExcept(-1f) < 0,
            "silent guitar and live effects use the same scale floor"
        );
        Check(
            buffer.AsSpan(view, view).SequenceEqual(buffer.AsSpan(2 * view, view))
                && buffer.AsSpan(2 * view, view).SequenceEqual(buffer.AsSpan(3 * view, view))
                && buffer.Max() > .7,
            "guitar plus effects, effects and mix stay aligned"
        );
        audio.Effects[0] = blank;
        audio.Original[0] = blank;
        Check(!features.PrepareRecovery(audio, 0, buffer, default), "reuse cannot invent picks in silence");
        Throws<OperationCanceledException>(
            () => features.PrepareRecovery(audio, 0, buffer, new(true)),
            "recovery analysis cancellation"
        );

        var pickup = EvidencePicks(
            (t, p, h) => p == 69 && (h == PluckMap.Ring || h == PluckMap.Pick && t == 44) ? 10 : -10
        );
        var motion = EvidencePicks((t, p, h) => p == 69 && h == PluckMap.Ring ? 10 : -10);
        var silent = EvidencePicks((_, _, _) => -10);
        float[] Carry(PluckMap picks, PluckMap tracking, PluckMap? broad = null, int from = 20)
        {
            var mask = new float[170];
            mask[2 * from] = 1;
            EffectBlend.Sustain(mask, [new(0, 1.44, 69, .94)], picks, tracking, broad);
            return mask;
        }
        var held = Carry(pickup, motion);
        Check(
            held[76] == 1 && held[92] is > 0 and < 1 && held[100] == 0,
            "effect tail follows a held tone but stops at the new pick"
        );
        Check(
            Carry(pickup, silent)[70] == 0
                && Carry(silent, motion)[70] == 0
                && Carry(silent, motion, motion)[70] == 1,
            "two independent detectors must hear the sustained effect"
        );
        Check(Carry(pickup, motion, from: 3)[50] == 0, "a short leak is never extended");
        EffectBlend.Sustain([], [new(0, 1.1, 69, .93)], pickup, motion, null);
    }

    static void BassAndBends()
    {
        var field = EvidenceTrack((_, _, _) => -10);
        StringReview Bass(bool repick)
        {
            var bass = SoundingString(
                _ => 45,
                phaseJump: t => repick && t >= .60 ? 2.1 : 0,
                extra: t => t >= .60 ? .46 * Math.Sin(Math.Tau * 220 * t) : 0
            );
            return new(new PartialSpectrum(bass, default), field);
        }
        var unchanged = Bass(false);
        Check(
            unchanged.ContinuousBass(30, 45) && !Bass(true).ContinuousBass(30, 45),
            "a higher string can join a bass without resetting its phase"
        );
        Check(
            !unchanged.ContinuousBass(2, 45) && !unchanged.ContinuousBass(30, 57),
            "phase continuity requires enough bass history"
        );
        var bent = new Detection(.08, .78, 67, .93)
        {
            Cents = [0, 70, 165, 200, 200, 200, 200, 200, 200],
            Foreground = true,
        };
        var high = new Detection(.64, .60, 69, .78);
        Check(
            StringReview.MovingVoice(bent, .4)
                && !StringReview.MovingVoice(bent with { Foreground = false }, .4)
                && !StringReview.MovingVoice(bent with { Cents = [0, 0, 110, 0, 0] }, .08),
            "a brief excursion is not a continuing lead bend"
        );
        var signal = new PartialSpectrum(SoundingString(t => 67 + Math.Clamp((t - .08) * 7, 0, 2)), default);
        var review = new StringReview(signal, field);
        List<Detection> notes = [bent, high];
        review.BendTarget(notes, null, default);
        Check(
            notes.Count == 1 && notes[0].Pitch == 67 && notes[0].Cents![^1] == 200 && notes[0].Duration > 1.1,
            "a fully reached bend continues at the destination pitch"
        );
        var second = EvidencePicks((t, p, h) => t == 32 && p == 69 && h == PluckMap.Pick ? 10 : -10);
        notes = [bent, high];
        review.BendTarget(notes, second, default);
        Check(notes.Count == 2, "an independently picked unison stays on its own string");
        notes = [bent with { Cents = [0, 140, 210, 190, 110, 0] }, high];
        review.BendTarget(notes, null, default);
        Check(notes.Count == 2, "a passing unison cannot absorb a second voice");
    }

    static float ShiftLogit(double cents) => (float)Math.Log((425 + cents) / (425 - cents));

    static void FollowMovement()
    {
        static double Excursion(double t) => 92 * Math.Sin(t * Math.Tau * 5);
        const int pitch = 67;
        var clip = SoundingString(t => pitch + Excursion(t) / 100);
        var signal = new PartialSpectrum(clip, default);
        var field = EvidenceTrack(
            (t, p, h) =>
            {
                if (p == pitch && h == PitchField.Shift)
                    return ShiftLogit(Excursion(t * .02));
                if (p == pitch && h is PitchField.Motion or PitchField.Sustain)
                    return 9;
                if (h >= 5 && Math.Abs((p - pitch) * 100 + 20 * (h - 7) - Excursion(t * .02)) < 18)
                    return 9;
                return -10;
            }
        );
        var review = new StringReview(signal, field);
        var vibrato = review.Vibrato(new(.08, 1.2, pitch, .9));
        Check(
            vibrato.Cents is { Length: >= 60 } motion && motion.Max() > 60 && motion.Min() < -60,
            "multiple rapid pitch excursions stay on a single sustained note"
        );
        var a = new Detection(.1, .3, pitch, .9) { Cents = [0, 80, 40, -40, -80, 0] };
        var slide = a with { Slide = true };
        Check(review.Vibrato(slide) == slide, "do not superimpose a vibrato on a tracked slide");

        var sustain = new PartialSpectrum(SoundingString(_ => pitch + 2), default);
        var shifted = EvidenceTrack(
            (t, p, h) =>
            {
                if (p == pitch && h == PitchField.Shift)
                    return ShiftLogit(200);
                if (p == pitch && h is PitchField.Motion or PitchField.Sustain || p == pitch + 2 && h == 7)
                    return 10;
                return -10;
            }
        );
        var held = new StringReview(sustain, shifted);
        var path = new NotePath(sustain, shifted);
        var bend = a with { Cents = [0, 140, 200, 200, 200, 200, 200] };
        var longer = held.MovingRelease(bend, 36, path);
        Check(
            longer.Duration > .51 && longer.Time + longer.Duration <= .721 && longer.Cents![^1] > 174,
            "extend the moving pitch up to the next pick, not its original fret"
        );
        Check(held.MovingRelease(bend, 21, path) == bend, "two uncertain frames alone cannot lengthen a release");
        Check(held.MovingRelease(slide, 58, path) == slide, "slides have a separate release estimate");

        var strong = MockParts(78, 0, (_, _, _) => 10);
        var reset = EvidenceTrack(
            (t, p, h) =>
                h == PitchField.Offset ? 0
                : p == pitch && (t == 36 && h == PitchField.Attack || t >= 36 && h is PitchField.Sustain or 7) ? 10
                : -10
        );
        var burst = new PartialSpectrum(SoundingString(_ => pitch, t => t < .3 || t >= .72 ? 1 : 0), default);
        var incoming = new StringReview(burst, reset);
        var old = bend with { Duration = 1.1 };
        List<Detection> notes = [old];
        incoming.Restart(notes, new(burst, reset), strong, null, default);
        Check(
            notes.Count == 2 && notes[0].Time + notes[0].Duration < .6 && Math.Abs(notes[1].Time - .72) < .001,
            "a new pick after silence must not be swallowed by the old bend"
        );
        notes = [old];
        incoming.Restart(notes, new(burst, reset), MockParts(78, 0, (_, _, _) => -10), null, default);
        Check(notes.Count == 1, "do not reattack on a single detector's vote");
        var high = EvidenceTrack(
            (t, p, h) =>
                p == pitch + 2 && (h == PitchField.Attack && t == 34 || h is PitchField.Sustain or 7) ? 10 : -10
        );
        var arrival = new Detection(.68, .52, pitch + 2, .96);
        notes = [old, arrival];
        var shared = new StringReview(sustain, high);
        shared.SharedPitch(notes, strong, null, false, default);
        Check(
            notes.Count == 2 && notes[0].Time + notes[0].Duration <= .7,
            "a fresh pick takes over from an unsupported bend"
        );
        var crossing = old with { Cents = [0, 100, 200, 200, 200, 80, 0, 0, 0] };
        notes = [crossing, arrival];
        shared.SharedPitch(notes, strong, null, false, default);
        Check(notes[0] == crossing, "do not truncate an independent string during a pitch crossing");
    }

    static void BendContinuity()
    {
        const int pitch = 66;
        var track = EvidenceTrack(
            (t, p, h) =>
                h == PitchField.Shift ? 0
                : p == pitch && (h is PitchField.Sustain or PitchField.Motion || t == 30 && h == PitchField.Attack)
                    ? 9
                : -9
        );
        var faint = EvidencePicks((t, p, h) => -9);
        var verified = EvidencePicks((t, p, h) => p == pitch && t == 30 ? 9 : -9);
        var first = new Detection(.08, .52, pitch, .97);
        var second = new Detection(.60, .74, pitch, .75) { Cents = [0, 0, 33, 150, 200, 200, 200, 150, 50, 0] };
        static double Bend(double t) => pitch + 2 * Math.Clamp(Math.Min((t - .70) / .18, (1.34 - t) / .20), 0, 1);
        List<Detection> Trace(GuitarPreview clip, Detection next, PluckMap map)
        {
            var spectrum = new PartialSpectrum(clip, default);
            List<Detection> tones = [first, next];
            var review = new StringReview(spectrum, track);
            review.JoinTails(tones, new NotePath(spectrum, track), default, map, new Intonation(clip, spectrum));
            return tones;
        }
        var fading = SoundingString(Bend, t => t < .60 ? 1 : .35);
        var joined = Trace(fading, second, faint);
        Check(
            joined.Count == 1 && Math.Abs(joined[0].Duration - 1.26) < 1e-6,
            "carry the sounding note through a delayed bend"
        );
        Check(Trace(fading, second, verified).Count == 2, "preserve a corroborated picking attack before bending");
        Check(Trace(fading, second with { Repeated = true }, faint).Count == 2, "preserve a marked repeated pick");
        Check(
            Trace(SoundingString(Bend, t => t < .6 ? 1 : .36, t => t < .6 ? 0 : 2.0), second, faint).Count == 2,
            "a phase reset under a volume drop still indicates a new pluck"
        );
        Check(
            Trace(SoundingString(Bend, t => Math.Abs(t - .60) < .033 ? 0 : 1), second, faint).Count == 2,
            "no bend across a mute"
        );
        Check(
            Trace(fading, second with { Time = .69 }, faint).Count == 2,
            "preserve a rest before the next attack"
        );
    }

    static void SlidingOrPicked()
    {
        static List<Detection> Trace(bool separate)
        {
            double Shift(double t) => separate ? (t >= .66 ? 1 : 0) : Math.Clamp((t - .44) / .22, 0, 1);
            var signal = SoundingString(t => 60 + 7 * Shift(t), t => separate && t is > .54 and < .66 ? 0 : 1);
            var travel = new FretTravel(new(signal, default), signal);
            List<Detection> notes = [new(.08, .46, 60, .97), new(.66, .74, 67, .85)];
            travel.Review(notes, default);
            Throws<OperationCanceledException>(() => travel.Review(notes, new(true)), "cancel pitch travel review");
            return notes;
        }
        Check(
            !FretTravel.Crossed([new(5204, .84f, .21f), new(5870, .65f, .26f), new(5410, .72f, .24f)], 6400, 900),
            "a lower harmony is not an intermediate pitch on the way up"
        );
        Check(
            FretTravel.Crossed([new(6820, .70f, .30f)], 7300, -900)
                && FretTravel.Crossed([new(6820, .70f, .30f)], 6400, 900)
                && !FretTravel.Crossed([new(6820, .18f, .30f), new(7281, .92f, .28f)], 7300, -900),
            "require an in-register pitch between the two attacks in either direction"
        );
        var slide = Trace(false);
        Check(
            slide.Count == 1
                && slide[0].Slide
                && slide[0].Cents![^1] is >= 681 and <= 719
                && slide[0].Duration > 1.1,
            "a connected seven-fret glissando is one gesture"
        );
        var picked = Trace(true);
        Check(
            picked.Count == 2 && !picked[0].Slide && picked[1].Pitch == 67,
            "preserve both attacks after a mute between the same two frets"
        );
    }

    static void SameFretOnTwoGuitars()
    {
        const int pitch = 65;
        static double Shift(double t) => 200 * Math.Clamp(Math.Min((t - .64) / .14, (1.26 - t) / .20), 0, 1);
        static float Logit(double cents)
        {
            double v = .5 + cents / 850;
            return (float)Math.Log(v / (1 - v));
        }
        var track = EvidenceTrack(
            (t, p, h) =>
                h switch
                {
                    PitchField.Offset => 0,
                    PitchField.Shift => Logit(Shift(t / 50.0)),
                    PitchField.Attack => p == pitch && t == 8 ? 10 : -10,
                    PitchField.Motion => p == pitch && t is >= 28 and <= 63 ? 10 : -10,
                    _ => p == pitch && t is >= 8 and <= 66 ? 10 : -10,
                }
        );
        var stem = new PartialSpectrum(SoundingString(t => pitch + Shift(t) / 100), default);
        var backing = new PartialSpectrum(SoundingString(_ => pitch), default);
        var parts = MockParts(76, 0, (_, p, h) => p == pitch ? 9 : -9);
        var first = new Detection(.16, .48, pitch, .96);
        var other = new Detection(.64, .36, pitch, .93) { Cents = [0, 90, 190, 200, 200] };
        var review = new StringReview(stem, track);
        List<Detection> chords = [first, other],
            lead = [];
        void Fit(PartialSpectrum support) =>
            review.UnisonBends(lead, chords, parts, new(stem, track), support, default);
        Fit(stem);
        Check(lead.Count == 0, "one moving string duplicated across the separator does not create a second voice");
        Fit(backing);
        Check(
            lead is [{ Time: > .14 and < .19, Duration: > .8, Cents: not null }] && lead[0].Cents!.Max() > 163,
            "restore a unison that diverges during the second strum from its earlier pick"
        );
        Fit(backing);
        Check(lead.Count == 1, "a shared bend already represented in the lead is not restored twice");
        var nextPick = new Detection(1.058, .33, pitch, .9);
        List<Detection> picked = [nextPick];
        review.UnisonBends(picked, chords, parts, new(stem, track), backing, default);
        Check(
            picked.Count == 2 && picked[1] == nextPick && picked[0].Time + picked[0].Duration <= nextPick.Time,
            "a restored unison must stop before the next independent pick"
        );
        Check(
            review.SharedAttack(lead[0], 32, backing) == null,
            "a clear solo attack needs no gain from the other guitar"
        );
        var weak = new PartialSpectrum(
            SoundingString(t => pitch + Shift(t) / 100, t => t < .64 ? .15 : 1),
            default
        );
        var masked = new StringReview(weak, track);
        var level = masked.SharedAttack(lead[0], 32, backing);
        Check(
            level is { Length: > 8 } && level[1] > .1 && level[^1] == 0,
            "shared attack estimate fades out before the next strum"
        );
        var soloSignal = new PerformanceReview(weak, default);
        List<Detection> original = [lead[0]],
            balanced = [lead[0]];
        HarmonicFit.Apply(original, soloSignal, default);
        HarmonicFit.Apply(
            balanced,
            soloSignal,
            default,
            new Dictionary<(int, int), float[]> { [(NotePath.Start(lead[0]), pitch)] = level! }
        );
        Check(
            balanced.Count == 1
                && balanced[0].Expression![2] > original[0].Expression![2]
                && balanced[0].Harmonics!.SequenceEqual(original[0].Harmonics!)
                && balanced[0].Cents!.SequenceEqual(original[0].Cents!)
                && balanced[0].Duration == original[0].Duration
                && balanced[0].Time == original[0].Time,
            "only the opening dynamics change when the backing guitar masks a solo unison"
        );
        new StringReview(backing, track).SteadyChords(chords, lead, default);
        Check(
            chords[0] == first && chords[1].Cents?.All(c => Math.Abs((int)c) < 40) == true,
            "the second guitar holds the stationary note"
        );
        chords[1] = other;
        review.SteadyChords(chords, lead, default);
        Check(chords[1] == other, "an independently moving second string retains its bend");
        var opposite = other with { Cents = [0, -60, -98, -98, -95] };
        chords[1] = opposite;
        new StringReview(backing, track).SteadyChords(chords, lead, default);
        Check(chords[1] == opposite, "preserve an independently descending second voice");
        var ringing = first with { Duration = 1.08, Cents = [0, 0, 135, 198, 198, 185], Velocity = 72 };
        var faint = new Detection(.88, .22, pitch + 14, .76) { Velocity = 21 };
        var near = faint with { Pitch = pitch + 13 };
        var reply = faint with { PhaseReset = true, Time = .92 };
        var support = new PartSupport(PickupFeatures.Valid);
        support.Append(0, EvidenceGrid(PartSupport.Outputs, (_, _, _) => -9));
        var quiet = parts with { Recovery = EvidencePicks((_, _, _) => -9), Support = support };
        List<Detection> harmonics = [ringing, faint, near, reply];
        StringReview.BendHarmonics(harmonics, chords, quiet, GuitarPart.Lead, default);
        Check(
            harmonics.SequenceEqual([ringing, near, reply]),
            "look for quiet octave shadows at the sounding pitch during a bend"
        );
        harmonics = [ringing, faint];
        StringReview.BendHarmonics(
            harmonics,
            chords,
            quiet with
            {
                Recovery = EvidencePicks((_, _, _) => 8),
            },
            GuitarPart.Lead,
            default
        );
        Check(harmonics.Count == 2, "an independent high note can accompany a bend");
        var half = first with { Duration = .92, Cents = [0, 0, 0, 0, 0, 0, 110, 200, 200, 200] };
        var restored = review.BendReturn(half, 74);
        Check(
            restored.Duration > 1.07 && Math.Abs((int)restored.Cents![^1]) < 25,
            "trace the falling part of a bend through a fade"
        );
        Check(review.BendReturn(half, 55) == half, "do not extend through the next attack");
        var staticPitch = new PartialSpectrum(SoundingString(_ => pitch + 2), default);
        Check(
            new StringReview(staticPitch, track).BendReturn(half, 74) == half,
            "a pitch estimate returning to zero cannot invent a release on an unmoving string"
        );
    }

    static void RingingOctave()
    {
        const int pitch = 65;
        var signal = SoundingString(_ => pitch);
        var spectrum = new PartialSpectrum(signal, default);
        var detail = new Intonation(signal, spectrum);
        var field = EvidenceTrack((t, p, h) => h == PitchField.Sustain && (p == pitch || p == pitch - 12) ? 9 : -9);
        var support = new PartSupport(PickupFeatures.Valid);
        support.Append(0, EvidenceGrid(PartSupport.Outputs, (_, p, _) => p == pitch + 7 ? 9 : -9));
        var views = MockParts(76, 0, (_, p, h) => p == pitch + 7 ? 10 : -10) with
        {
            Support = support,
            Recovery = EvidencePicks((_, _, _) => -9),
        };
        var bass = new Detection(.08, 1.24, pitch - 12, .97);
        var held = new Detection(.28, .40, pitch, .96);
        var again = new Detection(.68, .31, pitch, .68);
        List<Detection> Review(Detection under, Detection next, PartEvidence models)
        {
            List<Detection> notes = [under, held, next, new(.69, .27, pitch + 7, .91)];
            new StringReview(spectrum, field).RepeatedPitch(notes, models, new(spectrum, field), detail, default);
            return notes;
        }
        var filtered = Review(bass, again, views);
        Check(
            filtered.Count == 3 && filtered[1].Duration == held.Duration && filtered[2].Pitch == pitch + 7,
            "a chord change above a steady octave does not create a third pluck or prolong the higher string"
        );
        Check(
            Review(bass with { Duration = .48 }, again, views).Count == 4,
            "a stopped bass cannot explain a new attack"
        );
        Check(
            Review(bass, again with { PhaseReset = true }, views).Count == 4,
            "a phase reset above a sustained octave remains playable"
        );
        Check(
            Review(bass, again, views with { Recovery = EvidencePicks((_, p, _) => p == pitch ? 9 : -9) }).Count
                == 4,
            "a supported quiet repick survives the neighbouring attack"
        );
    }

    static void OctaveEvidence()
    {
        const int low = 52,
            high = 64;
        var strength = new PartSupport(PickupFeatures.Valid);
        // At 0.2 s both models know the lower pitch. At 0.8 s the
        // upper pitch has the much stronger attack estimate.
        float Value(int t, int p, int h) => p == high || t < 23 ? 9 : .45f;
        strength.Append(0, EvidenceGrid(PartSupport.Outputs, Value));
        var plucks = EvidencePicks(Value);
        var upper = SoundingString(_ => high);
        var bright = new PartialSpectrum(upper, default);
        var lower = new PartialSpectrum(SoundingString(_ => low), default);
        var bass = new Detection(.80, .33, low, .79) { Velocity = 32 };
        var top = new Detection(.81, .38, high, .93) { Velocity = 61 };
        double Trust(PartialSpectrum stem, Detection n, Detection other, bool known = false)
        {
            List<Detection> notes = [n, other];
            if (known)
                notes.Insert(0, n with { Time = .20, Strength = .96 });
            new OctaveReview(stem, strength, plucks).Check(notes, plucks, default);
            Check(notes[^1] == other, "the confidently picked octave is preserved");
            return notes[^2].Strength;
        }
        Check(
            Trust(bright, bass, top) < NoteFusion.Floor,
            "even overtones alone with a doubtful attack do not occupy a bass string"
        );
        Check(Trust(lower, bass, top) == bass.Strength, "independent odd overtones preserve the bass note");
        Check(
            Trust(bright, bass, top, true) == bass.Strength,
            "recognize a familiar string even when its fundamental is weak"
        );
        Check(Trust(bright, bass, top with { Time = .85 }) == bass.Strength, "keep separately picked octaves");
        Check(
            Trust(bright, bass with { Cents = [0, 25, 69, 100] }, top) == bass.Strength,
            "an independent bend cannot be folded into an upper note"
        );
        Check(
            Trust(bright, bass with { PhaseReset = true }, top) == bass.Strength,
            "a verified new stroke is stronger than an octave guess"
        );
        Throws<OperationCanceledException>(
            () => new OctaveReview(bright, strength, plucks).Check([bass, top], plucks, new(true)),
            "cancel octave review"
        );
    }

    static void MissingPassage()
    {
        const int pitch = 62;
        var clip = SoundingString(_ => pitch, t => t < .18 ? 1 : 0);
        var stem = new PartialSpectrum(clip, default);
        var audio = new GuitarStems();
        audio.Original.Add(
            SoundingString(_ => pitch, t => t is >= .32 and < .65 or >= .92 and < 1.25 ? 1 : 0).Left[0]
        );
        var support = new PartSupport(PickupFeatures.Valid);
        support.Append(0, EvidenceGrid(PartSupport.Outputs, (_, p, _) => p == pitch ? 10 : -10));
        var evidence = MockParts(78, 0, (_, _, _) => 10) with
        {
            Support = support,
            Recovery = EvidencePicks((_, _, _) => 10),
        };
        var first = new Detection(.32, .32, pitch, .96) { Velocity = 1 };
        var octave = first with { Pitch = pitch + 12 };
        var second = first with { Time = .92 };
        List<Detection> notes = [first, octave, second];
        Check(
            stem.RecoverQuietPicks([first, octave], audio, evidence, default) == null,
            "one weak attack and its octave are not a missing passage"
        );
        Check(
            stem.RecoverQuietPicks([first, second with { Velocity = 32 }], audio, evidence, default) == null,
            "an audible neighbour cannot authorize a level increase"
        );
        Check(
            stem.RecoverQuietPicks(notes, audio, evidence with { Recovery = null }, default) == null,
            "level recovery requires independent agreement"
        );
        Throws<OperationCanceledException>(
            () => stem.RecoverQuietPicks(notes, audio, evidence, new(true)),
            "cancel missing passage review"
        );
        var backup = stem.RecoverQuietPicks(notes, audio, evidence, default);
        Check(
            backup != null && notes[0] == first && stem.At(20).IsEmpty,
            "review of the original leaves the stem and the fingering candidates untouched"
        );
        var review = new PerformanceReview(stem, default);
        var selected = new List<Detection> { first with { Duration = .15 }, octave, second };
        var changed = backup!.Balance(selected, review, default);
        Check(
            changed?.Count == 2
                && selected[0] is { Velocity: > 10 and <= 42, Duration: .15, Harmonics: not null }
                && selected[2].Velocity > 10
                && selected[1] == octave,
            "restore only confirmed, played notes after fingering"
        );
        var louder = new List<Detection> { first with { Velocity = 44 }, octave };
        Check(
            backup.Balance(louder, review, default) == null && louder[0].Velocity == 44,
            "never override a clearly heard string after a chord has changed"
        );
        var pure = SoundingString(_ => pitch, _ => 0, extra: t => Math.Sin(Math.Tau * 293.66 * t));
        Check(
            stem.RecoverFromMix([first, second], pure.Left, default) == null,
            "a continuous tone with no pluck or overtones cannot fill a gap"
        );
        var bare = SoundingString(_ => pitch);
        Check(
            stem.RecoverFromMix([first, second], bare.Left, default) == null,
            "a chord held across the gap does not count as a new attack"
        );
    }

    static void RecoverHeldChord()
    {
        LongBassRelease();
        static Detection String(bool mute = false, bool pick = false, bool foreground = false)
        {
            var wave = SoundingString(_ => 69, t => mute && t >= .74 ? .35 : 1);
            var signal = new PartialSpectrum(wave, default);
            var field = EvidenceTrack(
                (t, k, h) =>
                    k == 69
                    && (h == 7 || h == PitchField.Sustain || h == PitchField.Attack && (t == 6 || pick && t == 38))
                        ? 8
                        : -8
            );
            var review = new StringReview(signal, field);
            List<Detection> notes = [new(.125, .625, 69, .94) { Foreground = foreground }, new(1.25, .16, 71, .9)];
            review.ContinueString(notes, default);
            return notes[0];
        }
        var continued = String();
        Check(
            continued.Ring is { End: 1.25 } && continued.Duration == .625,
            "steady high string proposes a later release without changing the attack search"
        );
        Check(
            String(mute: true).Ring == null && String(pick: true).Ring == null,
            "do not bridge a palm mute or a renewed attack"
        );
        Check(String(foreground: true).Ring == null, "a backing chord must not extend the foreground solo");
        static Score Realise(Detection first, bool blocked)
        {
            var voice = new Tone(1, 5);
            var next = blocked ? new Tone(1, 8) : new Tone(2, 8);
            var s = new Score
            {
                Title = "共鸣",
                Bpm = 120,
                Bars = [new() { Hits = [new(1, 5, [voice]), new(7, 3, [next])] }],
            };
            Dictionary<(int Step, int Pitch), Detection> data = new()
            {
                [(1, 69)] = first,
                [(7, next.Pitch())] = new(.875, .375, next.Pitch(), .89),
            };
            ExpressiveTab.Attach(s, data, 0, .125, default, playable: true);
            s.Validate();
            return s;
        }
        var free = Realise(continued, false);
        var used = Realise(continued, true);
        Near(
            free.Bars[0].Hits[0].Performance![0].Length,
            9,
            .0001,
            "let the confirmed string ring across another fret"
        );
        Near(
            used.Bars[0].Hits[0].Performance![0].Length,
            5,
            .0001,
            "an optional sustain may not take the next string"
        );
        Check(used.Count == 2 && free.Count == 2, "release review leaves the attacks unchanged");
    }

    static void LongBassRelease()
    {
        const int rate = Transcriber.SampleRate,
            pitch = 42;
        static StringReview Hear(bool mute = false, bool reset = false, float? attack = null, bool repick = false)
        {
            var clip = new GuitarPreview();
            double f = Guitar.Hertz(pitch);
            for (int from = 0; from < 7 * rate; from += GuitarPreview.Chunk)
            {
                var left = new short[Math.Min(7 * rate - from, GuitarPreview.Chunk)];
                var right = new short[left.Length];
                for (int i = 0; i < left.Length; ++i)
                {
                    double t = (from + i) / (double)rate;
                    if (t >= 6.35 || mute && t is >= 5 and < 5.16)
                        continue;
                    double phase = Math.Tau * f * t + (reset && t >= 5 ? Math.PI : 0);
                    double volume = repick && t >= 5.4 ? 1.4 : 1;
                    left[i] = (short)(12000 * volume * Math.Exp(-.21 * t) * Math.Sin(phase));
                    right[i] = (short)-left[i];
                }
                clip.Append(left, right);
            }
            var spectrum = new PartialSpectrum(clip, default);
            var field = new PitchField(spectrum.Frames);
            if (attack is { } logit)
            {
                const int first = 2 * PickupFeatures.Valid;
                field.Append(
                    first,
                    EvidenceGrid(PitchField.Heads, (t, p, h) =>
                        first + t == 270 && p == pitch && h == PitchField.Attack ? logit : -10
                    )
                );
            }
            return new StringReview(spectrum, field);
        }
        var held = Hear();
        Detection Try(StringReview review, double length = 5, bool next = false)
        {
            List<Detection> notes = [new(0, length, pitch, .91)];
            if (next)
                notes.Add(new(5.46, .3, pitch, .87));
            review.ContinueString(notes, default);
            return notes[0];
        }
        var note = Try(held);
        Check(
            note.Ring is { End: > 6.25 and < 6.45 } && note.Duration == 5,
            "a decaying low string outlasts the initial five-second window"
        );
        Check(Try(held, next: true).Ring is { End: >= 5.4 and <= 5.46 }, "stop at the next pluck");
        Check(Try(held, 4.86).Ring == null, "ordinary releases still need sustained pitch votes");
        Check(Try(Hear(mute: true)).Ring == null, "a silent gap separates same-pitch notes");
        Check(Try(Hear(reset: true)).Ring == null, "a phase reset ends an apparently sustained tone");
        Check(Try(Hear(attack: 1)).Ring is { End: > 6.25 }, "continuous decay survives an ambiguous attack");
        Check(Try(Hear(attack: 1, repick: true)).Ring is { End: <= 5.4 }, "a new envelope confirms a soft pick");
        Check(Try(Hear(attack: 3)).Ring is { End: <= 5.4 }, "a strong onset still limits the tail");
        var score = new Score
        {
            Title = "延音",
            Bpm = 120,
            Bars = [new() { Hits = [new(0, 16, [new Tone(6, 2)])] }, new(), new(), new()],
        };
        ExpressiveTab.Attach(score, new() { [(0, pitch)] = note }, 0, .125, default, playable: true);
        score.Validate();
        Check(
            score.Count == 1 && score.Bars[0].Hits[0].Performance![0].Length * .125 is > 6.25 and < 6.45,
            "keep one playable attack through the final decay"
        );
    }

    static void MissingStrings()
    {
        const int pitch = 67;
        var clip = SoundingString(_ => pitch, t => t >= .3 && t < 1 ? 1 : 0);
        var spectrum = new PartialSpectrum(clip, default);
        var track = EvidenceTrack(
            (t, p, h) =>
                h is PitchField.Shift or PitchField.Offset ? 0
                : p == pitch
                && (h == PitchField.Attack && t == 15 || t is >= 15 and < 50 && h is PitchField.Sustain or 7)
                    ? 10
                : -10
        );
        var parts = MockParts(78, -10, (_, p, h) => p == pitch && h == PartHead.Attack ? 10 : -10);
        var network = EvidencePicks(
            (t, p, h) =>
                p == pitch && (h == PluckMap.Ring && t is >= 15 and < 50 || t == 15 && h != PluckMap.Ring)
                    ? 10
                    : -10
        );
        var path = new NotePath(spectrum, track);
        var review = new StringReview(spectrum, track);
        var empty = new Unplayed(spectrum, track, [], default);
        var quiet = new PartialSpectrum(SoundingString(_ => pitch, _ => 0), default);
        var secondary = new Unplayed(quiet, track, [], default);
        Check(
            empty.Unexplained(15) > .3 && secondary.Unexplained(15) == 0,
            "a silent stem cannot request extra notes"
        );
        List<Detection> heard = [];
        void Restore(PluckMap net, bool isolated = false)
        {
            review.RestorePicks(heard, path, empty, parts, net, network, GuitarPart.Mix, null, isolated, default);
        }
        Restore(EvidencePicks((_, _, _) => -10));
        Check(heard.Count == 0, "a single pitch estimate cannot stand in for a missing pluck");
        Restore(network);
        Check(
            heard is [{ Restored: true, Pitch: pitch, Duration: > .64 and < .78 }],
            "a corroborated missing string gets its measured release"
        );
        Restore(network);
        Check(heard.Count == 1, "revisiting a confirmed pick is idempotent");
        heard = [new(.28, .16, pitch, .38)];
        Restore(network);
        Check(heard.Count == 1 && heard[0].Restored, "a weak proposal is replaced in place");
        List<Detection> silent = [];
        new StringReview(quiet, track).RestorePicks(
            silent,
            new(quiet, track),
            secondary,
            parts,
            network,
            network,
            GuitarPart.Mix,
            null,
            false,
            default
        );
        Check(silent.Count == 0, "even two networks cannot put a silent note on the score");

        var independent = new Detection(.3, .7, pitch, .92)
        {
            Velocity = 110,
            Harmonics = TestTone(),
            Foreground = true,
        };
        var pair = new GuitarPair(new(clip, [independent]), new(clip, []));
        List<Detection> merged = [new(.3, .24, pitch, .91)];
        var covered = new Unplayed(spectrum, track, merged, default);
        covered.Project(merged, pair, network, default);
        Check(
            merged.Count == 1 && merged[0].Duration > .65,
            "keep the audible part of an already picked string after the chord fades"
        );
        covered.Project(merged, pair, network, default);
        Check(merged.Count == 1, "the independent projection does not double the attack");
        merged.Clear();
        covered.Project(merged, pair, network, default);
        Check(
            merged.Count == 1 && merged[0].Restored && merged[0].Foreground,
            "an exposed independent melody also has a place in the reduction"
        );
        merged.Clear();
        secondary.Project(merged, pair, network, default);
        Check(merged.Count == 0, "a silent region of the reduction cannot borrow an unrelated string");
    }

    static void FallingSlide()
    {
        static List<Detection> Run(bool falling, bool repick, int pitch = 69)
        {
            double Fall(double t) => falling ? Math.Clamp((t - .76) * 40, 0, 8) : 0;
            double Level(double t) =>
                repick && t is > .815 and < .856 ? 0
                : t >= .96 ? 0
                : 1;
            var wave = SoundingString(t => pitch - Fall(t), Level);
            var motion = new FretTravel(new(wave, default), wave);
            short[] trace = new short[44];
            for (int j = 0; j < 10; j++)
                trace[34 + j] = (short)(-68 * Math.Min(j, 9 - j));
            List<Detection> notes = [new(.08, .86, pitch, .94) { Cents = trace }, new(.99, .32, 62, .9)];
            motion.Review(notes, default);
            return notes;
        }
        var slide = Run(true, false);
        Check(
            slide.Count == 2
                && slide[0].Slide
                && slide[0].Cents![^1] < -510
                && slide[1].Pitch == 62
                && slide[1].Time == .99,
            "falling away from a sustained tone does not reset its pitch at release"
        );
        Check(
            !Run(false, false)[0].Slide && !Run(true, true)[0].Slide,
            "only uninterrupted measured travel can turn a dip into a slide"
        );
        Check(!Run(true, false, 45)[0].Slide, "do not fall below the available frets");
    }

    static void NarrowStereo()
    {
        const int n = StageDirection.Block;
        static StageDirection Scene(int blocks = 12, float agreement = 1, float bias = .44f, float drift = 0)
        {
            var pairs = new StageDirection(blocks * n);
            pairs.Analyze(
                (t, _, frame) =>
                {
                    float offset = drift * (t / n % 2 == 0 ? 1 : -1);
                    foreach (int side in new[] { 1, -1 })
                    {
                        float x = offset + .041f * side;
                        float l = 1 - x,
                            r = 1 + x;
                        frame.Include(l, r, agreement * l * r, .5f + side * bias);
                    }
                },
                default
            );
            return pairs;
        }
        var focus = Scene().Focus(n);
        Check(
            focus.Trust > .99 && Math.Abs(focus.Lead - .041) < .00001 && Math.Abs(focus.Rhythm + .041) < .00001,
            "stable narrow pair corroborated by both roles"
        );
        Check(!Scene(4).HasFocus, "a brief stereo effect must not trigger narrow projection");
        Check(!Scene(bias: .08f).HasFocus, "narrow pair needs distinct role evidence");
        Check(!Scene(drift: .010f).HasFocus, "reject moving peaks in a near-mono recording");
        Check(
            !Scene(agreement: .998f).HasFocus,
            "a small phase mismatch can generate loud cancelling copies on close axes"
        );
        var track = new StageDirection(150 * n);
        track.Analyze(
            (t, _, frame) =>
            {
                foreach (float x in new[] { -.041f, .041f })
                {
                    float l = 1 - x,
                        r = 1 + x;
                    float agreement = t < 60 * n ? .994f : 1;
                    frame.Include(l, r, agreement * l * r, x < 0 ? .05f : .95f);
                }
            },
            default
        );
        Check(!track.Separates(0) && track.Separates(n * 148), "expire room energy with the panning history");
    }

    static void StringMute()
    {
        static bool Dip(int pitch, Func<double, double> gain, double time = .64)
        {
            var clip = SoundingString(_ => pitch, gain);
            return new Intonation(clip, new PartialSpectrum(clip, default)).MutedBetween(pitch, time);
        }
        foreach (int pitch in new[] { 60, 71, 83 })
        {
            Check(Dip(pitch, t => t is > .630 and < .644 ? 0 : 1), "same-phase return after a short mute");
            Check(!Dip(pitch, t => t > .634 ? .20 : 1), "gain step has no intermediate mute");
            Check(!Dip(pitch, _ => 1), "do not trigger on a carrier zero crossing");
            Check(!Dip(pitch, t => t > .634 ? 0 : 1), "a silence without a return is a release");
        }
        Check(!Dip(72, _ => 1, .001) && !Dip(72, _ => 1, 1.499), "both sides of the mute must be readable");
        Check(!Dip(43, t => t is > .630 and < .644 ? 0 : 1), "insufficient periods for a short bass mute");
    }

    static void ChordReturn()
    {
        const int pitch = 72,
            frame = 25,
            repeat = 46;
        var direction = new StageDirection(100);
        direction.Analyze(
            (_, _, block) =>
            {
                block.Include(.8f, 1.2f, .96f, .95f);
                block.Include(1.2f, .8f, .96f, .05f);
            },
            default
        );
        var clip = SoundingString(
            _ => pitch,
            t =>
                t is > .50 and < .84 or > .92 and < 1.26 ? 1
                : t is > .415 and < .48 ? .06
                : 0
        );
        var signal = new PartialSpectrum(clip, default);
        List<Detection> Run(
            bool echo = false,
            bool prior = false,
            bool related = true,
            bool proven = true,
            bool own = false,
            bool high = true
        )
        {
            var field = EvidenceTrack(
                (t, p, h) =>
                {
                    if (p != pitch)
                        return -10;
                    if (h == PitchField.Attack && t == frame)
                        return echo || prior ? 8f : 2.35f;
                    if (h == PitchField.Attack && t == repeat)
                        return 9;
                    return
                        (h == PitchField.Sustain || h >= 5)
                        && (t >= frame && t < frame + 16 || t >= repeat && t < repeat + 16)
                        ? 8
                        : -10;
                }
            );
            var stage = new PartMap(PickupFeatures.Valid, false);
            stage.Append(0, EvidenceGrid(PartMap.Heads, (t, p, h) =>
                {
                    if (p != pitch)
                        return -10;
                    if (t == frame - 4 && h == (int)(own ? PartHead.Rhythm : PartHead.Lead))
                        return 10;
                    return h == (int)PartHead.Rhythm && (t == repeat || t == frame && proven) ? 8 : -10;
                }), []);
            List<Detection> notes =
            [
                new(.48, .34, 60, .88),
                new(.5, .34, 67, .91),
                new(.90, .34, 60, .87),
                new(.92, .34, related ? 67 : 66, .88),
                new(.92, .34, pitch, .94),
            ];
            if (echo)
                notes.Add(new(.42, .08, pitch, .96));
            if (prior)
                notes.Add(new(.24, high ? .26 : .39, pitch, .87));
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
            new StringReview(signal, field).ChordTones(
                notes,
                new NotePath(signal, field),
                new PartEvidence(stage, null),
                default,
                rhythm: direction
            );
            return notes.Where(n => n.Pitch == pitch && n.Time < .88).ToList();
        }
        Check(Run().Single().Time == .50, "repeated strum recovers a corroborated upper octave");
        Check(
            Run(related: false).Count == 0 && Run(proven: false).Count == 0,
            "a harmonic needs a matching chord and onset"
        );
        Check(Run(echo: true).Single().Time == .50, "align a quiet reflection to the real strum only once");
        Check(Run(echo: true, own: true).Single().Time == .42, "preserve an independent early rhythm attack");
        Check(
            Run(prior: true).Count == 2 && Run(prior: true, high: false).Count == 1,
            "allow touching chords but not a ringing string"
        );
    }

    static void CoincidentStereo()
    {
        const int n = StageDirection.Block;
        static StageDirection Scene(
            float separation,
            bool overlap = true,
            float agreement = 1,
            bool reverse = false
        )
        {
            var result = new StageDirection(110 * n);
            result.Analyze(
                (t, _, frame) =>
                {
                    float direction = reverse && t >= 55 * n ? -1 : 1;
                    void Peak(float side, float chance)
                    {
                        float left = 1 - side,
                            right = 1 + side;
                        frame.Include(left, right, left * right * agreement, chance);
                    }
                    if (overlap || t < 55 * n)
                        Peak(direction * .6f * separation, .93f);
                    if (overlap || t >= 55 * n)
                        Peak(-direction * .4f * separation, .05f);
                },
                default
            );
            return result;
        }
        var image = Scene(.115f);
        var focus = image.Focus(3 * n);
        Check(
            focus.Trust > .99 && Math.Abs(focus.Lead - .069) < .0001 && Math.Abs(focus.Rhythm + .046) < .0001,
            "resolve two close stable directions"
        );
        var projector = new StereoFocus.Projection(focus);
        float u = 0,
            ui = 0,
            v = 0,
            vi = 0;
        // Two instruments occupy one FFT bin with distinct phases.
        float a = focus.Lead,
            b = focus.Rhythm;
        projector.Apply(2 - a - b, 1 + 2 * a - 3 * b, 2 + a + b, 1 - 2 * a + 3 * b, ref u, ref ui, ref v, ref vi);
        Check(
            Math.Abs(u - (1 - a)) < .0001
                && Math.Abs(v - (1 + a)) < .0001
                && Math.Abs(ui + 2 * (1 - a)) < .0001
                && Math.Abs(vi + 2 * (1 + a)) < .0001,
            "preserve both quadratures of the solo during a unison"
        );
        u = ui = v = vi = .3f;
        projector.Apply(1, 0, -1, 0, ref u, ref ui, ref v, ref vi);
        Check(u == .3f && ui == .3f && v == .3f && vi == .3f, "cancellation cannot amplify the residual");
        Check(Scene(.5f, false).Focus(55 * n) == default, "one guitar moving between phrases is not simultaneous");
        Check(Scene(.06f).Focus(20 * n) == default, "avoid the ill-conditioned near-mono projection");
        Check(Scene(.27f, agreement: .83f).Focus(65 * n) == default, "reject diffuse stereo even with two peaks");
        var changed = Scene(.44f, reverse: true);
        Check(changed.Focus(0).Lead > 0 && changed.Focus(109 * n).Lead < 0, "expire stale stereo evidence");
    }

    static void StableStereo()
    {
        const int n = StageDirection.Block;
        static StageDirection Layout(int low = 18, int high = 42, double cross = 21, bool flip = false)
        {
            var layout = new StageDirection(n * 81);
            layout.Analyze(
                (i, h, _) =>
                {
                    bool front = flip && i >= 40 * n;
                    h[low] = new()
                    {
                        Left = 49,
                        Right = 9,
                        Cross = cross,
                        Lead = front ? 10 : 27,
                        Rhythm = front ? 27 : 10,
                    };
                    h[high] = new()
                    {
                        Left = 9,
                        Right = 49,
                        Cross = cross,
                        Lead = front ? 27 : 10,
                        Rhythm = front ? 10 : 27,
                    };
                },
                default
            );
            return layout;
        }
        var pair = Layout();
        foreach (int t in new[] { -2, 0, 7, 41 * n, 80 * n + 1, 81 * n + 2 })
        {
            var p = pair.At(t);
            Check(
                p is { Lead: < -.38f, Rhythm: > .38f, Trust: > .92f },
                "two steady parts have separate positions even at the edges"
            );
        }
        Check(new StageDirection(0).At(0) == default, "empty stage");
        Check(Layout(30, 30).At(0).Trust == 0, "a mono guitar cannot be split by its direction");
        Check(Layout(8, 27).At(0).Trust == 0, "both clusters on the same side");
        Check(Layout(cross: 6).At(0).Trust == 0, "ignore diffuse stereo reverberation");
        var swapped = Layout(flip: true);
        Check(
            swapped.At(0).Lead < 0 && swapped.At(80 * n).Lead > 0,
            "the first verse need not determine the last verse"
        );
        for (int i = 36 * n; i <= 44 * n; i++)
        {
            var p = swapped.At(i);
            if (p.Trust > .001f && Math.Abs(p.Lead - p.Rhythm) < .74f)
                throw new Exception("swapping performers generated an imaginary center");
        }
        var filter = new StereoProfile();
        filter.Update(default);
        var neutral = filter.Matrix(.5f, 18);
        filter.Correct(pair.At(30 * n));
        var l = filter.Matrix(.5f, 18);
        var r = filter.Matrix(.5f, 42);
        Check(l.LL > neutral.LL && r.LL < neutral.LL, "long-term panning resolves local ties");
        filter.Update(default);
        filter.Correct(default);
        Check(filter.Matrix(.5f, 18) == neutral, "no historical boost when direction becomes unreliable");
        try
        {
            pair.Analyze((_, _, _) => throw new Exception("unexpected scan"), new CancellationToken(true));
            throw new Exception("stage analysis ignored cancellation");
        }
        catch (OperationCanceledException) { }
    }
}
