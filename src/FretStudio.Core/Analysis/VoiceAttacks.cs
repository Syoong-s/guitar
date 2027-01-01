using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

// A second pass hears the actual separated audio without the competing
// guitar. It can contribute a new attack even if that pitch never entered
// the combined score. Soft masks also leak harmonics, so require support
// from the stereo analysis before accepting any of these extra notes.
internal static class VoiceAttacks
{
    internal static void Recover(
        List<Detection> line,
        List<Detection> chords,
        VoiceChecks checks,
        PartEvidence parts,
        StringTrace leadTrace,
        StringTrace rhythmTrace,
        PluckMap? mix,
        CancellationToken cancel
    )
    {
        int frames = parts.Stage.Frames;
        var assigned = new byte[frames * Pitches];
        var strums = new byte[frames];
        var single = new byte[frames];
        void Mark(Detection n, byte role)
        {
            int t = (int)Math.Round(n.Time * Hz);
            int k = n.Pitch - 40;
            assigned[t * Pitches + k] |= role;
            if (role == 2)
                strums[t]++;
            else
                single[t]++;
        }
        foreach (var n in line)
        {
            Mark(n, 1);
            // A secondary pass may mistake the apex of a bend for a
            // lightly picked higher fret. Keep track of pitches traversed
            // by an already sounding string, including releases.
            if (n.Cents is not { } curve)
                continue;
            int t = (int)Math.Round(n.Time * Hz);
            for (int j = 4; j < curve.Length && t + j < frames; j++)
            {
                if (Math.Abs((int)curve[j]) < 62)
                    continue;
                int k = n.Pitch - 40 + (int)Math.Round(curve[j] / 100d);
                if ((uint)k < Pitches)
                    assigned[(t + j) * Pitches + k] |= 8;
            }
        }
        foreach (var n in chords)
            Mark(n, 2);
        // A faint peak in the intro or a break can be keyboard bleed.
        // Look for a guitar phrase before accepting marginal evidence.
        var nearPhrase = new bool[frames];
        for (int i = 0; i < frames; i++)
            if (single[i] != 0 || strums[i] != 0)
                Array.Fill(nearPhrase, true, Math.Max(i - 65, 0), Math.Min(i + 66, frames) - Math.Max(i - 65, 0));
        int Group(int t)
        {
            int count = 0;
            for (int i = Math.Max(0, t - 2); i <= Math.Min(frames - 1, t + 2); i++)
                count += strums[i];
            return count;
        }

        bool Nearby(int t, int k, int window, byte role)
        {
            for (int i = Math.Max(0, t - window); i <= Math.Min(frames - 1, t + window); i++)
                if ((assigned[i * Pitches + k] & role) != 0)
                    return true;
            return false;
        }

        // Only established picks can support a missing stroke. A recovered
        // note never becomes evidence for another note in the same pass.
        bool InTime(int t, bool melody)
        {
            var picks = melody ? single : strums;
            for (int d = 5; d <= 32 && d <= t; d++)
            {
                if (picks[t - d] == 0)
                    continue;
                int slack = Math.Max(1, d / 8);
                for (int j = t + d - slack; j <= Math.Min(t + d + slack, frames - 1); j++)
                    if (picks[j] > 0)
                        return true;
            }
            return false;
        }

        // A lightly picked note in a fast run may still be below the
        // previous string's decay. Require an actual onset between two
        // confirmed picks of this pitch, on a pulse heard at least once
        // more before or after. A long note by itself cannot start a run.
        bool InsideRun(int t, int k, byte role, bool[] anchors)
        {
            bool Confirmed(int frame) => (assigned[frame * Pitches + k] & role) != 0 || anchors[frame];
            bool Around(int frame, int slack)
            {
                for (int j = Math.Max(0, frame - slack); j <= Math.Min(frames - 1, frame + slack); j++)
                    if (Confirmed(j))
                        return true;
                return false;
            }
            for (int d = 5; d <= 17 && d <= t; d++)
            {
                if (!Confirmed(t - d))
                    continue;
                int slack = Math.Max(1, (d + 3) / 7);
                if (!Around(t + d, slack))
                    continue;
                if (Around(t - 2 * d, slack + 1) || Around(t + 2 * d, slack + 1))
                    return true;
            }
            return false;
        }

        // A complete but very soft chord may have no representative in
        // the combined transcription. Require the other strings to show
        // both a new attack and a continuing tone in a second observation.
        bool QuietStrum(int t, int pitch)
        {
            int count = 0,
                clear = 0;
            for (int k = 40; k <= 88; k++)
            {
                if (
                    k == pitch
                    || parts.Stage.Peak(t, k, PartHead.Rhythm) < .86
                    || parts.Stage.Peak(t, k, PartHead.RhythmSound, 1, 5) < .83
                )
                    continue;
                if (checks.Rhythm.Peak(t, k, -2, 2) > .66 || parts.Isolated?.Peak(t, k, PartHead.Rhythm) > .76)
                    clear++;
                count++;
            }
            return count >= 2 && clear >= 1;
        }

        // An upper chord tone can coincide with a bent lead. A unison
        // belongs to both scores only if both attacks have sustained
        // evidence and the other strings form a separate strum.
        foreach (var n in line)
        {
            int i = (int)Math.Round(n.Time * Hz),
                pitch = n.Pitch;
            if (Group(i) < 2 || Nearby(i, pitch - 40, 4, 2))
                continue;
            var (a, b) = parts.Voices(i, pitch);
            if (a < .73 || b < .62 || parts.Stage.Peak(i, pitch, PartHead.Rhythm) < .68)
                continue;
            if (parts.Isolated?.Peak(i, pitch, PartHead.Rhythm) < .61 && checks.Rhythm.Peak(i, pitch, -2, 2) < .74)
                continue;
            var other = n with { Cents = null, Expression = null, Strength = Math.Min(.75, n.Strength) };
            chords.Add(other);
            Mark(other, 2);
        }

        void Scan(bool melody, List<Detection> voice, PluckMap picks, PluckMap other, StringTrace trace)
        {
            var role = melody ? PartHead.Lead : PartHead.Rhythm;
            var held = melody ? PartHead.LeadSound : PartHead.RhythmSound;
            var confidence = new float[frames];
            var anchors = new bool[frames];
            for (int k = 0; k < Pitches; k++)
            {
                cancel.ThrowIfCancellationRequested();
                int pitch = k + 40;
                for (int i = 0; i < frames; i++)
                {
                    confidence[i] = .62f * parts.Read(i, pitch, role) + .38f * picks.Read(i, pitch);
                    // Also count independently corroborated peaks on a
                    // separated track. None of the inferred notes below
                    // participate in this decision.
                    anchors[i] =
                        parts.Stage.Read(i, pitch, role) > .83
                        && picks.Peak(i, pitch, -1, 1) > .79
                        && parts.Stage.Peak(i, pitch, held, 1, 4) > .76;
                }
                for (int i = 0; i < frames; i++)
                {
                    if (confidence[i] < .31 || Nearby(i, k, 3, 7))
                        continue;
                    bool peak = true;
                    for (int d = 1; d <= 3; d++)
                        if (
                            i >= d && confidence[i - d] >= confidence[i]
                            || i + d < frames && confidence[i + d] > confidence[i]
                        )
                            peak = false;
                    if (!peak)
                        continue;

                    double attack = picks.Peak(i, pitch, -1, 1);
                    double own = parts.Stage.Peak(i, pitch, role);
                    double separated = parts.Isolated?.Peak(i, pitch, role) ?? own;
                    double body = 0,
                        support = 0;
                    for (int j = 1; j <= 5; j++)
                    {
                        body += picks.Read(i + j, pitch, Ring) * .2;
                        support += parts.Stage.Read(i + j, pitch, held) * .2;
                    }
                    double score =
                        .28 * own
                        + .15 * separated
                        + .10 * parts.Stage.Peak(i, pitch, PartHead.Attack)
                        + .10 * support
                        + .23 * attack
                        + .14 * body
                        - .06 * other.Peak(i, pitch, -2, 2);
                    double source = mix?.Peak(i, pitch, -2, 2) ?? 0;
                    if (!nearPhrase[i] && (separated < .62 || attack < .7 || body < .66))
                        continue;
                    double pan = (melody ? 1 : -1) * (parts.Pan?.Location(i, pitch) ?? 0);
                    bool inRun =
                        own > .79
                        && support > .62
                        && other.Peak(i, pitch, -2, 2) < .35
                        && (source > .38 || separated > .56 || attack > .42)
                        && InsideRun(i, k, melody ? (byte)1 : (byte)2, anchors);
                    var competing = melody ? rhythmTrace : leadTrace;
                    if (!inRun && separated < .54 && trace.Loudest(i) < competing.Loudest(i) - 24)
                        continue;
                    double weak =
                        .33 * own
                        + .23 * separated
                        + .17 * support
                        + .10 * attack
                        + .08 * body
                        + .09 * source
                        + .07 * pan
                        - .10 * other.Peak(i, pitch, -2, 2);
                    var (rise, dip, level) = trace.Attack(i, pitch);
                    if (level < -94)
                        continue;
                    bool ongoing = picks.Peak(i, pitch, -5, -2, Ring) > .8;
                    bool between = InTime(i, melody);
                    bool aligned =
                        inRun
                        || between
                            && own > .75
                            && support > .64
                            && (separated > .7 || attack > .59)
                            && other.Peak(i, pitch, -2, 2) < .56;
                    // A stroke masked by a louder held chord may still
                    // be clear in the other views. Require a separate
                    // attack in the rhythm track before admitting it.
                    bool corroborated = false;
                    if (
                        !melody
                        && parts.Support is { } agreement
                        && own > .68
                        && support > .54
                        && !Nearby(i, k, 2, 8)
                    )
                    {
                        double from = agreement.Peak(i, pitch, role, -1, 1);
                        double heard = agreement.Peak(i, pitch, held, 1, 5);
                        double combined =
                            .54 * from
                            + .18 * agreement.Likelihood(i, pitch, GuitarPart.Rhythm)
                            + .18 * own
                            + .10 * heard;
                        bool sounding =
                            ongoing
                            || agreement.Peak(i, pitch, held, -5, -2) > .63
                            || parts.Stage.Peak(i, pitch, held, -5, -3) > .70;
                        bool moving = rise > 3.1 || dip > 5 && rise > 1 || !sounding;
                        bool independent =
                            (attack > .59 || separated > .66 || body > .68 && pan > .25)
                            && level > -68
                            && pan > -.5
                            && (!sounding || rise > 2.5 || dip > 4.5 || attack > .84 && Group(i) > 0)
                            && (Group(i) > 0 || !sounding || separated > .62 || aligned);
                        if (
                            combined > .825
                            && independent
                            && (
                                moving
                                || aligned && attack > .62
                                || Group(i) > 0 && from > .89 && (attack > .74 || separated > .84)
                            )
                            && (agreement.Peak(i, pitch, PartHead.Lead) < .40 || pan > .65 && attack > .7)
                        )
                        {
                            corroborated = true;
                            score = Math.Max(score, Math.Min(.83, combined - .15));
                        }
                    }
                    if (!corroborated && ongoing && rise < 2 && dip < 4 && attack < .96 && !aligned)
                        continue;
                    if (melody)
                    {
                        if (Nearby(i, k, 2, 8) && (own < .93 || separated < .86 || attack < .9))
                            continue;
                        bool clear = score >= .676 && own >= .56 && (attack >= .6 || rise >= 4 && support >= .75);
                        bool quiet = weak >= .59 && own > .56 && support > .47 && (rise > 2 || attack > .54);
                        bool fill =
                            pan > .5 && own > .55 && support > .54 && rise > 2 && source > .38 && level > -76;
                        bool distinct =
                            attack > .87
                            && body > .74
                            && source > .77
                            && rise > 2
                            && other.Peak(i, pitch, -2, 2) < .28
                            && (own > .3 || parts.Stage.Peak(i, pitch, PartHead.Attack) > .83);
                        bool pulse = aligned && (attack > .34 || separated > .83 && own > .88);
                        if (!clear && !quiet && !fill && !distinct && !pulse && !inRun)
                            continue;
                    }
                    else if (!corroborated)
                    {
                        int group = Group(i);
                        if (own < .8 || support < .6)
                            continue;
                        bool repeated = Nearby(i, k, 62, 2);
                        bool chord = group >= 2 && repeated;
                        bool fast = Nearby(i, k, 17, 2);
                        bool fading = ongoing || parts.Stage.Peak(i, pitch, held, -5, -3) > .78;
                        bool fresh = rise >= 3.5 || dip >= 6;
                        if (fading && !fresh && (group < 2 || attack < .955 || body < .78) && !aligned)
                            continue;
                        if (
                            fast
                            && !inRun
                            && (!fresh || source < .62 || attack < .83 || body < .66)
                            && !(aligned && own > .9 && (fresh || attack > .6))
                        )
                            continue;
                        bool clear =
                            group > 0 && score >= (chord ? .80 : .88) && (source > .36 || pan > .2 || attack > .91);
                        bool faint =
                            chord
                            && !fast
                            && weak > .594
                            && own > .87
                            && support > .74
                            && (pan > .31 || fresh && (source > .44 || attack > .55));
                        bool isolated = !fast && group < 2 && repeated && weak > .74 && rise > 3 && source > .65;
                        // The quietest string in a strum may be all but
                        // absent from the separated waveform. Look for it
                        // in both original channels and in a nearby chord.
                        bool outline =
                            !fast
                            && !fading
                            && repeated
                            && own > .85
                            && separated > .67
                            && support > .73
                            && other.Peak(i, pitch, -2, 2) < .29
                            && (group >= 2 || fresh && pan > .24);
                        bool pulse =
                            aligned && support > .73 && own > .85 && (fresh || body > .55 || separated > .84);
                        bool soft =
                            !fast
                            && support > .74
                            && own > .85
                            && (fresh || !fading)
                            && (attack > .6 || separated > .65 || pan > .36)
                            && QuietStrum(i, pitch);
                        if (!clear && !faint && !isolated && !outline && !pulse && !soft && !inRun)
                            continue;
                    }
                    int last = i;
                    for (int j = i + 1; j < Math.Min(i + 250, frames); j++)
                        if (picks.Read(j, pitch, Ring) >= .55)
                            last = j;
                        else if (j - last > 3)
                            break;
                    var note = new Detection(
                        i / (double)Hz,
                        Math.Max(4, last - i + 1) / (double)Hz,
                        pitch,
                        Math.Clamp(score, .56, .96)
                    );
                    voice.Add(note);
                    assigned[i * Pitches + k] = 4;
                }
            }
            voice.Sort((a, b) => a.Time != b.Time ? a.Time.CompareTo(b.Time) : a.Pitch.CompareTo(b.Pitch));
        }
        Scan(true, line, checks.Lead, checks.Rhythm, leadTrace);
        Scan(false, chords, checks.Rhythm, checks.Lead, rhythmTrace);
    }

    // A distorted power chord can suggest a very convincing fourth
    // or fifth string at twice/three times a lower string's frequency.
    // Challenge just the upper partial of dense strums. Do not treat a
    // two-note octave figure or a lightly picked bass note this way.
    internal static void CheckOvertones(
        List<Detection> chords,
        List<Detection> line,
        List<Detection> mix,
        PartMap stage,
        PluckMap rhythm,
        PluckMap? full
    )
    {
        int first = 0,
            lead = 0,
            combined = 0;
        var rejected = new HashSet<Detection>();
        for (int i = 0; i < chords.Count; i++)
        {
            var n = chords[i];
            int pitch = n.Pitch;
            int t = (int)Math.Round(n.Time * Hz);
            while (first < i && chords[first].Time < n.Time - .06)
                first++;
            int lower = 0;
            bool partial = false,
                top = true;
            for (int j = first; j < chords.Count && chords[j].Time <= n.Time + .06; j++)
            {
                int d = pitch - chords[j].Pitch;
                if (d < 0)
                    top = false;
                if (d > 0)
                    lower++;
                if (d is 12 or 19)
                    partial = true;
            }
            if (!top || !partial || lower < 3)
                continue;
            double sustain = 0;
            for (int j = 1; j <= 5; j++)
                sustain += rhythm.Read(t + j, pitch, Ring) * .2;
            double confidence =
                .32 * sustain
                + .23 * rhythm.Peak(t, pitch, -2, 2)
                + .32 * stage.Peak(t, pitch, PartHead.Rhythm)
                + .13 * (full?.Peak(t, pitch, -2, 2) ?? 0);
            if (confidence > .66)
                continue;
            rejected.Add(n);
            while (lead < line.Count && line[lead].Time < n.Time - .08)
                lead++;
            bool solo = false;
            for (int j = lead; j < line.Count && line[j].Time <= n.Time + .08; j++)
                if (line[j].Pitch == pitch)
                    solo = true;
            if (solo)
                continue;
            // Retain the uncertain upper note in the full-harmony
            // alternative, even when leaving it out of the main tab.
            while (combined < mix.Count && mix[combined].Time < n.Time - .04)
                combined++;
            for (int j = combined; j < mix.Count && mix[j].Time <= n.Time + .04; j++)
                if (mix[j].Pitch == pitch && mix[j].Strength >= NoteFusion.Floor)
                    mix[j] = mix[j] with { Strength = .49 };
        }
        if (rejected.Count > 0)
            chords.RemoveAll(rejected.Contains);
    }

    // Only a very clear, independently confirmed pick may return to the
    // six-string arrangement. Do not simply concatenate two guitar tabs.
    internal static void Restore(
        List<Detection> mix,
        IReadOnlyList<Detection> line,
        IReadOnlyList<Detection> chords,
        PartEvidence parts,
        VoiceChecks checks,
        PluckMap? full,
        StringTrace main,
        StringTrace backing,
        CancellationToken cancel
    )
    {
        List<Detection> extra = [];
        var refinedBends = new HashSet<int>();
        // A run of real alternate picking can be completely smoothed
        // away under a sustained accompaniment. Look for a regular series
        // of independently detected strokes on the exposed solo guitar.
        var runs = new HashSet<Detection>();
        var recent = new Queue<Detection>?[Pitches];
        foreach (var stroke in line)
        {
            var queue = recent[stroke.Pitch - 40] ??= new Queue<Detection>(4);
            queue.Enqueue(stroke);
            if (queue.Count < 4)
                continue;
            double interval = (stroke.Time - queue.Peek().Time) / 3;
            if (interval is >= .093 and <= .29)
            {
                double target = queue.Peek().Time;
                bool regular = true;
                foreach (var n in queue)
                {
                    if (Math.Abs(n.Time - target) > .033 || n.Cents != null)
                        regular = false;
                    target += interval;
                }
                if (regular)
                    runs.UnionWith(queue);
            }
            queue.Dequeue();
        }
        void Add(IReadOnlyList<Detection> voice, PartHead role, PluckMap picks, StringTrace trace)
        {
            int first = 0;
            foreach (var n in voice)
            {
                cancel.ThrowIfCancellationRequested();
                int pitch = n.Pitch,
                    t = (int)Math.Round(n.Time * Hz);
                while (first < mix.Count && mix[first].Time < n.Time - .31)
                    first++;
                int group = 0;
                bool close = false,
                    repeat = false;
                for (int i = first; i < mix.Count && mix[i].Time <= n.Time + .18; i++)
                {
                    var old = mix[i];
                    if (old.Strength < NoteFusion.Floor)
                        continue;
                    double gap = Math.Abs(n.Time - old.Time);
                    if (old.Pitch == n.Pitch)
                    {
                        if (gap < .085)
                            close = true;
                        else
                            repeat = true;
                        // A quiet chord can obscure a bend on the combined
                        // recording, or make a static string appear to move.
                        // Copy only the contour of this exact attack. In a
                        // unison the moving lead takes precedence.
                        if (gap < .001 && (n.Cents != null || old.Cents != null) && refinedBends.Add(i))
                        {
                            bool melody = role == PartHead.Lead;
                            int length = (int)Math.Round(old.Duration * Hz);
                            double support = picks.Peak(t, pitch, 1, length - 1, Bend);
                            // Keep the original trajectory if it survives
                            // in this stem and only the duration disagrees.
                            if (
                                old.Cents != null
                                && support > (melody ? .66 : .75)
                                && parts.Peak(t, pitch, PartHead.Moving, 1, length - 1) > .52
                                && (n.Cents == null || old.Duration > n.Duration + .21)
                            )
                                continue;
                            mix[i] = old with
                            {
                                Cents = n.Cents,
                                Duration = n.Cents != null ? n.Duration : old.Duration,
                            };
                        }
                    }
                    if (gap < .045)
                        group++;
                }
                if (close || group >= 6)
                    continue;
                double attack = parts.Stage.Peak(t, pitch, role);
                double body = parts.Stage.Peak(
                    t,
                    pitch,
                    role == PartHead.Lead ? PartHead.LeadSound : PartHead.RhythmSound,
                    1,
                    5
                );
                double pick = picks.Peak(t, pitch, -2, 2),
                    sound = picks.Peak(t, pitch, 1, 4, Ring);
                double source = full?.Peak(t, pitch, -2, 2) ?? 0;
                double isolated = parts.Isolated?.Peak(t, pitch, role) ?? attack;
                if (
                    role == PartHead.Lead
                    && attack > .84
                    && body > .76
                    && (pick > .48 || source > .6 || isolated > .71)
                    && runs.Contains(n)
                )
                {
                    extra.Add(n with { Strength = Math.Clamp(n.Strength, .56, .8) });
                    continue;
                }
                if (attack < .86 || body < .77 || pick < .73 || sound < .72)
                    continue;
                var (rise, dip, level) = trace.Attack(t, pitch);
                if (level < -75 || repeat && (rise < 4 || pick < .91))
                    continue;
                bool clear = source > .79 && attack > .94 && pick > .91 && (rise > 3 || dip > 6);
                bool solo =
                    role == PartHead.Lead && (n.Cents != null || isolated > .72 && rise > 2) && source > .58;
                bool strum =
                    group >= 2 && !repeat && rise > 4 && attack > .94 && isolated > .8 && body > .91 && sound > .8;
                if (clear || solo || strum)
                    extra.Add(n with { Strength = Math.Clamp(n.Strength, .56, .74) });
            }
        }
        Add(line, PartHead.Lead, checks.Lead, main);
        Add(chords, PartHead.Rhythm, checks.Rhythm, backing);
        if (extra.Count == 0)
            return;
        extra.Sort((a, b) => a.Time.CompareTo(b.Time));
        var last = Enumerable.Repeat(-1d, Pitches).ToArray();
        foreach (var n in extra)
            if (n.Time - last[n.Pitch - 40] >= .085)
            {
                mix.Add(n);
                last[n.Pitch - 40] = n.Time;
            }
        mix.Sort((a, b) => a.Time != b.Time ? a.Time.CompareTo(b.Time) : a.Pitch.CompareTo(b.Pitch));
    }
}
