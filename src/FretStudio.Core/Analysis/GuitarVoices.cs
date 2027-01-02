using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

internal sealed partial class PluckConsensus
{
    // In a sequence of octave double stops a quieter upper string
    // sometimes looks like a distortion harmonic. Never infer it from
    // the lower note alone. Require multiple neighboring octave shapes
    // and a separate attack on that string confirmed by another view.
    void ReviewOctaves(List<Detection> hits, PartEvidence parts, List<Detection> guide, CancellationToken cancel)
    {
        List<(Detection Root, int Count, bool Octave, int Index)> strokes = [];
        for (int j = 0; j < hits.Count; j++)
        {
            var n = hits[j];
            if (n.Strength < NoteFusion.Floor)
                continue;
            if (strokes.Count == 0 || n.Time - strokes[^1].Root.Time > .052)
                strokes.Add((n, 1, false, j));
            else
            {
                var (first, count, _, index) = strokes[^1];
                strokes[^1] = (first, count + 1, count == 1 && Math.Abs(n.Pitch - first.Pitch) == 12, index);
            }
        }
        if (strokes.Count < 5)
            return;
        var basic = new Guide(guide);
        List<Detection> extra = [];
        for (int i = 0; i < strokes.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var (n, count, _, index) = strokes[i];
            if (n.Pitch > 76 || n.Cents != null)
                continue;
            int pairs = 0,
                close = 0,
                single = 0;
            int lowest = 88,
                highest = 40;
            for (int j = Math.Max(0, i - 6); j <= Math.Min(i + 6, strokes.Count - 1); j++)
            {
                var other = strokes[j];
                if (i == j || Math.Abs(other.Root.Time - n.Time) > 4)
                    continue;
                close++;
                if (other.Count == 1)
                    single++;
                if (!other.Octave)
                    continue;
                pairs++;
                lowest = Math.Min(lowest, other.Root.Pitch);
                highest = Math.Max(highest, other.Root.Pitch);
            }
            if (count > 1)
            {
                // Conversely, an isolated octave inside a single-note
                // run may just be overdrive. Keep it in the full variant
                // if neither stereo observation confirms a new string.
                if (single < 7 || single < close - 1 || count > 3)
                    continue;
                int frame = (int)Math.Round(n.Time * Hz);
                if (parts.Peak(frame, n.Pitch, PartHead.Attack) < .91)
                    continue;
                for (int j = index + 1; j < hits.Count && hits[j].Time <= n.Time + .052; j++)
                {
                    var high = hits[j];
                    if (
                        high.Pitch - n.Pitch is not (12 or 19)
                        || high.Strength < NoteFusion.Floor
                        || parts.Stage.Peak(frame, high.Pitch, PartHead.Attack) > .55
                        || parts.Isolated?.Peak(frame, high.Pitch, PartHead.Attack) > .65
                        || parts.Peak(frame, high.Pitch, PartHead.Sound, 3, 9) > .56
                    )
                        continue;
                    hits[j] = high with { Strength = .49 };
                }
                continue;
            }
            if (pairs < 3 || 2 * pairs < close - 1 || lowest == highest)
                continue;
            int pitch = n.Pitch + 12,
                t = (int)Math.Round(n.Time * Hz);
            double attack = primary.Peak(t, pitch, -2, 2),
                context = expert?.Peak(t, pitch, -2, 2) ?? 0;
            double support = parts.Peak(t, pitch, PartHead.Attack);
            double pick = basic.Near(n.Time, pitch);
            if (
                attack > .63 && pick > .38 && (context > .36 || support > .52)
                || support > .8 && mixContour?.Peak(t, pitch, -2, 2) > .84 && attack > .38
            )
                extra.Add(new(n.Time, n.Duration, pitch, .60));
        }
        if (extra.Count == 0)
            return;
        hits.AddRange(extra);
        hits.Sort((a, b) => a.Time != b.Time ? a.Time.CompareTo(b.Time) : a.Pitch.CompareTo(b.Pitch));
    }

    double ReviewAttack(
        Proposal p,
        PartEvidence parts,
        double margin,
        double basic,
        double rise,
        double clarity,
        bool ringing,
        bool mixStroke
    )
    {
        if (mixStroke)
            return margin;
        int t = p.Frame,
            pitch = p.Pitch;
        double attack = parts.Stage.Peak(t, pitch, PartHead.Attack);
        double direct = parts.Isolated?.Peak(t, pitch, PartHead.Attack) ?? attack;
        double sustain = parts.Stage.Peak(t, pitch, PartHead.Sound, 0, 5);
        double full = mixContour?.Peak(t, pitch, -2, 2) ?? p.Mix;
        // Check both directions. Power chords may really use two octaves,
        // while distortion alone can imply a missing fundamental or a
        // second string. Penalize only the unsupported member of the pair.
        double other = Math.Max(
            parts.Stage.Peak(t, pitch - 12, PartHead.Attack),
            parts.Stage.Peak(t, pitch + 12, PartHead.Attack)
        );
        if (other > .86 && !p.Repeated)
        {
            // A stroke one octave away can excite the same partial as a
            // bend that has just returned to its starting pitch. Requiring
            // a new pick here keeps the following release on one string.
            if (
                ringing
                && attack < .64
                && direct < .73
                && parts.Peak(t, pitch, PartHead.Moving, -6, -2) > .71
                && parts.Peak(t, pitch, PartHead.Moving, 2, 6) > .71
            )
                return Math.Min(margin, -.04);
            double confirmation = .33 * attack + .16 * sustain + .18 * p.Mix + .19 * full + .14 * basic;
            if (confirmation < .51 && (basic < .48 || Math.Max(full, p.Mix) < .44))
                return Math.Min(margin, -.02);
            if (confirmation < .68)
                margin -= (.68 - confirmation) * .60;
        }
        // A faint string need not dominate the accompaniment. Look for the
        // same attack and ensuing sustain, independent of absolute volume.
        double joint =
            .36 * attack
            + .09 * direct
            + .12 * sustain
            + .12 * Math.Max(p.Shape, p.Isolated)
            + .13 * p.Mix
            + .12 * p.Attack
            + .06 * basic;
        if (!p.Repeated)
        {
            margin += Math.Clamp((joint - .755) * .18, -.028, .012);
            if (attack < .42 && direct < .43 && basic < .38 && p.Mix < .81)
                margin -= .045;
            if (ringing && attack < .70 && rise < 3 && basic < .62)
                margin -= .093;
        }
        if (attack < .72 || sustain < .62 || ringing && !p.Repeated)
            return margin;
        var (lead, rhythm) = parts.Voices(t, pitch);
        bool phrase = lead > rhythm + .18 && lead > .62;
        if (phrase && basic < .36 && p.InGuitar < .54 && p.Context < .65)
            return margin;
        double threshold = phrase ? .715 + .05 * (1 - clarity) : .91;
        if (p.Mix > .92 && p.Shape > .87 && p.Body > .75 && basic > .52)
            threshold -= .024;
        if (!phrase)
        {
            if (clarity > .64 && p.Mix > .72 && full > .75 && p.Shape > .67 && basic > .38 && rhythm > .7)
                threshold = .78;
            else if (p.Mix < .64 || rise < 1.5 || p.Context < .62 || p.Shape < .7)
                return margin;
        }
        return Math.Max(margin, joint - threshold);
    }

    static int Hold(PartEvidence parts, int t, int pitch, int length)
    {
        double motion = parts.Peak(t, pitch, PartHead.Moving, 1, Math.Max(9, length));
        int stop = t + length;
        if (motion < .54 && parts.Peak(t, pitch, PartHead.Attack) < .75)
            return length;
        int last = t;
        for (int i = t + 1; i < Math.Min(t + NotePath.InitialFrames, parts.Stage.Frames); i++)
        {
            double on = parts.Read(i, pitch, PartHead.Sound);
            if (on >= .65)
                last = i;
            else if (i - last >= (motion > .54 ? 8 : 4))
                break;
        }
        if (last >= stop && (motion > .54 || length < 10))
            length = last - t + 1;
        return length;
    }

    // Velocities are normalized for solo practice. Restore the relative
    // levels of the two parts only when playing together.
    static (double Lead, double Rhythm) BalanceLevels(float main, float backing)
    {
        double a = Math.Pow(main, .84);
        double b = Math.Pow(backing, .84);
        double combined = Math.Max(1e-12, Math.Sqrt(a * a + b * b));
        return (Math.Clamp(a / combined, .12, 1), Math.Clamp(b / combined, .12, 1));
    }

    static GuitarPair FitVoices(GuitarPair pair, CancellationToken cancel)
    {
        float Fit(GuitarVoice voice)
        {
            var clip = voice.Audio;
            var spectrum = new PartialSpectrum(clip, cancel);
            if (voice.Notes is List<Detection> notes && notes.Any(n => n.Harmonics == null && n.Velocity > 1))
                HarmonicFit.Apply(notes, spectrum, cancel, clip.SharedPicks);
            clip.Review = new PerformanceReview(spectrum, cancel) { Shared = clip.SharedPicks };
            clip.SharedPicks = null;
            return spectrum.Reference;
        }

        var gain = BalanceLevels(Fit(pair.Lead), Fit(pair.Rhythm));
        return new(pair.Lead with { EnsembleGain = gain.Lead }, pair.Rhythm with { EnsembleGain = gain.Rhythm });
    }

    GuitarPair? SplitVoices(
        List<Detection> hits,
        GuitarPreview originalAudio,
        GuitarStems audio,
        PartEvidence parts,
        PartSeparator separator,
        BendTracker tracker,
        CancellationToken cancel,
        HarmonyLine? harmony
    )
    {
        parts.Pan?.Learn(hits, parts);
        var image = parts.Pan != null ? new PickDirection(hits, parts) : null;
        var lead = separator.Split(originalAudio, parts, cancel, image, harmony);
        image?.Resolve();
        var rhythm = originalAudio.Difference(lead);
        var checks = parts.Check?.Invoke(lead, rhythm, cancel);
        var main = new StringTrace(lead, cancel);
        var backing = new StringTrace(rhythm, cancel);
        List<Detection> line = [],
            chords = [];
        foreach (var note in hits)
        {
            if (note.Strength < NoteFusion.Floor)
                continue;
            cancel.ThrowIfCancellationRequested();
            int t = (int)Math.Round(note.Time * Hz),
                pitch = note.Pitch;
            var (a, b) = parts.Voices(t, pitch);
            double l = main.Attack(t, pitch).Peak,
                r = backing.Attack(t, pitch).Peak;
            double level = 0;
            for (int i = 2; i <= 7; i++)
            {
                int shift = note.Cents is { } c ? c[Math.Min(c.Length - 1, i)] : 0;
                level += Math.Clamp(main.Level(t + i, pitch, shift) - backing.Level(t + i, pitch, shift), -22, 22);
            }
            double pan = Math.Clamp((l - r + level / 3) / 45, -1, 1);
            double delta = (a - b) + .48 * pan;
            if (checks != null)
            {
                double confidence(PluckMap v) => v.Peak(t, pitch, -2, 2) + .66 * v.Peak(t, pitch, 1, 5, Ring);
                delta += .31 * (confidence(checks.Lead) - confidence(checks.Rhythm));
            }
            // A loud neighbouring part can mask the direction of a much
            // quieter string. Do not switch a confident chord on pan alone.
            double placement = parts.Pan?.Location(t, pitch) ?? 0;
            double fine = image?.At(t, pitch) ?? 0;
            placement += fine * 1.93 * (1 - Math.Abs(placement)) * Math.Clamp((Math.Abs(fine) - .11) * 4.3, 0, 1);
            double contrary = parts.Stage.Peak(t, pitch, placement > 0 ? PartHead.Lead : PartHead.Rhythm);
            delta += placement * Math.Clamp(contrary * 3.3 + .34, .45, 1.39);
            if (checks != null && note.Cents == null)
            {
                double attack = parts.Stage.Peak(t, pitch, PartHead.Attack);
                double sound = parts.Peak(t, pitch, PartHead.Sound, 1, 5);
                double actual = (delta >= 0 ? checks.Lead : checks.Rhythm).Peak(t, pitch, 1, 5, Ring);
                double clean = mixContour?.Peak(t, pitch, -2, 2) ?? 0;
                if (
                    attack < .57 && sound < .65 && clean < .72
                    || attack < .74 && sound < .72 && actual < .84 && clean < .94 && Math.Abs(placement) < .65
                )
                    continue;
                // A repeated lead figure can look like accompaniment in a
                // short window. If it is audible on only one separated
                // guitar, trust the actual pick and sustain over the role.
                if (clean > .72 && attack > .76 && Math.Abs(pan) > .19)
                {
                    bool left = pan > 0;
                    var near = left ? checks.Lead : checks.Rhythm;
                    var far = left ? checks.Rhythm : checks.Lead;
                    if (
                        near.Peak(t, pitch, -2, 2) > .90
                        && near.Peak(t, pitch, 1, 5, Ring) > .82
                        && far.Peak(t, pitch, -2, 2) < .33
                        && far.Peak(t, pitch, 1, 5, Ring) < .55
                    )
                        delta = pan;
                }
            }
            if (parts.Support is { } support && note.Cents == null)
            {
                double Confidence(PartHead pick, PartHead ring, GuitarPart part) =>
                    .55 * support.Peak(t, pitch, pick)
                    + .25 * support.Likelihood(t, pitch, part)
                    + .2 * support.Peak(t, pitch, ring, 1, 5);
                var votes =
                    Confidence(PartHead.Lead, PartHead.LeadSound, GuitarPart.Lead)
                    - Confidence(PartHead.Rhythm, PartHead.RhythmSound, GuitarPart.Rhythm);
                delta += .8 * (votes - .72 * (a - b));
            }
            bool both =
                Math.Min(a, b) > .75
                && Math.Abs(pan) < .48
                && main.Attack(t, pitch).Rise > 4
                && backing.Attack(t, pitch).Rise > 4;
            int player = parts.Pan?.Player(t, pitch) ?? 0;
            if (player != 0)
            {
                delta = player;
                both = false;
            }
            if (delta >= 0 || both)
                line.Add(note);
            if (delta < 0 || both)
                chords.Add(note);
        }
        if (checks != null)
        {
            VoiceAttacks.Recover(line, chords, checks, parts, main, backing, mixContour, cancel);
            VoiceAttacks.CheckOvertones(chords, line, hits, parts.Stage, checks.Rhythm, mixContour);
        }
        if (line.Count < 3 || chords.Count < 3)
        {
            if (separator.Harmony == null)
                return null;
            separator.Harmony.Assign(line, chords, parts, cancel);
        }
        void Refine(List<Detection> voice, StringTrace trace, PartHead sounding, PluckMap? check)
        {
            var next = Enumerable.Repeat(int.MaxValue, Pitches).ToArray();
            for (int i = voice.Count - 1; i >= 0; i--)
            {
                cancel.ThrowIfCancellationRequested();
                var n = voice[i];
                int pitch = n.Pitch,
                    k = pitch - 40,
                    t = (int)Math.Round(n.Time * Hz);
                int start = (int)Math.Round(n.Duration * Hz);
                int end = Math.Min(Math.Min(t + NotePath.InitialFrames, parts.Stage.Frames), next[k]);
                int last = t;
                for (int j = t + 1; j < end; j++)
                    if (parts.Read(j, pitch, sounding) > .55)
                        last = j;
                    else if (j - last > 5)
                        break;
                int duration = start;
                if (last - t >= 4 && parts.Peak(t, pitch, sounding, 1, 5) > .65)
                    duration = last - t + 1;
                short[]? curve = n.Cents;
                var technique = check != null && check.Peak(t, pitch, -2, 2) > .72 ? check : contour;
                if (
                    sounding == PartHead.LeadSound
                    && (
                        n.Cents?.Any(c => Math.Abs((int)c) >= 60) == true
                        || parts.Peak(t, pitch, PartHead.Moving, 1, Math.Min(36, start)) > .68
                    )
                )
                {
                    if (i + 1 < voice.Count && voice[i + 1].Time > n.Time + .14)
                        end = Math.Min(end, (int)Math.Round(voice[i + 1].Time * Hz));
                    duration = tracker.Sustain(trace, t, pitch, Math.Max(duration, start), end, technique, contour);
                }
                duration = Math.Min(Math.Max(3, duration), Math.Max(3, end - t));
                if (duration != start || technique == check && check != null)
                    curve = PitchCurve.Decode(trace, t, pitch, duration, n.Cents != null, technique);
                if (sounding == PartHead.LeadSound || n.Cents != null)
                    curve = tracker.Follow(trace, t, pitch, duration, technique, curve);
                if (sounding == PartHead.LeadSound)
                    curve = BendTracker.Vibrato(trace, t, pitch, duration, curve);
                // Do not copy a solo's bend to an adjacent chord tone
                // when the two instruments play a unison.
                if (sounding == PartHead.RhythmSound && curve != null)
                {
                    double own = check?.Peak(t, pitch, 1, duration - 1, PluckMap.Bend) ?? 0;
                    if (
                        own < .75
                        && (
                            parts.Peak(t, pitch, PartHead.LeadSound, 1, duration - 1) > .57
                            || check != null && curve.Any(c => c is >= 65 or <= -65)
                        )
                    )
                        curve = null;
                }
                voice[i] = n with { Duration = duration / (double)Hz, Cents = curve };
                next[k] = t;
            }
            GuitarDynamics.Apply(voice, trace, audio, true, cancel);
        }
        Refine(line, main, PartHead.LeadSound, checks?.Lead);
        Refine(chords, backing, PartHead.RhythmSound, checks?.Rhythm);
        RemoveSharedBends(line, chords);
        if (checks != null)
            VoiceAttacks.Restore(hits, line, chords, parts, checks, mixContour, main, backing, cancel);
        double leadWeight = .7,
            rhythmWeight = .7;
        if (parts.Track != null)
        {
            var soloSpectrum = new PartialSpectrum(lead, cancel);
            var backingSpectrum = new PartialSpectrum(rhythm, cancel);
            (leadWeight, rhythmWeight) = BalanceLevels(soloSpectrum.Reference, backingSpectrum.Reference);
            var fixedPositions = separator.Direction is { HasFocus: true } direction ? direction : null;
            StringReview.Apply(
                line,
                lead,
                GuitarPart.Lead,
                parts,
                false,
                cancel,
                soloSpectrum,
                backingSpectrum,
                originalPicks: primary,
                accompaniment: chords,
                total: originalAudio,
                checks: checks,
                direction: fixedPositions
            );
            StringReview.Apply(
                chords,
                rhythm,
                GuitarPart.Rhythm,
                parts,
                false,
                cancel,
                backingSpectrum,
                soloSpectrum,
                melody: line,
                originalPicks: primary,
                direction: fixedPositions
            );
        }
        separator.Harmony?.Assign(line, chords, parts, cancel);
        separator.Solo?.Assign(line, parts, cancel);
        parts.Pan?.KeepPartner(hits, line, chords, parts, cancel);
        if (parts.Track != null)
            StringReview.LeadRepicks(line, parts, cancel);
        return new(new(lead, line, leadWeight), new(rhythm, chords, rhythmWeight));
    }

    // A centered unison can leak the same bend into both re-analyses.
    // Compare the actual trajectories, allowing independent or opposing
    // bends when the two strings move differently.
    static void RemoveSharedBends(List<Detection> line, List<Detection> chords)
    {
        int first = 0;
        for (int i = 0; i < chords.Count; i++)
        {
            var n = chords[i];
            if (n.Cents is not { } curve)
                continue;
            while (first < line.Count && line[first].Time < n.Time - .06)
                first++;
            for (int j = first; j < line.Count && line[j].Time <= n.Time + .06; j++)
            {
                var lead = line[j];
                if (lead.Pitch != n.Pitch || lead.Cents is not { } other)
                    continue;
                int offset = (int)Math.Round((n.Time - lead.Time) * Hz);
                int count = 0,
                    matches = 0;
                for (int t = 0; t < curve.Length; t++)
                {
                    if (Math.Abs((int)curve[t]) < 50)
                        continue;
                    count++;
                    if ((uint)(t + offset) < other.Length && Math.Abs(curve[t] - other[t + offset]) <= 30)
                        matches++;
                }
                if (matches >= 3 && 5 * matches >= 4 * count)
                    chords[i] = n with { Cents = null };
            }
        }
    }
}
