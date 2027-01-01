namespace FretStudio.Analysis;

// An amp or pedal can send most of a quiet guitar to the effects bus.
// Recover the stereo return only where several confident attacks went
// missing from the instrument track, with independent local and song-wide
// checks. The ordinary single-note repairs are kept at their original gain.
internal static class EffectBlend
{
    // The short return window is a guard against adding unrelated keyboard
    // and room sound. A held note can last much longer. Only continue an
    // already audible return while two models still hear that same note
    // across the wider instrument bus. A new pick ends the exception.
    internal static void Sustain(float[] mask, Detection[] notes, PluckMap pickup, PluckMap motion, PluckMap? broad)
    {
        const int Hz = PluckMap.Hz;
        for (int i = 0; i < notes.Length; i++)
        {
            var n = notes[i];
            if (n.Duration < .72 || n.Strength < .70)
                continue;
            int first = NotePath.Start(n);
            int end = Math.Min(pickup.Frames, first + NotePath.Steps(n));
            for (int j = i + 1; j < notes.Length; j++)
                if (notes[j].Time > n.Time + .065)
                {
                    end = Math.Min(end, NotePath.Start(notes[j]));
                    break;
                }
            if (end - first < Hz * .68)
                continue;
            int t = Math.Min(end - 1, mask.Length / 2 - 1);
            while (t > first && mask[t * 2] < .92f)
                t--;
            if (t < first + Hz * .25 || end - t < 6)
                continue;
            int stop = t;
            for (int k = t; k < end; k++)
            {
                float p = pickup.Read(k, n.Pitch, PluckMap.Ring);
                // The separator can temporarily classify a quiet string as
                // keyboard. Still require the technique model to agree on
                // the guitar + effects signal without the keyboard channel.
                if (broad != null)
                    p = Math.Max(p, .80f * broad.Read(k, n.Pitch, PluckMap.Ring));
                float q = motion.Read(k, n.Pitch, PluckMap.Ring);
                if (pickup.Read(k, n.Pitch) > .75f || k - stop > 2)
                    break;
                if (p > .62f && q > .70f)
                    stop = k + 1;
            }
            if (stop - t < 5)
                continue;
            for (int k = t * 2; k < Math.Min(mask.Length, stop * 2 + 9); k++)
                mask[k] = Math.Max(mask[k], Math.Min(1, (stop * 2 + 9 - k) / 9f));
        }
    }

    const int Span = 4 * PluckMap.Hz;
    const int Taper = 8;

    internal static void Extend(float[] mask, PartEvidence parts, CancellationToken cancel)
    {
        if (parts.Isolated is not { } isolated)
            return;
        var stage = parts.Stage;
        int n = stage.Frames;
        var counts = new int[n + 1];
        var lost = new double[n + 1];
        for (int t = 0; t < n; t++)
        {
            if ((t & 255) == 0)
                cancel.ThrowIfCancellationRequested();
            counts[t + 1] = counts[t];
            lost[t + 1] = lost[t];
            for (int k = 40; k <= 88; k++)
            {
                double attack = stage.Read(t, k, PartHead.Attack);
                if (
                    attack < .80
                    || stage.Peak(t, k, PartHead.Attack, -2, -1) >= attack
                    || stage.Peak(t, k, PartHead.Attack, 1, 2) > attack
                    || stage.Peak(t, k, PartHead.Sound, 1, 5) < .75
                )
                    continue;
                counts[t + 1]++;
                lost[t + 1] += Math.Clamp((attack - isolated.Peak(t, k, PartHead.Attack) - .16) * 1.9, 0, 1);
            }
        }
        if (lost[n] < 3)
            return;
        double overall = Math.Clamp((lost[n] / counts[n] - .025) * 39, 0, 1);
        var gain = new double[n + 1];
        for (int t = 0; t < n; t++)
        {
            int lo = Math.Max(0, t - Span),
                hi = Math.Min(n, t + Span + 1);
            double rate = (lost[hi] - lost[lo]) / Math.Max(8, counts[hi] - counts[lo]);
            double likely = Math.Max(overall, Math.Clamp((rate - .26) * 4, 0, 1));
            // A weak player can disappear for several beats between
            // two clearly displaced attacks. Carry part of the longer
            // phrase's evidence through this valley, but require local
            // support too. Do not turn a single return into a song-wide bed.
            int before = Math.Max(0, t - 2 * Span),
                after = Math.Min(n, t + 2 * Span + 1);
            double context = (lost[after] - lost[before]) / Math.Max(12, counts[after] - counts[before]);
            double support = Math.Clamp(rate * 60, 0, 1) * Math.Clamp((context - .025) * 12, 0, 1);
            double strength = Math.Max(support, Math.Clamp((rate - .032) * 15, 0, 1));
            // Cover only an active phrase. Silence between sections must
            // stay silent even when the preceding return was very loud.
            bool active = counts[Math.Min(n, t + 31)] != counts[Math.Max(0, t - 30)];
            gain[t + 1] = gain[t] + (active ? likely * strength : 0);
        }
        for (int i = 0; i < mask.Length; i++)
        {
            int t = Math.Min(i / 2, n - 1);
            int lo = Math.Max(0, t - Taper),
                hi = Math.Min(n, t + Taper + 1);
            mask[i] = Math.Max(mask[i], (float)((gain[hi] - gain[lo]) / (hi - lo)));
        }
    }
}
