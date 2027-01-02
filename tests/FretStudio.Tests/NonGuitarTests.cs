using FretStudio.Analysis;
using static FretStudio.Analysis.PluckMap;

static partial class Program
{
    static void NonGuitarSounds()
    {
        const int rate = Transcriber.SampleRate;
        static double Wave(double hz, double t) => Math.Sin(Math.Tau * hz * t);
        static double String(double t) => .28 * Wave(220, t) + .15 * Wave(440, t) + .07 * Wave(660, t);
        static double Bell(double t) => .15 * Wave(2593, t) + .19 * Wave(5123, t) + .11 * Wave(7017, t);
        static double Beat(double t)
        {
            double u = t % .8;
            return .60 * Math.Exp(-4 * (u % .4)) * Wave(38, t) + .07 * Wave(76, t);
        }
        static GuitarStems Audio(double seconds, Func<double, double> signal)
        {
            var x = new short[(int)(seconds * rate)];
            for (int i = 0; i < x.Length; i++)
                x[i] = (short)Math.Round(30000 * signal(i / (double)rate));
            return TestSignal(x);
        }
        static PluckMap Vote(int pitch, Func<double, bool> playing, int attack = -1, float logit = 8)
        {
            const int count = 12 * Hz;
            var result = new PluckMap(count);
            for (int start = 0; start < count; start += PickupFeatures.Valid)
                result.Append(
                    start,
                    EvidenceGrid(Heads, (t, p, h) =>
                        p == pitch
                        && (h == Ring && playing((start + t) / (double)Hz) || h == Pick && start + t == attack)
                            ? logit
                            : -8
                    )
                );
            return result;
        }
        var missing = new PluckMap(12 * Hz);
        var always = Vote(57, _ => true);
        var playing = Vote(57, t => t < 3 || t >= 9);
        var recording = Audio(11.47, t =>
            t < 3 || t >= 9 ? String(t)
            : t < 6 ? Bell(t)
            : Beat(t)
        );
        var filter = NonGuitarRegions.Find(recording, always, playing, null, true, default);
        Check(!filter.Rejects(2.95) && !filter.Rejects(9), "retain music on each side of the effects");
        Check(
            filter.Rejects(3.01) && filter.Rejects(5.4) && filter.Rejects(8.85),
            "reject mechanical ring and bass pulses mid-song"
        );
        List<Detection> hits =
        [
            new(2, 3, 57, .9)
            {
                Cents = Enumerable.Range(0, 301).Select(i => (short)i).ToArray(),
                Expression = [31, 67, 99, 125],
                Ring = new(7, 0),
            },
            new(3, 1, 57, 1),
            new(7, .2, 62, .46),
            new(9, 1, 57, .9),
        ];
        filter.Filter(hits);
        Check(
            hits is [{ Duration: 1, Cents: [.., 100], Expression: [31, 67], Ring: null }, { Time: 9 }],
            "trim duration and expression, reject both weak and strong reports"
        );
        var total = recording.Preview;
        var lead = Audio(11.47, _ => .2).Preview;
        var rhythm = total.Difference(lead);
        filter.Suppress(total);
        filter.Suppress(lead);
        float[] window = new float[rate * 12];
        foreach (var bus in new[] { total, lead, rhythm })
        {
            int n = bus.ReadStereo(3 * rate, window);
            Check(
                n == rate * 6 && !window.AsSpan().ContainsAnyExcept(0f),
                "silence both stereo channels across PCM chunks"
            );
            bus.ReadStereo(rate, window.AsSpan(0, 200));
            Check(window.AsSpan(0, 200).ContainsAnyExcept(0f), "retain real signal before the transition");
            bus.ReadStereo(rate * 10, window.AsSpan(0, 200));
            Check(window.AsSpan(0, 200).ContainsAnyExcept(0f), "retain real signal after the transition");
        }
        Check(
            NonGuitarRegions.Find(Audio(3, Beat), missing, missing, null, false, default).Rejects(1.5),
            "sub-bass without a guitar stem"
        );
        Check(
            NonGuitarRegions.Find(Audio(3, Bell), always, missing, null, false, default).Rejects(1.5),
            "one overconfident pitch model is insufficient"
        );
        // Either effect can dominate a window even when both are present.
        // Keep the same signal level relationships on both sides of a pick.
        static double Layers(double t) => .58 * (Bell(t) + Beat(t));
        foreach (var amount in new[] { .5, 1, 2 })
        {
            var layers = Audio(4, t => (Bell(t) + amount * Beat(t)) / (1 + amount));
            Check(
                NonGuitarRegions.Find(layers, always, missing, null, false, default).CoversRecording,
                $"overlapping ringing and sub-bass, pulse gain {amount}"
            );
        }
        // The lowest resonance of a chime can sit on a high fret.
        // Its other peaks are unrelated and a pulse is still audible.
        static double Chime(double t) =>
            .28 * Wave(1031, t) + .11 * Wave(1747, t) + .085 * Wave(4231, t) + .085 * Wave(5821, t) + .51 * Beat(t);
        Check(
            NonGuitarRegions.Find(Audio(5, Chime), always, missing, null, false, default).CoversRecording,
            "a treble resonance does not turn a pulse and chime into a guitar"
        );
        Check(
            NonGuitarRegions
                .Find(Audio(5, t => .70 * Chime(t) + .62 * String(t)), missing, missing, null, false, default)
                .Empty,
            "preserve a lower string in the gap between bass and treble even without a model vote"
        );
        static double Treble(double t) =>
            .27 * Wave(988, t) + .12 * Wave(1977, t) + .09 * Wave(2968, t) + .08 * Wave(3960, t) + .49 * Beat(t);
        Check(
            NonGuitarRegions.Find(Audio(5, Treble), missing, missing, null, false, default).Empty,
            "a high fret with a slightly stretched harmonic series is not a chime over a pulse"
        );
        var mixedPick = Vote(57, InPick, 155);
        var overlap = NonGuitarRegions.Find(
            Audio(7, t => Layers(t) + (InPick(t) ? .77 * String(t) : 0)),
            mixedPick,
            mixedPick,
            null,
            false,
            default
        );
        Check(
            overlap.Rejects(2.5) && !overlap.Rejects(3.3) && overlap.Rejects(4.5),
            "preserve a short pick between overlapping effects"
        );
        Check(
            NonGuitarRegions
                .Find(Audio(3, t => String(t) + Bell(t)), always, Vote(57, _ => true), null, false, default)
                .Empty,
            "keep a string over simultaneous high ringing"
        );
        Check(
            NonGuitarRegions
                .Find(Audio(4, t => String(t) + .48 * Wave(37, t)), always, playing, null, false, default)
                .Empty,
            "keep a string with bass underneath"
        );
        Check(
            NonGuitarRegions
                .Find(Audio(4, t => t > 1 && t < 1.6 ? Bell(t) : String(t)), missing, missing, null, false, default)
                .Empty,
            "do not mask a short bright gesture"
        );
        Check(
            NonGuitarRegions
                .Find(Audio(4, t => .41 * Wave(82.41, t)), missing, missing, null, false, default)
                .Empty,
            "single low string is not a diffuse rumble"
        );
        var octave = Audio(4, t => .65 * Wave(41.2, t) + .17 * Wave(82.4, t) + .12 * Wave(164.8, t));
        foreach (var pitch in new[] { 40, 52 })
            Check(
                NonGuitarRegions
                    .Find(octave, Vote(pitch, _ => true), Vote(pitch, _ => true), null, true, default)
                    .CoversRecording,
                "octaves of one bass pulse are not two guitars"
            );
        // A centered bass can mask the entry of a real, much wider low
        // string an octave above. Do not rescue an octave of the same
        // bass sound, or a note present only in the other channel.
        foreach (var channel in new[] { PitchView.Left, PitchView.Right })
        foreach (int pitch in new[] { 40, 45 })
        foreach (var kind in new[] { "wide", "center", "other", "pulse", "mute", "brief-vote" })
        {
            int position = 0;
            int attack = pitch == 40 ? 200 : 197;
            double onset = attack / (double)Hz;
            double hz = FretStudio.Music.Guitar.Hertz(pitch);
            int ReadOctaves(float[] buffer, int offset, int count)
            {
                int frames = Math.Min((int)(8.2 * rate) - position, count / 2);
                for (int j = 0; j < frames; ++j)
                {
                    double t = position++ / (double)rate;
                    double bass = t < onset ? .45 * Beat(t) : .43 * Wave(hz / 2, t);
                    double high =
                        t < onset || kind == "mute" && t >= onset + 2.4
                            ? 0
                            : .24 * Wave(hz, t) + .13 * Wave(hz * 2, t) + .075 * Wave(hz * 3, t);
                    double value = bass + (kind == "other" ? 0 : high);
                    double opposite = kind switch
                    {
                        "wide" or "mute" or "brief-vote" => bass - .6 * high,
                        "pulse" => .65 * value,
                        _ => bass + high,
                    };
                    buffer[offset++] = (float)(channel == PitchView.Left ? value : opposite);
                    buffer[offset++] = (float)(channel == PitchView.Right ? value : opposite);
                }
                return 2 * frames;
            }
            var selected = GuitarStems.ReadChannel(channel, ReadOctaves, 8.2, null, default);
            var late = Vote(pitch, t => t >= onset + .40 && (kind != "brief-vote" || t < onset + .54), attack);
            var full = Vote(pitch, t => t >= onset, attack);
            var gate = NonGuitarRegions.Find(selected, missing, late, null, false, default, full, late);
            List<Detection> entries = [];
            gate.RestorePicks(entries, default);
            bool heard =
                !gate.Rejects(onset) && entries.Count == 1 && entries[0].Time == onset && entries[0].Pitch == pitch;
            bool ok = kind switch
            {
                "wide" => heard && entries[0].Duration > 4,
                "mute" => heard && Math.Abs(entries[0].Duration - 2.4) <= .04 && gate.Rejects(7.2),
                _ => gate.CoversRecording && entries.Count == 0,
            };
            Check(gate.Rejects(onset - .25) && ok, $"low entry under bass {pitch} {channel} {kind}");
            if (kind is "wide" or "other")
            {
                // One strong vote in the selected channel can have weak
                // support at the attack and no sustain until after the bass.
                var weak = Vote(pitch, t => t >= onset, attack, -1.5f);
                var delayed = Vote(pitch, t => t >= onset + .36, attack);
                var sideOnly = NonGuitarRegions.Find(
                    selected,
                    missing,
                    missing,
                    null,
                    false,
                    default,
                    missing,
                    missing,
                    full
                );
                Check(sideOnly.CoversRecording, "a difference-channel vote alone cannot create an attack");
                var cross = NonGuitarRegions.Find(
                    selected,
                    missing,
                    weak,
                    null,
                    false,
                    default,
                    delayed,
                    weak,
                    full
                );
                entries.Clear();
                cross.RestorePicks(entries, default);
                Check(
                    kind == "wide"
                        ? entries.Count == 1 && entries[0].Pitch == pitch && entries[0].Time == onset
                        : entries.Count == 0 && cross.CoversRecording,
                    "confirm a delayed low string only if the selected channel contains its harmonics"
                );
            }
        }
        CheckSidePages();
        // With a centered bass and wide upper partials, L-R alone can
        // appear to be a guitar to both networks. Keep the exact same
        // side waveform for a real hard-panned or out-of-phase string.
        static bool ActiveSide(double t) => t is >= 3 and < 3.8;
        static double Wide(double t) => .09 * Wave(82.4, t) + .06 * Wave(164.8, t) + .04 * Wave(247.2, t);
        var leftPick = Vote(40, ActiveSide, 150);
        var rightPick = Vote(40, ActiveSide, 150);
        foreach (int center in new[] { 3, 1, -1, 0 })
        {
            int position = 0;
            int ReadPairs(float[] buffer, int offset, int count)
            {
                int frames = Math.Min(7 * rate - position, Math.Min(count / 2, 157));
                for (int i = 0; i < frames; i++)
                {
                    double t = position++ / (double)rate;
                    double side = ActiveSide(t) ? Wide(t) : .3 * Beat(t);
                    double mid = ActiveSide(t) ? .38 * Wave(41.2, t) + center * side : Beat(t);
                    buffer[offset++] = (float)(mid + side);
                    buffer[offset++] = (float)(mid - side);
                }
                return 2 * frames;
            }
            var stereoSide = GuitarStems.ReadChannel(PitchView.Side, ReadPairs, 7, null, default);
            var selected = NonGuitarRegions.Find(stereoSide, leftPick, rightPick, null, false, default);
            Check(
                selected.Rejects(2.6) && selected.Rejects(4.4) && selected.Rejects(3.4) == (center == 3),
                "reject centered bass partials but protect side-only and hard-panned strings"
            );
            int index = (int)(rate * 3.47);
            Span<float> actual = new float[20];
            stereoSide.Read(PitchView.Original, index, actual);
            Check(
                Math.Abs(actual[0] - Wide(index / (double)rate)) < .0001 && stereoSide.Side.Count == 0,
                "the center reference never enters the side input"
            );
        }
        // In the difference channel a distorted low string may have
        // only upper partials. The same partials shared with a much
        // louder centered bass should still be rejected.
        foreach (bool independent in new[] { true, false })
        {
            int position = 0;
            int ReadDrive(float[] buffer, int offset, int count)
            {
                int frames = Math.Min(7 * rate - position, count / 2);
                for (int i = 0; i < frames; i++)
                {
                    double t = position++ / (double)rate;
                    double upper = .042 * Wave(220, t) + .045 * Wave(330, t) + .031 * Wave(440, t);
                    double side = ActiveSide(t) ? upper : .12 * Beat(t);
                    double mid = .46 * Wave(55, t) + .14 * Wave(110, t);
                    if (!independent)
                        mid += 1.5 * upper;
                    buffer[offset++] = (float)(mid + side);
                    buffer[offset++] = (float)(mid - side);
                }
                return 2 * frames;
            }
            var diff = GuitarStems.ReadChannel(PitchView.Side, ReadDrive, 7, null, default);
            var vote = Vote(45, ActiveSide, 150);
            var mask = NonGuitarRegions.Find(diff, vote, vote, null, false, default);
            Check(
                mask.Rejects(2.8) && mask.Rejects(3.4) != independent && mask.Rejects(4.2),
                "keep the upper series of a separate low string but reject the bass's own partials"
            );
            Check(
                NonGuitarRegions.Find(diff, missing, missing, null, false, default).Rejects(3.4),
                "side harmonics alone do not establish a guitar"
            );
        }
        Throws<InvalidDataException>(
            () => GuitarStems.ReadChannel(PitchView.Side, (_, _, _) => 3, 1, null, default),
            "an incomplete pair of stereo samples cannot become a side attack"
        );
        // One pitch head loses a brief pick in ringing. The left and
        // right channels contain it with opposite polarity, or only the
        // unselected channel has a pick. The two remaining votes agree
        // deliberately in both cases.
        static bool InPick(double t) => t is >= 3.1 and < 3.74;
        var panned = Vote(57, InPick, 155);
        var confirmation = Vote(57, InPick, 155);
        foreach (var channel in new[] { PitchView.Left, PitchView.Right })
        foreach (bool audible in new[] { false, true })
        {
            int position = 0;
            int ReadPair(float[] buffer, int offset, int count)
            {
                int frames = Math.Min(7 * rate - position, Math.Min(count / 2, 311));
                for (int i = 0; i < frames; ++i)
                {
                    double t = position++ / (double)rate;
                    double pick = InPick(t) ? String(t) : 0;
                    buffer[offset++] = (float)(Bell(t) + (audible || channel == PitchView.Right ? pick : 0));
                    buffer[offset++] = (float)(Bell(t) - (audible || channel == PitchView.Left ? pick : 0));
                }
                return 2 * frames;
            }
            var mono = GuitarStems.ReadChannel(channel, ReadPair, 7, null, default);
            var result = NonGuitarRegions.Find(mono, panned, missing, null, false, default, confirmation, missing);
            Check(
                result.Rejects(2.8) && result.Rejects(4.2) && result.Rejects(3.4) != audible,
                "only a string in the selected channel may interrupt centered ringing"
            );
            List<Detection> channelNotes = [];
            result.RestorePicks(channelNotes, default);
            Check(
                audible ? channelNotes is [{ Pitch: 57, Time: 3.1 }] : channelNotes.Count == 0,
                "a panned pick needs acoustic support in the selected channel"
            );
            // A block starting after the pick can confirm its onset
            // again, but lose the attack model's sustain after 200 ms.
            var weaker = Vote(57, InPick, 155, 1.2f);
            var shorter = Vote(57, t => InPick(t) && t < 3.3, 155);
            var repeat = NonGuitarRegions.Find(mono, weaker, panned, null, false, default, shorter, panned);
            channelNotes.Clear();
            repeat.RestorePicks(channelNotes, default);
            Check(
                audible
                    ? channelNotes is [{ Pitch: 57, Time: 3.1, Duration: > .60 and < .68 }]
                    : channelNotes.Count == 0,
                "a second vote for one attack cannot shorten its spatially confirmed sustain"
            );
            int index = (int)(rate * 3.437);
            double time = index / (double)rate;
            double expected = Bell(time) + (audible ? String(time) * (channel == PitchView.Left ? 1 : -1) : 0);
            float[] value = new float[1];
            mono.Read(PitchView.Original, index, value);
            Check(Math.Abs(value[0] - expected) < .0001, "keep the selected phase and level");
        }
        int nextPair = 0;
        int Machine(float[] buffer, int offset, int count)
        {
            int frames = Math.Min(rate * 3 + 317 - nextPair, count / 2);
            for (int i = 0; i < frames; i++)
            {
                double t = nextPair++ / (double)rate;
                double mid = 0;
                for (int j = 0; j < 19; j++)
                    mid += .035 * Wave(50 + 10 * j, t);
                double side = .03 * Wave(137, t);
                buffer[offset++] = (float)(mid + side);
                buffer[offset++] = (float)(mid - side);
            }
            return 2 * frames;
        }
        var machinery = GuitarStems.ReadChannel(PitchView.Side, Machine, 4, null, default);
        Check(
            NonGuitarRegions.Find(machinery, missing, missing, null, false, default).CoversRecording,
            "check a centered rumble through the last partial side window"
        );
        bool Burst(double t) => t is >= 3 and < 3.2;
        var lowPulse = Audio(7, t =>
            Burst(t)
                ? .25 * Wave(41.2, t) + .26 * Wave(82.4, t) + .21 * Wave(164.8, t) + .19 * Wave(247.2, t)
                : Beat(t)
        );
        Check(
            NonGuitarRegions
                .Find(lowPulse, Vote(40, Burst, 150), Vote(40, Burst, 150), null, true, default)
                .CoversRecording,
            "a pulse with strong even harmonics is not an isolated low E pick"
        );
        // The upper partials may arrive before the body of a bass pulse.
        // Moving the attack across the analysis grid must not turn that
        // partial into a guitar. A real pick over an unrelated low tone
        // must still break the background run.
        foreach (int pitch in new[] { 40, 45, 52 })
        {
            double f = FretStudio.Music.Guitar.Hertz(pitch);
            double low = pitch == 52 ? f / 4 : f / 2;
            double Notes(double t) => .22 * Wave(f, t) + .17 * Wave(2 * f, t) + .13 * Wave(3 * f, t);
            var vote = Vote(pitch, t => t is >= 3.06 and < 3.4, 153);
            NonGuitarRegions Detect(double bass)
            {
                var sample = Audio(7, t =>
                    t is >= 3.06 and < 3.2 ? Notes(t) + .088 * Wave(low, t)
                    : t is >= 3.2 and < 3.6 ? .57 * Wave(bass, t) + .4 * Notes(t)
                    : Beat(t)
                );
                return NonGuitarRegions.Find(sample, vote, vote, null, true, default);
            }
            Check(Detect(low).CoversRecording, "reject a delayed sub-bass fundamental with the same partials");
            var separate = Detect(low > 50 ? 35 : 58);
            Check(
                separate.Rejects(2.8) && !separate.Rejects(3.1) && separate.Rejects(4.2),
                "an unrelated bass under a short guitar pick is harmless"
            );
        }
        var tail = Audio(9, t => t is >= 3 and < 5.8 ? String(t) + .20 * Wave(38, t) : Bell(t));
        bool Flicker(double t) => t is >= 3.8 and < 4;
        var echo = Vote(57, Flicker);
        var fresh = Vote(57, Flicker, 190);
        Check(
            NonGuitarRegions.Find(tail, echo, echo, null, true, default).CoversRecording,
            "one short sustain vote does not reopen the decay between two background runs"
        );
        Check(
            !NonGuitarRegions.Find(tail, fresh, fresh, null, true, default).Rejects(3.85),
            "a new pick splits an otherwise continuous tail"
        );
        var composite = Audio(4, t => String(t) + Bell(t));
        var overlay = NonGuitarRegions.Find(composite, always, Vote(57, _ => true), null, true, default);
        Detection[] sustained = [new(0, 4, 57, .94)];
        GuitarPreview Stereo(double level)
        {
            var bus = Audio(4, t => level * (String(t) + Bell(t))).Preview;
            var right = Audio(4, t => level * (String(t) - .5 * Bell(t))).Preview;
            for (int i = 0; i < bus.Right.Count; ++i)
                bus.Right[i] = right.Left[i];
            return bus;
        }
        var stereo = Stereo(1);
        var half = Stereo(.5);
        var residual = stereo.Difference(half);
        Throws<OperationCanceledException>(
            () => overlay.ReduceRinging(stereo, half, sustained, always, missing, new CancellationToken(true)),
            "cancel ringing suppression"
        );
        overlay.ReduceRinging(stereo, half, sustained, always, missing, default);
        var leftOver = new float[rate * 2];
        var melody = new float[rate * 2];
        stereo.ReadStereo(rate, window);
        half.ReadStereo(rate, melody);
        residual.ReadStereo(rate, leftOver);
        for (int channel = 0; channel < 2; channel++)
        {
            double fundamental = 0,
                carrier = 0,
                mismatch = 0;
            for (int i = 0; i < rate; i++)
            {
                int index = i * 2 + channel;
                fundamental += window[index] * Wave(220, i / (double)rate);
                carrier += window[index] * Wave(5123, i / (double)rate);
                mismatch = Math.Max(mismatch, Math.Abs(melody[index] - leftOver[index]));
            }
            Check(fundamental * 2 / rate is > .25 and < .26, "retain the sustained guitar under ringing");
            Check(Math.Abs(carrier * 2 / rate) < .04, "remove the high carrier in both channels");
            Check(mismatch < 5.0 / 32768, "use the same gain for both voices and the bus");
        }
        var isolated = Audio(4, t => String(t) + .12 * Wave(5060, t));
        var before = isolated.Preview.Left[0].ToArray();
        NonGuitarRegions
            .Find(isolated, always, playing, null, true, default)
            .ReduceRinging(isolated.Preview, null, sustained, always, playing, default);
        Check(isolated.Preview.Left[0].SequenceEqual(before), "one stationary guitar harmonic is not a bell");

        // The separator removed the complete note along with the bell.
        // The amp has also removed the fundamental from the original.
        static bool Driven(double t) => t is >= 3 and < 3.5;
        static double Drive(double t) => .22 * Wave(220, t) + .19 * Wave(330, t) + .14 * Wave(440, t);
        var raw = Vote(45, Driven, 150);
        // A quieter attack can fall just before the block boundary.
        // The effect tail can outlast the detected note by over a second.
        var across = Audio(9, t => t is >= 3.16 and < 4.8 ? Drive(t) : Bell(t));
        var pick = Vote(45, t => t is >= 3.16 and < 3.76, 158);
        var shape = Vote(45, t => t is >= 3.18 and < 3.76, 159);
        List<Detection> recovered = [];
        var direct = NonGuitarRegions.Find(across, missing, shape, shape, false, default, pick, shape);
        direct.RestorePicks(recovered, default);
        Check(
            recovered is [{ Pitch: 45, Restored: true, Time: 3.16, Duration: > .59 and < .61 }]
                && direct.Rejects(3.08)
                && !direct.Rejects(3.16)
                && direct.Rejects(4.82),
            "the quick attack head preserves an early pick without lengthening it to the effect boundary"
        );
        recovered.Clear();
        NonGuitarRegions
            .Find(across, missing, shape, shape, false, default, missing, shape)
            .RestorePicks(recovered, default);
        Check(recovered.Count == 0, "the technique head cannot confirm its own attack in quick mode");
        var underBass = Audio(7, t =>
            Driven(t) ? .13 * Wave(55, t) + .17 * Wave(220, t) + .16 * Wave(330, t) + .13 * Wave(440, t) : Beat(t)
        );
        var unseparated = NonGuitarRegions.Find(underBass, raw, Vote(45, Driven, 150), null, false, default);
        unseparated.RestorePicks(recovered, default, addMissing: false);
        Check(recovered.Count == 0, "the release review cannot bring back a rejected pick");
        List<Detection> shortened = [new(3, .32, 45, .95)];
        unseparated.RestorePicks(shortened, default, addMissing: false);
        Check(
            shortened is [{ Time: 3, Duration: .5 }] && unseparated.Rejects(4.2),
            "keep the full sustain when several upper partials together exceed a coincident bass tone"
        );
        foreach (bool mono in new[] { false, true })
        {
            var masked = Audio(7, t => .55 * Bell(t) + (Driven(t) ? Drive(t) : 0));
            for (int i = 0; i < masked.Original.Count; ++i)
            {
                masked.Preview.Left[i] = new short[masked.Original[i].Length];
                masked.Preview.Right[i] = mono ? masked.Preview.Left[i] : new short[masked.Original[i].Length];
            }
            var alone = NonGuitarRegions.Find(masked, missing, missing, null, true, default, raw, missing);
            Check(alone.CoversRecording, "no restoration from one uncorroborated model");
            var gate = NonGuitarRegions.Find(masked, missing, missing, null, true, default, raw, raw);
            Check(gate.Rejects(2.9) && !gate.Rejects(3.06) && gate.Rejects(3.9), "recover a missing fundamental");
            List<Detection> notes = [];
            gate.RestorePicks(notes, default);
            gate.RestorePicks(notes, default);
            Check(
                notes is [{ Pitch: 45, Restored: true, Time: 3, Duration: .5 }],
                "restore a single pick only once"
            );
            List<Detection> brief = [new(3, .14, 45, .9) { Cents = [0, 8, 14] }];
            gate.RestorePicks(brief, default);
            Check(
                brief is [{ Duration: .5, Cents: [0, .., 14] }],
                "preserve the original attack and sustain the same quiet string"
            );
            List<Detection> active = [new(3, .14, 45, .9), new(3.20, .20, 45, .93)];
            gate.RestorePicks(active, default);
            Check(active is [{ Duration: .14 }, { Duration: .20 }], "never span a second attack");
            List<Detection> bend = [new(3, .20, 45, .96) { Cents = [0, 105, 160] }];
            gate.RestorePicks(bend, default);
            Check(bend is [{ Duration: .20 }], "do not stretch a bend to fit a steady partial");
            Throws<OperationCanceledException>(
                () => gate.RestorePartials(masked, [.. notes], new CancellationToken(true)),
                "cancel harmonic recovery"
            );
            gate.RestorePartials(masked, [.. notes], default);
            masked.Preview.ReadStereo(3 * rate, window.AsSpan(0, rate));
            double str = 0,
                bell = 0,
                difference = 0;
            for (int i = 0; i < rate / 2; ++i)
            {
                str += window[2 * i] * Wave(220, i / (double)rate);
                bell += window[2 * i] * Wave(5123, i / (double)rate);
                difference = Math.Max(difference, Math.Abs(window[2 * i] - window[2 * i + 1]));
            }
            Check(str * 4 / rate is > .105 and < .17 && difference == 0, "restore guitar energy in both channels");
            Check(Math.Abs(bell * 4 / rate) < .001, "do not restore the bell with a distorted pick");
            masked.Preview.ReadStereo(2 * rate, window.AsSpan(0, rate * 2));
            Check(!window.AsSpan(0, rate * 2).ContainsAnyExcept(0f), "no pre-echo into the background");
            var healthy = Audio(7, t => Driven(t) ? Drive(t) : 0);
            var unchanged = healthy.Preview.Left.SelectMany(a => a).ToArray();
            gate.RestorePartials(healthy, [.. notes], default);
            Check(
                healthy.Preview.Left.SelectMany(a => a).SequenceEqual(unchanged),
                "a healthy guitar sample is unchanged by recovery"
            );
        }
        foreach (var effect in new Func<double, double>[] { Bell, Beat })
        foreach (int first in new[] { 50, 150, 155 })
        {
            double onset = first / (double)Hz;
            bool Active(double t) => t >= onset && t < (first + 10) / (double)Hz;
            bool Ringing(double t) => t >= (first + 1) / (double)Hz && Active(t);
            var shortPick = Audio(7, t => effect(t) + (Active(t) ? String(t) : 0));
            var onsetMap = Vote(57, Ringing, first);
            var gate = NonGuitarRegions.Find(shortPick, onsetMap, Vote(57, Ringing, first), null, true, default);
            Check(
                gate.Rejects(onset - .12)
                    && !gate.Rejects(onset)
                    && !gate.Rejects(onset + .19)
                    && gate.Rejects(onset + .45),
                "protect one 200 ms pick between the effects on either side"
            );
            gate.Suppress(shortPick.Preview);
            gate.ReduceRinging(shortPick.Preview, null, [new(onset, .2, 57, .95)], onsetMap, always, default);
            var samples = shortPick.Preview;
            samples.ReadStereo((int)Math.Round((onset - .2) * rate), window.AsSpan(0, rate));
            Check(
                !window.AsSpan(0, rate / 5).ContainsAnyExcept(0f)
                    && window.AsSpan(rate / 2, rate / 5).ContainsAnyExcept(0f),
                "overlap-add cannot put ringing back into the preceding silence"
            );
        }
        Throws<OperationCanceledException>(
            () => NonGuitarRegions.Find(recording, always, playing, null, false, new CancellationToken(true)),
            "cancel acoustic checks"
        );
    }

    static void CheckSidePages()
    {
        const int chunk = GuitarPreview.Chunk,
            rate = Transcriber.SampleRate,
            samples = 6 * chunk + 241;
        static float Side(int i) => (i % 113 - 56) / 1024f;
        foreach (bool withBass in new[] { false, true })
        {
            int position = 0;
            int Read(float[] buffer, int offset, int count)
            {
                // Uneven blocks, including a short final buffer.
                int frames = Math.Min(Math.Min(count / 2, 1601), samples - position);
                for (int i = 0; i < frames; i++)
                {
                    int j = position++;
                    bool bass = withBass && j >= 3 * chunk && j < 3 * chunk + 3 * rate;
                    float mid = bass ? .30f * (float)Math.Sin(Math.Tau * j * 43 / rate) : .125f;
                    buffer[offset++] = mid + Side(j);
                    buffer[offset++] = mid - Side(j);
                }
                return frames * 2;
            }
            var audio = GuitarStems.ReadChannel(PitchView.Right, Read, samples / (double)rate, null, default);
            if (!withBass)
            {
                Check(audio.Side.Count == 0, "do not keep a second stream without sustained bass");
                continue;
            }
            Check(
                audio.Side.Count == 7
                    && ReferenceEquals(audio.Side[0], audio.Side[^1])
                    && audio.Side[0].All(x => x == 0),
                "reuse one silent buffer away from bass, without overwriting it"
            );
            var frame = new float[7200];
            int first = 3 * chunk - 300;
            Check(
                audio.Read(PitchView.Side, first, frame) == frame.Length
                    && frame.Select((v, i) => Math.Abs(v - Side(first + i))).Max() <= 1f / 32768,
                "keep side evidence sample-aligned across recycled buffers"
            );
            audio.Read(PitchView.Original, 0, frame);
            Check(
                frame.Select((v, i) => Math.Abs(v - (.125f - Side(i)))).Max() <= 1f / 32768,
                "discarding an auxiliary buffer preserves the selected channel"
            );
        }
    }
}
