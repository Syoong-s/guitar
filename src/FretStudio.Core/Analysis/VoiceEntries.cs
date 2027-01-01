using FretStudio.Music;
using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

// Restore an independently picked note that both decoders assigned to
// an already ringing accompaniment string. Never create an onset from
// the spectrum: the stroke and pitch must be present in the guitar mix.
internal static class VoiceEntries
{
    static double End(Detection n) => n.Time + n.Duration;

    internal static GuitarPair Resolve(IReadOnlyList<Detection> mix, GuitarPair pair, CancellationToken cancel)
    {
        if (pair.Lead.Audio.Review is not { } solo || pair.Rhythm.Audio.Review is not { } backing)
            return pair;
        var lead = pair.Lead.Notes;
        var chords = pair.Rhythm.Notes;
        List<Detection>? extra = null;
        int left = 0,
            right = 0;
        for (int i = 0; i < mix.Count; i++)
        {
            var n = mix[i];
            cancel.ThrowIfCancellationRequested();
            if (!Stable(n) || n.Strength < .75 || n.Duration < .46 || n.Ring != null)
                continue;
            double t = n.Time;
            while (left < lead.Count && End(lead[left]) <= t)
                left++;
            double until = left < lead.Count ? Math.Min(End(n), lead[left].Time) : End(n);
            if (until - t < .46 || extra != null && End(extra[^1]) > t)
                continue;
            while (right < chords.Count && End(chords[right]) <= t)
                right++;
            if (!HeldEarlier(chords, right, n, until))
                continue;
            if (LaterStroke(mix, i, until) || !Distinct(solo, backing, n, until))
                continue;
            // Keep the recorded attack, but do not steal time from the
            // next lead note. Level, pan and timbre are refitted from the
            // lead by PerformanceReview once the fingering is assigned.
            var recovered = new Detection(t, until - t, n.Pitch, n.Strength)
            {
                Velocity = n.Velocity,
                Cents =
                    n.Cents is { } cents && until < End(n)
                        ? cents[
                            ..Math.Min(
                                cents.Length,
                                Math.Max(1, (int)Math.Round(cents.Length * (until - t) / n.Duration))
                            )
                        ]
                        : n.Cents,
                Restored = true,
            };
            (extra ??= []).Add(recovered);
        }
        if (extra == null)
            return pair;
        extra.AddRange(lead);
        extra.Sort((a, b) => a.Time.CompareTo(b.Time));
        return pair with { Lead = pair.Lead with { Notes = extra } };
    }

    static bool Stable(Detection n) =>
        n.Strength >= .6 && !n.Slide && n.Cents?.Any(c => Math.Abs((int)c) >= 50) != true;

    static bool HeldEarlier(IReadOnlyList<Detection> chords, int index, Detection n, double until)
    {
        bool earlier = false;
        for (int k = index; k < chords.Count && chords[k].Time < until; k++)
        {
            var a = chords[k];
            if (a.Pitch != n.Pitch || End(a) <= n.Time)
                continue;
            if (earlier || !Stable(a) || n.Time - a.Time < .16 || End(a) < n.Time + .22)
                return false;
            earlier = true;
        }
        return earlier;
    }

    static bool LaterStroke(IReadOnlyList<Detection> mix, int pos, double until)
    {
        for (int k = pos + 1; k < mix.Count && mix[k].Time < until; k++)
            if (mix[k].Pitch == mix[pos].Pitch)
                return true;
        return false;
    }

    // A sustained or leaking fundamental can be loud. An independent
    // entry also needs a new attack in its upper partials, and support
    // for that fundamental in both halves of the rest.
    static bool Distinct(IStringSpectrum solo, IStringSpectrum backing, Detection n, double until)
    {
        int t = Start(n),
            last =
                Math.Min(Math.Min(solo.Frames, backing.Frames), Math.Min((int)(until * PluckMap.Hz), t + 80)) - 1;
        if (t < 8 || last - t < 18)
            return false;
        double hz = Guitar.Hertz(n.Pitch),
            previous = 0,
            attack = 0,
            body = 0,
            reference = 0;
        for (int f = t - 8; f < t - 1; f++)
            previous = Math.Max(previous, PartialPower.Read(solo, f, hz).Overtones);
        int clear = 0,
            held = 0;
        for (int f = t; f < last; f++)
        {
            var a = PartialPower.Read(solo, f, hz);
            var b = PartialPower.Read(backing, f, hz);
            if (f <= t + 6)
                attack = Math.Max(attack, a.Overtones);
            if (f < t + 2)
                continue;
            body += a.Family;
            reference += b.Family;
            if (a.Family >= .6 && a.Odd >= .15 && a.Root >= .06 && a.Family >= b.Family * 1.5)
            {
                clear++;
                if (2 * f > t + last)
                    held++;
            }
        }
        int frames = last - t - 2;
        return attack > Math.Max(.0001, previous * 4)
            && body >= .58 * frames
            && body > 1.65 * reference
            && clear * 3 >= frames
            && held * 8 >= frames
            && (clear - held) * 8 >= frames;
    }
}
