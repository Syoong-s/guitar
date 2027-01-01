using FretStudio.Music;
using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// Two notes an octave apart can both be recognized in the guitar bus,
// yet both part decoders can follow the louder upper partial. Revisit
// only that conflict. Never manufacture a note from a subharmonic.
internal static class VoiceOctaves
{
    const double Together = .05;

    internal static GuitarPair Resolve(IReadOnlyList<Detection> mix, GuitarPair pair, CancellationToken cancel)
    {
        if (pair.Lead.Audio.Review is not { } solo || pair.Rhythm.Audio.Review is not { } backing)
            return pair;

        var lead = pair.Lead.Notes;
        var rhythm = pair.Rhythm.Notes;
        Detection[]? changed = null;
        int ia = 0,
            ib = 0,
            im = 0;
        for (int i = 0; i < lead.Count; )
        {
            cancel.ThrowIfCancellationRequested();
            var first = lead[i];
            int high = first.Pitch,
                low = high - 12;
            // Keep a run of repeated attacks in one register. A contradictory
            // repetition or an independent bend vetoes the entire change.
            int next = i + 1;
            while (next < lead.Count && lead[next].Pitch == high && lead[next].Time - End(lead[next - 1]) <= .12)
                next++;
            int start = i;
            i = next;
            double from = first.Time,
                until = End(lead[next - 1]);
            if (low < 40 || !Steady(first) || next < lead.Count && lead[next].Time < until - .03)
                continue;

            Advance(lead, ref ia, from);
            Advance(rhythm, ref ib, from);
            Advance(mix, ref im, from);
            if (Ringing(lead, ia, start, from))
                continue;

            // Require two recorded pitches in the mix and a doubled upper
            // attack across both parts. Never overwrite a sounding lower
            // string or replace an already verified second string.
            if (
                !Sounding(rhythm, ib, high, first, out var upper)
                || Math.Abs(upper.Time - from) > Together
                || !Sounding(mix, im, low, first, out var root)
                || Math.Abs(root.Time - from) > Together
                || !Sounding(mix, im, high, first, out _)
                || Occupied(lead, ia, low, from, until)
                || Occupied(rhythm, ib, low, from, until)
            )
                continue;

            bool valid = true;
            bool distinct = false;
            for (int j = start; j < next; j++)
            {
                var n = lead[j];
                Advance(rhythm, ref ib, n.Time);
                Advance(mix, ref im, n.Time);
                if (
                    !Steady(n)
                    || n.IndependentFundamental
                    || n.Ring != null
                    || solo.Shared?.ContainsKey((Start(n), high)) == true
                    || !Sounding(rhythm, ib, high, n, out _)
                    || !Sounding(mix, im, low, n, out _)
                )
                {
                    valid = false;
                    break;
                }
                var evidence = Measure(solo, backing, n);
                if (!evidence.Supported)
                {
                    valid = false;
                    break;
                }
                distinct |= evidence.Distinct;
            }
            if (!valid || !distinct)
                continue;
            changed ??= lead.ToArray();
            for (int j = start; j < next; j++)
                changed[j] = lead[j] with { Pitch = low, StringCosts = 0, Ring = null, HoldFrom = null };
        }
        return changed == null ? pair : pair with { Lead = pair.Lead with { Notes = changed } };
    }

    static double End(Detection n) => n.Time + n.Duration;

    static bool Steady(Detection n) =>
        n.Strength >= .65 && n.Duration >= .24 && !n.Slide && n.Cents?.Any(c => Math.Abs((int)c) >= 50) != true;

    static void Advance(IReadOnlyList<Detection> notes, ref int i, double t)
    {
        while (i < notes.Count && End(notes[i]) <= t)
            i++;
    }

    static bool Ringing(IReadOnlyList<Detection> notes, int pos, int end, double t)
    {
        for (int j = pos; j < end; j++)
            if (End(notes[j]) > t + .03)
                return true;
        return false;
    }

    static bool Occupied(IReadOnlyList<Detection> notes, int pos, int pitch, double from, double until)
    {
        for (int i = pos; i < notes.Count && notes[i].Time < until; i++)
            if (notes[i].Pitch == pitch && End(notes[i]) > from)
                return true;
        return false;
    }

    static bool Sounding(IReadOnlyList<Detection> notes, int pos, int pitch, Detection target, out Detection found)
    {
        double through = target.Time + Math.Min(.38, .62 * target.Duration);
        for (int i = pos; i < notes.Count && notes[i].Time <= target.Time + Together; i++)
        {
            var n = notes[i];
            if (n.Pitch == pitch && End(n) >= through && Steady(n))
            {
                found = n;
                return true;
            }
        }
        found = default;
        return false;
    }

    // Reuse the same 50 Hz peak summaries used for final tone fitting.
    // The upper note alone cannot explain sustained odd harmonics of the
    // lower one. Require the lower pitch to be clearer in the lead part
    // and the upper one to have its own support in the backing part.
    static (bool Supported, bool Distinct) Measure(IStringSpectrum solo, IStringSpectrum backing, Detection n)
    {
        int first = Math.Max(0, Start(n) + 2),
            last = Math.Min(Math.Min(solo.Frames, backing.Frames), Start(n) + Math.Min(50, Steps(n)) - 1);
        int heard = 0,
            distinct = 0;
        double hz = Guitar.Hertz(n.Pitch - 12);
        for (int t = first; t < last; t++)
        {
            var a = PartialPower.Read(solo, t, hz);
            if (a.Root < .06 || a.Family < .60)
                continue;
            var b = PartialPower.Read(backing, t, hz);
            if (a.Root < 1.25 * b.Root)
                continue;
            heard++;
            if (a.Odd >= .10 && a.Family >= .80 && b.Second >= .04)
                distinct++;
        }
        return (heard >= 6 && heard * 3 >= last - first, distinct >= 8 && distinct * 3 >= last - first);
    }
}
