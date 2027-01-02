using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

internal sealed partial class NonGuitarRegions
{
    // A brief, wide pick can disappear in the center reference while
    // the centered effects remain. Require an independent spatial onset,
    // a series of partials in the selected channel, and two sustained
    // pitch votes. Never copy a note from the reference to the score.
    static StringCue PannedPick(
        StereoContext stereo,
        float[] power,
        double total,
        int block,
        PluckMap primary,
        PluckMap shape,
        PluckMap attack
    )
    {
        int first = block * (Hz / Blocks);
        StringCue pick = default;
        double best = 0;
        for (int t = Math.Max(0, first - 6); t < first + Hz / Blocks; ++t)
        {
            if (!stereo.OffCenter(t))
                continue;
            for (int pitch = 40; pitch < 40 + Pitches; ++pitch)
            {
                float a = primary.Read(t, pitch),
                    b = shape.Read(t, pitch),
                    c = attack.Read(t, pitch);
                if (Math.Max(a, Math.Max(b, c)) < .60f || a + b + c < 1.10f)
                    continue;
                var (root, second, third, fourth, _, _) = Partials.Measure(power, pitch);
                if (
                    root + second + third + fourth < .09 * total
                    || Math.Min(second, third) < .008 * total
                    || Math.Max(second, third) < .030 * total
                    || root < .006 * total && fourth < .015 * total
                )
                    continue;
                bool Held(int frame)
                {
                    // On a partially masked string one head can lose
                    // confidence briefly. Require a majority in both
                    // strongest votes and the usual .62 mean support.
                    float u = primary.Read(frame, pitch, Ring),
                        v = shape.Read(frame, pitch, Ring),
                        w = attack.Read(frame, pitch, Ring);
                    float high = Math.Max(u, Math.Max(v, w)),
                        second = Math.Max(Math.Min(u, v), Math.Min(Math.Max(u, v), w));
                    return second >= .50f && high + second >= 1.24f;
                }
                int start = t;
                while (start < t + 2 && !Held(start))
                    ++start;
                int stop = start;
                while (stop < t + MaxPickLength / (Rate / Hz) && Held(stop))
                {
                    if (stop >= t + 5 && primary.Read(stop, pitch) > .88f && shape.Peak(stop, pitch, -1, 1) > .78f)
                        break;
                    ++stop;
                }
                double score = a + b + c;
                if (stop >= start + 3 && score > best)
                {
                    best = score;
                    int end = stereo.Release(t, stop);
                    pick = new(true, true, t * (Rate / Hz), end * (Rate / Hz), pitch, Strong: true, Panned: true);
                }
            }
        }
        return pick;
    }

    // The selected channel alone reaches the onset networks. Also
    // measure the stereo center at 5 Hz. With L-R a strong sub-bass
    // fundamental can vanish, leaving several guitar-like harmonics.
    internal sealed class StereoContext(PitchView view)
    {
        const int First = (20 * Size + Rate - 1) / Rate,
            Stop = (58 * Size + Rate - 1) / Rate,
            Strings = (75 * Size + Rate - 1) / Rate,
            Upper = (250 * Size + Rate - 1) / Rate;

        internal readonly record struct Evidence(bool Bass, bool Thump, bool Tail, bool Bell, bool Rumble);

        readonly record struct Block(float Total, float Harmonics, Evidence Scene, float[]? Bass);

        readonly record struct Energy(float Selected, float Center, float Side);

        readonly List<Block> blocks = [];
        readonly List<Energy> frames = [];
        Energy energy;
        readonly float[] history = new float[Size],
            re = new float[Size],
            im = new float[Size];
        int position,
            oldest;

        internal void Append(ReadOnlySpan<float> stereo, Span<float> selected)
        {
            for (int i = 0; i < selected.Length; i++)
            {
                float l = stereo[2 * i],
                    r = stereo[2 * i + 1];
                float mid = (l + r) * .5f,
                    side = (l - r) * .5f;
                selected[i] =
                    view == PitchView.Left ? l
                    : view == PitchView.Right ? r
                    : side;
                history[oldest] = mid;
                oldest = (oldest + 1) & (Size - 1);
                if (view != PitchView.Side)
                {
                    energy = new(
                        energy.Selected + selected[i] * selected[i],
                        energy.Center + mid * mid,
                        energy.Side + side * side
                    );
                    if ((position + 1) % (Rate / Hz) == 0)
                    {
                        frames.Add(energy);
                        energy = default;
                    }
                }
                if (++position == Size)
                    blocks.Add(Measure());
                if (position == Hop)
                    position = 0;
            }
        }

        internal void Finish()
        {
            // Match the last complete FFT window used by Find, even
            // when only a few samples remain in the final block.
            if (position is > 0 and < Size && blocks.Count > 0)
                blocks.Add(Measure());
        }

        Block Measure()
        {
            for (int i = 0; i < Size; ++i)
                re[Plan.Reverse[i]] = history[(oldest + i) & (Size - 1)] * Window[i];
            Array.Clear(im);
            Plan.Transform(re, im);
            for (int i = 1; i < Size / 2; ++i)
                re[i] = re[i] * re[i] + im[i] * im[i];
            var m = Spectrum.Measure(re);
            // Include the fourth partial of A2 and the neighboring bins
            // used for pitch tolerance, only in bass-dominated blocks.
            const int length = 460 * Size / Rate;
            var sub = m.Deep > .18 * m.Total && m.Low > .70 * m.Total ? re[..length] : null;
            if (view != PitchView.Side)
                return new((float)m.Total, 0, new(m.Bass, m.Thump, m.Tail, m.Bell, m.Rumble), sub);
            double notes = 0;
            for (int i = Strings; i < Upper; i++)
                notes += re[i];
            return new((float)m.Total, (float)notes, new(false, false, false, false, m.Rumble), sub);
        }

        // Keep a neighborhood on both sides of the bass for the model's
        // input context. The clips themselves do not become score sources.
        internal bool NeedsSide(int chunk)
        {
            if (view == PitchView.Side)
                return false;
            int first = Math.Max(0, (chunk * GuitarPreview.Chunk - 4 * Rate) / Hop);
            int end = Math.Min(blocks.Count, ((chunk + 1) * GuitarPreview.Chunk + 4 * Rate) / Hop + 1);
            int count = 0;
            for (int i = first; i < end; ++i)
                if (blocks[i].Bass != null && ++count >= 4)
                    return true;
            return false;
        }

        // For a bass and its own octave, changing the pan preserves the
        // ratios of the partials. A second instrument can move separately.
        // Driven guitars often have a weak root, so check upper partials too.
        internal int IndependentOctaves(int block, float[] power, double total)
        {
            if (view == PitchView.Side || block >= blocks.Count || blocks[block].Bass is not { } sub)
                return 0;
            int mask = 0;
            // E2 through A2 have a lower octave in the 20–58 Hz band.
            for (int pitch = 40; pitch <= 45; ++pitch)
            {
                var part = Partials.Measure(power, pitch);
                if (
                    part.Sub < .04 * total
                    || part.Second < .003 * total
                    || part.Third < .003 * total
                    || part.Root + part.Second + part.Third < .018 * total
                )
                    continue;
                var center = Partials.Measure(sub, pitch);
                if (center.Sub < .08 * blocks[block].Total)
                    continue;
                bool wider =
                    part.Root > .04 * total && part.Root * center.Sub > 2.5 * part.Sub * center.Root
                    || part.Second * center.Sub > 2.5 * part.Sub * center.Second
                    || part.Third * center.Sub > 2.5 * part.Sub * center.Third;
                if (wider)
                    mask |= 1 << (pitch - 40);
            }
            return mask;
        }

        internal bool JointAttack(int t)
        {
            if (t < 4 || t + 1 >= frames.Count)
                return false;
            var a = frames[t];
            var b = frames[t + 1];
            double selected = a.Selected + b.Selected;
            return selected > .4 * (a.Center + b.Center)
                && selected > 2 * (frames[t - 4].Selected + frames[t - 3].Selected + frames[t - 2].Selected) + 1e-7
                && a.Side + b.Side > 1.5 * (frames[t - 4].Side + frames[t - 3].Side + frames[t - 2].Side) + 1e-7;
        }

        // Compare a new 40 ms attack with the preceding 60 ms. Both a
        // hard pan and an out-of-phase pick raise the difference signal.
        // An attack confined to the *unselected* channel must not qualify.
        internal bool OffCenter(int t)
        {
            if (t < 3 || t + 1 >= frames.Count)
                return false;
            var a = frames[t];
            var b = frames[t + 1];
            float side = a.Side + b.Side,
                mid = a.Center + b.Center;
            return side > 2 * (frames[t - 3].Side + frames[t - 2].Side + frames[t - 1].Side) + 1e-7f
                && 3 * side > mid
                && a.Selected + b.Selected > 1.5f * mid;
        }

        // A low string and the harmonic of a centered pulse can share
        // the same pitch. Stop extending when both stereo cues disappear
        // for three frames, even if pitch confidence remains high.
        internal int Release(int start, int stop, bool sharedBass = false)
        {
            // A sustained bass reduces the relative width of the note.
            // Only truncate a confirmed long note once the side signal
            // has almost vanished for 120 ms, even if the bass sustains.
            int ratio = sharedBass ? 25 : 5;
            int required = sharedBass ? 6 : 3;
            int quiet = 0;
            for (int i = start + 3; i < Math.Min(frames.Count, stop); ++i)
            {
                var e = frames[i];
                quiet = ratio * e.Side <= e.Center && e.Selected <= 1.35f * e.Center ? quiet + 1 : 0;
                if (quiet == required)
                    return i + 1 - required;
            }
            return stop;
        }

        internal bool CenterBass(int block, int pitch, int divisor)
        {
            if (divisor == 0 || block >= blocks.Count || blocks[block].Bass is not { } sub)
                return false;
            return SubLevel(sub, pitch, divisor) > .18 * blocks[block].Total;
        }

        static float SubLevel(float[] sub, int pitch, int divisor)
        {
            int bin = (int)Math.Round(Music.Guitar.Hertz(pitch) * Size / (Rate * divisor));
            float level = 0;
            for (int i = Math.Max(First, bin - 1); i <= Math.Min(Stop - 1, bin + 1); i++)
                level = Math.Max(level, sub[i]);
            return level;
        }

        // Distortion can leave almost no fundamental in the difference
        // channel. Only trust a series of three upper partials that are
        // all stronger here than in the centered bass. This merely skips
        // the bass veto. A note still needs the usual model evidence.
        static bool WideHarmonics(float[] power, float[] center, double total)
        {
            for (int p = 40; p <= 45; ++p)
            {
                var side = Partials.Measure(power, p);
                if (!side.UpperSeries(total))
                    continue;
                var mid = Partials.Measure(center, p);
                if (side.Second > 2 * mid.Second && side.Third > 2 * mid.Third && side.Fourth > 2 * mid.Fourth)
                    return true;
            }
            return false;
        }

        internal Evidence CheckCenter(int block, float[] power)
        {
            if (block >= blocks.Count)
                return default;
            var center = blocks[block];
            if (view != PitchView.Side)
                return center.Scene;
            if (!center.Scene.Rumble && center.Bass == null)
                return default;
            double total = 0,
                notes = 0;
            for (int i = 1; i < Size / 2; ++i)
                total += power[i];
            if (total >= .5 * center.Total)
                return default;
            if (center.Bass is not { } bass)
                return center.Scene;
            // A hard-panned guitar contributes equally to mid and side.
            // Compare both the string band and the entire spectrum. A
            // pulse can shift most energy to one partial for one block.
            for (int i = Strings; i < Upper; i++)
                notes += power[i];
            if (
                notes < (total < .25 * center.Total ? .8 : .5) * center.Harmonics
                && !WideHarmonics(power, bass, total)
            )
                for (int i = First; i < Stop; ++i)
                    power[i] = Math.Max(power[i], bass[i]);
            return center.Scene;
        }
    }
}
