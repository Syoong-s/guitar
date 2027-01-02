using FretStudio.Music;
using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // Over a chord the mix tracker sometimes stops at the first valley
    // of a wide vibrato. Protect it during reduction only if the lead and
    // mix both heard the pick and the same motion for several frames.
    internal static void PreserveLead(List<Detection> mix, IReadOnlyList<Detection> lead, CancellationToken cancel)
    {
        int first = 0;
        for (int i = 0; i < mix.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = mix[i];
            if (
                n.Foreground
                || n.Slide
                || n.Duration < .3
                || n.Velocity < 60
                || n.Strength < NoteFusion.Floor
                || n.Cents == null
                || !StringGesture.NeedsFinger(n.Cents, n.Duration)
            )
                continue;
            while (first < lead.Count && lead[first].Time < n.Time - .05)
                first++;
            for (int j = first; j < lead.Count && lead[j].Time <= n.Time + .05; j++)
            {
                var solo = lead[j];
                if (
                    solo.Pitch != n.Pitch
                    || solo.Slide
                    || solo.Cents == null
                    || solo.Duration < .3
                    || solo.Strength < NoteFusion.Floor
                    || solo.Velocity < 60
                )
                    continue;
                int agree = 0,
                    total = 0;
                int limit = Math.Min(Start(n) + Steps(n), Start(solo) + Steps(solo));
                for (int t = Math.Max(Start(n), Start(solo)); t < limit; t++)
                {
                    float a = Position(n, t),
                        b = Position(solo, t);
                    if (Math.Max(Math.Abs(a), Math.Abs(b)) < 55)
                        continue;
                    total++;
                    if (Math.Min(Math.Abs(a), Math.Abs(b)) >= 55 && Math.Abs(a - b) < 30)
                        agree++;
                }
                if (agree < 3 || agree * 2 < total)
                    continue;
                var kept = n with { Foreground = true };
                double end = solo.Time + solo.Duration;
                bool repicked = false;
                for (int k = i + 1; k < mix.Count && mix[k].Time < end - .04; k++)
                    if (
                        mix[k].Pitch == n.Pitch
                        && mix[k].Time > n.Time + .06
                        && mix[k].Strength >= NoteFusion.Floor
                    )
                    {
                        repicked = true;
                        break;
                    }
                if (!repicked && end > n.Time + n.Duration + .08)
                    kept = kept with
                    {
                        Duration = end - n.Time,
                        Cents = solo.Cents,
                        Expression = solo.Expression,
                        Harmonics = solo.Harmonics,
                        Ring = null,
                    };
                mix[i] = kept;
                break;
            }
        }
    }

    // A heavily driven string can carry most of its power on the third
    // or fourth partial. Check that the other partials of the lower
    // string share its pitch and motion, even when the fundamental dips
    // below the backing. A separate upper attack vetoes reassignment.
    bool SharedMotion(Detection upper, int order)
    {
        int first = Start(upper);
        int length = Math.Min(70, Steps(upper));
        int body = 0,
            moving = 0,
            joined = 0;
        double baseHz = Guitar.Hertz(upper.Pitch) / order;
        for (int t = first + 1; t < first + length; t++)
        {
            float cents = Position(upper, t);
            float f = (float)(baseHz * Math.Pow(2, cents / 1200));
            int separate = 0;
            bool odd = false;
            for (int h = 1; h <= 10; h++)
            {
                if (h % order == 0)
                    continue;
                float hz = f * h * (1 + .000012f * (h * h - 1));
                if (hz > 7600)
                    break;
                float width = Math.Min(.31f * f, 3 + .012f * hz);
                if (signal.Find(t, hz, width).Level < .046f * signal.Reference)
                    continue;
                separate++;
                if ((h & 1) == 1)
                    odd = true;
            }
            if (separate >= 3 && odd)
                body++;
            if (Math.Abs(cents) < 55)
                continue;
            moving++;
            if (separate >= 2 && odd)
                joined++;
        }
        return body >= .44 * length && (moving < 3 || joined >= .44 * moving);
    }

    static int PartialOrder(int distance) =>
        distance switch
        {
            19 => 3,
            24 => 4,
            28 => 5,
            31 => 6,
            _ => 0,
        };

    // Two nearly simultaneous attacks can still be independent players.
    // Allow a one-hop difference in the measured release only if the
    // frames in common follow the same fluctuations of pitch.
    static bool SameString(Detection root, Detection upper, int order)
    {
        if (root.Cents == null || upper.Cents == null)
            return false;
        int from = Math.Max(Start(root), Start(upper));
        int end = Math.Min(Start(root) + Steps(root), Start(upper) + Steps(upper));
        double offset = (upper.Pitch - root.Pitch) * 100 - 1200 * Math.Log2(order);
        int agree = 0;
        for (int t = from; t < end; t++)
            if (Math.Abs(Position(root, t) - Position(upper, t) - offset) <= 18)
                agree++;
        return agree >= 6 && agree >= .78 * (end - from);
    }

    internal void SingingPartials(
        List<Detection> notes,
        PartEvidence evidence,
        CancellationToken cancel,
        IReadOnlyList<Detection>? lead = null
    )
    {
        if (evidence.Support is not { } votes || evidence.Recovery is not { } recovery)
            return;
        for (int i = notes.Count - 1; i >= 0; i--)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var upper = notes[i];
            int p = upper.Pitch,
                t = Start(upper);
            if (
                p < 72
                || upper.IndependentFundamental
                || upper.Slide
                || upper.Repeated
                || upper.PhaseReset
                || upper.Duration < .10
                || upper.Strength < NoteFusion.Floor
                || votes.Likelihood(t, p, GuitarPart.Mix, 3) > .37f
                || votes.Likelihood(t, p, GuitarPart.Lead, 3) > .34f
                || recovery.Peak(t, p, -3, 3) > .28f
                || evidence.Stage.Peak(t, p, PartHead.Attack) > .79f
            )
                continue;
            int start = i;
            while (start > 0 && notes[start - 1].Time >= upper.Time - .05)
                start--;
            bool removed = false;
            for (int k = start; k < notes.Count && notes[k].Time <= upper.Time + .05; k++)
            {
                var root = notes[k];
                int order = PartialOrder(p - root.Pitch);
                if (
                    order == 0
                    || root.Strength < .62
                    || root.Duration + .02 < upper.Duration * .72
                    || root.Slide
                    || recovery.Peak(t, root.Pitch, -3, 3) < .52f
                    || votes.Likelihood(t, root.Pitch, GuitarPart.Mix, 3) < .46f
                    || !SharedMotion(upper, order)
                )
                    continue;
                bool together = SameString(root, upper, order);
                if (root.Duration < upper.Duration * .72 && !together)
                    continue;
                // If the louder partial tracked the vibrato but the lower
                // estimate ran into the next chord, keep the observed
                // movement and place it on its actual string.
                if (
                    upper.Cents is { Length: >= 8 } curve
                    && upper.Velocity > root.Velocity
                    && curve.Max() - curve.Min() >= 80
                    && root.Duration <= upper.Duration + .36
                    && root.Cents is { } lower
                    && lower.Max() - lower.Min() > curve.Max() - curve.Min() + 90
                )
                {
                    double offset = (p - root.Pitch) * 100 - 1200 * Math.Log2(order);
                    notes[k] = root with
                    {
                        Cents = Array.ConvertAll(curve, v => (short)Math.Clamp(Math.Round(v + offset), -400, 400)),
                        Duration = upper.Duration,
                        Velocity = upper.Velocity,
                        Ring = null,
                        HoldFrom = null,
                    };
                }
                else if (together && upper.Velocity > root.Velocity)
                    notes[k] = root with { Velocity = upper.Velocity };
                notes.RemoveAt(i);
                removed = true;
                break;
            }
            // The combined detector can keep only the loud upper
            // partial. In that case reuse a verified lead attack, never
            // infer an absent root from an octave interval alone.
            if (removed || lead == null || votes.Likelihood(t, p, GuitarPart.Rhythm, 3) > .34f)
                continue;
            for (
                int k = LowerBound(lead, upper.Time - .05);
                k < lead.Count && lead[k].Time <= upper.Time + .05;
                k++
            )
            {
                var root = lead[k];
                int order = PartialOrder(p - root.Pitch);
                if (
                    order == 0
                    || root.Strength < .62
                    || root.Slide
                    || root.Duration + .02 < upper.Duration * .72
                    || recovery.Peak(t, root.Pitch, -3, 3) < .70f
                    || votes.Likelihood(t, root.Pitch, GuitarPart.Mix, 3) < .64f
                    || !SameString(root, upper, order)
                    || !SharedMotion(upper, order)
                )
                    continue;
                bool present = false;
                for (int j = start; j < notes.Count && notes[j].Time <= upper.Time + .05; j++)
                    if (notes[j].Pitch == root.Pitch)
                    {
                        present = true;
                        break;
                    }
                if (!present)
                    notes[i] = root with
                    {
                        Time = upper.Time,
                        Foreground = true,
                        Velocity = Math.Max(upper.Velocity, root.Velocity),
                    };
                break;
            }
        }

        static int LowerBound(IReadOnlyList<Detection> list, double time)
        {
            int a = 0,
                b = list.Count;
            while (a < b)
            {
                int mid = (a + b) / 2;
                if (list[mid].Time < time)
                    a = mid + 1;
                else
                    b = mid;
            }
            return a;
        }
    }

    // A held chord on the other guitar can leak a soft duplicate under
    // the singing note. Only reject it when both the other player's note
    // and a distinct, stronger attack on this instrument are present.
    internal static void RejectBleed(
        List<Detection> lead,
        IReadOnlyList<Detection> backing,
        PartEvidence parts,
        CancellationToken cancel
    )
    {
        int cursor = 0;
        List<int>? removed = null;
        for (int i = 0; i < lead.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var note = lead[i];
            int t = Start(note),
                pitch = note.Pitch;
            while (cursor < backing.Count && backing[cursor].Time + backing[cursor].Duration < note.Time - .05)
                cursor++;
            bool drop = false;
            if (
                note.Velocity is > 0 and <= 49
                && !note.IndependentFundamental
                && !note.PhaseReset
                && !note.Repeated
                && note.HoldFrom == null
                && !note.Slide
                && note.Cents?.Any(v => Math.Abs((int)v) >= 60) != true
                && parts.Support is { } support
                && support.Likelihood(t, pitch, GuitarPart.Lead, 3) < .35f
            )
            {
                for (int j = cursor; j < backing.Count && backing[j].Time <= note.Time + .05; j++)
                {
                    var other = backing[j];
                    if (
                        other.Pitch != pitch
                        || other.Velocity < note.Velocity * 1.85
                        || other.Strength < .68
                        || other.Time + other.Duration < note.Time + .14
                    )
                        continue;
                    bool coincident =
                        Math.Abs(other.Time - note.Time) <= .052
                        && note.Velocity <= 32
                        && support.Likelihood(t, pitch, GuitarPart.Rhythm, 3)
                            >= support.Likelihood(t, pitch, GuitarPart.Lead, 3);
                    bool leaking =
                        other.Time < note.Time - .3
                        && parts.Stage.Peak(t, pitch, PartHead.Attack) < .45f
                        && support.Likelihood(t, pitch, GuitarPart.Mix, 3) < .44f;
                    if (!coincident && !leaking)
                        continue;
                    int k = i;
                    while (k > 0 && lead[k - 1].Time >= note.Time - .55)
                        k--;
                    for (; k < lead.Count && lead[k].Time <= note.Time + .055; k++)
                    {
                        var main = lead[k];
                        if (
                            main.Pitch <= pitch
                            || main.Strength < .76
                            || main.Velocity < Math.Max(58, note.Velocity * 1.4)
                        )
                            continue;
                        if (
                            coincident && Math.Abs(main.Time - note.Time) <= .055
                            || leaking && main.Pitch - pitch == 12 && main.Time + main.Duration > note.Time + .12
                        )
                        {
                            drop = true;
                            break;
                        }
                    }
                    if (drop)
                        break;
                }
            }
            if (drop)
                (removed ??= []).Add(i);
        }
        if (removed != null && removed.Count < lead.Count)
            for (int k = removed.Count - 1; k >= 0; k--)
                lead.RemoveAt(removed[k]);
    }

    internal static void LeadRepicks(List<Detection> lead, PartEvidence parts, CancellationToken cancel)
    {
        // A confirmed repick stops the previous note at the original time,
        // including across a bar line. Do not cut an independent unison
        // bend or a second string that has been verified separately.
        Span<int> next = stackalloc int[PluckMap.Pitches];
        next.Fill(-1);
        for (int i = lead.Count - 1; i >= 0; i--)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var a = lead[i];
            int k = a.Pitch - 40;
            int j = next[k];
            next[k] = i;
            if (j < 0)
                continue;
            var b = lead[j];
            double length = b.Time - a.Time;
            if (
                a.Slide
                || b.Slide
                || a.IndependentFundamental
                || b.IndependentFundamental
                || length < .095
                || length + .035 >= a.Duration
                || b.Strength < .72
                || b.HoldFrom != null
                || parts.Stage.Peak(Start(b), b.Pitch, PartHead.Attack) < .73f
                || Math.Abs(Position(a, Start(b))) >= 50
                || Math.Abs(Position(b, Start(b))) >= 50
            )
                continue;
            bool different = false;
            for (int frame = Start(b) + 1; frame < Math.Min(Start(a) + Steps(a), Start(b) + Steps(b)); frame++)
                if (Math.Abs(Position(a, frame) - Position(b, frame)) > 62)
                {
                    different = true;
                    break;
                }
            if (different)
                continue;
            var curve = a.Cents;
            if (curve != null)
            {
                int n = (int)Math.Round(length / a.Duration * (curve.Length - 1)) + 1;
                curve = curve[..Math.Min(curve.Length, n)];
            }
            lead[i] = a with { Duration = length, Cents = curve, Expression = null, Harmonics = null, Ring = null };
        }
    }
}
