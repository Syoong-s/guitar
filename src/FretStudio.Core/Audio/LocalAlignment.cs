using System.Numerics;

namespace FretStudio.Audio;

public sealed partial class ScoreFollower
{
    const int Width = 32;

    // Strict paths expect small timing errors. One keeps the configured
    // tempo, the others are initialized from measured inter-onset intervals.
    // Adaptive paths can follow expressive timing, including half speed.
    readonly record struct Path(
        int Index,
        double Time,
        double Period,
        double Score,
        int Run,
        float Fit,
        int Pulse = 0,
        bool Strict = false,
        bool Skipped = false
    );

    readonly record struct Observation(
        double Time,
        double Weak,
        double Separation,
        bool Strumming,
        bool ChordRun,
        bool Interrupted,
        ulong Peaks
    )
    {
        public ulong Overtones => (Peaks >> 19) | (Peaks >> 24);
        public ulong Nearby => (Peaks << 1) | (Peaks >> 1) | (Peaks << 12) | (Peaks >> 12);
    }

    Path[] beam = new Path[Width],
        work = new Path[Width];
    int count,
        used;

    void ResetBeam(bool suspended = false)
    {
        count = 1;
        beam[0] = new Path(cursor >= 0 ? cursor : anchor - 1, suspended ? -1 : last, period, 0, 0, 0);
    }

    // A partial chord can be recognized by a strong member, but give a
    // bonus to chords with more of their voices present.
    static float Fit(ulong mask, ReadOnlySpan<float> strengths)
    {
        float max = 0,
            sum = 0;
        int count = 0;
        while (mask != 0)
        {
            float v = strengths[BitOperations.TrailingZeroCount(mask)];
            mask &= mask - 1;
            max = Math.Max(max, v);
            sum += v;
            count++;
        }
        if (count == 1)
            return max;
        return Math.Min(1.10f, .64f * max + .50f * (sum / count));
    }

    bool Similar(Path a, Path b)
    {
        if (a.Index != b.Index || a.Strict != b.Strict)
            return false;
        double ratio = a.Period / b.Period;
        if (!a.Strict)
            return ratio is > .89 and < 1.124;
        return (a.Period == basePeriod) == (b.Period == basePeriod) && ratio is > .982 and < 1.018;
    }

    // Sorted fixed-capacity insertion, retaining only the stronger of
    // paths for the same position, pulse model and comparable tempo.
    void Propose(Path candidate)
    {
        if (used == Width && candidate.Score <= work[used - 1].Score)
            return;
        int dest = 0;
        while (dest < used && work[dest].Score >= candidate.Score)
        {
            if (Similar(work[dest], candidate))
                return;
            dest++;
        }
        int i = dest;
        while (i < used && !Similar(work[i], candidate))
            i++;
        if (i == used && used < Width)
            used++;
        for (int j = Math.Min(i, Width - 1); j > dest; j--)
            work[j] = work[j - 1];
        work[dest] = candidate;
    }

    void Seed(Path next)
    {
        Propose(next with { Strict = true });
        Propose(next with { Period = next.Period * 2, Score = next.Score - .96 });
        Propose(next with { Period = next.Period * 1.48, Score = next.Score - .62 });
        Propose(next with { Period = next.Period * 1.21, Score = next.Score - .41 });
        Propose(next with { Period = next.Period * .84, Score = next.Score - .52 });
        Propose(next with { Period = next.Period * .68, Score = next.Score - .78 });
    }

    bool Reachable(int target, in Path path, in Observation sound)
    {
        if (cursor < 0)
        {
            // Limit how far a few faint opening noises can advance a path
            // before the first confirmed note, especially across a long rest.
            double elapsed = sound.Time - times[Math.Max(0, history - History) % History];
            double limit = path.Time < 0 ? 8 : Math.Max(8, elapsed / basePeriod * 1.9 + 4);
            return Offset(target) - Offset(anchor) <= limit;
        }
        int offset = Offset(target) - Offset(cursor);
        if (target == cursor + 1 && offset >= 8 && sound.Time - last + .125 < .72 * period * offset)
            return false;
        return offset >= (sound.Strumming ? -14 : -8)
            && offset <= Math.Max(7, (sound.Time - last) / period * 1.82 + 4);
    }

    void Extend(in Path path, in Observation sound, ReadOnlySpan<float> values)
    {
        // An unstarted path can explain another string in the first
        // strum. Once we resume, it must not steal the next beat.
        if (sound.ChordRun && path.Time < 0 && aligned >= 8 && cursor > path.Index && sound.Time - last > .18)
            return;
        bool strumming = sound.Strumming,
            firm = path.Strict;
        double time = sound.Time,
            weak = sound.Weak,
            separation = sound.Separation;
        // Preserve a hypothesis for an extra pluck, including at the start.
        double prior = .90 * path.Score;
        prior -= Math.Min(.085, Math.Max(0, Math.Abs(path.Period / basePeriod - 1) - .09) * .43);
        // After a phrase, prefer gradual tempo changes over a sudden
        // octave error in the pulse caused by repeated strums.
        if (aligned >= (strumming ? 16 : 7) && cursor >= 0)
            prior -= Math.Min(.36, Math.Max(0, Math.Abs(path.Period / period - 1) - .095) * 1.85);

        bool rolled = false;
        if (path.Time >= 0 && separation <= .18 && !path.Skipped && (loop || path.Index + 1 < cues.Length))
        {
            ulong previous = At(path.Index).Notes;
            double expected = (Offset(path.Index + 1) - Offset(path.Index)) * path.Period;
            rolled =
                !BitOperations.IsPow2(previous)
                && (firm ? time - path.Time : separation) < .74 * expected
                && Fit(previous, values) >= .51;
        }
        double skipCost =
            firm ? .43
            : strumming ? .38
            : .54;
        double penalty = rolled ? .03 : skipCost - .38 * weak;
        Propose(path with { Score = prior - penalty, Skipped = true });
        double elapsed = time - path.Time;
        bool known =
            path.Time >= 0 && !sound.Interrupted && (strumming || elapsed < Math.Max(2.8, path.Period * 24));
        int walk = known ? 7 : 4;
        for (int k = 1; k <= walk; k++)
        {
            int target = path.Index + k;
            if (!loop && target >= cues.Length)
                break;

            if (!Reachable(target, path, sound))
                continue;
            Advance(path, sound, values, target, prior, known, rolled);
        }
    }

    void Advance(
        in Path path,
        in Observation sound,
        ReadOnlySpan<float> values,
        int target,
        double prior,
        bool known,
        bool rolled
    )
    {
        int k = target - path.Index;
        bool strumming = sound.Strumming,
            firm = path.Strict;
        double time = sound.Time,
            weak = sound.Weak,
            elapsed = time - path.Time;
        // The third and fourth harmonics can dominate a single pluck.
        // Partial, octave and tuning tolerance is restricted to nearby
        // notes on an already supported path, never global search.
        ulong notes = At(target).Notes;
        float fit = Fit(notes, values);
        if (
            fit < .51f
            && known
            && BitOperations.IsPow2(notes)
            && path.Run >= 1
            && (notes & sound.Overtones) != 0
            && Math.Abs(elapsed - (Offset(target) - Offset(path.Index)) * path.Period) < .045 + .39 * path.Period
        )
            fit = .51f;
        if (
            fit < .47f
            && known
            && path.Run >= 2
            && (notes & sound.Nearby) != 0
            && Math.Abs(elapsed - (Offset(target) - Offset(path.Index)) * path.Period) < .052 + path.Period * .38
        )
            fit = .47f;
        // Only a previously established run of chords gets a new pulse
        // on re-entry. If the first attack is unclear, keep the timing
        // hypothesis, but do not promote its fit enough to advance Step.
        bool resuming = !known && sound.ChordRun && aligned >= 8;
        if (resuming && k == 1 && fit < .26f && weak < .5)
            Propose(new Path(target, time, path.Period, prior - .40, 0, fit, 4, true));
        if (fit < (firm && strumming ? .10f : .20f))
            return;
        double pace = path.Period,
            phase = time;
        int pulse = 0;
        double cost =
            (k - 1)
            * (
                known ? .235
                : resuming ? 1.8
                : .64
            );
        if (known)
        {
            int diff = Offset(target) - Offset(path.Index);
            double predicted = diff * pace;
            double ratio = (elapsed + .07) / (predicted + .07);
            double error = elapsed - predicted;
            bool timely = Math.Abs(error) < .036 + .3 * pace + .05 * predicted;
            pulse = Math.Clamp(path.Pulse + (timely ? 1 : -2), 0, 12);

            // A well-established pulse may carry a partially muted
            // stroke. There still has to be a new audible attack.
            if (firm && strumming && timely && weak < .85 && (fit >= .35f || path.Pulse >= 4 && fit >= .11f))
                fit = Math.Max(fit, .75f);
            cost += firm
                ? Math.Min(3.4, Math.Abs(error) / (.032 + pace * (.11 + diff * .04)))
                : Math.Min(2.5, Math.Abs(error) / (.048 + pace * (.60 + diff * .108)));
            // A strong next note after a ritardando is better evidence
            // than an assumption that the player kept an exact tempo.
            if ((!firm || !loop && target == cues.Length - 1) && k == 1 && !strumming && error > 0 && fit >= .85)
                cost = Math.Min(cost, 1.4);
            if (firm)
                cost += strumming ? (k - 1) * .16 - .34 : -.30;
            if (strumming && !firm)
                cost += .035 * k;

            // From a reliable pair, also try a stable pulse at the
            // player's measured speed, even far from the printed BPM.
            if (
                !firm
                && strumming
                && fit >= .55
                && weak <= .4
                && ratio is > .80 and < 1.28
                && diff >= 2
                && elapsed >= .24
                && k == 1
            )
            {
                double estimate = elapsed / diff;
                double trust = .44 + .8 * Math.Abs(ratio - 1);
                if (estimate > .47 * basePeriod && estimate < 2.4 * basePeriod)
                    Propose(
                        new Path(
                            target,
                            time,
                            estimate,
                            prior + 2.45 * fit - .87 - .81 * weak - cost - trust,
                            path.Run + 1,
                            fit,
                            1,
                            true
                        )
                    );
            }
            if (rolled)
                cost += 1.25;

            // Phase and tempo are separate. Adjusting both heavily
            // on every stroke makes a rolled chord accelerate playback.
            phase = time - Math.Clamp(error * (firm ? .85 : .63), -pace, pace);
            if (ratio is > .54 and < 1.8 && fit >= .40 && (!firm || pace != basePeriod))
            {
                double change = Math.Clamp(elapsed / diff, pace * .66, pace * 1.45);
                pace = Math.Clamp(
                    pace
                        + (
                            firm
                                ? Math.Clamp(error, -.085, .085) * Math.Max(.003, .021 - pulse * .0015)
                                : (change - pace) * .07
                        ),
                    basePeriod * .43,
                    basePeriod * 3.4
                );
            }
        }
        // In the first phrase after a stop, discourage a whole-beat
        // slip. Widen the window over time to allow a gradual tempo change.
        if (sound.ChordRun && restartRemaining > 0 && known && resumeOffset >= 0)
        {
            double diff = Offset(target) - resumeOffset;
            double elapsedAfter = time - entered;
            if (diff >= 0)
            {
                double late = Math.Abs(elapsedAfter - diff * entryPeriod);
                cost += Math.Min(.72, Math.Max(0, late - .13 - .042 * elapsedAfter) * 1.85);
            }
        }
        var next = new Path(
            target,
            phase,
            pace,
            prior + 2.45 * fit - .87 - .81 * weak - cost,
            fit > .49 ? path.Run + 1 : 0,
            fit,
            pulse,
            firm
        );
        Propose(next);
        if (resuming && k == 1 && fit >= .26f)
        {
            Propose(next with { Strict = true, Score = next.Score + 1.3, Pulse = 4, Fit = Math.Max(.48f, fit) });
        }
        if (!known && fit >= .60f && path.Time < 0 && cursor < 0)
        {
            Seed(next);
        }
    }
}
