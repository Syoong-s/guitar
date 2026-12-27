using System.Numerics;

namespace FretStudio.Audio;

public sealed partial class ScoreFollower
{
    const int History = 24;
    const int MaxSearchCues = 48000,
        MaxCandidates = 384;

    // A single ring buffer holds the most recent pitch observations.
    // None of the microphone waveform is needed for phrase matching.
    readonly float[] recent = new float[History * GuitarListener.Notes];

    Span<float> SpectrumAt(int slot) => recent.AsSpan(slot * GuitarListener.Notes, GuitarListener.Notes);

    readonly double[] times = new double[History],
        weights = new double[History];
    readonly ulong[] signatures = new ulong[History];
    int history,
        voteCount;
    double entryPeriod,
        entered;
    uint localMatches;
    int restartRemaining,
        entryIndex,
        resumeOffset = -1;

    readonly record struct Vote(int Index, double Time, double Pace, bool Strong);

    readonly Vote[] votes = new Vote[8];

    void Remember(
        double time,
        ReadOnlySpan<float> values,
        ulong peaks,
        double weak,
        bool interruption,
        bool breakInSound
    )
    {
        // A pause opens a limited window for a deliberate restart. Keep
        // the first notes even if the next note is held for a long time.
        bool keepPhrase =
            restartRemaining > 0 && time - lastEvent < 3.5 && (!breakInSound || history < 9 || !interruption);
        if ((interruption || breakInSound && (restartRemaining < 12 || time - lastEvent > .70)) && !keepPhrase)
        {
            restartRemaining = cursor >= 0 && breakInSound ? 46 : 0;
            resumeOffset =
                cursor >= 0 && CanAdvance && time - last - (Offset(cursor + 1) - Offset(cursor)) * period > .53
                    ? Offset(cursor + 1)
                    : -1;
            entryPeriod = period;
            entryIndex = cursor < 0 ? anchor : cursor % cues.Length;
            entered = time;
            localMatches = 0;
            history = 0;
            voteCount = 0;
        }
        else if (restartRemaining > 0)
        {
            restartRemaining--;
        }
        int slot = history++ % History;
        signatures[slot] = peaks;
        weights[slot] = 1 - .64 * weak;
        values.CopyTo(SpectrumAt(slot));
        times[slot] = time;
    }

    // Chords that share just one loud note should not locate a phrase
    // as strongly as chords which explain several spectral peaks.
    float DistinctFit(ulong notes, int slot)
    {
        float fit = Fit(notes, SpectrumAt(slot));
        if (BitOperations.IsPow2(notes))
            return fit;
        float shared = BitOperations.PopCount(notes & signatures[slot]);
        float coverage = shared / Math.Max(1, BitOperations.PopCount(signatures[slot]));
        return .78f * fit + .25f * coverage;
    }

    // Use the most recent attack as a temporary anchor. Walk backwards through
    // a narrow interval of plausible times for each older observation. Neither
    // a missed score note nor a surplus sound should invalidate the phrase.
    double Phrase(int end, int n, double pace, double time, float latest, bool alternative, double normalizer)
    {
        double sum = latest;
        int hits = 1,
            j = 1;
        ulong lastNotes = cues[end].Notes;
        bool varied = false;
        double first = times[(history - n) % History];
        for (int k = end - 1; k >= 0 && k >= end - 3 * n && j < n; k--)
        {
            double dt = (cues[end].Offset - cues[k].Offset) * pace;
            double wanted = time - dt;
            double tolerance = .047 + .44 * pace + .021 * dt;
            if (wanted < first - tolerance)
                break;
            while (j < n && times[(history - 1 - j) % History] > wanted + tolerance)
                j++;
            double best = .24,
                shift = 0;
            int take = -1;
            for (int m = j; m < n; m++)
            {
                int slot = (history - 1 - m) % History;
                double error = times[slot] - wanted;
                if (error < -tolerance)
                    break;
                double value =
                    weights[slot] * (DistinctFit(cues[k].Notes, slot) - .48 * Math.Abs(error) / tolerance);
                if (value <= best)
                    continue;
                best = value;
                shift = error;
                take = m;
            }
            if (take < 0)
            {
                sum -= .13;
                continue;
            }
            sum += best;
            j = take + 1;
            if (best > .40)
            {
                time += .43 * shift;
                hits++;
                varied |= lastNotes != cues[k].Notes;
            }
        }
        return alternative || hits >= (restartRemaining > 0 ? 3 : 4) && varied
            ? sum / (.72 * normalizer + .28 * Math.Min(hits, normalizer))
            : 0;
    }

    int CollectCandidates(
        int origin,
        bool open,
        ReadOnlySpan<float> spectrum,
        Span<int> candidates,
        Span<float> fits
    )
    {
        // Fit(M) <= 1.14 * max(M). A cheap bit-mask test comes before
        // computing phrase costs. Abstain when there are too many ties.
        float minFit = open ? .49f : .63f;
        ulong mask = 0;
        for (int j = 0; j < spectrum.Length; j++)
            if (spectrum[j] >= minFit / 1.141f)
                mask |= 1UL << j;
        int tested = 0;
        for (int i = 2; i < cues.Length; i++)
        {
            bool close = Math.Abs(i - origin) <= 3;
            if (!close && (cues[i].Notes & mask) == 0)
                continue;
            float fit = Fit(cues[i].Notes, spectrum);
            if (!close && fit < minFit)
                continue;
            if (tested == candidates.Length)
            {
                voteCount = 0;
                return 0;
            }
            candidates[tested] = i;
            fits[tested++] = fit;
        }
        return tested;
    }

    // Phrase reads at most 3*n predecessors. Identical notes and relative
    // offsets over that whole range give identical scores at every tempo.
    // Keep both destinations as competitors even when we can reuse the work.
    bool SameWindow(int left, int right, int span)
    {
        if (left < span)
            return false;
        int delta = cues[right].Offset - cues[left].Offset;
        for (int k = 0; k <= span; k++)
        {
            ref readonly var a = ref cues[left - k];
            ref readonly var b = ref cues[right - k];
            if (a.Notes != b.Notes || b.Offset - a.Offset != delta)
                return false;
        }
        return true;
    }

    readonly record struct Comparison(
        int Index,
        double Pace,
        double Best,
        double Local,
        double Runner,
        double Resume
    );

    // At a restart, also try the configured speed and nearby faster and
    // slower tempos. Compare each candidate with both a competing phrase
    // elsewhere in the score and the likely continuation after the pause.
    Comparison RankCandidates(
        int origin,
        bool open,
        int n,
        double time,
        ReadOnlySpan<int> candidates,
        Span<float> fits
    )
    {
        int tested = candidates.Length;
        double resume =
            restartRemaining > 0
                ? cues[Math.Min(cues.Length - 1, entryIndex + 1)].Offset + (time - entered) / entryPeriod
                : -1;
        double best = 0,
            runner = 0,
            local = 0,
            pace = period;
        int at = -1;
        double normalizer = 1;
        for (int j = 1; j < n; j++)
            normalizer += weights[(history - 1 - j) % History];
        // The fourth entry tests the printed tempo, independently of
        // the speed estimate. Skip identical tests when already on it.
        ReadOnlySpan<double> factors = [1, .94, 1.065, 1.0, .88, 1.135, .81, 1.27, .69, 1.45, 2];
        double preferred = restartRemaining > 0 ? entryPeriod : period;
        int paces =
            cursor < 0 || history <= 9 && !open ? factors.Length
            : restartRemaining > 0 ? 6
            : 3;
        Span<double> lastScores = stackalloc double[factors.Length];
        for (int j = 0; j < tested; j++)
        {
            int i = candidates[j];
            float fit = fits[j];
            bool close = Math.Abs(i - origin) <= 3;
            bool reuse =
                j > 0
                && !close
                && Math.Abs(candidates[j - 1] - origin) > 3
                && SameWindow(candidates[j - 1], i, 3 * n);
            double top = 0,
                speed = period;
            for (int p = 0; p < paces; p++)
            {
                double test = p == 3 ? basePeriod : preferred * factors[p];
                if (p == 3 && test == preferred)
                    continue;
                if (test < .43 * basePeriod || test > 3.4 * basePeriod)
                    continue;
                if (!reuse)
                    lastScores[p] =
                        Phrase(i, n, test, time, fit, close, normalizer) - .19 * Math.Abs(test / preferred - 1);
                double score = lastScores[p];
                if (restartRemaining > 0 && history <= History && score > 0)
                {
                    double first = cues[i].Offset - (time - times[0]) / test;
                    double distance = Math.Abs(first - size * Math.Round(first / size));
                    score +=
                        .076 * Math.Max(0, 1 - distance / 2)
                        + .044 * Math.Max(0, 1 - Math.Abs(first - 4 * Math.Round(first / 4)));
                }
                if (score > top)
                {
                    top = score;
                    speed = test;
                }
            }
            if (restartRemaining > 0 && i > entryIndex && i > origin + 3)
                top -= .078;
            if (resume >= 0 && Math.Abs(cues[i].Offset - resume) < 5)
            {
                top += .13 - .014 * Math.Abs(cues[i].Offset - resume);
                if (close || Math.Abs(cues[origin].Offset - resume) <= 7)
                    local = Math.Max(local, top);
            }
            if (close)
                local = Math.Max(local, top);
            fits[j] = (float)top;
            if (top > best)
            {
                best = top;
                at = i;
                pace = speed;
            }
        }
        if (at < 0)
            return new(-1, pace, 0, 0, 0, resume);
        // Ignore differences of less than a quarter note when computing
        // the runner-up. Such paths represent the same passage.
        for (int j = 0; j < tested; j++)
            if (Math.Abs(cues[candidates[j]].Offset - cues[at].Offset) > 3)
                runner = Math.Max(runner, fits[j]);
        return new(at, pace, best, local, runner, resume);
    }

    // Two strong observations suffice for an unambiguous passage.
    // A plausible continuation needs more evidence before we leave it.
    bool HasConsensus(int at, double time, double pace, bool clear, bool familiar)
    {
        int agreeing = 0,
            reliable = 0;
        for (int j = 0; j < Math.Min(voteCount, votes.Length); j++)
        {
            var vote = votes[(voteCount - 1 - j) % votes.Length];
            double dt = time - vote.Time;
            if (dt > 3.6)
                break;
            if (dt < .10)
                continue;
            if (at <= vote.Index || Math.Abs(pace / vote.Pace - 1) > .19)
                continue;
            double span = (cues[at].Offset - cues[vote.Index].Offset) * pace;
            if (Math.Abs(span - dt) > .111 + .108 * dt)
                continue;
            agreeing++;
            if (vote.Strong)
                reliable++;
        }
        if (agreeing >= (familiar ? 3 : 2) || clear && reliable > 0 && !familiar)
            return true;
        votes[voteCount++ % votes.Length] = new(at, time, pace, clear);
        return false;
    }

    bool TryRelocate(double time)
    {
        int n = Math.Min(History, history);
        if (cues.Length < 5 || cues.Length > MaxSearchCues)
            return false;
        bool open = restartRemaining > 0 || cursor < 0;
        int nearby = BitOperations.PopCount(localMatches & 63);
        if (!open && nearby >= 3 || open && nearby >= 5)
        {
            voteCount = 0;
            return false;
        }
        int latest = (history - 1) % History;
        // Repetition of one pitch shape cannot distinguish between
        // passages. Wait for a change instead of fitting thousands of ties.
        int different = 1;
        while (different < n && signatures[(history - 1 - different) % History] == signatures[latest])
            different++;
        if (different == n)
        {
            voteCount = 0;
            return false;
        }
        int origin = cursor < 0 ? anchor : cursor % cues.Length;
        Span<int> candidates = stackalloc int[MaxCandidates];
        Span<float> fits = stackalloc float[MaxCandidates];
        int tested = CollectCandidates(origin, open, SpectrumAt(latest), candidates, fits);
        if (tested == 0)
            return false;

        var (at, pace, best, local, runner, resume) = RankCandidates(
            origin,
            open,
            n,
            time,
            candidates[..tested],
            fits
        );
        if (at < 0)
            return false;
        if (
            cursor >= 0
            && at > origin
            && cues[at].Offset - cues[origin].Offset > 2 * size
            && (best < runner + .065 || best < local + .16)
        )
            return false;
        if (
            best < (open ? .35 : .74)
            || best < runner + (open ? .022 : .10)
            || best < local + (open ? .062 : .23)
            || Math.Abs(at - origin) <= 3
            || open && nearby >= 4 && local > .55
        )
            return false;

        bool clear = best >= .6 && best > runner + .074 && best > local + .18;
        bool familiar = open && local > .25 && Math.Abs(cues[origin].Offset - resume) <= size && best < local + .25;
        if (!HasConsensus(at, time, pace, clear, familiar))
            return false;

        int index = Math.Max(cursor, 0) / cues.Length * cues.Length + at;
        Commit(index, time, pace, relocation: true);
        relocations++;
        ResetBeam();
        history = restartRemaining = 0;
        localMatches = 0;
        voteCount = 0;
        return true;
    }
}
