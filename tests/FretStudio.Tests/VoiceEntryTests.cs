using FretStudio.Analysis;

static partial class Program
{
    static void LeadAfterSamePitch()
    {
        static GuitarPreview Hear(int pitch, Func<double, double>? level = null)
        {
            var clip = SoundingString(_ => pitch, level);
            clip.Review = new PerformanceReview(new PartialSpectrum(clip, default), default);
            return clip;
        }

        foreach (int pitch in new[] { 44, 48, 53, 58, 62, 66, 72, 78 })
        {
            // Independently prepare a known attack and a held chord. The
            // amplitude and spectrum alone must never create an extra note.
            var struck = Hear(pitch, t => t < .42 ? .09 : .72 * Math.Exp(-.41 * (t - .42)));
            var other = Hear(pitch + 5);
            var held = new Detection(.04, 1.2, pitch, .85);
            var hit = new Detection(.42, 1, pitch, .91)
            {
                Velocity = 51,
                Cents = Enumerable.Range(0, 50).Select(i => (short)(i / 4)).ToArray(),
                StringCosts = 205,
                Pan = 50,
                Spread = 23,
            };
            var later = new Detection(1.12, .24, pitch + 2, .94);
            var lead = new GuitarVoice(struck, [later], .6);
            var rhythm = new GuitarVoice(other, [held], .8);
            var pair = new GuitarPair(lead, rhythm);
            Detection[] mix = [held, hit, later];
            var result = VoiceEntries.Resolve(mix, pair, default);
            Check(
                result.Lead.Notes.Count == 2 && result.Lead.Notes[1] == later,
                "detect a lead entrance over a ringing pitch"
            );
            var added = result.Lead.Notes[0];
            Check(
                added.Pitch == pitch && added.Time == hit.Time && added.Velocity == hit.Velocity && added.Restored,
                "recover the mix stroke and dynamics"
            );
            Check(
                Math.Abs(added.Duration - .70) < 1e-8 && added.Cents!.SequenceEqual(hit.Cents.Take(35)),
                "end at the next lead attack and align pitch changes"
            );
            Check(
                added.StringCosts == 0
                    && added.Pan == 0
                    && added.Spread == 0
                    && result.Lead.EnsembleGain == .6
                    && ReferenceEquals(pair.Rhythm, result.Rhythm),
                "leave the other guitar alone and refit lead tone"
            );
            Check(
                ReferenceEquals(result, VoiceEntries.Resolve(mix, result, default)),
                "repeat review is idempotent"
            );
            Check(pair.Lead.Notes.Count == 1 && hit.Cents.Length == 50, "source detections are immutable");

            void Keep(GuitarPair source, Detection[] input, string label) =>
                Check(ReferenceEquals(source, VoiceEntries.Resolve(input, source, default)), label);
            void MainNotes(string label, params Detection[] notes) =>
                Keep(pair with { Lead = lead with { Notes = notes } }, mix, label);
            void Chords(string label, params Detection[] notes) =>
                Keep(pair with { Rhythm = rhythm with { Notes = notes } }, mix, label);
            void Listen(GuitarPreview solo, GuitarPreview backing, string label) =>
                Keep(new(lead with { Audio = solo }, rhythm with { Audio = backing }), mix, label);
            Keep(pair, [held, later], "no new attack without mix evidence");
            Keep(pair, [hit with { Strength = .46 }], "skip uncertain attacks");
            Keep(pair, [hit with { Slide = true }], "do not insert a slide");
            Keep(pair, [hit with { Cents = [0, 90, 175] }], "protect bends");
            Keep(pair, [hit with { Ring = new(1.47, .06) }], "protect ring extensions");
            Keep(pair, [hit, hit with { Time = .75 }], "do not obscure real repeat strokes");
            Keep(pair, [hit with { Time = .04 }], "handle left edge");
            Keep(pair, [hit with { Time = 1.46 }], "handle right edge");
            MainNotes("no second entry over an active voice", new Detection(.2, .6, pitch + 7, .73), later);
            MainNotes("skip short gaps", later with { Time = .62 });
            Chords("unison attack on both instruments", held with { Time = hit.Time });
            Chords("a second chord attack has its own explanation", held, hit);
            Chords("unrelated chord", held with { Pitch = pitch - 3 });
            Chords("bend on the other guitar", held with { Cents = [0, 140] });
            Chords("skip notes that stopped sounding", held with { Duration = .3 });
            Chords("do not infer an entry over silence");
            Listen(Hear(pitch), other, "a steady ringing note needs no new attack");
            Listen(Hear(pitch + 12, t => t < .42 ? 0 : .8), other, "the octave alone is insufficient");
            Listen(struck, struck, "symmetric leakage is not a separate solo entry");
            Listen(Hear(pitch, t => t < .42 || t > .55 ? 0 : .65), other, "reject short leakage");
            Listen(new GuitarPreview(), other, "missing lead review");
            Listen(struck, new GuitarPreview(), "missing backing review");
            Throws<OperationCanceledException>(
                () => VoiceEntries.Resolve(mix, pair, new CancellationToken(true)),
                "cancel lead entry review"
            );
        }
    }
}
