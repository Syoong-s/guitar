using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

internal sealed partial class NonGuitarRegions
{
    // A simultaneous bass can hide an entire string attack as the player
    // enters after background effects. Establish the note before grouping
    // the background. The recording may end during this same note.
    void ProtectEntries(
        StereoContext stereo,
        Slice[] slices,
        PluckMap primary,
        PluckMap shape,
        PluckMap attack,
        PluckMap? sideShape,
        CancellationToken cancel
    )
    {
        const int step = Rate / Hz;
        for (int t = Hz; t < sampleCount / step; ++t)
        {
            if (t % Hz == 0)
                cancel.ThrowIfCancellationRequested();
            if (!stereo.JointAttack(t))
                continue;
            int first = t / (Hz / Blocks);
            // Ordinary phrases and already confirmed picks do not need
            // the more permissive delayed onset test.
            if (slices[first].Cue.Clear || first + 1 < slices.Length && slices[first + 1].Cue.Clear)
                continue;
            int background = 0;
            for (int j = first - 1; j >= Math.Max(0, first - 4 * Blocks) && !slices[j].Played; --j)
                if (slices[j].Background)
                    ++background;
            if (background < 3)
                continue;
            int pitch = EntryPitch(slices, t, primary, shape, attack, sideShape);
            if (pitch == 0)
                continue;
            int stop = LowStringEnd(t, pitch, primary, shape, attack, sideShape);
            if (stop == 0)
                continue;
            stop = stereo.Release(t, stop, sharedBass: true);
            if (stop - t < Hz)
                continue;
            int end = Math.Min(stop * step, sampleCount);
            var cue = new StringCue(true, true, t * step, end, pitch);
            picks.Add(cue);
            slices[first] = slices[first] with { Cue = cue };
            for (int j = first + 1; j * Hop < end; ++j)
                if (!slices[j].Played)
                    slices[j] = slices[j] with { Cue = new(true) };
        }
    }

    static int EntryPitch(
        Slice[] slices,
        int t,
        PluckMap primary,
        PluckMap shape,
        PluckMap attack,
        PluckMap? sideShape
    )
    {
        int pitch = 0;
        for (int p = 40; p <= 45; ++p)
        {
            // The side channel can corroborate a weak ensemble vote. It
            // cannot propose a pitch or time on behalf of the channel.
            float raw = attack.Read(t, p);
            float other = Math.Max(primary.Read(t, p), shape.Read(t, p));
            if (sideShape?.Peak(t, p, -1, 1) >= .7f)
            {
                float peak = Math.Max(raw, other);
                if (
                    peak < .6f
                    || Math.Min(raw, other) < .1f
                    || peak
                        < Math.Max(
                            attack.Peak(t, p, -1, 1),
                            Math.Max(primary.Peak(t, p, -1, 1), shape.Peak(t, p, -1, 1))
                        )
                )
                    continue;
            }
            else if (
                raw < .70f
                || raw < attack.Peak(t, p, -1, 1)
                || Math.Max(primary.Peak(t, p, -1, 1), shape.Peak(t, p, -1, 1)) < .25f
            )
                continue;
            // One loud pulse may sound like a string for a few frames.
            // Insist on 800 ms of independent stereo evidence in 2 s.
            int first = t / (Hz / Blocks);
            int spatial = 0;
            for (int j = first; j < Math.Min(slices.Length, first + 2 * Blocks); ++j)
                if ((slices[j].Octaves & (1 << (p - 40))) != 0)
                    ++spatial;
            if (spatial < 4)
                continue;
            if (pitch != 0)
                return 0;
            pitch = p;
        }
        return pitch;
    }

    static int LowStringEnd(
        int t,
        int pitch,
        PluckMap primary,
        PluckMap shape,
        PluckMap attack,
        PluckMap? sideShape
    )
    {
        // The attack model can hear the body before the other two do.
        // Require delayed confirmation, never bridge a second real pick.
        bool confirmed = sideShape?.Peak(t, pitch, -1, 1) >= .7f;
        int stop = t,
            held = 0,
            together = 0;
        for (int k = t; k < t + 5 * Hz && k < stop + Hz / 5; ++k)
        {
            if (
                k >= t + 5
                && attack.Read(k, pitch) >= .7f
                && Math.Max(primary.Read(k, pitch), shape.Read(k, pitch)) > .5f
            )
                break;
            float support = Math.Max(primary.Read(k, pitch, Ring), shape.Read(k, pitch, Ring));
            float sustain = attack.Read(k, pitch, Ring);
            if (confirmed)
            {
                sustain = Math.Max(sustain, support);
                support = sideShape!.Read(k, pitch, Ring);
            }
            // The centered bass can dominate the first half-second.
            // Allow the weaker channel to catch up while both still
            // report the same pitch. These frames do not count as hits.
            if (sustain >= .5f || confirmed && k < t + Hz / 2 && support >= .80f && sustain >= .15f)
                stop = k + 1;
            if (k >= t + 2 * Hz || sustain < .65f)
                continue;
            ++held;
            if (support >= .60f)
                ++together;
        }
        return held >= Hz && together >= Hz / 3 ? stop : 0;
    }
}
