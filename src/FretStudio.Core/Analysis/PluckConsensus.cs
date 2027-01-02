using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

/// <summary>Match independent attack estimates at the same time and pitch.
/// The pickup model favors quiet notes. The context pass saw louder competing
/// instruments in training. The technique model traces movement after the attack.</summary>
internal sealed partial class PluckConsensus
{
    readonly PluckMap primary;
    readonly PluckMap? expert,
        broad,
        expertBroad,
        spatial,
        original;
    readonly bool solo;
    readonly PluckMap? contour,
        direct,
        wide,
        mixContour;

    readonly record struct Proposal(
        int Frame,
        int Pitch,
        double Score,
        double Attack,
        double Body,
        double InGuitar,
        double Context,
        double Mix,
        double Bend,
        double Shape,
        double Isolated
    )
    {
        internal double Time => Frame / (double)Hz;
        internal bool Repeated { get; init; }
        internal bool LostInStem { get; init; }
        internal bool StereoOnly { get; init; }
    }

    internal PluckConsensus(
        Dictionary<PitchView, PluckMap> attacks,
        Dictionary<PitchView, PluckMap>? context,
        bool solo,
        Dictionary<PitchView, PluckMap>? technique = null
    )
    {
        this.solo = solo;
        var main = solo ? PitchView.Original : PitchView.Combined;
        primary = attacks[main];
        contour = technique?.GetValueOrDefault(main);
        direct = technique?.GetValueOrDefault(PitchView.Center);
        wide = technique?.GetValueOrDefault(PitchView.Instruments);
        mixContour = technique?.GetValueOrDefault(PitchView.Original);
        expert = context?.GetValueOrDefault(main);
        broad = attacks.GetValueOrDefault(PitchView.Instruments);
        expertBroad = context?.GetValueOrDefault(PitchView.Instruments);
        spatial = attacks.GetValueOrDefault(PitchView.Side);
        original = context?.GetValueOrDefault(PitchView.Original);
    }

    static double Vote(double a, double b) => Math.Max(.66 * a + .34 * b, .83 * a + .11 * b);

    double AttackAt(int t, int pitch)
    {
        double a = primary.Read(t, pitch);
        if (expert == null)
            return a;
        double joint = Vote(a, expert.Read(t, pitch));
        if (broad != null && expertBroad != null)
            joint = Math.Max(joint, .95 * Vote(broad.Read(t, pitch), expertBroad.Read(t, pitch)));
        double other = Math.Max(spatial?.Read(t, pitch) ?? 0, wide?.Read(t, pitch) ?? 0);
        return Math.Max(joint, .90 * other);
    }

    double BodyAt(int t, int p, int from, int to, int head)
    {
        double read(PluckMap? source) => source?.Peak(t, p, from, to, head) ?? 0;
        return Math.Max(
            Math.Max(read(primary), read(expert)),
            Math.Max(read(spatial), Math.Max(read(broad), read(expertBroad)))
        );
    }

    List<Proposal> Locate(CancellationToken cancel, PartEvidence? parts)
    {
        List<Proposal> notes = [];
        var pulse = new double[primary.Frames];
        for (int p = 40; p <= 88; p++)
        {
            cancel.ThrowIfCancellationRequested();
            for (int i = 0; i < pulse.Length; i++)
            {
                double level = AttackAt(i, p);
                if (parts != null && !solo && level < .62)
                    level = Math.Max(level, .58 * parts.Stage.Read(i, p, PartHead.Attack));
                pulse[i] = level;
            }
            for (int i = 0; i < pulse.Length; i++)
            {
                double q = pulse[i];
                // A short separation dropout can erase an entire stroke.
                // A peak on the mix is only a *candidate* until three
                // neighboring strokes on the separated part verify it.
                bool dropout = q < .38;
                if (
                    dropout
                    && (
                        solo
                        || original == null
                        || mixContour == null
                        || original.Read(i, p) < .92
                        || mixContour.Peak(i, p, -1, 1) < .92
                    )
                )
                    continue;
                bool peak = true;
                for (int j = 1; j <= 3; j++)
                    if (dropout)
                    {
                        float v = original!.Read(i, p);
                        if (
                            original.Read(i - j, p) >= v
                            || original.Read(i + j, p) > v
                            || i >= j && pulse[i - j] >= .38
                            || i + j < pulse.Length && pulse[i + j] >= .38
                        )
                            peak = false;
                    }
                    else if (i >= j && pulse[i - j] >= q || i + j < pulse.Length && pulse[i + j] > q)
                        peak = false;
                if (!peak)
                    continue;
                double pick(PluckMap? source) => source?.Peak(i, p, -2, 2) ?? 0;
                double focus = pick(primary),
                    confirm = pick(expert);
                double a = expert != null ? Vote(focus, confirm) : focus;
                double b = Vote(pick(broad), pick(expertBroad)),
                    side = pick(spatial),
                    mix = pick(original);
                double confidence =
                    solo || broad == null
                        ? a
                        : Math.Max(
                            .78 * a + .22 * Math.Max(b, side),
                            Math.Max(
                                .75 * b + .25 * Math.Max(mix, Math.Max(a, side)),
                                .58 * side + .42 * Math.Max(mix, Math.Max(a, b))
                            )
                        );
                if (!solo && expert != null)
                    confidence = Math.Max(confidence, .90 * focus + .10 * Math.Max(confirm, mix));
                double body = BodyAt(i, p, 0, 4, Ring);
                double bend = BodyAt(i, p, 1, 8, Bend);
                double shape = Math.Max(pick(contour), pick(wide)),
                    isolated = pick(direct);
                notes.Add(
                    new(
                        i,
                        p,
                        confidence - .3 * Math.Max(0, .65 - body),
                        q,
                        body,
                        a,
                        confirm,
                        mix,
                        bend,
                        shape,
                        isolated
                    )
                    {
                        LostInStem = dropout,
                        // A new stereo vote must not hide a dropout in
                        // the original pick train used by MarkRuns.
                        StereoOnly =
                            parts != null && !solo && !dropout && q <= .58 && mix > .92 && AttackAt(i, p) < .38,
                    }
                );
            }
        }
        notes.Sort((a, b) => a.Frame != b.Frame ? a.Frame.CompareTo(b.Frame) : a.Pitch.CompareTo(b.Pitch));
        // A run of repeated downstrokes may keep the level nearly constant.
        // Find its intervals independently for each pitch. A single echo
        // or the moving peak of a bend should not qualify as a pick train.
        MarkRuns(notes, false);
        if (mixContour != null && original != null && !solo)
            MarkRuns(notes, true);
        notes.RemoveAll(n => n.LostInStem && !n.Repeated);
        return notes;
    }

    void MarkRuns(List<Proposal> notes, bool bridge)
    {
        static int Strong(Proposal p) => p.Score >= .87 && p.Body >= .73 ? 1 : 0;
        var previous = Enumerable.Repeat(-1, Pitches).ToArray();
        var earlier = (int[])previous.Clone();
        var run = (int[])previous.Clone();
        for (int i = 0; i < notes.Count; i++)
        {
            var p = notes[i];
            if (
                Strong(p) == 0
                && (
                    !bridge
                    || !(p.LostInStem || p.StereoOnly)
                        && !(
                            p.Score > .74
                            && p.Body > .63
                            && p.Mix > .93
                            && mixContour?.Peak(p.Frame, p.Pitch, -1, 1) > .9
                        )
                )
            )
                continue;
            int k = p.Pitch - 40,
                j = previous[k],
                h = earlier[k];
            if (h >= 0)
            {
                int a = notes[j].Frame - notes[h].Frame,
                    b = p.Frame - notes[j].Frame;
                if (
                    a >= 5
                    && a <= 32
                    && b >= 5
                    && Math.Abs(a - b) <= Math.Max(1, a * .13)
                    && run[k] >= 0
                    && Math.Abs(notes[h].Frame - notes[run[k]].Frame - a) <= Math.Max(1, a * .13)
                    && Strong(notes[run[k]]) + Strong(notes[h]) + Strong(notes[j]) + Strong(p) >= 3
                )
                {
                    notes[run[k]] = notes[run[k]] with { Repeated = true };
                    notes[h] = notes[h] with { Repeated = true };
                    notes[j] = notes[j] with { Repeated = true };
                    notes[i] = p with { Repeated = true };
                }
            }
            run[k] = h;
            earlier[k] = j;
            previous[k] = i;
        }
    }

    PluckMap? SelectCurve(Proposal n)
    {
        var source = contour;
        double strength = 0;
        void Consider(PluckMap? map, double weight)
        {
            if (map == null)
                return;
            double score =
                weight * (map.Peak(n.Frame, n.Pitch, -1, 1) + .44 * map.Peak(n.Frame, n.Pitch, 1, 5, Ring));
            if (score > strength)
            {
                strength = score;
                source = map;
            }
        }
        Consider(contour, 1);
        Consider(direct, 1.01);
        Consider(wide, .98);
        if (n.Mix > .87)
            Consider(mixContour, .93);
        return source;
    }

    int Sustain(Proposal n, PluckMap? shape)
    {
        int start = n.Frame,
            pitch = n.Pitch;
        int last = start,
            quiet = 0;
        bool bending = shape?.Peak(start, pitch, 1, 12, Bend) > .71;
        for (int i = start + 1; i < Math.Min(start + NotePath.InitialFrames, primary.Frames); i++)
        {
            double active = Math.Max(primary.Read(i, pitch, Ring), expert?.Read(i, pitch, Ring) ?? 0);
            if (broad != null && n.InGuitar < .8)
                active = Math.Max(active, Math.Max(broad.Read(i, pitch, Ring), spatial?.Read(i, pitch, Ring) ?? 0));
            if (shape != null)
            {
                double movement = shape.Read(i, pitch, Ring);
                active = bending ? Math.Max(active, movement) : .55 * active + .45 * movement;
            }
            if (active >= .52)
            {
                last = i;
                quiet = 0;
            }
            else if (++quiet >= (bending ? 10 : 4))
                break;
        }
        return Math.Max(4, last - start + 1);
    }

    // A continuously ringing string can produce a fresh network peak when
    // another string or a cymbal sounds. Count it again only if the energy
    // rises, decays first, or the models agree on a distinct second attack.
    bool Continues(Proposal p, Detection prev, double support, double rise, double dip, double basic)
    {
        double gap = p.Time - prev.Time;
        if (gap < .076)
            return true;
        if (gap > prev.Duration + .08 || p.Repeated && support > .033 && p.Score > .91)
            return false;
        double sounding = BodyAt(p.Frame, p.Pitch, -4, -2, Ring);
        if (sounding < .43 && gap > .12)
            return false;
        if (
            contour != null
            && sounding > .87
            && p.Shape < .55
            && p.Context < .63
            && !p.Repeated
            && basic < .65
            && gap < .58
        )
            return true;
        if (rise > 3.5 || dip > 6.5)
            return false;
        if (support > .046 && p.Score > .74 && (p.InGuitar > .58 || p.Mix > .54))
            return false;
        if (p.Attack > .972 && basic > .64 && dip > 1.5)
            return false;
        return sounding > .72 || gap < .24 || rise < 1;
    }

    // In quick mode the attack head is used only to check interruptions
    // in background effects. Do not count it as an extra vote everywhere.
    internal PluckMap? BackgroundAttack { private get; init; }
    internal PluckMap? BackgroundSide { private get; init; }

    internal NonGuitarRegions Background(GuitarStems audio, CancellationToken cancel, PluckConsensus? mix = null) =>
        NonGuitarRegions.Find(
            audio,
            primary,
            contour,
            expert,
            !solo,
            cancel,
            solo ? BackgroundAttack : mix?.primary ?? original,
            mix?.contour ?? mixContour,
            BackgroundSide
        );

    internal AnalysisResult Decode(
        GuitarStems audio,
        bool stereo,
        bool accelerated,
        List<Detection> guide,
        List<Detection> rescue,
        CancellationToken cancel,
        PartEvidence? parts = null,
        IProgress<int>? progress = null,
        NonGuitarRegions? exclusions = null
    )
    {
        var quiet = exclusions ?? Background(audio, cancel);
        if (quiet.CoversRecording)
            throw new InvalidDataException("检测到持续的背景声，未确认吉他拨弦。请换一段吉他演奏更清晰的录音。");
        var proposals = Locate(cancel, parts);
        if (!quiet.Empty)
        {
            proposals.RemoveAll(p => quiet.Rejects(p.Time));
            quiet.Filter(guide);
            quiet.Filter(rescue);
        }
        var bends = parts == null ? null : new BendTracker(parts);
        var pulse = Pulse.Find(proposals, cancel);
        var basic = new Guide(guide);
        var guitar = solo ? null : new Presence(audio, guide, cancel);
        var recovered = new Guide(rescue);
        var source = solo ? PitchView.Original : PitchView.Combined;
        var trace = new StringTrace(audio, source, cancel);
        var echoes = new EchoMap(audio, source, cancel);
        progress?.Report(93);
        var last = Enumerable.Repeat(-1, Pitches).ToArray();
        List<Detection> hits = [],
            extras = [];
        int held = 0;
        var high = proposals
            .Where(p => p.Score > .75)
            .Select(p => trace.Level(p.Frame + 2, p.Pitch))
            .Order()
            .ToArray();
        double level = high.Length > 0 ? high[(int)(.8 * high.Length)] : -30;
        foreach (var p in proposals)
        {
            if (
                p.Score < .56
                && !p.LostInStem
                && (solo || parts == null || parts.Stage.Peak(p.Frame, p.Pitch, PartHead.Attack) < .76)
            )
                continue;
            cancel.ThrowIfCancellationRequested();
            int key = p.Pitch - 40;
            var (rise, dip, peak) = trace.Attack(p.Frame, p.Pitch);
            double bp = basic.Near(p);
            bool ringing = last[key] >= 0 && p.Time - hits[last[key]].Time < hits[last[key]].Duration + .075;
            Detection? octave = key >= 12 && last[key - 12] >= 0 ? hits[last[key - 12]] : null;
            var (margin, support, mixStroke) = RateAttack(p, pulse, trace, rise, peak - level, bp, ringing, octave);
            if (parts != null && !solo)
                margin = ReviewAttack(p, parts, margin, bp, rise, pulse.Clarity, ringing, mixStroke);
            if (margin < -.11 || (pulse.Clarity < .65 && guitar?.Nearby(p.Time) == false))
                continue;
            bool strong = margin >= 0;
            var shapeMap = p.LostInStem ? mixContour : SelectCurve(p);
            int length = Sustain(p, shapeMap);
            if (parts != null)
            {
                length = Hold(parts, p.Frame, p.Pitch, length);
                if (strong && parts.Peak(p.Frame, p.Pitch, PartHead.Lead) > .66)
                    length = bends!.Sustain(trace, p.Frame, p.Pitch, length, primary.Frames, shapeMap, mixContour);
            }
            if (strong && last[key] >= 0)
            {
                int i = last[key];
                var prev = hits[i];
                double lag = echoes.Delay(p.Time);
                bool echo =
                    lag > 0
                    && Math.Abs(p.Time - prev.Time - lag) < .026
                    && !p.Repeated
                    && rise < 4
                    && p.Score < .97;
                if (echo || !mixStroke && Continues(p, prev, support, rise, dip, bp))
                {
                    double duration = Math.Min(
                        5,
                        Math.Max(prev.Duration, p.Time - prev.Time + length / (double)Hz)
                    );
                    if (duration > prev.Duration)
                    {
                        int first = (int)Math.Round(prev.Time * Hz);
                        int count = (int)Math.Round(duration * Hz);
                        var heldCurve = PitchCurve.Decode(
                            trace,
                            first,
                            prev.Pitch,
                            count,
                            prev.Cents != null,
                            shapeMap
                        );
                        if (bends != null)
                            heldCurve = bends.Follow(trace, first, prev.Pitch, count, shapeMap, heldCurve);
                        hits[i] = prev with { Duration = duration, Cents = heldCurve };
                    }
                    held++;
                    continue;
                }
            }
            if (strong && support < .04 && IsBend(p, hits, last, bp, rise, parts == null ? 2 : 4))
            {
                held++;
                continue;
            }
            short[]? curve =
                strong && length >= 6
                    ? PitchCurve.Decode(trace, p.Frame, p.Pitch, length, p.Bend > .82, shapeMap)
                    : null;
            if (strong && bends != null)
                curve = bends.Follow(trace, p.Frame, p.Pitch, length, shapeMap, curve);
            double strength = strong
                ? Math.Clamp(NoteFusion.Floor + .047 + 1.90 * margin, .56, 1)
                : .42 + (margin + .11) * .64;
            var d = new Detection(p.Time, length / (double)Hz, p.Pitch, strength)
            {
                Cents = curve,
                Repeated = p.Repeated,
            };
            if (strong)
            {
                if (last[key] >= 0)
                {
                    int j = last[key];
                    var old = hits[j];
                    if (old.Time + old.Duration > d.Time)
                        hits[j] = old with { Duration = d.Time - old.Time, Cents = Trim(old, d.Time - old.Time) };
                }
                last[key] = hits.Count;
                if (!solo && recovered.Near(p) >= NoteFusion.Floor)
                    extras.Add(d);
            }
            hits.Add(d);
        }
        for (int i = 0; i < hits.Count; i++)
        {
            var note = hits[i];
            if (
                note.Strength < NoteFusion.Floor
                || note.Cents != null
                || note.Duration < .5
                || echoes.Delay(note.Time) == 0
            )
                continue;
            int length = (int)Math.Round(note.Duration * Hz);
            int released = trace.Release((int)Math.Round(note.Time * Hz), note.Pitch, length);
            if (released < length)
                hits[i] = note with { Duration = released / (double)Hz };
        }
        quiet.Filter(hits);
        bool parallel =
            stereo && !solo && parts is { Pan: { } pan, Track: not null } && pan.FindIntervals(hits, parts, cancel);
        // For a nearly centered recording keep the original mono rules
        // unless many distinct pairs agree on both players' locations.
        if (!parallel && !audio.HasInstrumentWidth && parts?.Pan != null)
            parts = parts with { Pan = null };
        bool duet =
            parallel || parts?.Overlaps(hits, audio.DryInstrument || solo && !audio.HasInstrumentWidth) == true;
        // A clip cut out of a harmonised solo can contain two guitars
        // without a single independently classified "lead" entrance.
        // Probe the unsplit stereo guitar only after enough simultaneous
        // attacks. Dry recordings keep the stricter overlap test.
        HarmonyLine? harmony = null;
        if (
            !duet
            && !solo
            && stereo
            && !audio.DryInstrument
            && audio.HasInstrumentWidth
            && parts is { Track: not null, Isolated: not null }
        )
            duet = PartSeparator.Overdub(audio.Preview, parts, hits, cancel, out harmony);
        if (parts != null && !duet)
            ReviewOctaves(hits, parts, guide, cancel);
        quiet.RestorePicks(hits, cancel);
        quiet.Filter(hits);
        var strongNotes = hits.Where(n => n.Strength >= NoteFusion.Floor).ToArray();
        if (strongNotes.Length == 0)
            throw new InvalidDataException("没有找到可信的吉他拨弦。请尝试其他识谱模式或换一段录音。");
        int bpm = Transcriber.EstimateTempo(strongNotes);
        if (pulse.Clarity > .84)
            bpm = (int)Math.Round(pulse.Frequency * 30);
        // Preserve the isolated reference. Admitting a new note does not
        // grant permission to mix in the keyboard or effects track.
        if (!solo)
            audio.Blend(
                rescue,
                cancel,
                stereo && duet,
                duet ? parts : null,
                !duet && parts != null && contour != null
                    ? mask => EffectBlend.Sustain(mask, strongNotes, primary, contour, broad)
                    : null
            );
        GuitarPair? pair = null;
        PartSeparator? separator = null;
        GuitarPreview? preview = solo ? null : audio.Preview;
        if (preview != null)
        {
            quiet.RestorePartials(audio, strongNotes, cancel);
            quiet.Suppress(preview);
        }
        if (parts != null && duet)
        {
            var sourceAudio = audio.Preview;
            if (solo)
            {
                sourceAudio = new GuitarPreview();
                foreach (var chunk in audio.Original)
                    sourceAudio.Append(chunk, chunk);
                quiet.Suppress(sourceAudio);
                preview = sourceAudio;
            }
            // Everything after blending reads the preview and the onset
            // maps. Release three intermediate PCM tracks before allocating
            // the additional guitar (up to 50 MiB per mono track).
            audio.Side.Clear();
            audio.Original.Clear();
            audio.Effects.Clear();
            progress?.Report(94);
            separator = new PartSeparator();
            pair = SplitVoices(hits, sourceAudio, audio, parts, separator, bends!, cancel, harmony);
            if (pair != null)
            {
                preview = sourceAudio;
                strongNotes = hits.Where(n => n.Strength >= NoteFusion.Floor).ToArray();
                bpm = pair.ResolvePulse(bpm);
            }
        }
        GuitarDynamics.Apply(hits, trace, audio, solo, cancel);
        if (parts != null)
        {
            var clip = preview;
            if (clip == null)
            {
                clip = new GuitarPreview();
                foreach (var chunk in audio.Original)
                    clip.Append(chunk, chunk);
            }
            StringReview.Apply(
                hits,
                clip,
                GuitarPart.Mix,
                parts,
                solo,
                cancel,
                pair: pair,
                sources: new StringReview.ReleaseMaps(primary, expert, contour, echoes, quiet),
                recording: audio
            );
            if (pair != null)
                separator!.Harmony?.Combine(hits, pair, cancel);
            strongNotes = hits.Where(n => n.Strength >= NoteFusion.Floor).ToArray();
        }
        if (pair != null && parts?.Track != null)
        {
            // Keep the broad masks for weak picks, bends and fingering.
            // Remove common leakage only for listening and the final tone
            // fit. The separator never sees the resulting tab or its notes.
            separator!.Refine(cancel);
            if (pair.Lead.Notes is List<Detection> melody)
                Legato.Join(melody, pair.Lead.Audio, cancel, new Legato.Arrangement(hits, pair.Rhythm.Notes));
            pair = FitVoices(pair, cancel);
            // Compare levels only after fitting the actual stems. Before
            // this point both voices may still carry the mix velocity.
            if (pair.Lead.Notes is List<Detection> first && pair.Rhythm.Notes is List<Detection> second)
                parts.Pan?.RemoveEchoes(first, second, cancel);
            if (pair.Lead.Notes is List<Detection> revised)
                StringReview.RejectBleed(revised, pair.Rhythm.Notes, parts, cancel);
            pair = VoiceOctaves.Resolve(hits, pair, cancel);
            pair = VoiceEntries.Resolve(hits, pair, cancel);
            StringReview.PreserveLead(hits, pair.Lead.Notes, cancel);
            strongNotes = hits.Where(n => n.Strength >= NoteFusion.Floor).ToArray();
        }
        if (!quiet.Empty)
        {
            // Voice recovery and the second stereo pass have independent
            // maps. They must not restore a rejected attack or FFT tail.
            if (pair != null)
            {
                quiet.Suppress(pair.Lead.Audio);
                var melody = pair.Lead.Notes.ToList();
                var chords = pair.Rhythm.Notes.ToList();
                quiet.Filter(melody);
                quiet.Filter(chords);
                pair =
                    melody.Count == 0 || chords.Count == 0
                        ? null
                        : new(pair.Lead with { Notes = melody }, pair.Rhythm with { Notes = chords });
            }
            quiet.Filter(hits);
            quiet.Filter(extras);
            strongNotes = hits.Where(n => n.Strength >= NoteFusion.Floor).ToArray();
            if (strongNotes.Length == 0)
                throw new InvalidDataException("没有找到可信的吉他拨弦。请尝试其他识谱模式或换一段录音。");
        }
        // Retain all moving overtones during pitch and voice analysis.
        // Clean up overlapping bell tones only on the listening stems.
        if (preview != null)
            quiet.ReduceRinging(preview, pair?.Lead.Audio, strongNotes, primary, contour, cancel);
        int articulated = strongNotes.Count(n => n.Cents?.Any(c => Math.Abs((int)c) >= 35) == true);
        return Ensemble.Align(
            new(hits, bpm, audio.Preview.Seconds) { Stereo = stereo },
            audio,
            strongNotes,
            new(
                preview,
                accelerated,
                extras,
                null,
                true,
                held,
                articulated,
                UsedOriginal: solo && preview != null,
                CheckedParts: parts != null,
                Parts: pair
            ),
            cancel
        );
    }

    static short[]? Trim(Detection previous, double length)
    {
        if (previous.Cents == null)
            return null;
        int count = (int)Math.Round(length * Hz);
        if (count < 2)
            return null;
        return previous.Cents[..Math.Min(previous.Cents.Length, count)];
    }

    static bool IsBend(Proposal p, List<Detection> notes, int[] last, double basic, double rise, int range)
    {
        if (rise > 5 || basic > .65 && p.Attack > .95)
            return false;
        for (int d = -range; d <= range; d++)
        {
            int k = p.Pitch - 40 + d;
            if (d == 0 || k < 0 || k >= last.Length || last[k] < 0)
                continue;
            var prior = notes[last[k]];
            if (prior.Cents is not { } curve)
                continue;
            int at = (int)Math.Round((p.Time - prior.Time) * Hz);
            if (at < 4 || at >= curve.Length + 2)
                continue;
            int cents = curve[Math.Min(at, curve.Length - 1)];
            if (Math.Abs(cents + 100 * d) < 44 && Math.Abs(cents) > 60)
                return true;
        }
        return false;
    }
}
