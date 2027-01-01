using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Music;

static partial class Program
{
    static void SustainedUnison()
    {
        const int pitch = 69;
        var note = new Detection(.64, .28, pitch, .86);
        var clean = SoundingString(_ => pitch);
        var beating = SoundingString(_ => pitch, extra: t => .76 * Math.Sin(Math.Tau * 445 * t));
        var fresh = SoundingString(_ => pitch, t => t < .64 ? 0 : 1);
        var interrupted = SoundingString(_ => pitch, phaseJump: t => t < .64 ? 0 : 2.72);
        var analyzer = new UnisonMotion(beating);
        Check(analyzer.Steady(note), "beating sustained unison is continuous");
        Check(
            !analyzer.Steady(note with { Time = .075 }) && !analyzer.Steady(note with { Time = 1.45 }),
            "avoid partial unison windows"
        );
        Check(
            !new UnisonMotion(fresh).Steady(note) && !new UnisonMotion(fresh).RingingChord(note),
            "sudden attack is not a ringing chord"
        );
        Check(
            !new UnisonMotion(interrupted).Steady(note, true),
            "a split stem must not hide an independent re-pick"
        );
        Check(!new UnisonMotion(interrupted).Steady(note), "unison phase break keeps the second pluck");
        Check(!new UnisonMotion(SoundingString(_ => pitch, _ => 0)).Steady(note), "silent unison evidence");
        Check(new UnisonMotion(clean).RingingChord(note), "stereo harmonics carry through reversed polarity");

        var support = new PartSupport(PickupFeatures.Valid);
        support.Append(0, EvidenceGrid(PartSupport.Outputs, (_, _, _) => -10));
        var evidence = MockParts(PickupFeatures.Valid, .7f, (_, _, _) => -10) with
        {
            Support = support,
            Recovery = EvidencePicks((_, _, _) => -10),
        };
        var field = EvidenceTrack((_, p, h) => p == pitch && h == PitchField.Sustain ? 10 : -10);
        var signal = new PartialSpectrum(clean, default);
        var detail = new Intonation(clean, signal);
        var review = new StringReview(signal, field);
        var chord = new Detection(.34, .89, pitch, .98);
        var prior = new Detection(.16, .48, pitch, .87);
        Detection Test(Detection second, Detection accompaniment, PartEvidence? model = null)
        {
            List<Detection> a = [prior, second];
            review.SharedRinging(a, [accompaniment], detail, signal, model ?? evidence, beating, default);
            Check(a.Count == 2, "defer until actual fingering");
            return a[1];
        }
        Check(Test(note, chord).HoldFrom == 8, "suspect continuation linked to earlier onset");
        Check(Test(note, chord with { Time = .63 }).HoldFrom == null, "coincident unison is not leakage");
        Check(Test(note, chord with { Duration = .26 }).HoldFrom == null, "chord has stopped");
        Check(Test(note with { PhaseReset = true }, chord).HoldFrom == null, "protected phase reset");
        Check(Test(note with { Foreground = true }, chord).HoldFrom == null, "protected lead");
        Check(Test(note with { Repeated = true }, chord).HoldFrom == null, "protected re-pick");
        Check(Test(note with { Cents = [0, 100, 80] }, chord).HoldFrom == null, "protect independent bend");
        var picked = evidence with
        {
            Recovery = EvidencePicks((t, p, h) => t == 32 && p == pitch && h == PluckMap.RecoveryPick ? 10 : -10),
        };
        Check(Test(note, chord, picked).HoldFrom == null, "weak independent attack detected in mix");
        Check(
            Test(note, chord, evidence with { Support = null }).HoldFrom == null,
            "no support leaves the tab alone"
        );

        var weak = SoundingString(_ => pitch, _ => .12);
        var faint = new PartialSpectrum(weak, default);
        int Count(GuitarPreview sum, Detection candidate, PartialSpectrum other)
        {
            List<Detection> a = [candidate];
            new StringReview(faint, field).SharedRinging(
                a,
                [chord],
                new Intonation(weak, faint),
                other,
                evidence,
                sum,
                default
            );
            return a.Count;
        }
        Check(Count(clean, note, signal) == 0, "faint separated echo inside a chord");
        Check(Count(clean, note, faint) == 1, "equally strong voices may be separate");
        Check(Count(fresh, note, signal) == 1, "preserve a real onset in the unseparated guitar");
        Check(Count(clean, note with { Restored = true }, signal) == 1, "preserve independent restored attack");
        Check(Count(clean, note with { Time = .41 }, signal) == 1, "preserve a loose unison");
    }

    static void RepeatedChord()
    {
        const int p = 69;
        const double pick = .64;
        var clean = SoundingString(_ => p);
        var signal = new PartialSpectrum(clean, default);
        var detail = new Intonation(clean, signal);
        bool Held(GuitarPreview sound) =>
            new Intonation(sound, new PartialSpectrum(sound, default)).HeldAcross(p, pick);
        Check(detail.HeldAcross(p, pick), "sustained top note with opposing channels");
        Check(!detail.HeldAcross(p, .04) && !detail.HeldAcross(p, 1.45), "need the complete lead-in and decay");
        Check(!Held(SoundingString(_ => p, _ => 0)), "silence cannot extend a chord");
        Check(!Held(SoundingString(_ => p, t => t < pick ? 0 : 1)), "new high string on second strum");
        Check(!Held(SoundingString(_ => p, t => t > .61 && t < pick ? 0 : 1)), "short mute before a second strum");
        Check(!Held(SoundingString(_ => p, phaseJump: t => t < pick ? 0 : Math.PI)), "phase reset without a mute");
        var solo = new Detection(.217, .98, p, .94);
        var first = new Detection(.2, .42, p, .88);
        var second = new Detection(pick, .4, p, .83);
        var review = new StringReview(signal, EvidenceTrack((_, _, _) => -10));
        List<Detection> Chord() =>
            [
                new(.18, .42, 57, .83),
                new(.19, .42, 64, .93),
                first,
                new(.62, .42, 57, .81),
                new(.63, .42, 64, .9),
                second,
            ];
        int? From(Action<List<Detection>>? change = null, Detection? lead = null, StringReview? judge = null)
        {
            var a = Chord();
            change?.Invoke(a);
            (judge ?? review).RingingTop(a, [lead ?? solo], detail, default);
            var last = a[^1];
            if (last.HoldFrom.HasValue)
                Check(Math.Abs(a[2].Time + a[2].Duration - last.Time) < .00001, "close a small model gap");
            return last.HoldFrom;
        }
        Check(From() == 10, "lower octave can suggest another high note");
        Check(From(lead: solo with { Pitch = 68 }) == null, "unrelated solo");
        Check(From(lead: solo with { Time = .55 }) == null, "solo entered later");
        Check(From(lead: solo with { Duration = .21 }) == null, "solo stopped early");
        Check(From(a => a[4] = a[4] with { Pitch = 57 }) == null, "two distinct supporting strings required");
        Check(From(a => a.Insert(4, new(.625, .4, 61, .82))) == null, "second grip has an extra note");
        Check(From(a => a.Insert(3, new(.44, .12, 57, .83))) == null, "intervening strum");
        Check(From(a => a[2] = first with { Duration = .31 }) == null, "rest before second strum");
        Check(From(a => a[2] = first with { Cents = [0, 100, 0] }) == null, "protect a bend into the strum");
        Check(From(a => a[^1] = second with { Slide = true }) == null, "preserve a moving string");
        Check(From(a => a[^1] = second with { Repeated = true }) == null, "preserve a run of repeated notes");
        Check(From(a => a[^1] = second with { PhaseReset = true }) == null, "preserve confirmed phase break");
        Check(
            From(a =>
            {
                a[1] = a[1] with { Pitch = 74 };
                a[4] = a[4] with { Pitch = 74 };
            }) == null,
            "middle string, even with an audible lower octave"
        );
        Check(
            From(a =>
            {
                a[0] = a[0] with { Pitch = 58 };
                a[3] = a[3] with { Pitch = 58 };
            }) == null,
            "no matching partial in the chord"
        );
        var confident = EvidenceTrack(
            (t, pitch, head) => t == 32 && pitch == p && head == PitchField.Attack ? 10 : -10
        );
        Check(From(judge: new StringReview(signal, confident)) == null, "keep a clear attack even without a dip");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        bool canceled = false;
        try
        {
            review.RingingTop(Chord(), [solo], detail, stop.Token);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        Check(canceled, "honor cancellation during chord checks");
    }

    static void PartialOrPluck()
    {
        const int p = 69;
        var lower = new Detection(.21, 1.06, p - 12, .93) { Velocity = 75 };
        var upper = new Detection(.63, .34, p, .84) { Velocity = 23 };
        var steady = SoundingString(_ => p - 12);
        var extra = SoundingString(_ => p, t => t < .63 ? .05 : 1);
        var signal = new PartialSpectrum(steady, default);
        var field = EvidenceTrack((t, pitch, head) => pitch == p - 12 && head == PitchField.Sustain ? 10 : -10);
        var review = new StringReview(signal, field);
        var support = new PartSupport(PickupFeatures.Valid);
        support.Append(0, EvidenceGrid(PartSupport.Outputs, (_, _, _) => -10));
        var evidence = MockParts(PickupFeatures.Valid, .7f, (_, _, _) => -10) with
        {
            Support = support,
            Recovery = EvidencePicks((_, _, _) => -10),
        };
        int Count(Detection note, Detection? prior = null, StringReview? judge = null, PartEvidence? parts = null)
        {
            var last = new Detection(1.26, .15, p + 3, .88) { Velocity = 72 };
            List<Detection> notes = [prior ?? lower, note, last];
            (judge ?? review).RingingPartials(notes, parts ?? evidence, default);
            Check(notes[0] == (prior ?? lower) && notes[^1] == last, "keep surrounding notes intact");
            return notes.Count;
        }
        Check(Count(upper) == 2, "quiet octave of an existing string");
        Check(Count(upper with { Velocity = 66 }) == 3, "a clear upper voice");
        Check(Count(upper with { PhaseReset = true }) == 3, "independent pluck on the octave");
        Check(Count(upper with { Repeated = true }) == 3, "protect repeated strokes");
        Check(Count(upper with { HoldFrom = 9 }) == 3, "protect a pending join");
        var tail = upper with { Time = .97, HoldFrom = NotePath.Start(upper) };
        List<Detection> chain = [lower, upper, tail];
        review.RingingPartials(chain, evidence, default);
        Check(chain.Count == 3, "preserve the head of a pending hold");
        Check(Count(upper with { Cents = [0, 80, 0] }) == 3, "protect an upper bend");
        Check(Count(upper, lower with { Slide = true }) == 3, "different path below");
        Check(Count(upper, lower with { Duration = .55 }) == 3, "lower note released early");
        Check(Count(upper, lower with { Time = .61 }) == 3, "simultaneous octave double stop");
        Check(Count(upper, lower with { Velocity = 15 }) == 3, "upper note dominates");
        Check(Count(upper, lower with { Pitch = p - 11 }) == 3, "different interval");
        Check(
            Count(upper, judge: new StringReview(new PartialSpectrum(extra, default), field)) == 3,
            "independent attack in isolated audio"
        );
        Check(Count(upper, parts: evidence with { Support = null }) == 3, "missing attack information");
        var recovery = EvidencePicks((t, pitch, h) => t == 31 && pitch == p && h == PluckMap.Pick ? 10 : -10);
        Check(Count(upper, parts: evidence with { Recovery = recovery }) == 3, "support from recovery model");
        Check(
            Count(upper, judge: new StringReview(signal, EvidenceTrack((_, _, _) => -10))) == 3,
            "lower note is no longer sustained in the recording"
        );
    }

    static void UpperStringAttack()
    {
        const int pitch = 69;
        const int frame = 32;
        var tone = new Detection(.2, .93, pitch - 12, .88);
        var pluck = SoundingString(_ => pitch, t => t < .64 ? 0 : .75);
        var signal = new PartialSpectrum(pluck, default);
        var support = new PartSupport(PickupFeatures.Valid);
        support.Append(0, EvidenceGrid(PartSupport.Outputs, (_, _, _) => -10));
        var silent = EvidencePicks((_, _, _) => -10);
        var evidence = MockParts(PickupFeatures.Valid, .7f, (_, _, _) => -10) with
        {
            Support = support,
            Recovery = silent,
        };
        static PitchField Track(bool earlier, bool motion) =>
            EvidenceTrack(
                (t, p, h) =>
                {
                    if (p == pitch - 12 && h == PitchField.Sustain)
                        return 10;
                    if (p != pitch)
                        return -10;
                    if (h == PitchField.Attack && t == frame)
                        return 10;
                    if (t >= frame && motion && h == PitchField.Motion)
                        return 10;
                    if ((earlier || t >= frame) && h is PitchField.Sustain or 7)
                        return 10;
                    return h == PitchField.Offset ? 0 : -10;
                }
            );
        static PluckMap Picks(int stop) =>
            EvidencePicks(
                (t, p, h) =>
                    p == pitch && (h == PluckMap.Pick && t == frame || h == PluckMap.Ring && t >= frame && t < stop)
                        ? 10
                        : -10
            );
        var field = Track(false, false);
        var heard = Picks(frame + 18);
        var votes = new VoiceChecks(heard, silent);
        var neighbor = new Detection(.56, .3, pitch, .85);
        List<Detection> Test(
            VoiceChecks? checks = null,
            PitchField? grid = null,
            Detection? first = null,
            Detection? other = null,
            Detection? chord = null,
            PartialSpectrum? clip = null
        )
        {
            List<Detection> line = [first ?? tone];
            if (other is { } added)
                line.Add(added);
            var sound = clip ?? signal;
            var local = grid ?? field;
            new StringReview(sound, local).UpperDoubleStops(
                line,
                chord is { } n ? [n] : [],
                evidence,
                checks ?? votes,
                new NotePath(sound, local),
                default
            );
            return line;
        }
        var found = Test();
        Check(
            found.Count == 2 && found[0] == tone && found[1].Pitch == pitch,
            "independent octave above a sustained note"
        );
        Check(
            Math.Abs(found[1].Time - .64) < .01 && Math.Abs(found[1].Duration - .36) < .01,
            "use the upper string's own timing"
        );
        Check(found[1].IndependentFundamental, "protect a newly identified upper string");
        Check(Test(new(silent, silent)).Count == 1, "one model cannot restore an octave");
        Check(Test(new(heard, heard)).Count == 1, "ambiguous source of the top note");
        Check(Test(new(Picks(frame + 4), silent)).Count == 1, "very short ringing does not qualify");
        Check(Test(grid: Track(true, false)).Count == 1, "no independent upper sustain change");
        Check(Test(grid: Track(false, true)).Count == 1, "a moving weak tone needs its own analysis");
        Check(Test(first: tone with { Cents = [0, 100] }).Count == 1, "lower bend is in progress");
        Check(Test(first: tone with { Duration = .25 }).Count == 1, "lower string has stopped");
        Check(Test(chord: neighbor).Count == 1, "upper pick belongs to the rhythm guitar");
        Check(Test(other: neighbor).Count == 2, "already present in the melody");
        Check(Test(other: neighbor with { Pitch = 55 }).Count == 2, "avoid an overlapping chord");
        Check(
            Test(clip: new PartialSpectrum(SoundingString(_ => pitch, _ => 0), default)).Count == 1,
            "no audible upper partial"
        );
    }

    static void ContinuationAfterFingering()
    {
        static Score Phrase(Tone next, double held = 3.98, int? from = 75, bool bent = false)
        {
            var start = new Hit(12, 4, [new(1, 5)]) { Performance = [new(1, 0, held, 85, [7, 12])] };
            var second = new Hit(0, 2, [next, new(3, 8)])
            {
                Performance = [new(next.String, 0, 2, 73, [12, (short)(bent ? 108 : 16)]), new(3, 0, 3, 90)],
            };
            var third = new Hit(2, 3, [next]) { Performance = [new(next.String, 0, 3, 74, [16, 23])] };
            var score = new Score
            {
                Title = "同弦延音",
                Bpm = 120,
                Bars = [new() { Hits = [start] }, new() { TempoRatio = 1.25, Hits = [second, third] }],
            };
            var source = new Dictionary<(int, int), Detection>
            {
                [(12, 69)] = new(1.5, .5, 69, .9),
                [(16, 69)] = new(2, .2, 69, .84) { HoldFrom = from },
                [(16, 63)] = new(2, .3, 63, .87),
                [(18, 69)] = new(2.2, .3, 69, .84) { HoldFrom = 100 },
            };
            ExpressiveTab.JoinHeld(score, [0, 2, 3.6], source, default);
            score.Validate();
            return score;
        }
        var s = Phrase(new(1, 5));
        Check(
            s.Count == 2 && s.Bars[1].Hits.Single().Notes.Single() == new Tone(3, 8),
            "chord member survives a tie"
        );
        var note = PerformanceMap.Build(s)!.Notes.Single(n => n.Pitch == 69);
        Check(
            Math.Abs(note.Seconds - 1) < .00001 && note.Cents is [7, .., 23],
            "tempo change and release preserved"
        );
        Check(Phrase(new(2, 10)).Count == 3, "same pitch on another string is a new attack");
        Check(Phrase(new(1, 5), held: 3.6).Count == 3, "a forced early release must not be filled");
        Check(Phrase(new(1, 5), from: 74).Count == 3, "do not bridge a missing candidate");
        Check(Phrase(new(1, 5), bent: true).Count == 4, "a bend added during refinement still separates plucks");
    }

    static void RestedString()
    {
        static Hit Shape(int step, Tone tone) =>
            new(step, 2, [tone]) { Performance = [new(tone.String, 0, 2, 90)] };
        var a = new Tone(1, 7);
        var b = new Tone(2, 8);
        var ending = new Bar { Hits = [Shape(2, a), Shape(4, b), Shape(6, a)] };
        var s = new Score
        {
            Title = "休止后重新起拨",
            Bpm = 120,
            Bars = [new() { Hits = [Shape(0, a), Shape(10, b)] }, ending],
        };
        var map = PerformanceMap.Build(s)!;
        Check(
            map.Notes.Select(n => n.Alternate).SequenceEqual([false, false, false, true, true]),
            "rest resets the affected string alone"
        );
        s.Bars[0].Hits.RemoveAt(0);
        Check(
            PerformanceMap.Build(s)!.Notes.Where(n => n.Written >= 16).SequenceEqual(map.Notes.Skip(2)),
            "earlier edits cannot invert a later phrase"
        );
        s.Bars[0].Hits.Insert(0, Shape(0, a) with { Performance = [new(1, 0, 3, 90)] });
        Check(PerformanceMap.Build(s)!.Notes[2].Alternate, "count rest from performed release");
    }
}
