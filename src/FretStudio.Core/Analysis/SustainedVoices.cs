using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// A quiet, steady string can emerge well after the rest of a chord.
// Search the recording in 100 ms steps from low to high. Once we accept
// a string, its upper partials are no longer independent evidence.
internal sealed partial class ChordSustain
{
    const int Step = PluckMap.Hz / 10;
    const ulong Overtones = 1UL << 12 | 1UL << 19 | 1UL << 24 | 1UL << 28 | 1UL << 31;

    static void Reserve(Span<ulong> sounding, Span<ulong> upper, Detection note)
    {
        if (note.Strength < NoteFusion.Floor)
            return;
        int last = Math.Min(sounding.Length - 1, (int)Math.Ceiling((note.Time + note.Duration) * 10));
        for (int i = Math.Max(0, (int)(note.Time * 10)); i <= last; i++)
        {
            int p = (int)Math.Round(note.Pitch - Low + Position(note, i * Step) / 100);
            if ((uint)p < Width)
            {
                sounding[i] |= 1UL << p;
                upper[i] |= Overtones << p;
            }
        }
    }

    // Do not infer a missing string just from the total energy at its
    // pitch. It needs a stable fundamental, at least five independent
    // measurements, and agreement from both sustain detectors.
    struct Ring
    {
        int samples,
            independent,
            firstFree,
            lastFree;
        double sum,
            square,
            level,
            portion,
            tone,
            sustain,
            stage;

        internal readonly double Offset => sum / samples;
        internal readonly double Share => portion / samples;

        internal void Add(Band band, int i, int pitch, bool free, PitchField field, PartEvidence parts)
        {
            if (free)
            {
                if (independent++ == 0)
                    firstFree = i;
                lastFree = i;
            }
            samples++;
            sum += band.Offset;
            square += band.Offset * band.Offset;
            level += band.Level;
            portion += band.Portion;
            int t = i * Step;
            tone += field.Sound(t, pitch);
            sustain += field.Read(t, pitch, PitchField.Sustain);
            stage += Math.Max(
                parts.Stage.Read(t, pitch, PartHead.Sound),
                parts.Isolated?.Read(t, pitch, PartHead.Sound) ?? 0
            );
        }

        internal readonly bool Verified(int pitch, GuitarPart part, ref int first, ref int last)
        {
            if (
                last - first < 5
                || samples < .72 * (last - first + 1)
                || independent < 5
                || independent < .34 * samples
            )
                return false;
            if (
                level < .092 * samples
                || portion < .385 * samples
                || square / samples - Offset * Offset > .0207
                || tone < .78 * samples
                || sustain < .77 * samples
                || stage < .62 * samples
            )
                return false;
            // Low backing notes are particularly prone to bleeding into the solo.
            if (part == GuitarPart.Lead && (pitch < 54 || level < .19 * samples || portion < .52 * samples))
                return false;
            if (firstFree - first > 3)
                first = firstFree;
            if (last - lastFree > 9)
                last = lastFree + 3;
            return true;
        }
    }

    static (double Time, float Weight) FindPick(int frame, int pitch, PitchField field, PartEvidence parts)
    {
        int pick = frame;
        float weight = 0;
        for (int t = Math.Max(0, frame - 14); t <= frame + 6; t++)
        {
            float v =
                .52f * field.Read(t, pitch, PitchField.Attack)
                + .30f * parts.Recovery!.Read(t, pitch)
                + .18f * parts.Read(t, pitch, PartHead.Attack);
            v *= 1 - .019f * Math.Abs(frame - t);
            if (v > weight)
            {
                weight = v;
                pick = t;
            }
        }
        return (pick / (double)PluckMap.Hz, weight);
    }

    // Sample the original portion on its own clock. Stretching a
    // pre-existing curve over the extra tail would retime the vibrato.
    internal static Detection ExtendString(Detection old, double duration, double offset)
    {
        short[] curve = new short[Math.Clamp((int)Math.Round(duration * PluckMap.Hz), 2, 256)];
        for (int i = 0; i < curve.Length; i++)
        {
            double rel = duration * i / (curve.Length - 1);
            curve[i] =
                rel < old.Duration
                    ? (short)Math.Round(Position(old, (old.Time + rel) * PluckMap.Hz))
                    : (short)Math.Round((float)offset * 100);
        }
        return old with { Duration = duration, Cents = curve };
    }

    internal void Search(
        List<Detection> notes,
        PitchField field,
        PartEvidence parts,
        GuitarPart part,
        IReadOnlyList<Detection>? other,
        CancellationToken cancel
    )
    {
        if (parts.Recovery == null)
            return;
        int length = (signal.Frames + Step - 1) / Step;
        var measured = new Band[Width * length];
        var used = new ulong[length];
        var upper = new ulong[length];
        int total = notes.Count;
        List<int>?[] attacks = new List<int>?[Width];
        for (int j = 0; j < total; j++)
        {
            var note = notes[j];
            Reserve(used, upper, note);
            int k = note.Pitch - Low;
            if ((uint)k < Width && note.Strength >= NoteFusion.Floor)
                (attacks[k] ??= []).Add(j);
        }
        if (other != null)
            foreach (var note in other)
                Reserve(used, upper, note);

        // Reuse a single FFT buffer. Even at the 20-minute limit the
        // entire scan keeps fewer than 460,000 compact band summaries.
        for (int i = 0; i < length; i++)
        {
            if ((i & 31) == 0)
                cancel.ThrowIfCancellationRequested();
            Measure(i * Hop - Length / 2, measured.AsSpan(i * Width, Width));
        }
        for (int k = 0; k < Width; k++)
        {
            cancel.ThrowIfCancellationRequested();
            int pitch = k + Low,
                previous = -1,
                next = 0;
            var picks = attacks[k];
            int count = picks?.Count ?? 0;
            ulong bit = 1UL << k;
            bool Candidate(int j)
            {
                var band = measured[j * Width + k];
                return (used[j] & bit) == 0 && band.Level >= .052f && band.Portion >= .21f;
            }
            for (int i = 0; i < length; )
            {
                if (!Candidate(i))
                {
                    i++;
                    continue;
                }
                int first = i,
                    last = i;
                Ring ring = default;
                while (i < length && i - last <= 2)
                {
                    int j = i++;
                    if (!Candidate(j))
                        continue;
                    last = j;
                    ring.Add(measured[j * Width + k], j, pitch, (upper[j] & bit) == 0, field, parts);
                }
                if (!ring.Verified(pitch, part, ref first, ref last))
                    continue;
                var (time, weight) = FindPick(first * Step, pitch, field, parts);
                // The cursor visits each same-pitch attack only once.
                while (next < count && notes[picks![next]].Time <= first * .1 + .04)
                    previous = picks[next++];
                double stop = (last + .69) * .1;
                if (next < count)
                    stop = Math.Min(stop, notes[picks![next]].Time);
                var old = previous < 0 ? default : notes[previous];
                double prior = previous < 0 ? -1 : old.Time + old.Duration;
                bool tie = prior >= first * .1 - .27 && (time - prior < .07 || weight < .76f);
                if (tie && (old.Slide || old.Cents?.Any(c => Math.Abs((int)c) > 50) == true))
                    continue;
                if (!tie && (time - prior < .03 || weight < .345f || stop - time < .45))
                    continue;
                double duration = Math.Min(9.8, stop - (tie ? old.Time : time));
                if (duration < .42 || tie && duration - old.Duration < .35)
                    continue;
                Detection note;
                if (tie)
                    notes[previous] = note = ExtendString(old, duration, ring.Offset);
                else
                {
                    double confidence = Math.Min(.9, .59 + .27 * ring.Share + .12 * weight);
                    note = Evidence(time, pitch, duration, confidence, (float)ring.Offset);
                    note = note with { Restored = true, StringCosts = field.Fingering(note) };
                    previous = notes.Count;
                    notes.Add(note);
                }
                Reserve(used, upper, note);
            }
        }
        if (notes.Count != total)
            notes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }
}
