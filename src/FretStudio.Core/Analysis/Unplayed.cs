using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// A high activation alone is unsafe after separation. Analyse only the
// energy that the current set of strings does not already account for.
internal sealed partial class Unplayed
{
    const int Width = PitchField.Positions,
        Count = PluckMap.Pitches,
        Hz = PluckMap.Hz;
    readonly byte[] weight,
        played;
    readonly int frames;
    readonly ulong[] taken;
    readonly float[] residual;

    // Estimate how much music this passage is missing from the first
    // pass. Exclude silence so a short phrase does not resemble noise.
    internal float Unexplained(int frame)
    {
        float sum = 0;
        int active = 0;
        int end = Math.Min(frames, frame + 120);
        for (int j = Math.Max(0, frame - 120); j < end; j++)
        {
            if (signal.Level(j) <= .04 * signal.Reference)
                continue;
            sum += residual[j];
            active++;
        }
        return sum / Math.Max(1, active);
    }

    readonly PitchField field;
    readonly PartialSpectrum signal;

    internal Unplayed(PartialSpectrum signal, PitchField field, List<Detection> notes, CancellationToken cancel)
    {
        this.signal = signal;
        this.field = field;
        frames = signal.Frames;
        taken = new ulong[frames];
        residual = new float[frames];
        weight = new byte[frames * Count];
        played = new byte[frames * Count];
        List<Detection> sounding = [];
        int next = 0;
        for (int t = 0; t < frames; t++)
        {
            if ((t & 31) == 0)
                cancel.ThrowIfCancellationRequested();
            while (next < notes.Count && Start(notes[next]) <= t)
            {
                if (notes[next].Strength >= NoteFusion.Floor)
                    sounding.Add(notes[next]);
                next++;
            }
            for (int j = sounding.Count - 1; j >= 0; j--)
                if (Start(sounding[j]) + Steps(sounding[j]) <= t)
                    sounding.RemoveAt(j);
            Measure(t, sounding);
        }
    }

    static int Index(int t, int pitch) => Count * t + pitch - 40;

    void Mark(int t, int pitch)
    {
        if ((uint)(pitch - 40) < Count)
            played[Index(t, pitch)] = 1;
    }

    struct Contribution
    {
        internal float Power,
            First,
            Odd,
            Highest;
    }

    // Vote backwards from each free peak to its possible fundamentals.
    // A candidate with no odd partials is usually a sub-octave error.
    void Measure(int t, List<Detection> sounding)
    {
        Span<float> taken = stackalloc float[32];
        int count = 0;
        foreach (var a in sounding)
        {
            float bin = Bin(a.Pitch) + Position(a, t) * .05f;
            int step = (int)Math.Round(bin);
            if (count < taken.Length)
                taken[count++] = Hertz(Math.Clamp(step, -RadiusLimit, Width - 1 + RadiusLimit));
            Mark(t, a.Pitch);
            Mark(t, 40 + (int)Math.Round((bin - 2) * .2f));
        }
        float level = signal.Level(t);
        if (level < .014f * signal.Reference)
            return;
        Span<Contribution> votes = stackalloc Contribution[Width];
        votes.Clear();
        float total = 0,
            unsung = 0;
        int index = -1;
        foreach (var p in signal.At(t))
        {
            index++;
            total += p.Level * p.Level;
            if (p.Level < .073f * level)
                continue;
            float free = 1;
            for (int j = 0; j < count; j++)
            {
                float f = taken[j];
                int h = (int)(p.Hz / f + .5f);
                if (h < 1 || h > 20)
                    continue;
                float d = Math.Abs(p.Hz - f * h * (1 + .000012f * (h * h - 1)));
                float radius = Math.Min(.42f * f, 6.5f + p.Hz * .017f);
                free = Math.Min(free, Math.Max(0, 1.9f * d / radius - 1));
            }
            if (free < .35f)
            {
                this.taken[t] |= 1UL << index;
                continue;
            }
            float amplitude = p.Level * free;
            unsung += amplitude * amplitude;
            float pos = 2 + 60 * MathF.Log2(p.Hz / Hertz(2));
            for (int h = 1; h <= 8; h++)
            {
                float at = pos - Harmonics[h];
                if (at < -2)
                    break;
                if (at > Width + 1)
                    continue;
                float power = amplitude * amplitude / (.91f + .09f * h);
                int bin = (int)MathF.Round(at);
                for (int j = Math.Max(0, bin - 1); j <= Math.Min(Width - 1, bin + 1); j++)
                {
                    float delta = j - at;
                    float v = power * Math.Max(0, 1 - .46f * delta * delta);
                    ref var vote = ref votes[j];
                    vote.Power += v;
                    vote.Highest = Math.Max(vote.Highest, v);
                    if (h == 1)
                        vote.First += v;
                    if ((h & 1) != 0)
                        vote.Odd += v;
                }
            }
        }
        residual[t] = unsung / (total + .004f * signal.Reference * signal.Reference);
        float scale = 1 / MathF.Sqrt(total + .0025f * signal.Reference * signal.Reference);
        for (int j = 0; j < Width; j++)
        {
            ref var v = ref votes[j];
            if (v.Power < .004f * total)
                continue;
            float salience =
                MathF.Sqrt(v.Power)
                + .38f * MathF.Sqrt(v.First)
                + .42f * MathF.Sqrt(v.Odd)
                + .72f * MathF.Sqrt(Math.Max(0, v.Power - v.Highest));
            float confidence = Math.Max(field.At(t, j), .74f * Math.Max(field.At(t, j - 1), field.At(t, j + 1)));
            salience *= scale * (.24f + .76f * confidence);
            int pitch = j / 5 + 40;
            ref var slot = ref weight[Index(t, pitch)];
            slot = Math.Max(slot, (byte)Math.Min(255, MathF.Round(127 * salience)));
        }
    }

    static readonly float[] Harmonics = Enumerable
        .Range(0, 9)
        .Select(h => h == 0 ? 0 : 60 * MathF.Log2(h * (1 + .000012f * (h * h - 1))))
        .ToArray();

    internal float Strength(int t, int pitch)
    {
        if ((uint)t >= frames || (uint)(pitch - 40) >= Count)
            return 0;
        return weight[Index(t, pitch)] / 127f;
    }

    float Support(int frame, int pitch)
    {
        float amount = field.Read(frame, pitch, PitchField.Shift);
        int k = pitch + (int)MathF.Round(8.5f * (amount - .5f));
        float n = Strength(frame, pitch);
        if (k != pitch && field.Read(frame, pitch, PitchField.Motion) > .48f)
            n = Math.Max(n, Strength(frame, k));
        return n;
    }

    readonly record struct Candidate(
        int T,
        int Pitch,
        int Length,
        float Attack,
        float Presence,
        float Sound,
        float Weight,
        float Peak,
        float Level,
        float Stage,
        float Other,
        bool Legato
    )
    {
        internal bool Accept(GuitarPart role, bool direct, Unplayed source)
        {
            if (Length < 3 || Level < .025 || Sound < .29 || Weight < .066)
                return false;
            if (direct)
                return Attack >= .80
                    && Presence > .59
                    && Sound > .54
                    && (Weight > .125 || Attack > .935 && Weight > .082);
            if (role == GuitarPart.Lead)
            {
                if (Level < .048 || Weight < .26 || Presence < .46 || Sound < .48)
                    return false;
                if (Legato)
                    return Weight > .68 && Peak > .94 && Length >= 6 && Level > .095;
                return Attack > .83 && Weight > .47 && Length >= 4
                    || Attack > .66 && Weight > .32 && Stage > .35
                    || Attack > .56 && Weight > .67 && Peak > .82;
            }
            if (Legato)
                return false;
            if (role == GuitarPart.Rhythm)
                return Attack > .89
                    && Sound > .62
                    && Weight > .245
                    && (Stage > .36 || Weight > .57 && Other < .33)
                    && (Presence > .72 || source.StrongArrival(this));
            return Attack > .91 && Presence > .72 && Sound > .62 && Weight > .26 && (Stage > .44 || Weight > .61);
        }
    }

    IEnumerable<Candidate> Proposals(PartEvidence evidence, GuitarPart role, CancellationToken cancel)
    {
        for (int t = 0; t < frames - 2; t++)
        {
            if ((t & 31) == 0)
                cancel.ThrowIfCancellationRequested();
            for (int p = 40; p < 40 + Count; p++)
            {
                float pick = field.Read(t, p, PitchField.Attack);
                bool legato =
                    pick < .49f
                    || pick < field.Peak(t, p, PitchField.Attack)
                    || pick <= field.Read(t - 1, p, PitchField.Attack);
                if (
                    legato
                    && (
                        role != GuitarPart.Lead
                        || Strength(t, p) < .58f
                        || Strength(t - 1, p) >= .58f
                        || field.Peak(t, p, PitchField.Attack, -4, 3) > .57f
                    )
                )
                    continue;
                if (Occupied(t, p))
                    continue;
                float peak = 0,
                    energy = 0,
                    level = 0,
                    tone = 0,
                    present = 0;
                int last = 0,
                    used = 0;
                for (int d = legato ? 0 : 1; d < 200 && t + d < frames; d++)
                {
                    int j = t + d;
                    if (played[Index(j, p)] != 0)
                        break;
                    float w = Support(j, p);
                    float sustained = field.Read(j, p, PitchField.Sustain);
                    int cents = (int)(850 * (field.Read(j, p, PitchField.Shift) - .5f));
                    float heard = Math.Max(field.Sound(j, p, cents), field.Sound(j, p));
                    if (
                        d >= 4
                        && field.Read(j, p, PitchField.Attack) > .88f
                        && field.Read(j, p, PitchField.Attack) > field.Read(j - 1, p, PitchField.Attack)
                        && field.Read(j, p, PitchField.Attack) >= field.Read(j + 1, p, PitchField.Attack)
                    )
                        break;
                    if (
                        (
                            w > .052f && sustained > .32f
                            || w > .155f && heard > .48f
                            || sustained > .85f && heard > .72f && w > .024f
                        )
                    )
                        last = d;
                    if (d - last >= 3)
                        break;
                    if (d > 11)
                        continue;
                    energy += w;
                    peak = Math.Max(peak, w);
                    level += signal.Level(j);
                    tone += heard;
                    present += sustained;
                    used++;
                }
                if (last < 2 || used == 0 || peak < .07f)
                    continue;
                var (a, b) = evidence.Voices(t, p);
                float stage = role switch
                {
                    GuitarPart.Lead => (float)a,
                    GuitarPart.Rhythm => (float)b,
                    _ => Math.Max((float)Math.Max(a, b), evidence.Peak(t, p, PartHead.Attack)),
                };
                float other = role == GuitarPart.Lead ? (float)b : (float)a;
                yield return new(
                    t,
                    p,
                    last + 1,
                    pick,
                    present / used,
                    tone / used,
                    energy / used,
                    peak,
                    level / (signal.Reference * used),
                    stage,
                    other,
                    legato
                );
            }
        }
    }

    // A short, exposed low string can decay too quickly for a high
    // average sustain vote. Require a new fundamental after a quiet
    // interval, without treating the harmonics of a bass note as picks.
    // Keep the normal pick, part and spill checks. Only relax sustain
    // evidence for this short decay, never for a long held note.
    bool StrongArrival(Candidate c)
    {
        if (
            c.Length is < 7 or > 48
            || c.Presence < .56f
            || c.Sound < .67f
            || c.Weight < .92f
            || c.Peak < 1.09f
            || c.Stage < .35f
            || c.Other > .34f
            || c.Level < .10f
            || c.Pitch > 64
            || c.T < 10
        )
            return false;
        float hz = Hertz(Bin(c.Pitch));
        float band = 3.2f + .024f * hz;
        float before = 0,
            peak = 0,
            total = 0,
            amount = 0;
        int count = 0;
        for (int i = -10; i <= 6; i++)
        {
            int t = c.T + i;
            if (i < 0 && i >= -2)
                continue;
            float v = signal.Find(t, hz, band).Level;
            if (i < 0)
            {
                before = Math.Max(before, v);
                if (played[Index(t, c.Pitch)] != 0)
                    return false;
                continue;
            }
            float level = signal.Level(t);
            if (v >= level * .48f && level > .075f * signal.Reference)
                count++;
            amount += v * v;
            total += level * level;
            peak = Math.Max(peak, v);
        }
        return count >= 4 && peak > .15f * signal.Reference && before < peak * .22f && amount > .38f * total;
    }

    internal void Restore(
        List<Detection> notes,
        PartEvidence evidence,
        GuitarPart role,
        bool direct,
        NotePath path,
        PartialSpectrum? other,
        CancellationToken cancel,
        bool paired = false,
        StageDirection? direction = null
    )
    {
        // Once two fixed positions are independently confirmed, a strong
        // attack on this stem can survive even when the other instrument
        // occupies the same frequency. Keep the spectral checks below.
        // A stereo delay often places solo repeats on the rhythm side.
        // Keep the rhythm model's spill check even with clear directions.
        bool Isolated(Candidate c) => direct || role == GuitarPart.Lead && direction?.Separates(c.T) == true;
        var proposals = Proposals(evidence, role, cancel).Where(c => c.Accept(role, Isolated(c), this));
        foreach (var c in proposals.OrderByDescending(c => c.Weight * (.5f + c.Attack)))
        {
            if (Occupied(c.T, c.Pitch))
                continue;
            if (!direct && !paired && role == GuitarPart.Mix)
            {
                // With only one score there is no second part to verify
                // peaks left by the separation mask. Check the attack on
                // the original context as well as the isolated waveform.
                if (evidence.Peak(c.T, c.Pitch, PartHead.Attack) < .81f)
                    continue;
            }
            int length = 0;
            for (; length < c.Length; length++)
                if (played[Index(c.T + length, c.Pitch)] != 0)
                    break;
            if (length < 3 || !Independent(c, role, Isolated(c), other))
                continue;
            double strength = Math.Clamp(.52 + .24 * c.Attack + .1 * c.Weight + .12 * c.Stage, .57, .96);
            var n = new Detection(c.T / (double)Hz, length / (double)Hz, c.Pitch, strength);
            n = n with { Cents = path.Follow(n, true) };
            for (int i = 0; i < length; i++)
            {
                Reserve(c.T + i, Bin(c.Pitch) + (int)Math.Round(Position(n, c.T + i) * .05f));
                Mark(c.T + i, c.Pitch);
                Mark(c.T + i, c.Pitch + (int)Math.Round(Position(n, c.T + i) / 100f));
            }
            notes.Add(n);
        }
    }

    // Adjacent plucks on a solo string can share every harmonic. In
    // that case the initial allocation of partials is a poor guide.
    // Compare attacks on the original mix, the separated guitar and
    // the role-specific analysis before allowing a shared peak.
    bool LeadAttack(Detection n, PartEvidence parts)
    {
        if (parts.Support is not { } support)
            return false;
        int t = Start(n),
            p = n.Pitch;
        float pick = field.Peak(t, p, PitchField.Attack, -2, 2);
        if (pick < .66f || support.Peak(t, p, PartHead.Rhythm) > .52f)
            return false;
        float score =
            .32f * support.Peak(t, p, PartHead.Lead)
            + .21f * support.Likelihood(t, p, GuitarPart.Lead, 2)
            + .18f * parts.Stage.Peak(t, p, PartHead.Lead)
            + .08f * (parts.Recovery?.Peak(t, p, -2, 2) ?? 0)
            + .21f * pick;
        return score > .836f;
    }

    // Peaks under a moving solo can be masked in the first consensus
    // pass. Check the separated player's exact path against the original
    // mix. Prefer unassigned partials. Allow shared ones only when
    // there is independent evidence for a new attack or a moving pitch.
    internal void Confirm(
        List<Detection> notes,
        GuitarVoice voice,
        bool solo,
        PartEvidence parts,
        CancellationToken cancel
    )
    {
        int count = notes.Count,
            from = 0;
        foreach (var n in voice.Notes)
        {
            cancel.ThrowIfCancellationRequested();
            bool moving = n.Cents?.Any(c => Math.Abs((int)c) >= 65) == true;
            double level = n.Velocity * voice.EnsembleGain;
            bool exposed = level >= 44 && n.Duration >= .13 && n.Harmonics != null;
            if (n.Strength < NoteFusion.Floor || n.Duration < .09 || level < (solo ? 14 : 18))
                continue;
            // A weak repick can reuse every peak of the previous note. A
            // phase reset checked on the isolated lead counts as attack
            // evidence. The mix must still contain the note's own partials.
            bool repick = solo && n.Harmonics != null && (n.PhaseReset || level >= 23 && LeadAttack(n, parts));
            bool agreement = level >= 18 && n.Duration >= .13 && n.Harmonics != null && Agrees(n);
            if (!repick && !agreement && !exposed && (n.Strength < (solo ? .68 : .78) || !solo && level < 28))
                continue;
            while (from < count && notes[from].Time < n.Time - .107)
                from++;
            int match = -1;
            for (int j = from; j < count && notes[j].Time < n.Time + .107; j++)
            {
                if (notes[j].Pitch != n.Pitch)
                    continue;
                // Two separately filtered instruments can report the
                // same transient several frames apart. Preserve actual
                // repicks where the pitch model hears two local maxima.
                if (
                    Math.Abs(notes[j].Time - n.Time) >= .075
                    && (
                        n.Repeated
                        || notes[j].Repeated
                        || notes[j].Strength < NoteFusion.Floor
                        || DistinctPicks(n, notes[j])
                    )
                )
                    continue;
                double rank = notes[j].Strength - 2 * Math.Abs(notes[j].Time - n.Time);
                if (match < 0 || rank > notes[match].Strength - 2 * Math.Abs(notes[match].Time - n.Time))
                    match = j;
            }
            if (match >= 0 && notes[match].Strength >= NoteFusion.Floor)
            {
                if (!solo)
                    continue;
                var mix = notes[match];
                if (
                    moving && level >= 23 && (exposed || n.Strength >= .73) && n.Duration > .16
                    || exposed
                        && n.Duration > mix.Duration + .1
                        && mix.Cents?.Any(c => Math.Abs((int)c) >= 65) != true
                )
                    mix = mix with { Time = n.Time, Duration = n.Duration, Cents = n.Cents };
                notes[match] = mix with { Foreground = level >= 23 };
                continue;
            }
            bool prominent =
                repick || exposed || level >= 29 && n.Duration >= .105 && n.Strength >= .71 && n.Harmonics != null;
            if (!moving && !prominent && !agreement && (n.Strength < .77 || level < 21 && match < 0))
                continue;
            int start = Start(n);
            int length = Math.Min(frames - start, Steps(n));
            int support = 0;
            float sum = 0,
                free = 0,
                odd = 0,
                energy = 0,
                distinct = 0;
            for (int t = start + 1; t < start + Math.Min(length, 14); t++)
            {
                float hz = Hertz(Bin(n.Pitch)) * MathF.Pow(2, Position(n, t) / 1200);
                float left = 0;
                int j = -1;
                foreach (var p in signal.At(t))
                {
                    j++;
                    int h = (int)MathF.Round(p.Hz / hz);
                    if (h < 1 || h > 10)
                        continue;
                    float d =
                        (p.Hz - hz * h * (1 + .000012f * (h * h - 1))) / Math.Min(.37f * hz, 5 + .017f * p.Hz);
                    if (Math.Abs(d) >= 1)
                        continue;
                    float value = p.Level * p.Level * (1 - d * d) / (1 + .12f * (h - 1));
                    sum += value;
                    if ((h & 1) != 0)
                        distinct += value;
                    if ((taken[t] & (1UL << j)) != 0)
                        continue;
                    left += value;
                    if ((h & 1) != 0)
                        odd += value;
                }
                free += left;
                float power = signal.Level(t) * signal.Level(t);
                energy += power;
                if (left > power * .017f)
                    support++;
            }
            // A second, independent bend may land on the same pitch as
            // a held harmony. In that case both notes claim the same peaks.
            bool shared =
                solo
                && moving
                && n.Strength >= .81
                && n.Duration >= .18
                && level > 32
                && sum > .54f * energy
                && distinct > .09f * sum;
            // The lead can strike an octave of a ringing chord, or
            // re-pick a pitch the backing guitar is still sustaining.
            // Its independent attack and energy can justify sharing a peak.
            float pick = field.Peak(start, n.Pitch, PitchField.Attack);
            bool melody =
                solo
                && prominent
                && sum > .115f * energy
                && distinct > .038f * sum
                && (n.Strength > .84 || pick > .53f || moving);
            // Odd harmonics distinguish a lower note from an octave
            // already present in the reduction.
            melody |= repick && sum > .076f * energy && distinct > .083f * sum;
            bool independent =
                agreement
                && distinct > .077f * sum
                && sum > .062f * energy
                && (free > .071f * sum || level > 48 && n.Strength > .77 && sum > .24f * energy);
            if (
                !independent
                && !solo
                && (
                    n.Strength < .76 && pick < .87f
                    || pick < .42f && n.Strength < .88
                    || free < .044f * energy
                    || odd < .11f * free
                    || support < 4
                )
            )
                continue;
            if (
                !independent
                && !melody
                && !shared
                && (
                    support < 3
                    || odd < .04f * free
                    || free < (moving && match >= 0 ? .069f : .22f) * sum
                    || free
                        < (
                            moving ? .015f
                            : match >= 0 ? .038f
                            : .085f
                        ) * energy
                )
            )
                continue;
            if (!moving && !melody && Occupied(start, n.Pitch))
                continue;
            var restored = n with
            {
                Strength = Math.Min(.88, n.Strength),
                Foreground = solo && level >= 23,
                Harmonics = null,
            };
            if (match >= 0)
                notes[match] = restored;
            else
                notes.Add(restored);
            for (int t = start; t < start + length; t++)
            {
                Reserve(t, Bin(n.Pitch) + (int)MathF.Round(Position(n, t) * .05f));
                Mark(t, n.Pitch);
            }
        }
    }

    // Require a consistent attack, held fret and sounding pitch on
    // the combined signal as well as on the separated instrument.
    bool Agrees(Detection n)
    {
        int start = Start(n);
        if (field.Peak(start, n.Pitch, PitchField.Attack) < .91f)
            return false;
        int length = Math.Min(10, Steps(n));
        float sound = 0,
            hold = 0;
        for (int i = 1; i < length; i++)
        {
            int t = start + i;
            sound += field.Sound(t, n.Pitch, (int)Position(n, t));
            hold += field.Read(t, n.Pitch, PitchField.Sustain);
        }
        return sound > .84f * (length - 1) && hold > .84f * (length - 1);
    }

    bool DistinctPicks(Detection a, Detection b)
    {
        int p = a.Pitch;
        int first = Math.Min(Start(a), Start(b)),
            second = Math.Max(Start(a), Start(b));
        float lower = Math.Min(
            field.Peak(first, p, PitchField.Attack, -1, 1),
            field.Peak(second, p, PitchField.Attack, -1, 1)
        );
        if (lower < .67f)
            return false;
        for (int t = first + 1; t < second; t++)
            if (field.Read(t, p, PitchField.Attack) < .63f * lower)
                return true;
        return false;
    }

    // Assigning a note changes the evidence for every overlapping octave
    // and fifth. Reserve its peaks on the sounding grid, including bends.
    void Reserve(int t, int bin)
    {
        float f = Hertz(Math.Clamp(bin, -RadiusLimit, Width - 1 + RadiusLimit));
        var peaks = signal.At(t);
        for (int i = 0; i < peaks.Length; i++)
        {
            float hz = peaks[i].Hz;
            int h = (int)(hz / f + .5f);
            if (
                h >= 1
                && h <= 20
                && Math.Abs(hz - f * h * (1 + .000012f * (h * h - 1))) < Math.Min(.44f * f, 5.7f + .018f * hz)
            )
                taken[t] |= 1UL << i;
        }
    }

    bool Independent(Candidate n, GuitarPart role, bool direct, PartialSpectrum? other)
    {
        float power = 0,
            free = 0,
            odd = 0,
            leak = 0,
            energy = 0;
        for (int t = n.T + 1; t < n.T + Math.Min(n.Length, 11); t++)
        {
            float shift = field.Read(t, n.Pitch, PitchField.Shift) - .5f;
            int bin = Bin(n.Pitch) + (int)Math.Round(42.5f * shift);
            float f = Hertz(Math.Clamp(bin, -RadiusLimit, Width - 1 + RadiusLimit));
            var peaks = signal.At(t);
            energy += signal.Level(t) * signal.Level(t);
            for (int i = 0; i < peaks.Length; i++)
            {
                var p = peaks[i];
                int h = (int)(p.Hz / f + .5f);
                if (h < 1 || h > 10)
                    continue;
                float width = Math.Min(.4f * f, 5.8f + .018f * p.Hz);
                float distance = (p.Hz - f * h * (1 + .000012f * (h * h - 1))) / width;
                if (Math.Abs(distance) >= 1)
                    continue;
                float level = p.Level * (1 - distance * distance);
                float a = level * level / (.86f + .14f * h);
                power += a;
                if ((taken[t] & (1UL << i)) != 0)
                    continue;
                free += a;
                if ((h & 1) != 0)
                    odd += a;
                if (other != null)
                {
                    float rival = other.Find(t, p.Hz, 5.4f + .005f * p.Hz).Level;
                    leak += a * rival / (p.Level + rival + 1e-6f);
                }
            }
        }
        if (free < .25f * power || free < .003f * energy || odd < .027f * free)
            return false;
        if (direct)
            return n.Level > .078f
                && (n.Stage > .54f || n.Attack > .94f || n.Weight > .86f)
                && (n.Attack > .91f || n.Weight > .28f);
        if (role == GuitarPart.Mix)
            return n.Stage > .73f && n.Attack > .946f || n.Weight > .79f && n.Attack > .96f;
        float spill = leak / Math.Max(1e-14f, free);
        if (spill > .59f && n.Other > n.Stage + .12f)
            return false;
        if (role == GuitarPart.Rhythm)
            return n.Stage > .35f && (n.Other < .65f || spill < .38f);
        if (n.Other > .57f && n.Stage < .26f && (n.Weight < 1.04f || spill > .48f))
            return false;
        if (n.Legato)
            return spill < .45f && n.Level > .14f && n.Stage > .24f && n.Weight > .91f;
        if (n.Stage < .18f && n.Weight < .87f)
            return false;
        return free > .042f * energy && (n.Level > .11f || n.Stage > .50f && n.Weight > .61f);
    }

    const int RadiusLimit = 20;

    bool Occupied(int t, int pitch)
    {
        for (int i = Math.Max(0, t - 3); i <= Math.Min(frames - 1, t + 3); i++)
            if (played[Index(i, pitch)] != 0)
                return true;
        return false;
    }
}
