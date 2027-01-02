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

    // A pedal can divert the *tail* of a note while its attack is
    // still clear in the isolated guitar. Look for a sustained deficit
    // in a phrase with two independently identified players. Dense,
    // uncertain bands (e.g. keyboards and cymbals) must not qualify.
    struct Activity
    {
        public int Sounds,
            Clear,
            Deficit,
            Both;

        internal readonly double Return(Activity before)
        {
            int sounds = Sounds - before.Sounds,
                clear = Clear - before.Clear;
            int missing = Deficit - before.Deficit;
            if (sounds < 50 || missing < 6 || Both - before.Both < 20 || clear == 0)
                return 0;
            double trust = Math.Clamp((clear / (double)sounds - .62) * 6, 0, 1);
            return trust * Math.Clamp((missing / (double)clear - .005) * 32, 0, 1);
        }
    }

    internal static void Extend(float[] mask, PartEvidence parts, CancellationToken cancel)
    {
        if (parts.Isolated is not { } isolated)
            return;
        var stage = parts.Stage;
        int n = stage.Frames;
        var counts = new int[n + 1];
        var lost = new double[n + 1];
        var activity = new Activity[n + 1];
        for (int t = 0; t < n; t++)
        {
            if ((t & 255) == 0)
                cancel.ThrowIfCancellationRequested();
            counts[t + 1] = counts[t];
            lost[t + 1] = lost[t];
            ref var frame = ref activity[t + 1];
            frame = activity[t];
            bool lead = false,
                backing = false;
            for (int k = 40; k <= 88; k++)
            {
                if (stage.Read(t, k, PartHead.Sound) > .67f)
                {
                    frame.Sounds++;
                    float a = stage.Read(t, k, PartHead.LeadSound),
                        b = stage.Read(t, k, PartHead.RhythmSound);
                    if (Math.Max(a, b) > .90f)
                    {
                        frame.Clear++;
                        if (isolated.Read(t, k, PartHead.Sound) < .58f)
                            frame.Deficit++;
                        if (a > b + .25f)
                            lead = true;
                        else if (b > a + .25f)
                            backing = true;
                    }
                }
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
            if (lead && backing)
                frame.Both++;
        }
        if (counts[n] < 3 || lost[n] < 3 && activity[n].Deficit < 6)
            return;
        double overall = lost[n] < 3 ? 0 : Math.Clamp((lost[n] / counts[n] - .025) * 39, 0, 1);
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
            double attacks = lost[n] >= 3 ? likely * strength : 0;
            double sustain = activity[hi].Return(activity[lo]);
            gain[t + 1] = gain[t] + (active ? Math.Max(attacks, sustain) : 0);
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
