using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Formats;
using FretStudio.Music;

static partial class Program
{
    static PartEvidence MockParts(int frames, float mask, Func<int, int, PartHead, float>? value = null)
    {
        var data = new PartMap(frames, true);
        var predictions = new float[PartMap.Heads * PickupFeatures.Frames * PluckMap.Pitches];
        float[] weights = new float[PickupFeatures.Frames * PickupFeatures.Bins];
        Array.Fill(weights, mask);
        for (int i = 0; i < frames; i += PickupFeatures.Valid)
        {
            if (value != null)
                for (int h = 0; h < PartMap.Heads; h++)
                for (int t = 0; t < PickupFeatures.Valid; t++)
                for (int p = 0; p < PluckMap.Pitches; p++)
                    predictions[((h * PickupFeatures.Frames + t + PickupFeatures.Context) * PluckMap.Pitches) + p] =
                        value(i + t, p + 40, (PartHead)h);
            data.Append(i, predictions, weights);
        }
        return new(data, null);
    }

    static void StereoParts()
    {
        var rand = new Random(346);
        foreach (int n in new[] { 1, 499, 5008, GuitarPreview.Chunk + 1 })
        {
            GuitarPreview original = new();
            for (int offset = 0; offset < n; offset += GuitarPreview.Chunk)
            {
                int length = Math.Min(n - offset, GuitarPreview.Chunk);
                short[] l = new short[length],
                    r = new short[length];
                for (int j = 0; j < length; j++)
                {
                    l[j] = (short)rand.Next(-32768, 32768);
                    r[j] = n <= 5008 ? l[j] : (short)rand.Next(-32768, 32768);
                }
                l[0] = short.MaxValue;
                r[^1] = short.MinValue;
                original.Append(l, r);
            }
            foreach (float mask in new[] { -16f, .7f, 16f })
            {
                var map = MockParts(1 + n / 441, mask);
                var split = new PartSeparator();
                GuitarPreview lead = split.Split(original, map, default);
                GuitarPreview rhythm = original.Difference(lead);
                Check(lead.Samples == n && rhythm.Samples == n, "stem length including partial window");
                var sum = new float[n * 2];
                var a = new float[n * 2];
                var b = new float[n * 2];
                original.ReadStereo(0, sum);
                lead.ReadStereo(0, a);
                rhythm.ReadStereo(0, b);
                double error = 0;
                for (int j = 0; j < sum.Length; j++)
                {
                    if (a[j] + b[j] != sum[j] || b[j] is < -1 or >= 1)
                        throw new InvalidDataException("invalid complementary stereo samples");
                    error = Math.Max(error, Math.Abs(mask < 0 ? a[j] : b[j]));
                }
                if (Math.Abs(mask) > 10)
                    Check(error < .0001, "constant mask inverse FFT and overlap normalization");
                Span<float> end = new float[20];
                int offset = Math.Max(0, n - 9);
                int read = rhythm.ReadStereo(offset, end);
                Check(
                    read == n - offset && end[..(2 * read)].SequenceEqual(b.AsSpan(offset * 2)),
                    "residual seek across chunk"
                );

                var first = lead.Left[0];
                var axes = split.Direction;
                Throws<OperationCanceledException>(() => split.Refine(new(true)), "cancel before playback filter");
                split.Refine(default);
                Check(
                    ReferenceEquals(first, lead.Left[0]) && ReferenceEquals(axes, split.Direction),
                    "reuse analysis chunks and stereo axes"
                );
                lead.ReadStereo(0, a);
                rhythm.ReadStereo(0, b);
                error = 0;
                for (int j = 0; j < sum.Length; j++)
                {
                    if (a[j] + b[j] != sum[j] || b[j] is < -1 or >= 1)
                        throw new InvalidDataException("lost source sample during playback filter");
                    error = Math.Max(error, Math.Abs(mask < 0 ? a[j] : b[j]));
                }
                if (Math.Abs(mask) > 10)
                    Check(error < .0001, "preserve confident bins in playback filter");
                Throws<InvalidOperationException>(() => split.Refine(default), "one listening pass per split");
            }
        }
        static double Dot(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum();

        // A common, center-panned copy should diminish, but a quieter
        // real guitar in the same position must not disappear.
        GuitarPreview center = new();
        var centeredTone = Enumerable
            .Range(0, Transcriber.SampleRate * 2)
            .Select(i => (short)Math.Round(9000 * Math.Sin(Math.Tau * 440 * i / Transcriber.SampleRate)))
            .ToArray();
        center.Append(centeredTone, centeredTone);
        var bus = new float[centeredTone.Length * 2];
        center.ReadStereo(0, bus);
        var power = Dot(bus, bus);
        foreach (var sign in new[] { -1, 1 })
        {
            var split = new PartSeparator();
            var a = split.Split(center, MockParts(101, 1.65f * sign), default);
            var quiet = sign < 0 ? a : center.Difference(a);
            var residual = new float[bus.Length];
            quiet.ReadStereo(0, residual);
            double before = Dot(residual, bus) / power;
            split.Refine(default);
            quiet.ReadStereo(0, residual);
            double after = Dot(residual, bus) / power;
            Check(
                after < before * .95 && after > before * .615,
                "reduce coherent bleed without muting the quieter guitar"
            );
            center.ReadStereo(0, residual);
            Check(residual.SequenceEqual(bus), "unchanged guitar bus");
        }

        Throws<InvalidDataException>(() => MockParts(10, float.NaN), "non-finite stereo mask");
        Throws<InvalidDataException>(
            () => MockParts(10, 0, (_, _, _) => float.PositiveInfinity),
            "non-finite part confidence"
        );
        Throws<OperationCanceledException>(
            () => new PartSeparator().Split(new(), MockParts(1, 0), new(true)),
            "cancel before FFT"
        );
        var parts = MockParts(480, 0, (_, pitch, h) =>
            h switch
            {
                PartHead.Lead or PartHead.LeadSound when pitch == 64 => 12,
                PartHead.Rhythm or PartHead.RhythmSound when pitch == 52 => 12,
                _ => -12,
            }
        );
        List<Detection> duet = [],
            alternating = [];
        for (int t = 0; t < 8; t++)
        {
            duet.Add(new Detection(t, .45, 64, .89));
            duet.Add(new Detection(t + .03, .4, 52, .91));
            alternating.Add(new Detection(t, .35, 64, .89));
            alternating.Add(new Detection(t + .5, .35, 52, .91));
        }
        Check(parts.Overlaps(duet) && !parts.Overlaps(alternating), "avoid splitting alternating solos");
        Check(!parts.Overlaps(duet.Take(6).ToArray()), "brief coincidence alone is insufficient");
        var separated = new GuitarPair(new(new(), alternating), new(new(), duet));
        Check(separated.ResolvePulse(63) == 63, "preserve half-time with staggered strums");
        var fast = separated with
        {
            Lead = new(new(), Enumerable.Range(0, 12).Select(i => new Detection(i * .125, .11, 61, .8)).ToArray()),
        };
        Check(
            fast.ResolvePulse(60) == 120 && fast.ResolvePulse(120) == 120,
            "distinguish a run on one guitar from a slow strum"
        );

        static Detection[] Strum(params int[] keys) =>
            keys.Select((k, i) => new Detection(.5 + .01 * i, .24, k, .92)).ToArray();
        var upper = Strum(47, 54, 59, 66);
        var mono = new PluckMap(50);
        var uncertain = MockParts(50, 0, (_, _, _) => -12);
        List<Detection> backing = [.. upper],
            full = [.. upper];
        VoiceAttacks.CheckOvertones(backing, [], full, uncertain.Stage, mono, null);
        Check(
            backing.Count == 3 && backing[^1].Pitch == 59 && full[^1].Strength < NoteFusion.Floor,
            "uncorroborated high partial is only an alternative"
        );
        backing = [.. upper];
        full = [.. upper];
        VoiceAttacks.CheckOvertones(backing, [upper[^1]], full, uncertain.Stage, mono, null);
        Check(
            full[^1].Strength >= NoteFusion.Floor && backing.Count == 3,
            "independent picked lead survives chord overtone check"
        );
        backing = [.. Strum(47, 59)];
        VoiceAttacks.CheckOvertones(backing, [], [], uncertain.Stage, mono, null);
        Check(backing.Count == 2, "octave double stop is a valid voicing");

        const int frames = 80;
        var strokes = MockParts(frames, 0, (t, k, h) =>
            k == 65
            && (h == PartHead.Lead && t is 18 or 27 or 36 or 45 || h == PartHead.LeadSound && t >= 18 && t < 54)
                ? 12
                : -12
        );
        var silent = new PluckMap(frames);
        var reference = new GuitarPreview();
        reference.Append(new short[frames * 441], new short[frames * 441]);
        var silence = new StringTrace(reference, default);
        List<Detection> picks = [new(.36, .15, 65, .9), new(.54, .15, 65, .9), new(.9, .15, 65, .9)];
        VoiceAttacks.Recover(picks, [], new(silent, silent), strokes, silence, silence, null, default);
        Check(picks.Count == 3, "silence cannot supply a missing stroke");
        var ringing = new GuitarPreview();
        var samples = Enumerable
            .Range(0, 441 * frames)
            .Select(j => (short)(310 * Math.Sin(Math.Tau * Guitar.Hertz(65) * j / Transcriber.SampleRate)))
            .ToArray();
        ringing.Append(samples, samples);
        var faint = new StringTrace(ringing, default);
        VoiceAttacks.Recover(picks, [], new(silent, silent), strokes, faint, silence, null, default);
        Check(picks.Count == 4 && Math.Abs(picks[2].Time - .72) < .001, "quiet stroke inside a confirmed run");
        picks = [new(.36, .7, 65, .95)];
        VoiceAttacks.Recover(picks, [], new(silent, silent), strokes, faint, silence, null, default);
        Check(picks.Count == 1, "a single sustain cannot seed a run");
    }

    static void BendContours()
    {
        Check(
            BendMotion.Describe([0, 27, -23, 34, -32, 35, -32, 0]).Length == 0,
            "vibrato is not a series of bends"
        );
        var motion = BendMotion.Describe([0, 0, 90, 201, 182, 225, 191, 102, 90, 173, 250, 202, 0]);
        Check(motion.Select(m => m.End).SequenceEqual([200, 100, 250, 0]), "smooth small pitch reversals");
        var exercise = PerformedScore();
        exercise.Bars[0].Hits[0].Performance![1] = new(
            1,
            .05,
            13,
            95,
            [0, 0, 0, -100, -200, -200, -200, 0, 0, 120, 200, 200, 150, 0, 0]
        );
        string file = Write(exercise, ".musicxml");
        var changes = XDocument
            .Load(file)
            .Descendants("technical")
            .Where(x => x.Element("string")?.Value == "1")
            .SelectMany(x => x.Elements("bend"))
            .ToArray();
        Check(changes.Length >= 3 && changes[0].Element("release") != null, "initial downward bend");
        Check(
            changes.All(x =>
                ((double)x.Element("bend-alter")! < 0) == (x.Element("release") != null)
                && (double)x.Attribute("first-beat")! < (double)x.Attribute("last-beat")!
            ),
            "signed releases and movement timing"
        );
        Near(changes.Sum(m => (double)m.Element("bend-alter")!), 0, .001, "bend intervals sum across ties");
        var loaded = ScoreFiles.Read(file).Single().Score;
        var played = PerformanceMap.Build(loaded)!.Notes.Single(n => n.String == 1);
        Check(
            played.Cents is { } pitch && pitch.Min() <= -190 && pitch.Max() >= 190 && Math.Abs(pitch[^1]) < 5,
            "MusicXML release and rebend"
        );
        var invalid = new ImportedBends();
        invalid.Include(
            XElement.Parse("<technical><bend><bend-alter>NaN</bend-alter></bend></technical>"),
            1,
            0,
            1,
            0,
            8
        );
        Check(invalid.Curve(1, 0, 1, 8) == null, "invalid bend ignored");
        const int count = 95,
            rate = Transcriber.SampleRate;
        foreach (int direction in new[] { -1, 1 })
        {
            double Shift(double f) =>
                direction
                * (
                    f < 21 ? 0
                    : f < 34 ? (f - 21) * 350 / 13
                    : f < 46 ? 350
                    : f < 58 ? (58 - f) * 350 / 12
                    : f < 68 ? (f - 58) * 24
                    : f < 84 ? (84 - f) * 15
                    : 0
                );
            var notes = MockParts(count, 0, (t, p, h) =>
            {
                if (p != 69)
                    return -12;
                var delta = Shift(t) / 850 + .5;
                return h switch
                {
                    PartHead.Sound or PartHead.Moving => 12,
                    PartHead.Shift => (float)Math.Log(delta / (1 - delta)),
                    _ => -12,
                };
            });
            var signal = new short[count * 441];
            double phase = 0;
            for (int i = 0; i < signal.Length; i++)
            {
                phase += Math.Tau * 440 * Math.Pow(2, Shift(i / 441d) / 1200) / rate;
                signal[i] = (short)(18000 * Math.Sin(phase));
            }
            GuitarPreview clip = new();
            clip.Append(signal, signal);
            var trace = new StringTrace(clip, default);
            var bend = new BendTracker(notes).Follow(trace, 0, 69, count, null, null);
            Check(
                bend is { Length: count + 1 }
                    && Math.Abs(bend[18]) < 35
                    && bend[40] * direction > 315
                    && Math.Abs(bend[58]) < 45
                    && direction * bend[68] > 180
                    && Math.Abs(bend[88]) < 26,
                "delayed bend, return and second bend"
            );
            Check(
                new BendTracker(MockParts(count, -12, (_, _, _) => -12)).Follow(trace, 0, 69, count, null, null)
                    == null,
                "no bend without playing evidence"
            );
        }
        foreach (int width in new[] { 0, 36 })
        {
            var signal = new short[441 * count];
            double phase = 0;
            double Wiggle(double t) => width * Math.Sin(5.6 * Math.Tau * t / 50);
            for (int i = 0; i < signal.Length; i++)
            {
                phase += Math.Tau * 440 * Math.Pow(2, Wiggle(i / 441d) / 1200) / rate;
                signal[i] = (short)(14000 * Math.Sin(phase) + 7500 * Math.Sin(2 * phase));
            }
            GuitarPreview clip = new();
            clip.Append(signal, signal);
            var motionCurve = BendTracker.Vibrato(new StringTrace(clip, default), 0, 69, count, null);
            if (width == 0)
                Check(motionCurve == null, "no artificial vibrato on a fixed pitch");
            else
                Check(
                    motionCurve is { Length: count + 1 }
                        && BendMotion.Describe(motionCurve).Length == 0
                        && Enumerable.Range(3, count - 6).Average(i => Math.Abs(motionCurve[i] - Wiggle(i))) < 9,
                    "preserve periodic vibrato and timing without writing a bend"
                );
        }
    }

    static void GuitarPartFiles()
    {
        GuitarPreview audio = new(),
            leadClip = new();
        int n = Transcriber.SampleRate * 6;
        for (int t = 0; t < n; t += GuitarPreview.Chunk)
        {
            int size = Math.Min(n - t, GuitarPreview.Chunk);
            audio.Append(
                Enumerable.Repeat(short.MinValue, size).ToArray(),
                Enumerable.Repeat(short.MaxValue, size).ToArray()
            );
            leadClip.Append(
                Enumerable.Repeat((short)-24577, size).ToArray(),
                Enumerable.Repeat((short)20172, size).ToArray()
            );
        }
        Detection lead = new(.25, .85, 64, .92) { Cents = [0, 0, 120, 300, 350, 296, 182, 5], Velocity = 88 };
        Detection chord = new(.25, .48, 64, .81),
            bass = new(.25, .48, 40, .9),
            late = new(4.51, .55, 46, .89);
        var parts = new GuitarPair(
            new(leadClip, [lead, new(.8, .35, 69, .81)]),
            new(audio.Difference(leadClip), [chord, bass, late])
        );
        var times = Enumerable.Range(0, 20).Select(t => t < 5 ? t * .5 : 2.5 + (t - 5) * .48).ToArray();
        var source = new AnalysisResult([lead, bass, late], 120, 6)
        {
            Separation = new(
                audio,
                false,
                [],
                new BeatTrack(times),
                Expressive: true,
                CheckedParts: true,
                Parts: parts
            ),
        };
        var candidates = source.Arrange("双吉他", 120, 4, 4);
        Check(candidates[0].Part == GuitarPart.Mix, "combined recommendation");
        var lateEntry = source with { Detections = [new(1.25, .35, 60, .88)] };
        var extended = lateEntry.Arrange("双吉他", 120, 4, 4);
        Check(
            lateEntry.Origin == .25
                && extended.All(c => c.Score.Bars.Count == 3 && c.Score.Seconds == extended[0].Score.Seconds),
            "part-only intro and coda share the combined clock"
        );
        Check(
            extended.Single(c => c.Part == GuitarPart.Lead).Score.Bars[0].Hits[0].Step == 0,
            "first recovered note is retained"
        );
        var tail = new Detection(2.1, .87, 77, .97);
        var heldSource = source with
        {
            Separation = source.Separation! with
            {
                Parts = parts with { Lead = parts.Lead with { Notes = [lead, tail] } },
            },
        };
        var clock = heldSource.Arrange("跨小节", 120, 4, 4);
        var heldPair = GuitarBundle.Create(heldSource, clock, "跨小节");
        using (var sink = new MemoryStream())
            heldPair.Write(sink, default, null);
        Check(
            clock.All(c =>
                c.Score.Bars.Select(b => b.TempoRatio).SequenceEqual(heldPair.Lead.Bars.Select(b => b.TempoRatio))
            ),
            "tail after a tempo change keeps the shared clock"
        );
        Check(
            Math.Abs(PerformanceMap.Build(heldPair.Lead)!.Notes.Last().Seconds - .87) < .004,
            "held tail preserves duration under a tempo change"
        );
        var pair = GuitarBundle.Create(source, candidates, "双吉他");
        Check(
            pair.Lead.Bars.Count == pair.Rhythm.Bars.Count
                && pair.Lead.Bars.Count == 3
                && pair.Lead.Bars[^1].Hits.Count == 0,
            "pad trailing rests"
        );
        Check(pair.Lead.VariableTempo && pair.Lead.Seconds == pair.Rhythm.Seconds, "shared variable tempo");
        Check(
            PerformanceMap.Build(pair.Lead)!.Notes.Select(i => i.Pitch).SequenceEqual([64, 69]),
            "pitch absent from combined score"
        );
        Check(
            PerformanceMap.Build(pair.Rhythm)!.Notes.Any(i => i.Pitch == 64 && i.Cents == null),
            "independent unison"
        );
        Check(
            pair.Lead.Id != pair.Rhythm.Id
                && !candidates.Any(c => c.Score.Id == pair.Lead.Id || c.Score.Id == pair.Rhythm.Id),
            "distinct score ids"
        );
        Check(
            GuitarBundle.TitleFor(new string('a', 109), GuitarPart.Lead) is { Length: 100 } title
                && title.EndsWith("主音吉他"),
            "preserve part suffix"
        );
        Throws<InvalidDataException>(() => GuitarBundle.TitleFor("  ", GuitarPart.Rhythm), "empty title");
        string zipPath = Path.Combine(root, "两轨.zip");
        pair.Save(zipPath);
        CheckRenderedPair(pair, root);
        var reopened = ScoreFiles.Read(zipPath);
        Check(
            reopened is [{ Paired: true }, { Paired: true }]
                && reopened[0].Score.Count == pair.Lead.Count
                && reopened[1].Score.Count == pair.Rhythm.Count
                && reopened[0].Score.SharesClock(reopened[1].Score)
                && reopened.All(t =>
                    t.Score.Id != pair.Lead.Id && t.Score.Id != pair.Rhythm.Id && t.Score.CompanionId == null
                ),
            "reopen only the two scores from the bundle with new library identities"
        );
        string packed = Path.Combine(root, "只含乐谱.zip");
        void Pack(params (string Label, Score Song)[] records)
        {
            using var stream = File.Create(packed);
            using var target = new ZipArchive(stream, ZipArchiveMode.Create);
            foreach (var (label, song) in records)
            {
                using var body = target.CreateEntry(label + ".fret").Open();
                JsonSerializer.Serialize(body, song, Files.Json);
            }
        }
        var leadEntry = ("主音吉他", pair.Lead);
        var rhythmEntry = ("节奏吉他", pair.Rhythm);
        Pack(leadEntry, rhythmEntry);
        Check(ScoreFiles.Read(packed).Count == 2, "paired playback requires no recording files");
        Pack(leadEntry, rhythmEntry, rhythmEntry);
        Throws<InvalidDataException>(() => ScoreFiles.Read(packed), "ambiguous score name in ZIP");
        Pack(leadEntry, ("../节奏吉他", pair.Rhythm));
        Throws<InvalidDataException>(() => ScoreFiles.Read(packed), "ZIP lookup does not follow paths");
        Pack(leadEntry, ("节奏吉他", pair.Rhythm with { Bpm = pair.Rhythm.Bpm + 1 }));
        Throws<InvalidDataException>(() => ScoreFiles.Read(packed), "refuse unsynchronized pairs");
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            Check(archive.Entries.Count == 11, "file count");
            byte[] Read(string name)
            {
                using var entry = archive.GetEntry(name)!.Open();
                using var buffer = new MemoryStream();
                entry.CopyTo(buffer);
                return buffer.ToArray();
            }
            using var timing = JsonDocument.Parse(Read("同步.json"));
            Near(timing.RootElement.GetProperty("scoreStartSeconds").GetDouble(), .25, 1e-6, "recording origin");
            var leadWave = Read("主音吉他.wav");
            var rhythmWave = Read("节奏吉他.wav");
            Check(
                leadWave.Length == 44 + 4 * n
                    && leadWave.Length == rhythmWave.Length
                    && leadWave.AsSpan(0, 4).SequenceEqual("RIFF"u8),
                "stereo wave lengths"
            );
            for (int pos = 44; pos < leadWave.Length; pos += 2)
                if (
                    BitConverter.ToInt16(leadWave, pos) + BitConverter.ToInt16(rhythmWave, pos)
                    != (pos % 4 == 0 ? short.MinValue : short.MaxValue)
                )
                    throw new InvalidDataException("16 bit sum mismatch");
            foreach (string label in new[] { "主音吉他", "节奏吉他" })
            {
                var song = JsonSerializer.Deserialize<Score>(Read(label + ".fret"), Files.Json)!;
                song.Validate();
                Check(song.Title.EndsWith(label), "score part label");
                using var xml = new MemoryStream(Read(label + ".musicxml"));
                Check(XDocument.Load(xml).Descendants("measure").Count() == 3, "matching MusicXML bars");
                Check(Midi.Read(Read(label + ".mid"), label, default).Count == 1, "single MIDI");
            }
            var tracks = Midi.Read(Read("双轨.mid"), "双轨", default);
            Check(tracks.Count == 2, "two MIDI tracks without percussion");
            var a = tracks.Single(x => x.Score.Artist == "Lead Guitar").Score;
            var b = tracks.Single(x => x.Score.Artist == "Rhythm Guitar").Score;
            Check(a.Bars.Count == b.Bars.Count && a.Bars.Count == 3, "MIDI retains rests");
            Near(a.Seconds, b.Seconds, .0001, "MIDI common clock");
            var one = PerformanceMap.Build(a)!.Notes;
            var two = PerformanceMap.Build(b)!.Notes;
            Check(
                one.Length == 2
                    && two.Length == 3
                    && one[0].Cents!.Max() == 350
                    && two.All(x => x.Cents == null || x.Cents.All(c => c == 0)),
                "pitch bend isolation in paired MIDI"
            );
        }
        using var library = new Library(Path.Combine(root, "pair-library"), false);
        string second = library.ScoreFile(pair.Rhythm.Id);
        File.WriteAllText(second, "existing");
        Throws<IOException>(() => library.StorePair(pair.Lead, pair.Rhythm), "do not overwrite existing score");
        Check(
            library.Data.Items.Count == 0
                && !File.Exists(library.ScoreFile(pair.Lead.Id))
                && File.ReadAllText(second) == "existing",
            "roll back first file"
        );
        File.Delete(second);
        library.StorePair(pair.Lead, pair.Rhythm);
        Check(
            library.Data.Items.Count == 2
                && library.Read(pair.Lead.Id).Count == 2
                && library.Read(pair.Rhythm.Id).Count == 3,
            "store independent scores"
        );
        var primary = library.Read(pair.Lead.Id);
        var otherPart = library.Read(pair.Rhythm.Id);
        Check(
            library.Data.Items.All(e => e.PlayTogether) && library.Partner(primary)?.Id == otherPart.Id,
            "reopen a saved duet"
        );
        Check(
            library.Partner(primary with { Bpm = primary.Bpm + 1 }) == null,
            "edited tempo prevents a drifting duet"
        );
        library.Store(otherPart with { CompanionId = null });
        Check(library.Partner(primary) == null, "an unlinked partner is never played");
        library.Store(otherPart);
        File.Move(second, second + ".away");
        if (File.Exists(second + ".bak"))
            File.Move(second + ".bak", second + ".backup");
        Check(library.Partner(primary) == null, "a missing partner cannot prevent solo practice");
        File.Move(second + ".away", second);
        Throws<InvalidDataException>(() => library.StorePair(pair.Lead, pair.Rhythm), "duplicate pair");
        using var stop = new CancellationTokenSource();
        var bytes = File.ReadAllBytes(zipPath);
        Throws<OperationCanceledException>(
            () => pair.Save(zipPath, stop.Token, new CancelPair(stop)),
            "cancel midway through export"
        );
        Check(
            File.ReadAllBytes(zipPath).SequenceEqual(bytes) && Directory.GetFiles(root, "两轨.zip*").Length == 1,
            "cancel leaves destination intact"
        );
    }

    static void CheckRenderedPair(GuitarBundle pair, string root)
    {
        string path = Path.Combine(root, "按谱演奏.zip");
        pair.Save(path, source: BundleAudio.Score);
        var copy = ScoreFiles.Read(path);
        using (var zip = ZipFile.OpenRead(path))
        {
            using var data = zip.GetEntry("同步.json")!.Open();
            using var parsed = JsonDocument.Parse(data);
            var clock = parsed.RootElement;
            int frames = clock.GetProperty("samples").GetInt32();
            Check(
                clock.GetProperty("audioSource").GetString() == "score"
                    && clock.GetProperty("sampleRate").GetInt32() == Player.Rate
                    && clock.GetProperty("scoreStartSample").GetInt32() == 0
                    && clock.GetProperty("scoreStartSeconds").GetDouble() == 0
                    && clock.GetProperty("sourceOffsetSeconds").GetDouble() == pair.Origin
                    && frames == Player.WaveFrames(pair.Lead),
                "rendered files and MIDI start together at score zero"
            );
            foreach (var (song, label) in new[] { (copy[0].Score, "主音吉他"), (copy[1].Score, "节奏吉他") })
            {
                using var actual = new MemoryStream();
                using var audio = zip.GetEntry(label + ".wav")!.Open();
                audio.CopyTo(actual);
                using var expected = new MemoryStream();
                ScoreFiles.Write(song, expected, ".wav");
                var bytes = actual.ToArray();
                int channels = BitConverter.ToInt16(bytes, 22);
                Check(
                    BitConverter.ToInt32(bytes, 24) == Player.Rate
                        && bytes.Length == 44 + 2 * frames * channels
                        && bytes.Skip(44).Any(b => b != 0)
                        && expected.ToArray().AsSpan().SequenceEqual(bytes),
                    "the saved score alone reproduces the WAV exactly"
                );
            }
        }
        using var cancel = new CancellationTokenSource();
        var original = File.ReadAllBytes(path);
        Throws<OperationCanceledException>(
            () => pair.Save(path, cancel.Token, new CancelPair(cancel), BundleAudio.Score),
            "cancel rendering during the second part"
        );
        Check(
            File.ReadAllBytes(path).AsSpan().SequenceEqual(original),
            "cancelled rendering did not replace the archive"
        );
    }

    sealed class CancelPair(CancellationTokenSource source) : IProgress<int>
    {
        public void Report(int value)
        {
            if (value >= 50)
                source.Cancel();
        }
    }
}
