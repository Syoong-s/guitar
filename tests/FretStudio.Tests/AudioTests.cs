using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Music;

static partial class Program
{
    static void PlayerTiming()
    {
        var song = new Score
        {
            Bpm = 120,
            Bars = [new Bar { Hits = [new(0, 16, [new(5, 0)])] }, new Bar { Hits = [new(0, 8, [new(2, 1)])] }],
        };
        var player = new Player(song);
        float[] second = new float[Player.Rate];
        player.Play();
        player.Render(second);
        Check(
            second.Max() > .01 && second.All(s => float.IsFinite(s) && Math.Abs(s) <= 1),
            "audible PCM within range"
        );
        Near(player.State.Step, 8, .00001, "normal tempo");
        player.Pause();
        player.Render(second);
        Near(player.State.Step, 8, .00001, "pause stops time");
        Check(second.All(s => s == 0), "pause is silent");
        player.Seek(5);
        player.Play();
        player.Render(second);
        Check(second.Max() > .01, "resume held note");
        player.Render(second);
        player.Render(second);
        player.Render(second);
        Check(
            player.State is { Finished: true, Running: false, Audible: false, Step: 32 },
            "play to end and release"
        );
        player.Play();
        player.Render(second);
        Near(player.State.Step, 8, .00001, "replay from start");
        player.Pause();
        player.Configure(new(Speed: .5, CountIn: true, LoopFrom: 1, LoopTo: 1, Increase: 10));
        player.Play();
        Check(player.State.CountDown == 4, "count-in beats");
        player.Render(second);
        Check(player.State.CountDown is 3 or 4 && second.Max() > .01, "preroll click");
        for (int i = 0; i < 7; i++)
            player.Render(second);
        player.Render(second.AsSpan(0, 32));
        Check(player.State.Repeats == 1 && player.State.Step is >= 16 and < 16.1, "loop boundary");
        Near(player.State.Speed, .60, 1e-9, "speed increment");
        for (int i = 0; i < 20; i++)
            player.Render(second);
        Near(player.State.Speed, 1, 1e-9, "ramp ceiling");
        var drill = new Player(song, new(Speed: .8, LoopFrom: 0, LoopTo: 1, PlaysPerBar: 3, Increase: 5));
        drill.Play();
        var entireBar = new float[Player.Rate * 5 / 2];
        drill.Render(second.AsSpan(0, 100));
        for (int pass = 0; pass < 6; pass++)
        {
            Check(drill.State.BarPass == pass % 3 + 1, $"per-bar pass {pass}");
            Near(drill.State.Step, pass / 3 * 16 + 100 * 6.4 / Player.Rate, .00001, "bar drill clock");
            Check(drill.State.Repeats == 0 && drill.State.Speed == .8, "do not ramp early");
            if (pass == 1)
            {
                drill.Pause();
                drill.Play();
                Check(drill.State.BarPass == 2, "continue the same pass");
            }
            drill.Render(entireBar);
        }
        Check(drill.State is { Repeats: 1, BarPass: 1, Step: < .05 }, "repeat the entire sequence");
        Near(drill.State.Speed, .85, 1e-9, "ramp only after completing the range");
        drill.Seek(16);
        drill.Render(entireBar);
        Check(drill.State is { BarPass: 2, Step: >= 16 and < 18 }, "seek to a different bar");
        drill.Seek(3);
        Check(drill.State.BarPass == 1, "seek resets bar repeat");
        drill.Configure(new(LoopFrom: 0, LoopTo: 1));
        drill.Seek(15);
        drill.Render(second);
        Check(drill.State is { BarPass: 1, Step: > 22 and < 24 }, "return to continuous range playback");
        Check(new PlayOptions(PlaysPerBar: 4).For(song).PlaysPerBar == 1, "no implicit loop");
        var compound = new Player(Studies.Create()[3], new(CountIn: true));
        compound.Play();
        Check(compound.State.CountDown == 2, "6/8 count-in");
        var mute = new Player(song, new(MuteGuitar: true));
        mute.Play();
        mute.Render(second);
        Check(second.All(s => s == 0), "backing muted");
        mute.Configure(new(Click: true, MuteGuitar: true));
        mute.Render(second);
        Check(second.Max() > .01, "rhythm-only playback");
        using var mem = new MemoryStream();
        Player.ExportWav(song, mem);
        Check(
            mem.Length == 44 + (int)Math.Ceiling((song.Seconds + .4) * Player.Rate) * 2
                && mem.GetBuffer().AsSpan(0, 4).SequenceEqual("RIFF"u8),
            "WAV length"
        );
        Check(BinaryPrimitives.ReadInt32LittleEndian(mem.GetBuffer().AsSpan(24)) == 44100, "PCM rate");
        Throws<OperationCanceledException>(() => Player.ExportWav(song, mem, new(true)), "cancel WAV export");
    }

    static void Tuning()
    {
        foreach (var key in new[] { 40, 45, 50, 55, 59, 64, 69, 76, 80, 88 })
        foreach (double cents in new[] { -25.0, 0, 20 })
        {
            var samples = new float[Tuner.Samples];
            double hz = Guitar.Hertz(key) * Math.Pow(2, cents / 1200);
            for (int i = 0; i < samples.Length; i++)
            {
                double phase = i * Math.Tau * hz / Tuner.Rate;
                samples[i] = (float)(.2 * Math.Sin(phase) + .07 * Math.Sin(phase * 2));
            }
            var reading = Tuner.Detect(samples);
            Check(reading?.Midi == key, $"tuner midi {key} at {cents}, got {reading}");
            Near(reading!.Value.Cents, cents, key < 75 ? 1 : 4, "tuner cents");
        }
        var reference = new Player(Studies.Create()[0]);
        for (int i = 1; i <= 6; i++)
        {
            int key = Guitar.Open[i];
            reference.Reference(key);
            var audio = new float[2 * Player.Rate];
            reference.Render(audio);
            var input = new float[Tuner.Samples];
            for (int j = 0; j < input.Length; j++)
                input[j] = audio[Player.Rate / 2 + 2 * j];
            var detected = Tuner.Detect(input);
            Check(detected?.Midi == key && !reference.State.Audible, "reference pitch and release");
            Near(detected!.Value.Cents, 0, 1, "synthesized reference cents");
        }
        Check(
            Tuner.Detect(new float[Tuner.Samples]) == null && Tuner.Detect(new float[16]) == null,
            "insufficient signal"
        );
    }

    static void Following()
    {
        var s = new Score
        {
            Capo = 2,
            Bars = [new Bar { Hits = [new(0, 4, [new(6, 0), new(1, 3)]), new(4, 4, [new(1, 3)])] }],
        };
        var lesson = new Follow(s, 0, 0);
        Check(lesson.Count == 2 && lesson.Target.Pitch == 69, "follow highest capo pitch");
        var a = new PitchReading(440, 69, 0, .95);
        Check(
            !lesson.Update(a with { Midi = 68 })
                && !lesson.Update(a with { Cents = 45 })
                && !lesson.Update(a with { Confidence = .1 }),
            "follow rejects detuning"
        );
        Check(!lesson.Update(a) && lesson.Update(a) && lesson.Passed == 1, "stable target");
        Check(!lesson.Update(a) && !lesson.Update(a), "long note cannot trigger twice");
        lesson.Update(null);
        lesson.Update(a);
        Check(lesson.Update(a) && lesson.Finished && !lesson.Update(a), "released repeated note");
        var study = Studies.Create()[0];
        var drill = new Follow(study, 0, 1, playsPerBar: 2);
        Check(drill.Count == 2 * (study.Bars[0].Hits.Count + study.Bars[1].Hits.Count), "repeated targets");
        foreach (int bar in new[] { 0, 1 })
        foreach (int pass in new[] { 1, 2 })
        foreach (var hit in study.Bars[bar].Hits)
        {
            var goal = drill.Target;
            Check(goal.Bar == bar && goal.Pass == pass && goal.Step == hit.Step, "bar-by-bar follow order");
            var note = new PitchReading(Guitar.Hertz(goal.Pitch), goal.Pitch, 0, .99);
            drill.Update(null);
            drill.Update(note);
            Check(drill.Update(note), "advance in bar-by-bar follow");
        }
        Check(
            drill.Finished && PracticeGuide.Next(study, 0, 15, 0, 1, true) == study.Bars[0].Hits[0].Notes,
            "final note and next-pass preview"
        );
    }

    static void NetworkParity()
    {
        // Reference values from the original float32 ONNX graph on this multitone.
        var input = new float[PitchNetwork.Samples];
        for (int i = 0; i < input.Length; i++)
        {
            double t = (double)i / PitchNetwork.Rate;
            double Wave(double hz, double start) =>
                t > start && t < start + .45 ? .1 * Math.Sin(Math.Tau * hz * t) : 0;
            input[i] = (float)(Wave(110, .2) + Wave(220, .2) + Wave(330, .7) + Wave(440, 1.3));
        }
        var model = new PitchNetwork();
        model.Predict(input);
        Near(model.Onsets[1432], .736968, .005, "ONNX onset");
        Near(model.Notes[2664], .7417747, .005, "ONNX note");
        Near(model.Notes.ToArray().Max(), .7417747, .005, "global note peak");
        Throws<ArgumentException>(() => model.Predict(input.AsSpan(0, 32)), "feature input shape");
        Throws<OperationCanceledException>(() => model.Predict(input, new(true)), "cancel model");
    }

    static void Transcription() => TestTranscription(0);

    static void TestTranscription(int selected)
    {
        var songs = Studies.Create();
        foreach (var study in selected == 0 ? songs.AsEnumerable() : songs.Skip(selected - 1).Take(1))
        {
            using var mem = new MemoryStream();
            Player.ExportWav(study, mem);
            var samples = MemoryMarshal.Cast<byte, short>(mem.GetBuffer().AsSpan(44, (int)mem.Length - 44));
            var mono = new float[samples.Length / 2];
            for (int i = 0; i < mono.Length; i++)
                mono[i] = (samples[i * 2] + samples[i * 2 + 1]) / 65536f;
            int offset = 0;
            var time = Stopwatch.StartNew();
            var result = Transcriber.Listen(
                (buf, st, len) =>
                {
                    int n = Math.Min(mono.Length - offset, Math.Min(len, 717));
                    Array.Copy(mono, offset, buf, st, n);
                    offset += n;
                    return n;
                },
                study.Seconds
            );
            Check(result.Tempo == study.Bpm, $"{study.Title} BPM {result.Tempo}");
            var meter = result.SuggestMeter();
            Check(
                meter == (study.Numerator, study.Denominator),
                $"{study.Title} expected {study.Meter}, got {meter}"
            );
            var versions = result.Arrange(study.Title, result.Tempo, meter.Beats, meter.Unit);
            Check(versions.Length >= 2 && versions.First().Fit == versions.Max(v => v.Fit), "ranked choices");
            foreach (var choice in versions)
                choice.Score.Validate();
            var reference = Notes(study).Select(n => (n.Step, n.Key)).ToHashSet();
            var observed = Notes(versions[0].Score).Select(n => (n.Step, n.Key)).ToHashSet();
            double f1 = 2.0 * observed.Intersect(reference).Count() / (observed.Count + reference.Count);
            Console.WriteLine(
                $"  {study.Title} {result.Tempo} BPM · {versions.Length} versions · F1 {f1:P1} · {time.ElapsedMilliseconds}ms"
            );
            Check(f1 > .81, "demo reconstruction F1");
        }
    }

    static void AnalysisLimits()
    {
        Throws<InvalidDataException>(() => Transcriber.Listen((_, _, _) => 0, 1300), "time cap");
        Throws<InvalidDataException>(() => Transcriber.Listen((_, _, _) => 0, 0), "empty stream");
        int remaining = 80000;
        Throws<InvalidDataException>(
            () =>
                Transcriber.Listen(
                    (b, o, n) =>
                    {
                        int len = Math.Min(remaining, n);
                        remaining -= len;
                        Array.Clear(b, o, len);
                        return len;
                    },
                    4
                ),
            "silence"
        );
        Throws<OperationCanceledException>(
            () => Transcriber.Listen((_, _, _) => 0, 5, cancel: new(true)),
            "cancel task"
        );
        var result = new AnalysisResult([new(0, .2, 61, .9), new(.5, .2, 64, .9), new(.5, .2, 43, .75)], 120, 1);
        Throws<ArgumentException>(() => result.Arrange("x", 120, 10, 4), "bad meter");
        Throws<OperationCanceledException>(() => result.Arrange("x", 120, 4, 4, new(true)), "cancel arranging");
        Check(result.Arrange("x", 120, 6, 8).All(v => v.Score.Meter == "6/8"), "manual regrid");
    }
}
