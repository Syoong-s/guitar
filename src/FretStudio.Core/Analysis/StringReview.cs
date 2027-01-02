using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// The first pass looks for consensus on the whole mix. Revisit the notes
// once we know which waveform is actually going to be played for comparison.
internal sealed partial class StringReview(PartialSpectrum signal, PitchField field)
{
    const int Hz = PluckMap.Hz;

    internal static void Apply(
        List<Detection> notes,
        GuitarPreview clip,
        GuitarPart part,
        PartEvidence evidence,
        bool direct,
        CancellationToken cancel,
        PartialSpectrum? spectrum = null,
        PartialSpectrum? other = null,
        GuitarPair? pair = null,
        ReleaseMaps? sources = null,
        IReadOnlyList<Detection>? melody = null,
        PluckMap? originalPicks = null,
        GuitarStems? recording = null,
        IReadOnlyList<Detection>? accompaniment = null,
        StageDirection? direction = null,
        GuitarPreview? total = null,
        VoiceChecks? checks = null
    )
    {
        if (clip.Samples == 0 || notes.Count == 0 || evidence.Track == null)
            return;
        var field = evidence.Track(clip, part, cancel);
        spectrum ??= new PartialSpectrum(clip, cancel);
        var review = new StringReview(spectrum, field);
        var pickup = sources?.Pickup;
        var echoes = sources?.Echoes;
        var path = new NotePath(spectrum, field);
        for (int i = 0; i < notes.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (n.Strength < NoteFusion.Floor)
                continue;
            notes[i] = n with { Cents = path.Follow(n, false) };
        }
        if (pair != null)
            Reconcile(notes, pair);
        if (direct && part == GuitarPart.Mix)
            review.Repicks(notes, path, evidence, cancel);
        var remaining = new Unplayed(spectrum, field, notes, cancel);
        remaining.Restore(notes, evidence, part, direct, path, other, cancel, pair != null, direction);
        notes.Sort((a, b) => a.Time.CompareTo(b.Time));
        review.Aliases(notes, direct, part);
        if (part == GuitarPart.Rhythm && direction != null)
            review.ChordTones(notes, path, evidence, cancel, rhythm: direction);
        if (part == GuitarPart.Mix)
        {
            if (direct)
                review.ChordTones(notes, path, evidence, cancel);
            else if (pair == null && pickup != null)
                review.ChordTones(notes, path, evidence, cancel, new PhraseReview(notes, spectrum, pickup, cancel));
        }
        if (pair != null)
        {
            remaining.Confirm(notes, pair.Lead, true, evidence, cancel);
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
            remaining.Confirm(notes, pair.Rhythm, false, evidence, cancel);
        }
        notes.Sort((a, b) => a.Time.CompareTo(b.Time));
        if (!direct && evidence.Recovery is { } rec)
        {
            review.RestorePicks(
                notes,
                path,
                remaining,
                evidence,
                rec,
                sources?.Pickup ?? originalPicks,
                part,
                other,
                pair != null,
                cancel
            );
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
        }
        if (direct && part == GuitarPart.Mix)
            review.DifferenceTones(notes, cancel);
        var ringing = direct || part == GuitarPart.Lead ? new RingingPitch(spectrum, field, direct) : null;
        Span<int> following = stackalloc int[PluckMap.Pitches];
        following.Fill(spectrum.Frames);
        Span<int> nextLead = stackalloc int[PluckMap.Pitches];
        nextLead.Fill(spectrum.Frames);
        for (int i = notes.Count - 1; i >= 0; i--)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (n.Strength < NoteFusion.Floor)
                continue;
            int k = n.Pitch - 40;
            bool repeatedTail =
                echoes != null
                && n.Duration >= .3
                && (echoes.Delay(n.Time) > 0 || echoes.Delay(n.Time - 1.2) > 0)
                && n.Cents?.Any(p => Math.Abs((int)p) >= 60) != true;
            if (repeatedTail)
                n = review.EchoRelease(n);
            // A rhythm guitarist may pick the original pitch again
            // after the soloist has bent away from it. Let the layout
            // decide whether both can fit on different strings.
            bool soloBend =
                pair != null
                && following[k] < Start(n) + Steps(n)
                && MovingVoice(n, following[k] / (double)Hz - .035);
            // A backing strum at the same pitch need not stop the soloist.
            // Give the fingering search the full foreground note to weigh
            // against that strum. A fresh lead attack still stops it.
            bool carried =
                pair != null
                && n.Foreground
                && n.Strength >= .78
                && n.Duration >= .82
                && following[k] + 14 < Start(n) + Steps(n)
                && following[k] < nextLead[k]
                && following[k] >= Start(n) + 6;
            var sounding = review.Release(n, soloBend || carried ? nextLead[k] : following[k], part, repeatedTail);
            if (ringing != null && !repeatedTail)
            {
                int end = following[k];
                for (int p = Math.Max(0, k - 4); p <= Math.Min(following.Length - 1, k + 4); p++)
                    if (following[p] > Start(n) + 3)
                        end = Math.Min(end, following[p]);
                int next = spectrum.Frames;
                foreach (int frame in following)
                    next = Math.Min(next, frame);
                var wide = ringing.Slide(sounding, next);
                sounding =
                    wide.Duration != sounding.Duration || !ReferenceEquals(wide.Cents, sounding.Cents)
                        ? wide
                        : ringing.Extend(sounding, end);
            }
            notes[i] = review.Align(sounding);
            following[k] = Start(n);
            if (n.Foreground)
                nextLead[k] = Start(n);
        }
        notes.Sort((a, b) => a.Time.CompareTo(b.Time));
        var refine = part != GuitarPart.Rhythm ? new Intonation(clip, spectrum) : null;
        review.JoinTails(notes, path, cancel, evidence.Recovery, refine);
        if (part != GuitarPart.Rhythm)
            review.BendTails(notes, path, cancel);
        if (part == GuitarPart.Lead && ringing != null)
        {
            // Two fragments may just have joined into one continuous bend.
            // Recheck only the gap before the next real attack on this part.
            int next = spectrum.Frames;
            following.Fill(next);
            for (int i = notes.Count - 1; i >= 0; i--)
            {
                cancel.ThrowIfCancellationRequested();
                var n = notes[i];
                if (n.Strength < NoteFusion.Floor)
                    continue;
                n = review.MovingRelease(n, following[n.Pitch - 40], path);
                if (n.Cents is { } curve && curve.Any(c => Math.Abs((int)c) >= 60))
                    n = ringing.Extend(n, next);
                notes[i] = n;
                next = following[n.Pitch - 40] = Start(n);
            }
            int until = 0;
            for (int i = 0; i < notes.Count; i++)
            {
                var n = notes[i];
                if (n.Strength < NoteFusion.Floor)
                    continue;
                notes[i] = ringing.EarlierAttack(
                    n,
                    until,
                    part == GuitarPart.Lead ? originalPicks : null,
                    evidence
                );
                until = Math.Max(until, (int)Math.Ceiling((n.Time + n.Duration) * Hz));
            }
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
        }
        review.Restart(notes, path, evidence, sources, cancel);
        if (!direct && evidence.Recovery != null && part != GuitarPart.Lead)
            review.BassTies(notes, path, cancel);
        review.NeighborTails(notes, cancel);
        review.Changes(notes, cancel);
        review.SharedPitch(notes, evidence, sources, direct, cancel);
        if (part != GuitarPart.Mix || pair != null)
            review.UpperPartials(notes, part, pair, melody, cancel);
        if (pair == null && sources is { } maps)
            review.OverRingingBass(notes, maps, cancel);
        if (direct || part == GuitarPart.Lead)
        {
            for (int i = 0; i < notes.Count; i++)
            {
                if ((i & 127) == 0)
                    cancel.ThrowIfCancellationRequested();
                notes[i] = review.Vibrato(notes[i]);
            }
        }
        if (pair != null)
        {
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
            remaining.Project(notes, pair, evidence.Recovery, cancel);
        }
        if (refine != null)
        {
            review.BendTarget(notes, evidence.Recovery, cancel);
            review.RepeatedPitch(notes, evidence, path, refine, cancel, originalPicks ?? pickup);
            review.PairedBends(notes, evidence.Recovery, cancel);
        }
        review.ConfirmAttacks(notes, evidence, part, cancel);
        if (part == GuitarPart.Lead && total != null && refine != null && accompaniment != null && other != null)
            review.SharedRinging(notes, accompaniment, refine, other, evidence, total, cancel);
        review.ResolveOpenBass(notes);
        if (part == GuitarPart.Lead || (part == GuitarPart.Mix && pair == null))
            new FretTravel(spectrum, clip).Review(notes, cancel);
        if (part == GuitarPart.Lead && refine != null)
        {
            review.LightRepicks(notes, evidence, refine, cancel);
            review.LeadPickups(notes, evidence, path, cancel);
            if (direction != null)
                review.Repicks(notes, path, evidence, cancel, direction, refine);
        }
        if (part == GuitarPart.Lead && checks != null && accompaniment != null)
            review.UpperDoubleStops(notes, accompaniment, evidence, checks, path, cancel);
        var shared =
            part == GuitarPart.Lead && accompaniment != null && other != null
                ? review.UnisonBends(notes, accompaniment, evidence, path, other, cancel)
                : null;
        if (part == GuitarPart.Rhythm && melody != null)
        {
            var detail = new Intonation(clip, spectrum);
            if (direction != null)
                review.Repicks(notes, path, evidence, cancel, direction, detail, true);
            review.SteadyChords(notes, melody, cancel);
            review.RingingTop(notes, melody, detail, cancel);
            review.QuietStrings(notes, melody, evidence, path, cancel);
        }
        notes.Sort((a, b) => a.Time.CompareTo(b.Time));
        if (part == GuitarPart.Lead)
        {
            following.Fill(spectrum.Frames);
            for (int i = notes.Count - 1; i >= 0; i--)
            {
                var n = notes[i];
                notes[i] = review.BendReturn(n, following[n.Pitch - 40]);
                following[n.Pitch - 40] = Start(n);
            }
        }
        if (part == GuitarPart.Lead || part == GuitarPart.Mix && pair != null)
            review.SingingPartials(notes, evidence, cancel, pair?.Lead.Notes);
        for (int i = 0; i < notes.Count; i++)
            notes[i] = notes[i] with { StringCosts = field.Fingering(notes[i]) };
        if (refine != null && pair == null)
        {
            for (int j = 0; j < notes.Count; j++)
            {
                if ((j & 63) == 0)
                    cancel.ThrowIfCancellationRequested();
                notes[j] = refine.Refine(notes[j]);
            }
        }
        if (part != GuitarPart.Lead)
            ChordSustain.Apply(notes, clip, spectrum, cancel);
        if (!direct && evidence.Recovery != null && (pair != null || part != GuitarPart.Mix))
            new ChordSustain(clip, spectrum).Search(notes, field, evidence, part, melody ?? accompaniment, cancel);
        if (part == GuitarPart.Lead)
            review.OvertoneTails(notes, cancel);
        if (pair != null)
            Reconcile(notes, pair, true);
        if (!direct && part != GuitarPart.Lead)
            review.ContinueString(notes, cancel);
        if (part == GuitarPart.Mix && pair == null)
        {
            Legato.Join(notes, clip, cancel);
            // An unrelated bass pulse can look like a release to the
            // single-string tracker. Respect a sustained original vote
            // before estimating dynamics. Never undo a rejected onset.
            sources?.Background.RestorePicks(notes, cancel, addMissing: false);
        }
        HarmonicFit.Apply(notes, spectrum, cancel);
        for (int i = 0; i < notes.Count; i++)
            notes[i] = ReleaseTail(notes[i]);
        if ((accompaniment ?? pair?.Rhythm.Notes) is { } chords)
            BendHarmonics(notes, chords, evidence, part, cancel);
        if (part == GuitarPart.Lead)
            review.RingingPartials(notes, evidence, cancel);
        if (
            !direct
            && part == GuitarPart.Mix
            && sources is { Context: { } context } view
            && evidence.Support is { } calibrated
        )
            new OctaveReview(spectrum, calibrated, view.Pickup).Check(notes, context, cancel);
        var recovered =
            recording != null && !direct && part == GuitarPart.Mix && pair == null
                ? spectrum.RecoverQuietPicks(notes, recording, evidence, cancel)
                : null;
        // Separate parts are fitted once, against the final listening
        // tracks, after the single-player arrangement has been inferred.
        if (part == GuitarPart.Mix)
            clip.Review = new PerformanceReview(spectrum, cancel, recovered);
        else
            clip.SharedPicks = shared;
    }

    // A separated solo can fade in and out of the first-pass mask.
    // Only remove a second attack when the *same* string remains audible
    // throughout the gap and neither transient nor model supports a pick.
    internal void JoinTails(
        List<Detection> notes,
        NotePath path,
        CancellationToken cancel,
        PluckMap? recovery = null,
        Intonation? detail = null
    )
    {
        Span<int> previous = stackalloc int[PluckMap.Pitches];
        previous.Fill(-1);
        int count = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (n.Strength >= NoteFusion.Floor)
            {
                int index = previous[n.Pitch - 40];
                if (index >= 0 && recovery != null && detail != null && HeldBend(notes[index], n, recovery, detail))
                {
                    var whole = SustainTarget(notes[index], n, 0);
                    notes[index] = whole with { Cents = path.Follow(whole, true) };
                    continue;
                }
                if (index >= 0 && Join(notes[index], n, path) is { } joined)
                {
                    notes[index] = joined;
                    continue;
                }
                previous[n.Pitch - 40] = count;
            }
            notes[count++] = n;
        }
        notes.RemoveRange(count, notes.Count - count);
    }

    // A delayed bend can look like a new note when the separation
    // switches between the two guitars. Check the pitch and phase on
    // either side before following the whole curve from its real attack.
    bool HeldBend(Detection a, Detection b, PluckMap recovery, Intonation detail)
    {
        int t = Start(b),
            pitch = b.Pitch;
        if (
            b.Repeated
            || b.Slide
            || a.Slide
            || b.Time - a.Time - a.Duration is < -.025 or > .031
            || b.Time + b.Duration - a.Time > 5
            || a.Duration < .20
            || b.Duration < .06
            || Music.PlayedTone.Wide(a.Cents)
            || Music.PlayedTone.Wide(b.Cents)
            || !(
                a.Cents?.Any(v => Math.Abs((int)v) >= 65) == true
                || b.Cents?.Any(v => Math.Abs((int)v) >= 65) == true
            )
            || field.Peak(t, pitch, PitchField.Motion, 0, 5) < .66f
            || recovery.Peak(t, pitch, -2, 2, PluckMap.RecoveryPick) > .36f
            || recovery.Peak(t, pitch, -2, 2, PluckMap.RecoveryWindow) > .55f
        )
            return false;
        for (int k = t - 2; k <= t + 2; k++)
            if (field.Read(k, pitch, PitchField.Sustain) < .78f)
                return false;
        if (field.Peak(t, pitch, PitchField.Attack) > .55f || recovery.Peak(t, pitch, -2, 2) > .46f)
        {
            // Retain a real pluck even if it starts on the same fret.
            // Relax the attack veto only when the string is fading.
            float before = Power(t - 3, pitch, Position(a, t - 3)) + Power(t - 2, pitch, Position(a, t - 2));
            float after = Power(t + 2, pitch, Position(b, t + 2)) + Power(t + 3, pitch, Position(b, t + 3));
            if (after > .6f * before || detail.Interrupted(pitch, b.Time))
                return false;
        }
        return detail.Carries(a, b);
    }

    Detection? Join(Detection a, Detection b, NotePath path)
    {
        int pitch = a.Pitch,
            first = Start(a),
            next = Start(b);
        double duration = Math.Max(a.Duration, b.Time + b.Duration - a.Time);
        int end = first + Steps(a);
        // MarkRuns already verified a regular series against other
        // views, including peaks missing from a separated track.
        if (
            b.Repeated
            || next - first < 6
            || next - end > 25
            || duration > 5
            || b.Duration < .085
            || field.Peak(next, pitch, PitchField.Attack, -3, 3) > .31f
            || Music.PlayedTone.Wide(a.Cents)
            || Music.PlayedTone.Wide(b.Cents)
        )
            return null;
        float before = Position(a, Math.Min(end - 1, next - 1));
        float after = Position(b, next + 1);
        if (Math.Abs(before - after) > 87 || Fresh(next, pitch, .89f))
            return null;
        int begin = Math.Min(end - 2, next - 3),
            good = 0;
        float power = 0;
        for (int t = begin; t <= next + 2; t++)
        {
            float held = field.Read(t, pitch, PitchField.Sustain);
            if (held < .40f || field.Read(t, pitch, PitchField.Attack) > .55f)
                return null;
            float step = (field.Read(t, pitch, PitchField.Shift) - .5f) * 850;
            float amp = Power(t, pitch, step);
            float strength = amp / (signal.Level(t) + .021f * signal.Reference);
            if (held > .67f && field.Sound(t, pitch, (int)step) > .55f && strength > .13f)
                good++;
            if (strength < .029f || power > 0 && amp > 4 * power)
                return null;
            power = amp;
        }
        if (good < .79f * (next + 3 - begin))
            return null;
        int length = (int)Math.Round(duration * Hz);
        var curve = new short[length + 1];
        for (int k = 0; k <= length; k++)
        {
            double at = (a.Time + duration * k / length) * Hz;
            float offset =
                at >= next ? Position(b, at)
                : at < end ? Position(a, at)
                : (field.Read((int)Math.Round(at), pitch, PitchField.Shift) - .5f) * 850;
            curve[k] = (short)Math.Clamp(Math.Round(offset), -400, 400);
        }
        var candidate = a with { Duration = duration, Cents = curve, Foreground = a.Foreground || b.Foreground };
        return candidate with { Cents = path.Follow(candidate, true) };
    }

    // The top of a bend can light up an adjacent semitone. Keep the
    // pitch anchored to the picked fret when the moving harmonics are
    // continuous and the proposed new string has no independent sustain.
    internal void BendTails(List<Detection> notes, NotePath path, CancellationToken cancel)
    {
        int count = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var second = notes[i];
            bool joined = false;
            if (
                !second.Repeated
                && second.Strength >= NoteFusion.Floor
                && second.Duration >= .12
                && !Music.PlayedTone.Wide(second.Cents)
                && field.Peak(Start(second), second.Pitch, PitchField.Attack, -2, 3) < .86f
            )
                for (int j = count - 1; j >= 0 && second.Time - notes[j].Time < 5; j--)
                {
                    var first = notes[j];
                    double age = second.Time - first.Time;
                    if (
                        age < .12
                        || age > first.Duration + .14
                        || age < first.Duration - .12 && (!first.Foreground || second.Foreground)
                        || first.Strength < NoteFusion.Floor
                        || Math.Abs(first.Pitch - second.Pitch) is 0 or > 4
                        || first.Cents == null
                        || Music.PlayedTone.Wide(first.Cents)
                        || !first.Cents.Any(c => Math.Abs((int)c) > 91)
                    )
                        continue;
                    if (ContinueBend(first, second, path) is not { } note)
                        continue;
                    notes[j] = note;
                    joined = true;
                    break;
                }
            if (!joined)
                notes[count++] = second;
        }
        notes.RemoveRange(count, notes.Count - count);
    }

    Detection? ContinueBend(Detection a, Detection b, NotePath path)
    {
        int pitch = a.Pitch,
            start = Start(b);
        double duration = b.Time + b.Duration - a.Time;
        // The single-player arrangement may already have inherited
        // the complete curve from its independently analysed solo.
        bool carried = a.Foreground && !b.Foreground && duration <= a.Duration + .04;
        if (
            duration > 5
            || duration <= a.Duration && !carried
            || field.Peak(start, pitch, PitchField.Attack) > .65f
        )
            return null;
        int stop = start + Steps(b) - 1;
        int supported = 0,
            distinct = 0;
        float power = 0,
            other = 0;
        int before = Math.Min(start, Start(a) + Steps(a) - 1);
        for (int t = before; t < stop; t++)
        {
            float motion = field.Read(t, pitch, PitchField.Motion);
            float held = field.Read(t, pitch, PitchField.Sustain);
            float shift = (field.Read(t, pitch, PitchField.Shift) - .5f) * 850;
            if (t <= start + 1 && (held < .66f || motion < .58f))
                return null;
            if (t < start)
                continue;
            if (field.Read(t, b.Pitch, PitchField.Sustain) > .62f)
                distinct++;
            if (held > .74f && motion > .73f && field.Sound(t, pitch, (int)shift) > .62f)
                supported++;
            float f = Power(t, pitch, shift),
                g = Power(t, b.Pitch, Position(b, t));
            power += f * f;
            other += g * g;
        }
        int count = stop - start;
        if (
            supported < count * (carried ? .62f : .71f)
            || distinct > count * .13f
            || power < 1.42f * other
            || power <= 0
        )
            return null;
        if (carried)
            return a;
        int steps = (int)Math.Round(duration * Hz);
        var curve = new short[steps + 1];
        for (int k = 0; k <= steps; k++)
        {
            double t = (a.Time + duration * k / steps) * Hz;
            float cents =
                t < before
                    ? Position(a, t)
                    : (field.Read(Math.Min(stop, (int)Math.Round(t)), pitch, PitchField.Shift) - .5f) * 850;
            curve[k] = (short)Math.Clamp(Math.Round(cents), -400, 400);
        }
        var candidate = a with { Duration = duration, Cents = curve, Foreground = a.Foreground || b.Foreground };
        return candidate with { Cents = path.Follow(candidate, true) };
    }

    // Residual fitting cannot find a new pick on a string already
    // explaining the very same frequencies. Check for a new excitation
    // before ruling the pitch occupied. Loudness alone is insufficient:
    // a vibrato or an adjacent chord tone can also raise the local level.
    // A new bass note can excite the same partials as a fading upper
    // string. An increase in energy is not enough to split that string.
    // For coincident attacks, consult the independent full-context model.
    internal bool SharedPick(
        List<Detection> notes,
        int from,
        int count,
        int t,
        int pitch,
        float pick,
        PartEvidence evidence
    )
    {
        bool lower = false,
            higher = false;
        for (int i = from; i < count; i++)
        {
            var n = notes[i];
            int dt = Start(n) - t;
            if (dt > 2)
                break;
            if (dt < -2 || n.Strength < NoteFusion.Floor)
                continue;
            int d = pitch - n.Pitch;
            lower |= d is 12 or 19 or 24 or 28 or 31;
            higher |= d is -12 or -19 or -24;
        }
        if (!lower && !higher)
            return false;
        float confidence = evidence.Peak(t, pitch, PartHead.Attack);
        if (pick >= .97f && confidence >= .90f)
            return false;
        if (lower)
            return true;
        // For the lower candidate the fundamental must emerge as well.
        // The octave/fifth can have been supplied by the higher string.
        float hz = Hertz(Bin(pitch));
        float before = 0,
            fundamental = 0,
            total = 0;
        for (int j = t - 4; j <= t - 2; j++)
        {
            float level = signal.Find(j, hz, 6).Level;
            before += level * level;
        }
        for (int j = t + 1; j <= t + 6; j++)
        {
            float level = signal.Find(j, hz, 6).Level;
            fundamental += level * level;
            total += signal.Level(j) * signal.Level(j);
        }
        return fundamental < .012f * total || fundamental < 3.2f * before;
    }

    void Repicks(
        List<Detection> notes,
        NotePath path,
        PartEvidence evidence,
        CancellationToken cancel,
        StageDirection? direction = null,
        Intonation? detail = null,
        bool rhythm = false
    )
    {
        Span<int> next = stackalloc int[PluckMap.Pitches];
        next.Fill(signal.Frames);
        int count = notes.Count;
        for (int i = count - 1; i >= 0; i--)
        {
            cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (n.Strength < NoteFusion.Floor)
                continue;
            int first = Start(n),
                p = n.Pitch;
            int end = Math.Min(first + Steps(n), next[p - 40] - 5);
            next[p - 40] = first;
            if (end - first < 8 || direction != null && n.Slide || n.Cents?.Any(c => Math.Abs((int)c) > 64) == true)
                continue;
            int previous = i;
            for (int t = first + 6; t < end; t++)
            {
                float pick = field.Read(t, p, PitchField.Attack);
                if (
                    pick < .89f
                    || direction != null && !direction.Separates(t)
                    || rhythm && evidence.Peak(t, p, PartHead.Rhythm) < .72f
                    || pick < field.Peak(t, p, PitchField.Attack, -4, 4)
                    || pick <= field.Read(t - 1, p, PitchField.Attack)
                    || field.Read(t + 2, p, PitchField.Sustain) < .7f
                    || field.Sound(t + 2, p) < .68f
                    || field.Peak(t, p, PitchField.Motion, -3, 4) > .75f
                    || !Fresh(t, p, pick)
                    || SharedPick(notes, i + 1, count, t, p, pick, evidence)
                )
                    continue;
                int length = Math.Max(3, first + Steps(n) - t);
                if (length < 5 && field.Read(t + 4, p, PitchField.Sustain) < .6f)
                    continue;
                var a = new Detection(t / (double)Hz, length / (double)Hz, p, .65 + .29 * pick);
                if (detail != null)
                {
                    if (rhythm)
                    {
                        bool strum = false;
                        for (int j = i + 1; j < count && Start(notes[j]) <= t + 3; j++)
                            if (
                                Start(notes[j]) >= t - 3
                                && notes[j].Pitch != p
                                && notes[j].Strength >= NoteFusion.Floor
                            )
                            {
                                strum = true;
                                break;
                            }
                        if (!strum)
                            continue;
                    }
                    // The neural onset may land one frame to either side
                    // of the actual pluck. Check the earlier alignment
                    // only with a corroborated attack or a very clean stem.
                    bool reset = detail.Interrupted(p, a.Time) || detail.Interrupted(p, a.Time + 1.0 / Hz);
                    if (!reset && pick >= .94f)
                    {
                        var part = rhythm ? PartHead.Rhythm : PartHead.Lead;
                        bool confirmed = evidence.Peak(t, p, part) >= .72f;
                        bool isolated = !rhythm && pick >= .96f && direction?.Focus(t).Trust >= .94f;
                        reset =
                            (confirmed || isolated) && detail.Interrupted(p, a.Time - 1.0 / Hz)
                            || isolated && detail.MutedBetween(p, a.Time);
                    }
                    if (!reset && rhythm && pick >= .96f)
                        reset = ReturnsInStrum(notes, i, count, t, p, evidence);
                    if (!reset)
                        continue;
                    a = Align(a with { PhaseReset = true, Repeated = true, Foreground = n.Foreground });
                    var prior = notes[previous];
                    notes[previous] = Until(prior, Start(a) - Start(prior)) with { Duration = a.Time - prior.Time };
                    previous = notes.Count;
                }
                notes.Add(a with { Cents = path.Follow(a, true) });
                t += 5;
            }
        }
        if (notes.Count != count)
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }

    bool Fresh(int t, int pitch, float confidence)
    {
        float f = Hertz(Bin(pitch));
        float old = 0,
            now = 0,
            rise = 0;
        int high = 0;
        bool accent = false;
        for (int h = 1; h <= 12; h++)
        {
            float hz = f * h * (1 + .000012f * (h * h - 1));
            if (hz > 9200)
                break;
            float width = Math.Min(.36f * f, 6 + .02f * hz);
            float before = Math.Max(signal.Find(t - 4, hz, width).Level, signal.Find(t - 3, hz, width).Level);
            float after = Math.Max(signal.Find(t + 1, hz, width).Level, signal.Find(t + 2, hz, width).Level);
            float change = Math.Max(0, after - before);
            old += before * before;
            now += after * after;
            rise += change * change;
            if (h > 1 && change > .041f * signal.Level(t + 1) && after > 1.33f * before)
                high++;
            if (h > 1 && confidence > .94f)
            {
                float dip = Math.Min(signal.Find(t - 1, hz, width).Level, signal.Find(t - 2, hz, width).Level);
                if (after > 1.64f * dip && after - dip > .06f * signal.Level(t + 1))
                    accent = true;
            }
        }
        if (
            now < .005f * signal.Reference * signal.Reference
            || now < .06f * signal.Level(t + 1) * signal.Level(t + 1)
        )
            return false;
        bool isolated = true;
        for (int k = 40; k <= 88; k++)
            if (k != pitch && field.Peak(t, k, PitchField.Attack) > .84f)
            {
                isolated = false;
                break;
            }
        if (isolated && confidence > .94f && accent && now > old * .75f)
            return true;
        return (isolated || confidence > .96f || now > old * 4)
            && (
                confidence > .94f && (rise > .108f * now && high >= 1 || now > old * 3.2f)
                || rise > .29f * now && high >= 2 && now > old * 1.25f
            );
    }

    // A bend can land on a note still marked active in the first pass.
    // Cutting the earlier string at the observed release frees that pitch
    // for the next attack. Do this before measuring unexplained peaks.
    static void Reconcile(List<Detection> notes, GuitarPair pair, bool releasesOnly = false)
    {
        int a = 0,
            b = 0;
        static Detection? Find(GuitarVoice voice, ref int start, Detection n)
        {
            var part = voice.Notes;
            while (start < part.Count && part[start].Time < n.Time - .07)
                start++;
            Detection? match = null;
            for (int j = start; j < part.Count && part[j].Time <= n.Time + .07; j++)
                if (
                    part[j].Pitch == n.Pitch
                    && (part[j].Strength >= .68 || n.Foreground && part[j].Strength >= .58)
                    && (match == null || Math.Abs(part[j].Time - n.Time) < Math.Abs(match.Value.Time - n.Time))
                )
                    match = part[j];
            return match;
        }
        static bool Bend(Detection n) => n.Cents?.Any(c => Math.Abs((int)c) >= 65) == true;
        // The soloist stopped just as a new note began. A different
        // string in the combined recording can fool the bend tracker
        // into following it beyond the original pick.
        static bool PassedToNext(Detection n, Detection voice, IReadOnlyList<Detection> line, int first)
        {
            if (
                !n.Foreground
                || n.Slide
                || n.Cents is not { Length: >= 3 } c
                || voice.Duration > .46
                || n.Duration - voice.Duration < .105
                || voice.Strength < .58
                || voice.Velocity < 20
                || Bend(voice)
                || Math.Abs(n.Time - voice.Time) > .03
            )
                return false;
            int turn = Array.FindIndex(c, v => Math.Abs((int)v) >= 75);
            double off = voice.Time + voice.Duration;
            if (turn < 1 || Math.Abs(n.Time + n.Duration * turn / (c.Length - 1) - off) > .044)
                return false;
            for (int j = first; j < line.Count && line[j].Time <= off + .05; j++)
                if (
                    line[j].Pitch != n.Pitch
                    && line[j].Time >= off - .05
                    && line[j].Strength >= .78
                    && line[j].Velocity >= voice.Velocity
                )
                    return true;
            return false;
        }

        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (n.Strength < NoteFusion.Floor || releasesOnly && !n.Foreground)
                continue;
            var top = Find(pair.Lead, ref a, n);
            var low = Find(pair.Rhythm, ref b, n);
            if (low == null && top is { } picked && PassedToNext(n, picked, pair.Lead.Notes, a))
            {
                notes[i] = n with { Time = picked.Time, Duration = picked.Duration, Cents = picked.Cents };
                continue;
            }
            if (releasesOnly)
                continue;
            if (top?.Strength < .68)
                top = null;
            if (low?.Strength < .68)
                low = null;
            bool solo =
                top is { } l
                && l.Velocity * pair.Lead.EnsembleGain >= 19
                && (
                    low == null
                    || Bend(l)
                    || l.Velocity * pair.Lead.EnsembleGain >= low.Value.Velocity * pair.Rhythm.EnsembleGain
                );
            if ((solo ? top : low) is not { } voice)
                continue;
            if (
                n.Duration > voice.Duration * 1.65 + .17
                    && (
                        top == null
                        || low == null
                        || n.Duration > Math.Max(top.Value.Duration, low.Value.Duration) + .14
                    )
                || solo && Bend(voice) && voice.Duration >= .15
                || Bend(n) && !Bend(voice) && voice.Strength >= .76
            )
                notes[i] = n with
                {
                    Time = voice.Time,
                    Duration = voice.Duration,
                    Cents = voice.Cents,
                    Slide = voice.Slide,
                };
        }
        notes.Sort((x, y) => x.Time.CompareTo(y.Time));
    }

    float Power(int t, int pitch, float cents) => Power(signal, t, pitch, cents);

    static float Power(PartialSpectrum signal, int t, int pitch, float cents)
    {
        float f = Hertz(Bin(pitch)) * MathF.Pow(2, cents / 1200);
        float sum = 0;
        for (int h = 1; h <= 9; h++)
        {
            float hz = h * f * (1 + .000012f * (h * h - 1));
            var peak = signal.Find(t, hz, Math.Min(.41f * f, 6.5f + .021f * hz));
            sum += peak.Level * peak.Level / (.82f + h * .18f);
        }
        return MathF.Sqrt(sum);
    }

    // A sustained note may disappear from the attack model while its
    // harmonics are still audible. Conversely a ringing estimate can
    // outlive a real mute. Look for several consistent frames in both
    // directions. Never stretch an earlier bend to fill a longer tail.
    Detection Release(Detection n, int next, GuitarPart part, bool repeatedTail)
    {
        int first = Start(n),
            frames = Steps(n),
            pitch = n.Pitch;
        int end = Math.Min(InitialFrames, next - first);
        if (end < 3 || frames < 3)
            return n;
        bool moving = n.Cents?.Any(k => Math.Abs((int)k) >= 60) == true;
        if (moving && end >= frames)
            return n;
        int cap =
            moving ? 0
            : repeatedTail ? Math.Min(end, frames)
            : Math.Min(end, frames + (part == GuitarPart.Lead ? 43 : 23));
        int last = 0,
            stop = Math.Min(frames, end);
        float top = 0;
        for (int i = 1; i < cap; i++)
        {
            int t = first + i;
            float cents = Position(n, t);
            float power = Power(t, pitch, cents);
            top = Math.Max(top, power);
            float sustain = field.Read(t, pitch, PitchField.Sustain);
            float sounding = field.Sound(t, pitch, (int)cents);
            float fraction = power / (top + .006f * signal.Reference);
            if (i < stop)
            {
                if (
                    fraction > .055f && (sustain > .18f || sounding > .3f || power > signal.Level(t) * .25f)
                    || fraction > .017f && sustain > .68f && sounding > .51f
                )
                    last = i;
                if (i - last >= (part == GuitarPart.Lead ? 9 : 5) && last >= 2 && last + 2 < stop)
                {
                    stop = last + 1;
                    break;
                }
                continue;
            }
            if (i - last > 3 || field.Read(t, pitch, PitchField.Attack) > .925f && sustain < .69f)
                break;
            if (
                sustain > .66f && sounding > .63f && fraction > .19f && power > signal.Level(t) * .14f
                || sustain > .47f && sounding > .82f && fraction > .34f && power > signal.Level(t) * .42f
            )
            {
                last = i;
                stop = i + 1;
            }
        }
        if (stop > frames && stop - frames < 3)
            stop = frames;
        if (stop == frames || stop < 3)
            return n;
        return Until(n, stop);
    }

    // E2 cannot be re-fretted on a lower string in standard tuning.
    // Distinguish a sustained change of fret from a short pitch wobble
    // instead of asking a player to bend the lowest open string.
    void ResolveOpenBass(List<Detection> notes)
    {
        int count = notes.Count;
        for (int index = 0; index < count; index++)
        {
            var n = notes[index];
            if (n.Cents is not { Length: >= 2 } curve || !curve.Any(c => Math.Abs((int)c) >= 65))
                continue;
            if (n.Pitch > 40)
            {
                // Below an open low E there is no fret to slide to. A
                // descending tail can follow a leaked bass even after
                // the guitar has released its fretted chord.
                int floor = (40 - n.Pitch) * 100;
                if (n.Pitch <= 44 && curve.Min() <= floor + 48)
                {
                    int cutoff = curve.Length;
                    bool raised = false;
                    for (int k = 0; k < curve.Length; k++)
                    {
                        raised |= curve[k] >= 120;
                        if (k >= 4 && (curve[k] < floor - 45 || raised && curve[k] <= floor + 48))
                        {
                            cutoff = k;
                            break;
                        }
                    }
                    var trimmed = curve[..cutoff];
                    for (int k = 0; k < cutoff; k++)
                        trimmed[k] = (short)Math.Max((int)trimmed[k], floor);
                    notes[index] = n with
                    {
                        Cents = trimmed,
                        Duration = n.Duration * (cutoff - 1) / (curve.Length - 1),
                    };
                }
                continue;
            }
            int length = curve.Length - 1;
            int from = 0,
                fret = 0;
            void Write(int until)
            {
                int steps = until - from;
                if (steps <= 0)
                    return;
                short[] cents = new short[steps + 1];
                for (int j = 0; j < steps; j++)
                    cents[j] = (short)Math.Clamp(curve[from + j] - 100 * fret, -45, 45);
                cents[^1] = cents[steps - 1];
                var part = n with
                {
                    Pitch = 40 + fret,
                    Time = n.Time + n.Duration * from / length,
                    Duration = n.Duration * steps / length,
                    Cents = cents,
                };
                if (from == 0)
                    notes[index] = part;
                else
                {
                    for (int j = index - 1; j >= 0 && notes[j].Time >= part.Time - .08; j--)
                        if (notes[j].Pitch == part.Pitch && notes[j].Strength >= NoteFusion.Floor)
                            return;
                    for (int j = index + 1; j < count && notes[j].Time < part.Time + .08; j++)
                        if (
                            notes[j].Pitch == part.Pitch
                            && notes[j].Strength >= NoteFusion.Floor
                            && notes[j].Time > part.Time - .08
                        )
                            return;
                    notes.Add(part);
                }
            }
            for (int i = 4; i <= length - 4; i++)
            {
                int next = (int)Math.Round(curve[i] / 100.0);
                if (next < 0 || next == fret || i - from < 4)
                    continue;
                int stable = 0;
                float before = 0,
                    after = 0;
                for (int j = i; j < Math.Min(i + 6, length); j++)
                {
                    int frame = Start(n) + j;
                    if (Math.Abs(curve[j] - next * 100) < 40)
                        stable++;
                    before += Power(frame, 40 + fret, 0);
                    after += Power(frame, 40 + next, 0);
                }
                if (stable < 4 || after < before * 1.16f)
                    continue;
                Write(i);
                fret = next;
                from = i;
            }
            Write(length);
        }
    }

    // Once the fitted level drops to a fraction of the held level,
    // the delay can sound at a pitch the player has already left.
    // A second excursion there should not send the player's hand back.
    internal static Detection ReleaseTail(Detection n)
    {
        if (
            n.Strength < NoteFusion.Floor
            || n.Duration < .26
            || n.Expression is not { Length: >= 10 } e
            || n.Cents is not { Length: >= 5 } curve
            || !curve.Any(c => Math.Abs((int)c) >= 65)
        )
            return n;
        double dt = n.Duration / (e.Length - 1);
        int highest = 0;
        for (int k = e.Length - 1; k >= 6 && n.Duration - k * dt < .46; k--)
        {
            highest = Math.Max(highest, (int)e[k]);
            if (k == e.Length - 1)
                continue;
            float held = (e[k - 4] + e[k - 3] + e[k - 2]) / 3f;
            if (held < 42 || highest > .34f * held || e[k - 2] < highest * 1.7)
                continue;
            double end = (k - 1) * dt;
            if (end < .18 || end < n.Duration * .56)
                continue;
            double pitch = Position(n, (n.Time + end) * Hz);
            int j = (int)Math.Floor(end / n.Duration * (curve.Length - 1));
            while (j < curve.Length && Math.Abs(curve[j] - pitch) < 52)
                j++;
            if (j == curve.Length)
                continue;
            return TrimAt(n, end);
        }
        return n;
    }

    // Estimate the sub-frame pick time only when this track also contains
    // a clear onset. The original voting clock is safer for soft notes
    // underneath another player. Keep the release at its observed time.
    Detection Align(Detection n)
    {
        int t = Start(n),
            best = t;
        for (int i = t - 2; i <= t + 2; i++)
            if (field.Read(i, n.Pitch, PitchField.Attack) > field.Read(best, n.Pitch, PitchField.Attack))
                best = i;
        float support = field.Read(best, n.Pitch, PitchField.Attack);
        if (support < .76f || signal.Level(best + 1) < .007f * signal.Reference)
            return n;
        double target = best + 4 * (field.Read(best, n.Pitch, PitchField.Offset) - .5);
        double delta = Math.Clamp(target / Hz - n.Time, -.023, .023) * Math.Clamp((support - .76) * 4, 0, .83);
        if (n.Duration - delta < .045)
            return n;
        double time = Math.Max(0, n.Time + delta);
        return n with { Time = time, Duration = n.Time + n.Duration - time };
    }
}
