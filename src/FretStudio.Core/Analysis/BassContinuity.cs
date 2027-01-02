using static FretStudio.Analysis.NotePath;
using Peak = FretStudio.Analysis.PartialSpectrum.Peak;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // A new chord can give a sustained bass note a new set of upper
    // partials. Check whether the fundamental itself is still oscillating
    // in phase. A pluck can keep its original amplitude and pitch yet reset
    // phase. Leave ambiguous events alone.
    internal bool ContinuousBass(int t, int p)
    {
        if (p > 54 || t < 5 || t + 5 >= signal.Frames)
            return false;
        float hz = Hertz(Bin(p));
        Span<Peak> peaks = stackalloc Peak[11];
        for (int i = 0; i < peaks.Length; i++)
            peaks[i] = signal.Find(t + i - 5, hz, 4.7f + .014f * hz);
        float after = peaks[7].Level + peaks[8].Level + peaks[9].Level;
        float prior = peaks[0].Level + peaks[1].Level + peaks[2].Level;
        float local = Math.Max(signal.Level(t + 1), signal.Level(t + 2));
        if (after < .30f * local || after > 1.22f * prior || local < .035f * signal.Reference)
            return false;
        float low = after / 3,
            high = 0;
        for (int j = 2; j <= 8; j++)
        {
            low = Math.Min(low, peaks[j].Level);
            high = Math.Max(high, peaks[j].Level);
            if (Advance(peaks[j - 1], peaks[j]) > .020f)
                return false;
        }
        if (low < .31f * high)
            return false;
        // Also extrapolate right across the possible attack. The
        // intermediate frequencies closest to a pick are least reliable.
        float rate = (peaks[1].Hz + peaks[2].Hz + peaks[8].Hz + peaks[9].Hz) * .25f;
        return Deviation(peaks[2], peaks[8], rate * (6f / Hz)) < .082f;
    }

    // The initial path is bounded even when a low string is still
    // ringing. Near that limit the higher partials may already have
    // faded. Check the fundamental across the boundary on the actual
    // stereo stem. A pause or phase reset ends this pick permanently.
    RingExtension? LongRelease(Detection note, int first, double until)
    {
        if (note.Pitch > 54 || Math.Abs(note.Duration * Hz - InitialFrames) > 1)
            return null;
        int limit = Math.Min((int)(until * Hz), Math.Min(signal.Frames, Start(note) + RingingPitch.Limit));
        float hz = Hertz(Bin(note.Pitch)),
            radius = hz * .034f + 1.8f;
        var previous = signal.Find(first - 8, hz, radius);
        float threshold = Math.Max(.05f * signal.Reference, .18f * previous.Level);
        if (previous.Level <= threshold)
            return null;
        int t = first - 7;
        double offset = 0;
        for (; t < limit; ++t)
        {
            var wave = signal.Find(t, hz, radius);
            double cents = 1731.23 * (wave.Hz - hz) / hz;
            float attack = field.Read(t, note.Pitch, PitchField.Attack);
            if (
                wave.Level < threshold
                || wave.Level < .58f * previous.Level
                || wave.Level > 1.5f * previous.Level
                || Math.Abs(cents) > 45
                || Math.Abs(wave.Side - previous.Side) > 35
                || Advance(previous, wave) > .023f
                // A weak onset vote during decay may just be a change
                // in the overtones. Check phase across the whole transient.
                || attack > .84f
                || attack > .65f && !ContinuousBass(t, note.Pitch)
                || PartialPower.Read(signal, t, hz).Root < .65
            )
                break;
            if (t >= first)
                offset += cents;
            previous = wave;
        }
        int count = t - first;
        return count >= 10 ? new(t / (double)Hz, .01 * offset / count) : null;
    }

    // A clean ringing string may outlive the other notes in a grip.
    // Only carry the current string as far as the next attack.
    // Check stereo phase and amplitude at 20 ms intervals.
    internal void ContinueString(List<Detection> notes, CancellationToken cancel)
    {
        for (int j = notes.Count - 1; j >= 0; j--)
        {
            if ((j & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[j];
            // A solo and a chord can briefly sound the same pitch.
            // Do not give the chord's long release to the moving solo.
            if (n.Strength < NoteFusion.Floor || n.Foreground || n.Slide || n.Duration is < .48 or > 6)
                continue;
            double end = n.Time + n.Duration;
            // Skip overlapping voices in the same chord. Stop instead
            // of scanning arbitrarily dense passages, or a same-note pick.
            int after = j + 1;
            while (
                after < notes.Count
                && notes[after].Time < end - .045
                && after - j <= 48
                && notes[after].Pitch != n.Pitch
            )
                after++;
            double until = after == notes.Count ? signal.Frames / (double)Hz : notes[after].Time;
            if (until - end < .12 || n.Cents?.Any(c => Math.Abs((int)c) > 50) == true)
                continue;
            int first = (int)Math.Round(end * Hz),
                limit = Math.Min(first + 39, (int)Math.Round(until * Hz));
            // Keep the extension optional until the final fingering can
            // prove that no other string or hand position is displaced.
            if (LongRelease(n, first, until) is { } release)
            {
                notes[j] = n with { Ring = release };
                continue;
            }
            float hz = Hertz(Bin(n.Pitch));
            float radius = hz * .034f + 1.8f;
            var last = signal.Find(first - 4, hz, radius);
            float level = last.Level;
            if (level < .065f * signal.Reference)
                continue;
            int stop = first;
            float sustained = 0,
                pitch = 0,
                share = 0,
                entering = 0,
                leaving = 0;
            for (int t = first - 3; t < limit; t++)
            {
                var wave = signal.Find(t, hz, radius);
                if (
                    wave.Level <= Math.Max(.22f * level, .055f * signal.Reference)
                    || wave.Level < .27f * signal.Level(t)
                    || wave.Level > last.Level * 1.8f
                    || Advance(last, wave) > .052f
                    || field.Read(t, n.Pitch, PitchField.Attack) > .69f
                )
                    break;
                last = wave;
                if (t < first)
                {
                    entering += wave.Level;
                    continue;
                }
                if (t < first + 3)
                    leaving += wave.Level;
                float cents = 1731.23f * (wave.Hz - hz) / hz;
                if (Math.Abs(cents) > 62 || field.Sound(t, n.Pitch, (int)cents) < .24f)
                    break;
                pitch += cents;
                share += wave.Level / signal.Level(t);
                sustained += field.Read(t, n.Pitch, PitchField.Sustain);
                stop = t + 1;
            }
            int count = stop - first;
            // Distorted reverberation can still dominate the spectrum
            // after a mute. Require stable power across the predicted
            // release and agreement throughout the remaining frames.
            if (
                count < 6
                || share < .56f * count
                || sustained < .72f * count
                || leaving < entering * .73f
                || field.Peak(first, n.Pitch, PitchField.Attack, -3, count + 1) > .75f
            )
                continue;
            double finish = stop >= limit - 1 && until - end <= .78 ? until : stop / (double)Hz;
            notes[j] = n with { Ring = new(finish, .01 * pitch / count) };
        }
    }

    internal void BassTies(List<Detection> notes, NotePath path, CancellationToken cancel)
    {
        Span<int> prior = stackalloc int[15];
        prior.Fill(-1);
        int count = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 63) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (n.Pitch <= 54 && n.Strength >= NoteFusion.Floor)
            {
                int index = prior[n.Pitch - 40];
                if (index >= 0)
                {
                    var a = notes[index];
                    double duration = n.Time + n.Duration - a.Time;
                    static bool SteadyBass(Detection x) =>
                        !x.Slide && !x.Foreground && x.Cents?.Any(c => Math.Abs((int)c) >= 60) != true;
                    if (
                        n.Time - a.Time >= .14
                        && duration <= 5
                        && n.Time <= a.Time + a.Duration + .064
                        && SteadyBass(a)
                        && SteadyBass(n)
                        && ContinuousBass(Start(n), n.Pitch)
                    )
                    {
                        bool IsPartial(Detection x) =>
                            x.Strength >= NoteFusion.Floor
                            && x.Pitch - n.Pitch is 12 or 19 or 24 or 28 or 31 or 34 or 36;
                        bool higher = false;
                        for (int j = count - 1; j >= 0 && n.Time - notes[j].Time < .075; j--)
                            higher |= IsPartial(notes[j]);
                        for (int j = i + 1; j < notes.Count && notes[j].Time - n.Time < .075; j++)
                            higher |= IsPartial(notes[j]);
                        if (higher)
                        {
                            var joined = a with { Duration = Math.Max(a.Duration, duration), Cents = null };
                            notes[index] = joined with { Cents = path.Follow(joined, false) };
                            continue;
                        }
                    }
                }
                prior[n.Pitch - 40] = count;
            }
            notes[count++] = n;
        }
        notes.RemoveRange(count, notes.Count - count);
    }
}
