namespace FretStudio.Analysis;

// These heads share the pickup's 20 ms frame and MIDI 40..88 grid. Keep
// unquantized logits only while processing one window.
internal enum PartHead
{
    Attack,
    Sound,
    Moving,
    Shift,
    Lead,
    LeadSound,
    Rhythm,
    RhythmSound,
}

internal sealed class PartMap(int frames, bool includeMask)
{
    internal const int Heads = 8;
    internal int Frames => frames;
    readonly byte[] notes = new byte[checked(frames * PluckMap.Pitches * Heads)];
    readonly byte[] mask = includeMask ? new byte[checked(frames * PickupFeatures.Bins)] : [];

    internal float Read(int frame, int pitch, PartHead head)
    {
        if ((uint)frame >= frames || (uint)(pitch - 40) >= PluckMap.Pitches)
            return 0;
        return notes[((int)head * frames + frame) * PluckMap.Pitches + pitch - 40] / 255f;
    }

    internal float Peak(int frame, int pitch, PartHead head, int first = -2, int last = 2)
    {
        float best = 0;
        for (int i = first; i <= last; i++)
            best = Math.Max(best, Read(frame + i, pitch, head));
        return best;
    }

    internal ReadOnlySpan<byte> Mask(int frame) =>
        mask.AsSpan(Math.Clamp(frame, 0, frames - 1) * PickupFeatures.Bins, PickupFeatures.Bins);

    internal static void Copy(ReadOnlySpan<float> source, Span<byte> target)
    {
        for (int i = 0; i < target.Length; i++)
        {
            float value = source[i];
            if (!float.IsFinite(value))
                throw new InvalidDataException("吉他声部分析返回了无效值。");
            target[i] = (byte)MathF.Round(255 / (1 + MathF.Exp(-value)));
        }
    }

    internal void Window(int first, Span<float> target) => PartSupport.Window(notes, frames, first, target);

    internal void Append(int first, ReadOnlySpan<float> logits, ReadOnlySpan<float> weights)
    {
        int count = Math.Min(PickupFeatures.Valid, frames - first);
        for (int head = 0; head < Heads; head++)
        {
            int start = (head * PickupFeatures.Frames + PickupFeatures.Context) * PluckMap.Pitches;
            int offset = (head * frames + first) * PluckMap.Pitches;
            Copy(logits[start..], notes.AsSpan(offset, count * PluckMap.Pitches));
        }
        if (mask.Length > 0)
            Copy(
                weights[(PickupFeatures.Context * PickupFeatures.Bins)..],
                mask.AsSpan(first * PickupFeatures.Bins, count * PickupFeatures.Bins)
            );
    }
}

internal sealed record VoiceChecks(PluckMap Lead, PluckMap Rhythm);

internal sealed record PartEvidence(PartMap Stage, PartMap? Isolated)
{
    internal Func<GuitarPreview, GuitarPart, CancellationToken, PitchField>? Track { get; init; }
    internal PartSupport? Support { get; init; }
    internal PartPan? Pan { get; init; }
    internal PluckMap? Recovery { get; init; }
    internal Func<GuitarPreview, GuitarPreview, CancellationToken, VoiceChecks>? Check { get; init; }

    internal float Read(int frame, int pitch, PartHead head)
    {
        float a = Stage.Read(frame, pitch, head);
        return Isolated == null ? a : .72f * a + .28f * Isolated.Read(frame, pitch, head);
    }

    internal float Peak(int frame, int pitch, PartHead head, int from = -2, int to = 2)
    {
        float a = Stage.Peak(frame, pitch, head, from, to);
        return Isolated == null ? a : .72f * a + .28f * Isolated.Peak(frame, pitch, head, from, to);
    }

    internal (double Lead, double Rhythm) Voices(int frame, int pitch)
    {
        double lead = 0,
            rhythm = 0;
        for (int i = 1; i <= 7; i++)
        {
            lead += Read(frame + i, pitch, PartHead.LeadSound);
            rhythm += Read(frame + i, pitch, PartHead.RhythmSound);
        }
        return (
            (Peak(frame, pitch, PartHead.Lead) + .11 * lead) / 1.77,
            (Peak(frame, pitch, PartHead.Rhythm) + .11 * rhythm) / 1.77
        );
    }

    // A voice classifier can label a fast solo in the middle of a chord
    // as rhythm. Recheck sustained overlap from stereo locations. Require
    // independent, widely spaced attacks agreeing with both role labels
    // as well as multiple notes sounding together on the opposite sides.
    bool DistinctPositions(IReadOnlyList<Detection> notes)
    {
        if (Pan == null)
            return false;
        Pan.Learn(notes, this);
        int lead = 0,
            rhythm = 0,
            lastLead = -6,
            lastRhythm = -6;
        int leadEnd = -1,
            rhythmEnd = -1,
            contacts = 0,
            lastContact = -8;
        foreach (var n in notes)
        {
            int t = (int)Math.Round(n.Time * PluckMap.Hz);
            if (n.Strength < NoteFusion.Floor || (uint)t >= (uint)Stage.Frames)
                continue;
            float side = Pan.Location(t, n.Pitch);
            if (Math.Abs(side) < .4f)
                continue;
            var (a, b) = Voices(t, n.Pitch);
            int end = t + (int)Math.Round(Math.Min(n.Duration, 1) * PluckMap.Hz);
            if (side > 0)
            {
                leadEnd = Math.Max(leadEnd, end);
                if (a - b > .35 && t - lastLead >= 6)
                {
                    lead++;
                    lastLead = t;
                }
            }
            else
            {
                rhythmEnd = Math.Max(rhythmEnd, end);
                if (b - a > .35 && t - lastRhythm >= 6)
                {
                    rhythm++;
                    lastRhythm = t;
                }
            }
            if (t - lastContact >= 8 && Math.Min(leadEnd, rhythmEnd) >= t + 4)
            {
                contacts++;
                lastContact = t;
            }
            if (lead >= 4 && rhythm >= 4 && contacts >= 3)
                return true;
        }
        return false;
    }

    internal bool Overlaps(IReadOnlyList<Detection> notes, bool dry = false)
    {
        // Alternating solo and chord sections are not evidence of overdubs.
        // Require several independently sustained, simultaneous entrances.
        int lead = 0,
            rhythm = 0,
            overlaps = 0,
            length = 0;
        int lastLead = -1,
            lastRhythm = -1,
            lastOverlap = -10,
            until = -1;
        foreach (var n in notes)
        {
            if (n.Strength < NoteFusion.Floor)
                continue;
            int t = (int)Math.Round(n.Time * PluckMap.Hz);
            var (a, b) = Voices(t, n.Pitch);
            if (Math.Abs(a - b) < .36)
                continue;
            int end = t + (int)Math.Round(Math.Min(1, n.Duration) * PluckMap.Hz);
            if (a > b)
            {
                lead++;
                lastLead = Math.Max(lastLead, end);
            }
            else
            {
                rhythm++;
                lastRhythm = Math.Max(lastRhythm, end);
            }
            int stop = Math.Min(lastLead, lastRhythm);
            if (stop < t + 3)
                continue;
            length += Math.Max(0, stop - Math.Max(t, until));
            until = Math.Max(stop, until);
            if (lastOverlap + 6 < t)
            {
                overlaps++;
                lastOverlap = t;
            }
        }
        if (Math.Min(lead, rhythm) < 4)
            return false;
        // On a dry mono take, arpeggios and bass notes held under a
        // moving melody often look like two players. In the absence of
        // spatial cues, require substantially more sustained polyphony.
        if (dry)
            return overlaps >= 6 && length >= Math.Max(55, Stage.Frames * .24);
        if (overlaps >= 4 && length >= Math.Min(105, Math.Max(22, Stage.Frames / 10)))
            return true;
        if (Isolated == null || length < 18 || overlaps < 2)
            return false;
        if (DistinctPositions(notes))
            return true;
        if (length < 24)
            return false;

        // A quiet rhythm can vanish from the combined tab during a solo.
        // Check for another sustained pitch in the underlying observations
        // at several independent attacks, in both directions. A single
        // chord, an octave doubling or a few reverb tails are insufficient.
        int overLead = 0,
            overRhythm = 0;
        lastLead = lastRhythm = -10;
        foreach (var n in notes)
        {
            if (n.Strength < NoteFusion.Floor)
                continue;
            int t = (int)Math.Round(n.Time * PluckMap.Hz);
            var (a, b) = Voices(t, n.Pitch);
            if (Math.Abs(a - b) < .42 || t - (a > b ? lastLead : lastRhythm) < 6)
                continue;
            var head = a > b ? PartHead.RhythmSound : PartHead.LeadSound;
            for (int k = 40; k <= 88; k++)
            {
                if (k == n.Pitch || Math.Abs(k - n.Pitch) == 12 || Read(t + 3, k, head) < .77)
                    continue;
                double sustained = 0;
                for (int j = 1; j <= 6; j++)
                    sustained += Read(t + j, k, head);
                if (sustained < 4.68)
                    continue;
                if (a > b)
                {
                    overRhythm++;
                    lastLead = t;
                }
                else
                {
                    overLead++;
                    lastRhythm = t;
                }
                if (overLead >= 3 && overRhythm >= 3)
                    return true;
                break;
            }
        }
        return false;
    }
}
