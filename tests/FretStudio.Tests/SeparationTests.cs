using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Formats;
using FretStudio.Music;
using static FretStudio.Analysis.HybridBlock;

static partial class Program
{
    static void HybridTransform()
    {
        var block = new HybridBlock();
        // Different frequency, amplitude and phase in each channel. A
        // swapped imaginary plane or wrong FFT scale fails the round trip.
        for (int i = 0; i < Length; i++)
        {
            block.Mix[i] = .37f * MathF.Sin(MathF.Tau * i * 33 / 4096);
            block.Mix[i + Length] = .17f * MathF.Cos(MathF.Tau * i * 48 / 4096);
        }
        block.Encode(default);
        block.Spectrum.CopyTo(block.Bands, 0);
        block.Decode(default);
        double error = 0;
        for (int i = 2500; i < Length - 2500; i++)
        {
            error += Math.Pow(block.Mix[i] - block.Wave[i], 2);
            error += Math.Pow(block.Mix[i + Length] - block.Wave[i + Length], 2);
        }
        Check(Math.Sqrt(error / (2 * Length)) < 1e-5 && block.Consistent(), "stereo hybrid transforms");
        block.Wave[2 * Length] = float.NaN;
        Check(!block.Consistent(), "reject NaN stem");
        block.Wave[2 * Length] = 1e4f;
        Check(!block.Consistent(), "reject finite driver corruption");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Throws<OperationCanceledException>(() => block.Encode(canceled.Token), "cancel spectral analysis");
    }

    static void OverlapAndTail()
    {
        // Adversarially short reads and a partial final window longer
        // than one stride previously caused missing samples near EOF.
        foreach (int length in new[] { Length, 2 * GuitarStems.Stride + 54555, 333 })
        {
            int available = length * 2,
                calls = 0;
            int Read(float[] buffer, int start, int count)
            {
                int take = Math.Min(available, Math.Min(513, count));
                for (int i = 0; i < take; i++)
                    buffer[start + i] = ((start + i) % 2 == 0 ? .25f : -.125f);
                available -= take;
                return take;
            }
            void Fake(HybridBlock b, CancellationToken _)
            {
                calls++;
                b.Mix.CopyTo(b.Wave, 2 * HybridBlock.Guitar * Length);
            }
            var result = GuitarStems.Extract(Read, (double)length / Rate, Fake, null, default);
            int samples = (length + 1) / 2;
            Check(result.Preview.Samples == samples && calls == (length > Length ? 2 : 1), "end of stream flush");
            float[] audio = new float[samples * 2 + 16];
            Check(result.Preview.ReadStereo(0, audio) == samples, "read through final partial window");
            Check(result.Read(PitchView.Center, 0, audio.AsSpan(0, samples)) == samples, "read full center view");
            Check(
                audio.Take(samples).All(v => Math.Abs(v - .0625) < .0001),
                "linear crossfade and consistent stereo"
            );
            Check(
                result.Preview.ReadStereo(samples - 1, audio) == 1 && audio[0] == .25f && audio[1] == -.125f,
                "last frame"
            );
            Check(result.Preview.ReadStereo(samples, audio) == 0, "end of preview");
        }
    }

    static void SeparationLimits()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        int Unexpected(float[] buffer, int offset, int count) => throw new Exception("read after cancel");
        Throws<OperationCanceledException>(
            () => GuitarStems.Extract(Unexpected, 1, (_, _) => { }, null, canceled.Token),
            "cancel before allocation"
        );
        Throws<OperationCanceledException>(
            () => GuitarStems.ReadMono(Unexpected, 1, null, canceled.Token),
            "direct analysis cancelled before reading"
        );
        Throws<InvalidDataException>(
            () => GuitarStems.ReadMono(Unexpected, Transcriber.MaxSeconds + 1, null, default),
            "direct analysis duration limit"
        );
        Throws<InvalidDataException>(
            () => GuitarStems.ReadMono((_, _, _) => 0, 0, null, default),
            "empty direct recording"
        );
        int availableMono = GuitarPreview.Chunk + 17;
        int ShortRead(float[] buffer, int offset, int count)
        {
            int n = Math.Min(availableMono, Math.Min(113, count));
            Array.Fill(buffer, availableMono <= 17 ? -.5f : .25f, offset, n);
            availableMono -= n;
            return n;
        }
        var direct = GuitarStems.ReadMono(ShortRead, 0, null, default);
        var tail = new float[30];
        Check(
            direct.Read(PitchView.Original, GuitarPreview.Chunk - 3, tail) == 20
                && tail[2] == .25f
                && tail[3] == -.5f
                && tail[19] == -.5f
                && tail[20] == 0,
            "direct PCM across chunk boundary"
        );
        Check(
            ReferenceEquals(direct.Original[0], direct.Preview.Left[0])
                && ReferenceEquals(direct.Original[0], direct.Preview.Right[0])
                && direct.Effects.Count == 0
                && direct.Keys.Count == 0
                && direct.Side.Count == 0,
            "single PCM copy in quick analysis"
        );
        Throws<OperationCanceledException>(
            () => NoteFusion.Merge(new GuitarStems(), new(), canceled.Token),
            "cancel before merging"
        );
        GuitarStems Fake(bool stereo, bool vocal, bool empty = false, float right = .01f)
        {
            int available = 2 * Rate;
            int Read(float[] buffer, int offset, int count)
            {
                int n = Math.Min(available, count);
                for (int i = 0; i < n; i++)
                    buffer[offset + i] = stereo && i % 2 == 1 ? right : .2f;
                available -= n;
                return n;
            }
            void Separate(HybridBlock b, CancellationToken _)
            {
                for (int i = 0; i < 2 * Rate; i++)
                {
                    int sample = i / 2 + i % 2 * Length;
                    b.Wave[2 * (empty ? Other : HybridBlock.Guitar) * Length + sample] =
                        b.Mix[sample] * (vocal ? .6f : 1);
                    if (vocal)
                        b.Wave[2 * Voice * Length + sample] = b.Mix[sample] * .4f;
                }
            }
            return GuitarStems.Extract(Read, 1, Separate, null, default);
        }
        Check(Fake(false, false).LikelySolo, "isolated center source");
        Check(!Fake(false, true).LikelySolo, "do not bypass for mono vocals");
        Check(!Fake(true, false).LikelySolo, "preserve panned guitar");
        var narrow = Fake(true, false, true, .193f);
        Check(!narrow.HasGuitarSignal && narrow.DryInstrument, "check a dry narrow source routed to other");
        Check(!Fake(true, true, true, .193f).DryInstrument, "retain separation for vocals on a narrow recording");
        Check(!Fake(true, false, true, .155f).DryInstrument, "stereo without a guitar stem stays separated");
        Check(!Fake(true, false, false, .193f).DryInstrument, "narrow stereo alone cannot override a useful stem");
        int remaining = 7;
        int Broken(float[] b, int start, int count)
        {
            int n = remaining;
            remaining = 0;
            return n;
        }
        Throws<InvalidDataException>(
            () => GuitarStems.Extract(Broken, 1, (_, _) => { }, null, default),
            "incomplete stereo pair"
        );
    }

    static void FusionRules()
    {
        var audio = new GuitarStems();
        const int rate = Transcriber.SampleRate;
        var main = new short[rate * 2];
        var other = new short[rate * 2];
        var mix = new short[rate * 2];
        for (int i = 0; i < mix.Length; i++)
        {
            short sample = (short)(12000 * Math.Sin(Math.Tau * 440 * i / rate));
            if (i < rate)
                main[i] = sample;
            else
                other[i] = sample;
            mix[i] = sample;
        }
        audio.Preview.Append(main, (short[])main.Clone());
        audio.Original.Add(mix);
        audio.Effects.Add(other);
        Dictionary<PitchView, List<Detection>> views = new()
        {
            [PitchView.Center] = [new(.1, .18, 69, .87), new(.4, .18, 69, .79)],
            [PitchView.Left] = [new(.108, .18, 69, .81)],
            [PitchView.Right] = [new(.097, .18, 69, .71)],
            [PitchView.Effects] = [new(1.12, .18, 69, .86), new(1.61, .18, 69, .9)],
            [PitchView.Original] =
            [
                new(.10, .18, 69, .75),
                new(.41, .18, 69, .68),
                new(1.114, .18, 69, .78),
                new(1.76, .18, 74, .91),
            ],
        };
        var (notes, recovered) = NoteFusion.Merge(audio, views, default);
        Check(
            notes.Count == 3 && recovered.Count == 1,
            "one chord voice per pitch, preserve repeated pluck and supported transfer"
        );
        Check(
            notes.TrueForAll(d => d.Pitch == 69) && recovered[0].Time == 1.12,
            "do not transcribe mix or unconfirmed effects alone"
        );
        // A new route is accepted only after multiple attacks have also
        // appeared at the same pitches and times in the original mix.
        views[PitchView.Effects].AddRange([new(1.26, .1, 69, .89), new(1.4, .1, 69, .87)]);
        views[PitchView.Original].AddRange([new(1.26, .1, 69, .78), new(1.4, .1, 69, .79)]);
        var (_, transferred) = NoteFusion.Merge(audio, views, default);
        Check(transferred.Any(n => n.Time == 1.61), "preserve the guitar during a verified timbre transition");
        audio.Blend(recovered, default);
        Check(main[rate * 12 / 10 + 1] != 0 && main[rate * 16 / 10 + 1] == 0, "gated preview");
        views.Remove(PitchView.Center);
        views.Remove(PitchView.Left);
        views.Remove(PitchView.Right);
        Throws<InvalidDataException>(() => NoteFusion.Merge(audio, views, default), "no trusted guitar");
    }

    static void VariableTempo()
    {
        double[] seconds = [.60, .60, .60, .60, .60, .60, .62, .64, .65, .65, .65, .65, .63, .61, .60, .60];
        List<Detection> onsets = [];
        double time = 0;
        foreach (double beat in seconds)
            for (int i = 0; i < 8; i++)
            {
                onsets.Add(new(time, .1, 60, .8));
                time += beat / 2;
            }
        var track = BeatTrack.Trace(onsets.ToArray(), [], 100, default);
        Check(track != null && track.Improves(onsets.ToArray(), 100, 16), "tempo drift detected");
        Detection[] regular = Enumerable.Range(0, 120).Select(i => new Detection(i * .30, .1, 70, .8)).ToArray();
        Check(BeatTrack.Trace(regular, [], 100, default) == null, "preserve a metronomic performance");
        Check(BeatTrack.Trace(regular[..15], [], 100, default) == null, "insufficient timing evidence");
        Check(!track!.Improves(regular, 100, 16), "ignore a competing drum pulse that worsens guitar timing");
        Check(!track.Improves(regular, 100, 12), "ignore a competing pulse in compound meter");
        var a = new AnalysisResult(onsets, 100, time) { Separation = new(new(), false, [], track) };
        var map = a.Arrange("节拍", 100, 4, 4)[0].Score;
        Check(map.VariableTempo && map.Bars.Count == 16, "map preserves bar count");
        Check(!a.Arrange("定速", 100, 4, 4, followTempo: false)[0].Score.VariableTempo, "manual fixed tempo");
        Check(!a.Arrange("改速", 96, 4, 4)[0].Score.VariableTempo, "explicit BPM overrides map");
        Near(map.TimeAt(44.125), map.TimeAt(map.StepAt(map.TimeAt(44.125))), .00001, "fractional step inverse");
        double mean = onsets.Select((d, i) => Math.Abs(d.Time - map.TimeAt(2 * i))).Average();
        Check(mean < .028, "bar clock follows a known slowing and recovery");
        var player = new Player(map);
        player.Play();
        player.Render(new float[(int)Math.Round(map.TimeAt(144) * Player.Rate)]);
        Near(player.State.Step, 144, .002, "playback follows local tempos");
        foreach (string ext in new[] { ".fret", ".musicxml", ".mid" })
        {
            var copy = ScoreFiles.Read(Write(map, ext))[0].Score;
            Check(copy.VariableTempo && copy.Count == map.Count, ext + " variable tempo round trip");
            Near(copy.TimeAt(224), map.TimeAt(224), .0002, ext + " seek position");
        }
        var copyMap = map.Copy();
        copyMap.Bpm *= 2;
        Near(copyMap.Seconds * 2, map.Seconds, 1e-7, "global tempo adjustment preserves local timing");
        Near(map.TimeAt(map.TotalSteps + 1), map.Seconds, 1e-7, "clamped score end");
        Near(map.StepAt(map.Seconds + 1), map.TotalSteps, 1e-7, "clamped audio end");
        map.Bars[3].TempoRatio = double.NaN;
        Throws<InvalidDataException>(map.Validate, "reject invalid tempo map");
    }
}
