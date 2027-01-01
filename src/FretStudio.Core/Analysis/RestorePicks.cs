using static FretStudio.Analysis.NotePath;
using Peak = FretStudio.Analysis.PartialSpectrum.Peak;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // Phase at the centre of the next window can be predicted from
    // the frequency of a ringing partial. Test both channels separately.
    static float Advance(Peak a, Peak b)
    {
        if (a.Level <= 0 || b.Level <= 0)
            return .5f;
        return Deviation(a, b, (a.Hz + b.Hz) * (.5f / Hz));
    }

    static float Deviation(Peak a, Peak b, float cycles)
    {
        float left = (b.LeftAngle - a.LeftAngle) / 256f - cycles;
        float right = (b.RightAngle - a.RightAngle) / 256f - cycles;
        float pan = (a.Pan + b.Pan) * .0025f;
        return (.5f - pan) * Math.Abs(left - MathF.Round(left))
            + (.5f + pan) * Math.Abs(right - MathF.Round(right));
    }

    // Square levels before comparing partials. Broken is the share
    // showing a phase reset or a pronounced dip. Clear counts sustained
    // energy after the attack, Rise and Gap distinguish a new excitation
    // from the return of a temporarily masked note.
    readonly record struct Stroke(
        float Power,
        float Body,
        float Odd,
        float Rise,
        float Gap,
        float Broken,
        float Clear,
        float Before,
        float Accent
    );

    Stroke MeasureAttack(int t, int p)
    {
        float f = Hertz(Bin(p));
        float power = 0,
            odd = 0,
            rise = 0,
            gap = 0,
            broken = 0,
            clear = 0,
            before = 0,
            accent = 0;
        float peak = Math.Max(.002f * signal.Reference, Math.Max(signal.Level(t + 1), signal.Level(t + 2)));
        Span<Peak> wave = stackalloc Peak[8];
        for (int h = 1; h <= 12; h++)
        {
            float hz = h * f * (1 + .000012f * (h * h - 1));
            if (hz > 9250)
                break;
            float width = Math.Min(.4f * f, 5.8f + .015f * hz);
            for (int k = 0; k < wave.Length; k++)
                wave[k] = signal.Find(t + k - 4, hz, width);
            float a = Math.Max(wave[0].Level, wave[1].Level),
                b = Math.Max(wave[5].Level, Math.Max(wave[6].Level, wave[7].Level));
            float w = 1 / (.89f + h * .11f);
            before += w * a * a;
            if (b < .016f * peak)
                continue;
            float dip = Math.Min(wave[1].Level, Math.Min(wave[2].Level, Math.Min(wave[3].Level, wave[4].Level)));
            float maxSlip = 0;
            for (int k = 1; k <= 6; k++)
                maxSlip = Math.Max(maxSlip, Advance(wave[k - 1], wave[k]));
            float weight = w * b * b;
            power += weight;
            if ((h & 1) != 0)
                odd += weight;
            float increase = Math.Max(0, b - a),
                change = Math.Max(0, b - dip);
            rise += w * increase * increase;
            gap += w * change * change;
            if (maxSlip > .046f || dip < .24f * b)
                broken += weight;
            float after = Advance(wave[6], wave[7]);
            if (after < .011f && wave[7].Level > .36f * b)
            {
                clear += weight;
            }
            if (h > 1)
                accent = Math.Max(accent, change / peak);
        }
        float inv = 1 / (power + 1e-15f);
        return new(
            MathF.Sqrt(power) / signal.Reference,
            MathF.Sqrt(power) / peak,
            odd * inv,
            rise * inv,
            gap * inv,
            broken * inv,
            clear * inv,
            MathF.Sqrt(before * inv),
            accent
        );
    }

    readonly record struct Cluster(int Index, int Chord, bool Upper, bool Lower);

    static bool Available(List<Detection> notes, int from, int count, int t, int p, out Cluster cluster)
    {
        bool found = false,
            upper = false,
            lower = false;
        int present = -1,
            chord = 0;
        for (int j = from; j < count && Start(notes[j]) <= t + 4; j++)
        {
            var x = notes[j];
            if (x.Pitch == p)
            {
                if (x.Strength >= NoteFusion.Floor)
                {
                    found = true;
                    break;
                }
                present = j;
            }
            else if (x.Strength >= NoteFusion.Floor)
            {
                chord++;
                upper |= p - x.Pitch is 12 or 19 or 24 or 28 or 31 or 34 or 36;
                lower |= x.Pitch - p is 12 or 19 or 24 or 28;
            }
        }
        cluster = new(present, chord, upper, lower);
        return !found;
    }

    // Only visit local maxima that both the separated string tracker
    // and the multi-channel network hear. The list is sorted up to count.
    // Record new attacks separately so they cannot vote for each other.
    internal void RestorePicks(
        List<Detection> notes,
        NotePath path,
        Unplayed remaining,
        PartEvidence parts,
        PluckMap net,
        PluckMap? pickup,
        GuitarPart part,
        PartialSpectrum? other,
        bool pair,
        CancellationToken cancel
    )
    {
        Span<int> added = stackalloc int[PluckMap.Pitches];
        added.Fill(-9);
        int from = 0,
            count = notes.Count;
        Span<int> prior = stackalloc int[PluckMap.Pitches];
        prior.Fill(-1);
        for (int t = 2; t + 4 < signal.Frames; t++)
        {
            if ((t & 63) == 0)
                cancel.ThrowIfCancellationRequested();
            while (from < count && Start(notes[from]) < t - 4)
            {
                if (notes[from].Strength >= NoteFusion.Floor)
                    prior[notes[from].Pitch - 40] = from;
                from++;
            }
            for (int p = 40; p <= 88; p++)
            {
                float q = net.Read(t, p);
                if (q < .54f || q < net.Peak(t, p, -3, 3) || q <= net.Peak(t, p, -3, -1))
                    continue;
                float pick = field.Peak(t, p, PitchField.Attack, -2, 2);
                if (pick < .59f)
                    continue;
                if (added[p - 40] >= t - 5 || !Available(notes, from, count, t, p, out var cluster))
                    continue;
                int present = cluster.Index;
                int before = prior[p - 40];
                double old = before < 0 ? 3 : t / (double)Hz - (notes[before].Time + notes[before].Duration);
                float stay = 0,
                    hold = 0,
                    sound = 0,
                    raw = 0,
                    leak = 0;
                int frames = Math.Min(7, signal.Frames - 1 - t);
                float freq = Hertz(Bin(p));
                for (int i = 1; i <= frames; i++)
                {
                    int j = t + i;
                    stay += net.Read(j, p, PluckMap.Ring);
                    hold += field.Read(j, p, PitchField.Sustain);
                    sound += field.Sound(j, p);
                    raw += remaining.Strength(j, p);
                    if (other != null)
                        leak += other.Find(j, freq, 6 + freq * .018f).Level;
                }
                stay /= frames;
                hold /= frames;
                sound /= frames;
                raw /= frames;
                if (hold < .43f || sound < .44f || stay < .41f)
                    continue;
                float main = pickup?.Peak(t, p, -2, 2) ?? 0;
                var (lead, rhythm) = parts.Voices(t, p);
                float stage = parts.Peak(t, p, PartHead.Attack);
                float motion = field.Peak(t, p, PitchField.Motion, -2, 5);
                float conflict = field.Peak(t, p, PitchField.Sustain, -6, -3);
                float strength = present < 0 ? 0 : (float)notes[present].Strength;
                bool fresh = Fresh(t, p, pick);
                var s = MeasureAttack(t, p);
                float confirmed =
                    .57f * net.Read(t, p, PluckMap.RecoveryPick) + .43f * net.Read(t, p, PluckMap.RecoveryWindow);
                var candidate = new Rescue(
                    q,
                    pick,
                    stay,
                    hold,
                    sound,
                    raw,
                    main,
                    conflict,
                    cluster.Chord,
                    s,
                    stage,
                    strength,
                    (float)lead,
                    (float)rhythm,
                    old,
                    before < 0 ? 5 : t / (double)Hz - notes[before].Time,
                    motion,
                    leak / (frames * signal.Reference),
                    fresh,
                    remaining.Unexplained(t),
                    confirmed
                );
                if (
                    !candidate.Accept(part, pair, cluster.Upper, cluster.Lower)
                    && (part != GuitarPart.Rhythm || !candidate.NewStroke(parts, t, p))
                )
                    continue;
                // A newly exposed partial at the old pitch is not enough
                // reason to interrupt a bend in progress.
                if (before >= 0 && old < .012 && MovingVoice(notes[before], t / (double)Hz - .04))
                    continue;
                var note = Recover(t, p, net, candidate.Score, path);
                if (note == null)
                    continue;
                if (present >= 0)
                    notes[present] = note.Value;
                else
                    notes.Add(note.Value);
                added[p - 40] = t;
            }
        }
    }

    // Attack and Stay come from the mixture network. Pick, Hold and
    // Sound are measured independently on the source being transcribed.
    // Open is energy the existing voices have not accounted for.
    readonly record struct Rescue(
        float Attack,
        float Pick,
        float Stay,
        float Hold,
        float Sound,
        float Open,
        float Primary,
        float Earlier,
        int Chord,
        Stroke Stroke,
        float Stage,
        float Weak,
        float Solo,
        float Rhythm,
        double Old,
        double Interval,
        float Moving,
        float Leak,
        bool Fresh,
        float Residual,
        float Verify
    )
    {
        internal float Score =>
            .78f * (.47f * Attack + .53f * Pick) + .22f * (.37f * Stay + .34f * Hold + .29f * Sound);

        // A second analysis can resolve a picked string that was masked
        // at the instant of a strum. Its score alone must never break a
        // held note. Require a dip in this string's own partials or a
        // separate attack after a gap.
        internal bool NewStroke(PartEvidence evidence, int t, int pitch)
        {
            if (evidence.Support is not { } model || Pick < .82f || Moving > .4f || Stroke.Power < .035f)
                return false;
            float stage = evidence.Stage.Peak(t, pitch, PartHead.Rhythm);
            if (stage < .68f || model.Peak(t, pitch, PartHead.Lead) > .4f)
                return false;
            float support =
                .27f * model.Peak(t, pitch, PartHead.Rhythm)
                + .15f * model.Likelihood(t, pitch, GuitarPart.Rhythm, 1)
                + .2f * stage
                + .1f * Attack
                + .1f * Hold
                + .12f * Pick
                + .06f * Verify;
            if (support < .81f)
                return false;
            if (Old > .02 && Fresh && Stroke.Clear > .30f)
                return true;
            if (Stroke.Gap <= .38f)
                return false;
            bool broken = Stroke.Broken > .64f && (Stroke.Rise > .1f || Stroke.Gap > .61f);
            bool sustain = Stroke.Clear > .6f && Verify > .4f && Interval > .2;
            return broken && (Fresh || sustain)
                || support >= .89f && Stroke.Odd > .09f && Chord > 0 && Interval > .15;
        }

        // A sound that is stronger in the other stem may be bleed.
        // Require evidence specific to this player even on a downbeat.
        bool Accompaniment(bool same, bool partial)
        {
            if (
                Chord > 0
                && Rhythm > .73f
                && Solo < .45f
                && Stage > .82f
                && Interval > .145
                && Stroke.Before < .91f
                && Stroke.Odd > .07f
                && Open > .033f
                && Verify > .68f
                && Attack > .82f
                && Pick > .9f
                && Stroke.Power > .078f
                && Leak < Stroke.Power * .35f
                && Moving < .52f
            )
                return true;
            if (
                Attack < .68f
                || Pick < .78f
                || Stay < .48f
                || Hold < .6f
                || Interval < .131
                || Stage < .55f
                || Rhythm < .54f
                || Solo > .65f
                || Stroke.Power < .081f
                || Leak > .35f * Stroke.Power
                || Stroke.Broken < .24f
                || Moving > .58f
                || Stroke.Odd < .079f
                || Solo > .46f && Primary < .55f
                || partial && Primary < .28f && Open < .08f && Stage < .73f
                || same
                    && !(
                        Stroke.Broken > .5f && (Primary > .62f || Stage > .81f && Solo < .39f)
                        || Chord < 2 && Primary > .72f && Stage > .89f && Stroke.Odd > .12f
                    )
            )
                return false;
            if (
                Chord > 0
                && Fresh
                && Stroke.Broken > .52f
                && Rhythm > .62f
                && Attack > .75f
                && Hold > .69f
                && Stroke.Power > .108f
                && Solo < .55f
                && Leak < Stroke.Power * .26f
            )
                return true;
            if (
                !same
                && Open > .094f
                && Earlier < .61f
                && Stroke.Before < .52f
                && Stage > .74f
                && Stroke.Broken > .61f
                && Stroke.Clear > .24f
                && Rhythm > .69f
                && Score > .874f
            )
                return true;
            if (
                Primary < .64f
                || Stage < .875f
                || Rhythm < .78f
                || Score < .892f
                || Stroke.Before > 1.6f
                || Solo > .42f
            )
                return false;
            return Fresh
                || Stroke.Rise > .103f && Stroke.Gap > .19f
                || Chord == 0 && Score > .923f && Stage > .93f && Stroke.Broken > .41f && Stroke.Accent > .16f;
        }

        internal bool Accept(GuitarPart part, bool pair, bool upper, bool lower)
        {
            if (Chord >= 6 || Stroke.Body < .11f || Stroke.Power < .036f || Interval < .106)
                return false;
            bool same = Old < .06 || Earlier > .71f;
            if (Stage < .10f)
                return !pair
                    && part == GuitarPart.Mix
                    && Attack > .83f
                    && Pick > .76f
                    && Stroke.Before < .6f
                    && Stroke.Odd > .18f
                    && Open > .08f
                    && Hold > .67f
                    && Sound > .65f
                    && Stay > .64f
                    && Stroke.Power > .08f
                    && Stroke.Body > .4f
                    && Residual > .13f
                    && Verify > .62f
                    && Moving < .6f;
            if (part == GuitarPart.Lead)
                return Solo > .64f
                    && Rhythm < .41f
                    && Stroke.Power > .094f
                    && Pick > .91f
                    && Stroke.Body > .31f
                    && Open > .22f
                    && Stay > .76f
                    && Sound > .8f
                    && Attack > .77f
                    && Old > .09
                    && Leak < Stroke.Power * .32f
                    && Chord < 2;
            if (pair || part == GuitarPart.Rhythm)
            {
                return Accompaniment(same, upper || lower);
            }
            if (Verify < .315f && !Fresh && Residual < .28f)
                return false;
            // In a strummed chord the next pick may arrive without
            // a silent gap. Require multiple independent confirmations.
            if (
                same
                && Stroke.Odd > .10f
                && Stroke.Power > .085f
                && Moving < .51f
                && Stroke.Body > .34f
                && Stroke.Before < 2.15f
                && Earlier > .68f
                && Interval > .132
                && Attack > .8f
                && Pick > .86f
                && Hold > .69f
                && Sound > .62f
                && Stay > .59f
                && Stage > .55f
                && Residual > .092f
                && (Primary > .38f || Stroke.Broken > .38f && Verify > .79f)
            )
            {
                float strength =
                    .5f * Verify
                    + .22f * Score
                    + .11f * Math.Min(1, Primary + .25f)
                    + .09f * Stage
                    + .08f * Math.Min(1, Residual / .135f)
                    + .053f * (Interval < .69 && Old < .055 ? 1 : 0)
                    + .032f * (Hold > .81f ? 1 : 0)
                    + .032f * (Attack > .91f ? 1 : 0);
                if (strength > .84f)
                    return true;
            }
            if (
                Interval > .15
                && Moving < .58f
                && Residual > .111f
                && Verify > .68f
                && Stroke.Before < 1.55f
                && (Stroke.Odd > .12f || Primary > .53f)
            )
            {
                if (same && (Stroke.Broken > .14f || Stroke.Gap > .42f || Stroke.Rise > .057f || Fresh))
                    return true;
                if (
                    !same
                    && Chord < 3
                    && Stroke.Before < .64f
                    && Earlier < .61f
                    && (Open > .055f || Chord == 0 && Stroke.Odd > .23f)
                )
                    return true;
            }
            bool pure = Open > .27f && Stroke.Before < .49f && Residual > .095f && Earlier < .6f && Chord < 3;
            bool accent = Stroke.Rise > .10f || Stroke.Gap > .63f || Fresh;
            float priority =
                Score
                + .065f * Primary
                + .03f * Stage
                + .03f * Stroke.Clear
                + .027f * Stroke.Odd
                + .12f * Math.Clamp((Residual - .077f) / .17f, 0, 1)
                + (Weak > 0 && Primary > .64f && Stroke.Odd > .21f ? .028f : 0);
            if (same)
                return priority > 1.105f
                    && accent
                    && (Primary > .38f || Stage > .79f && Pick > .93f)
                    && Stroke.Broken > .28f
                    && Interval > .15
                    && Stroke.Before < 1.53f
                    && (Stroke.Odd > .21f || Stroke.Clear > .74f)
                    && (Open > .053f || Primary > .65f || Fresh);
            return priority > .974f && pure && (!(upper || lower) || Stroke.Odd > .23f && Primary > .46f)
                || priority > 1.076f
                    && Open > .082f
                    && (Stroke.Odd > .12f || Primary > .57f)
                    && (Open > .17f || Primary > .43f || Attack > .91f)
                    && (Stroke.Broken > .36f || Stroke.Accent > .25f);
        }
    }

    Detection? Recover(int t, int p, PluckMap net, float score, NotePath path)
    {
        int stop = 0;
        for (int i = 1; i < Math.Min(250, signal.Frames - t); i++)
        {
            int j = t + i;
            float hold = field.Read(j, p, PitchField.Sustain),
                tone = field.Sound(j, p);
            if (hold > .46f && tone > .39f || hold > .68f && net.Read(j, p, PluckMap.Ring) > .6f)
                stop = i;
            if (i - stop > 2)
                break;
        }
        if (stop < 3)
            return null;
        var n = new Detection(t / (double)Hz, (stop + 1) / (double)Hz, p, Math.Clamp(score * .91f, .57f, .88f));
        return n with { Cents = path.Follow(n, true), Restored = true };
    }
}
