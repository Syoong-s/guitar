using FretStudio.Analysis;
using FretStudio.Music;

static partial class Program
{
    static void OctavesAcrossParts()
    {
        static GuitarPreview Ready(GuitarPreview sound)
        {
            sound.Review = new PerformanceReview(new PartialSpectrum(sound, default), default);
            return sound;
        }

        foreach (int root in new[] { 42, 52, 58, 64, 69, 75 })
        {
            int high = root + 12;
            var low = new Detection(.18, .95, root, .94);
            var top = new Detection(.2, .94, high, .95);
            var first = top with { Duration = .4, Velocity = 58, Cents = [0, 15, 2], StringCosts = 100 };
            var second = first with { Time = .6, Duration = .50, Velocity = 51 };
            var mix = new[] { low, top };
            var solo = Ready(
                SoundingString(_ => root, extra: t => .86 * Math.Sin(Math.Tau * Guitar.Hertz(high) * t))
            );
            var other = Ready(SoundingString(_ => high));
            var line = new GuitarVoice(solo, [first, second], .77);
            var backing = new GuitarVoice(other, [top]);
            var pair = new GuitarPair(line, backing);
            var corrected = VoiceOctaves.Resolve(mix, pair, default);
            Check(
                corrected.Lead.Notes.Count == 2
                    && corrected.Lead.Notes[0] == (first with { Pitch = root, StringCosts = 0 })
                    && corrected.Lead.Notes[1] == (second with { Pitch = root, StringCosts = 0 }),
                "separated lower octave retains original attacks, duration, dynamics and vibrato"
            );
            Check(
                pair.Lead.Notes[0] == first
                    && pair.Lead.Notes[1] == second
                    && mix[0] == low
                    && mix[1] == top
                    && ReferenceEquals(corrected.Rhythm, backing)
                    && corrected.Lead.EnsembleGain == .77,
                "octave correction is isolated to one voice"
            );

            bool Keep(GuitarVoice melody, GuitarVoice accompaniment, Detection[]? both = null)
            {
                var original = new GuitarPair(melody, accompaniment);
                return ReferenceEquals(original, VoiceOctaves.Resolve(both ?? mix, original, default));
            }
            Check(Keep(line with { Audio = other }, backing), "two actual high notes stay in unison");
            Check(Keep(line, backing with { Audio = solo }), "common spill cannot decide the register");
            Check(Keep(line, backing, [top]), "no octave invented without independent lower note");
            Check(Keep(line, backing, [low]), "require an upper note in the combined transcription");
            Check(
                Keep(line, backing, [low with { Strength = .24 }, top]),
                "weak low proposal does not displace unison"
            );
            Check(
                Keep(line, backing with { Notes = [top with { Time = .35 }] }),
                "staggered unisons stay distinct"
            );
            Check(Keep(line, backing with { Notes = [low, top] }), "already voiced octave is retained");
            Check(Keep(line with { Notes = [low, first, second] }, backing), "held lower string vetoes the change");
            Check(
                Keep(line with { Notes = [first, second with { Cents = [0, 120, 0] }] }, backing),
                "do not split pitch registers before a bend"
            );
            Check(Keep(line with { Notes = [first with { Slide = true }, second] }, backing), "protect slides");
            Check(
                Keep(line with { Notes = [first with { IndependentFundamental = true }, second] }, backing),
                "respect an independently verified high string"
            );
            Check(
                Keep(line with { Notes = [first, second] }, backing with { Audio = new GuitarPreview() }),
                "no decision without two reviews"
            );
            if (root == 64)
            {
                var changing = Ready(SoundingString(t => t < .55 ? root : high));
                Check(
                    Keep(line with { Audio = changing }, backing),
                    "a conflicting reattack prevents octave jumps"
                );
                var brief = Ready(SoundingString(t => t < .26 ? root : high));
                Check(Keep(line with { Audio = brief }, backing), "short subharmonic is insufficient");
                Throws<OperationCanceledException>(
                    () => VoiceOctaves.Resolve(mix, pair, new CancellationToken(true)),
                    "cancel repeated octave review"
                );
            }
        }
    }
}
