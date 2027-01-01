using FretStudio.Analysis;
using FretStudio.Music;
using static FretStudio.Analysis.PluckMap;

static partial class Program
{
    static GuitarStems TestSignal(short[] pcm)
    {
        var audio = new GuitarStems();
        for (int begin = 0; begin < pcm.Length; begin += GuitarPreview.Chunk)
        {
            var part = pcm[begin..Math.Min(begin + GuitarPreview.Chunk, pcm.Length)];
            audio.Preview.Append(part, part);
            audio.Original.Add(part);
            audio.Effects.Add(new short[part.Length]);
        }
        return audio;
    }

    static void PluckDecoding()
    {
        // Supply controlled network outputs to the real decoder. No native
        // inference runtime or microphone is needed for these regressions.
        const int frames = 90,
            key = 69;
        static PluckMap Map(int[] picks, int[]? releases = null)
        {
            var logits = Enumerable.Repeat(-10f, Heads * PickupFeatures.Frames * Pitches).ToArray();
            int Index(int t, int head) =>
                (head * PickupFeatures.Frames + t + PickupFeatures.Context) * Pitches + key - 40;
            for (int t = 0; t < frames; t++)
            {
                if (t >= 5 && t < 83 && releases?.Contains(t) != true)
                    logits[Index(t, Ring)] = 10;
                if (picks.Contains(t))
                    logits[Index(t, Pick)] = 10;
                logits[Index(t, Displacement)] = 0;
            }
            var map = new PluckMap(frames);
            map.Append(0, logits);
            Check(
                map.Read(-1, key) == 0 && map.Read(frames, key) == 0 && map.Read(0, 39) == 0,
                "pitch map boundary"
            );
            return map;
        }
        static AnalysisResult Run(PluckMap map, short[] signal, CancellationToken cancel = default)
        {
            Dictionary<PitchView, PluckMap> source = new() { [PitchView.Original] = map };
            return new PluckConsensus(source, null, true, source).Decode(
                TestSignal(signal),
                false,
                false,
                [],
                [],
                cancel
            );
        }
        var pcm = Enumerable
            .Range(0, frames * 441)
            .Select(i =>
                i < 5 * 441 || i > 83 * 441
                    ? (short)0
                    : (short)(10000 * Math.Sin(440 * Math.Tau * i / Transcriber.SampleRate))
            )
            .ToArray();
        var sustain = Run(Map([5, 19, 39, 67]), pcm);
        Check(sustain.Detections.Count == 1 && sustain.Separation!.Held == 3, "flat held tone has one attack");
        Near(sustain.Detections[0].Duration, 1.56, .001, "flat held duration");
        var strokes = Run(Map([5, 11, 17, 23, 29, 35]), pcm);
        Check(strokes.Detections.Count == 6, "regular tremolo preserved even through compression");
        Check(
            strokes.Detections.Take(5).All(n => Math.Abs(n.Duration - .12) < .001),
            "same pitch releases on re-pick"
        );
        var muted = (short[])pcm.Clone();
        Array.Clear(muted, 26 * 441, 13 * 441);
        var separated = Run(Map([5, 39], Enumerable.Range(26, 13).ToArray()), muted);
        Check(separated.Detections.Count == 2, "two attacks with a muted gap");
        Throws<InvalidDataException>(() => Run(Map([]), pcm), "no attack from sustain alone");
        Throws<OperationCanceledException>(() => Run(Map([5]), pcm, new(true)), "decoder cancellation");
        var invalid = new float[Heads * PickupFeatures.Frames * Pitches];
        invalid[PickupFeatures.Context * Pitches] = float.NaN;
        Throws<InvalidDataException>(() => new PluckMap(1).Append(0, invalid), "bad inference output");

        Attack[] parts = [new(0, 8, 71, 101, .99, Bend: true), new(2, 2, 47, 35, .63), new(8, 2, 52, 76, .86)];
        Check(
            ExpressiveTab.Lead(parts, .125).Select(a => a.Pitch).SequenceEqual([71, 52]),
            "lead survives a backing pluck"
        );
        Check(ExpressiveTab.Focus(parts, .125).Count() == 2, "omit weak doubling, keep the quiet phrase");
        Attack[] arpeggio =
        [
            new(0, 10, 64, Preferred: new Tone(1, 0)),
            new(2, 1, 53, Preferred: new Tone(4, 3)),
            new(4, 2, 65),
        ];
        var arranged = Fingering.Arrange(arpeggio, 16, letRing: true);
        Check(arranged[0].Hits[2].Notes[0].String != 1, "ring through intervening attacks without refretting");
    }

    static void DelayRecognition()
    {
        const int rate = Transcriber.SampleRate,
            lag = rate / 5;
        var rng = new Random(5800);
        var dry = Enumerable.Range(0, rate * 5).Select(i => (short)rng.Next(-9000, 9001)).ToArray();
        var echo = (short[])dry.Clone();
        for (int i = lag; i < echo.Length; i++)
            echo[i] += (short)(dry[i - lag] * .68);
        var reference = new EchoMap(TestSignal(dry), PitchView.Original, default);
        var repeated = new EchoMap(TestSignal(echo), PitchView.Original, default);
        Check(reference.Delay(2.3) == 0, "no delay in an uncorrelated signal");
        Near(repeated.Delay(2.3), .2, 1d / rate, "waveform delay across chunks");
    }
}
