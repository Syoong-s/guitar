using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class StringReview
{
    // A pedal can repeat an almost exact copy of the partials *after*
    // the player stops the string. Do not keep that finger occupied.
    // Require the periodic echo in the waveform and a simultaneous
    // step down in the pitched energy and the sustain estimate.
    Detection EchoRelease(Detection n)
    {
        int length = Steps(n);
        if (length < 18)
            return n;
        int first = Start(n);
        Span<float> energy = stackalloc float[251];
        Span<float> held = stackalloc float[251];
        energy[0] = held[0] = 0;
        for (int j = 0; j < length; j++)
        {
            int t = first + j;
            energy[j + 1] = energy[j] + Power(t, n.Pitch, Position(n, t));
            held[j + 1] = held[j] + field.Read(t, n.Pitch, PitchField.Sustain);
        }
        int stop = length;
        float best = .16f;
        for (int j = 10; j + 6 <= length; j++)
        {
            float before = energy[j - 1] - energy[j - 6];
            float after = energy[j + 6] - energy[j + 1];
            if (before < .11f * signal.Reference || after > .77f * before)
                continue;
            float sustain = (held[j - 1] - held[j - 6]) * .2f;
            float drop = sustain - (held[j + 6] - held[j + 1]) * .2f;
            if (sustain < .72f || drop < .24f)
                continue;
            float score = drop * (1 - after / before + .18f);
            if (score > best)
            {
                best = score;
                stop = j;
            }
        }
        return stop == length ? n : Until(n, stop);
    }

    internal readonly record struct ReleaseMaps(
        PluckMap Pickup,
        PluckMap? Context,
        PluckMap? Motion,
        EchoMap Echoes,
        NonGuitarRegions Background
    );

    // A drone continues to sound *at* the frequencies of the notes played
    // above it. Do not hold an extra fret just because those overtones
    // survive. Look for a coordinated fall in support precisely when a new
    // string is picked, and leave real overlapping arpeggios alone.
    internal void OverRingingBass(List<Detection> notes, ReleaseMaps maps, CancellationToken cancel)
    {
        if (maps.Context == null || maps.Motion == null)
            return;
        int earliest = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (
                n.Strength < NoteFusion.Floor
                || n.Pitch < 52
                || n.Duration < .2
                || n.Slide
                || n.Cents?.Any(p => Math.Abs((int)p) >= 60) == true
            )
                continue;
            int j = i + 1;
            while (j < notes.Count && (notes[j].Time < n.Time + .125 || notes[j].Strength < NoteFusion.Floor))
                j++;
            if (j == notes.Count || notes[j].Pitch == n.Pitch || notes[j].Time + .085 > n.Time + n.Duration)
                continue;
            double change = notes[j].Time;
            while (earliest < i && notes[earliest].Time < n.Time - 5)
                earliest++;
            for (int k = i - 1; k >= earliest; k--)
            {
                var bass = notes[k];
                if (
                    bass.Strength < NoteFusion.Floor
                    || bass.Time > n.Time - .1
                    || bass.Time + bass.Duration < change + .04
                    || n.Pitch - bass.Pitch is not (12 or 19 or 24 or 28 or 31 or 34 or 36)
                )
                    continue;
                int first = Start(n),
                    t = Start(notes[j]);
                if (t < first + 6 || t + 6 > field.Frames || t - first > 250)
                    break;
                float high = 0,
                    low = 0,
                    remains = 0;
                for (int h = 2; h <= 5; h++)
                {
                    high += Vote(t - h, n.Pitch);
                    low += Vote(t + h, n.Pitch);
                    remains += field.Read(t + h, n.Pitch, PitchField.Sustain);
                }
                bool masked = remains > .9f * 4 && n.Pitch - notes[j].Pitch is 12 or 19 or 24;
                if (high > .88f * 20 && high - low > (masked ? .3f : .10f) * 20)
                    notes[i] = Until(n, t - first - 1);
                break;
            }
        }
        float Vote(int t, int pitch) =>
            field.Read(t, pitch, PitchField.Sustain)
            + field.Sound(t, pitch)
            + maps.Pickup.Read(t, pitch, PluckMap.Ring)
            + maps.Context.Read(t, pitch, PluckMap.Ring)
            + maps.Motion.Read(t, pitch, PluckMap.Ring);
    }

    // Two sounding strings can supply the harmonics of an absent lower
    // pitch. Distortion generates the difference tone itself. Do not
    // displace the previous bass for that weak common subharmonic unless
    // it has an independent attack or the network confirms its sustain.
    internal void DifferenceTones(List<Detection> notes, CancellationToken cancel)
    {
        for (int i = 0; i < notes.Count; i++)
        {
            if ((i & 127) == 0)
                cancel.ThrowIfCancellationRequested();
            var n = notes[i];
            if (
                n.Pitch >= 52
                || n.Strength is < NoteFusion.Floor or > .94
                || n.Repeated
                || n.Foreground
                || n.Cents?.Any(p => Math.Abs((int)p) >= 60) == true
            )
                continue;
            int t = Start(n);
            bool ringing = false,
                upper = false;
            int at = i;
            while (at > 0 && notes[at - 1].Time > n.Time - 5)
                at--;
            for (; at < notes.Count && notes[at].Time < n.Time + .055; at++)
            {
                var other = notes[at];
                if (other.Strength < .66)
                    continue;
                int gap = other.Pitch - n.Pitch;
                if (other.Time < n.Time - .1 && other.Time + other.Duration > n.Time + .08 && gap is 7 or 12 or 19)
                    ringing = true;
                if (
                    Math.Abs(other.Time - n.Time) < .055
                    && gap is 12 or 19 or 24 or 28 or 31
                    && field.Peak(t, other.Pitch, PitchField.Sustain, 1, 6) > .72f
                )
                    upper = true;
            }
            if (!ringing || !upper || field.Peak(t, n.Pitch, PitchField.Attack) > .94f)
                continue;
            int count = Math.Min(9, Math.Min(Steps(n), field.Frames - t - 1));
            if (count < 3)
                continue;
            float freq = Hertz(Bin(n.Pitch)),
                baseTone = 0,
                level = 0,
                support = 0;
            for (int j = 1; j <= count; j++)
            {
                float v = signal.Find(t + j, freq, 6).Level;
                baseTone += v * v;
                level += signal.Level(t + j) * signal.Level(t + j);
                support += field.Read(t + j, n.Pitch, PitchField.Sustain);
            }
            if (
                baseTone < level * .04f && support < count * .42f
                || baseTone < level * .016f && support < count * .75f
            )
                notes[i] = n with { Strength = .49 };
        }
    }

    // Only protect a settled excursion in the foreground part. A
    // single detuned frame, a narrow vibrato or a release that has
    // finished cannot mask a later pick by the rhythm guitarist.
    internal static bool MovingVoice(Detection note, double from)
    {
        if (!note.Foreground || note.Cents is not { Length: >= 5 } curve || note.Duration < .50)
            return false;
        // Opposing swings over more than three and a half semitones
        // are often two overlapping players or a long slide.
        if (curve.Max() - curve.Min() > 360)
            return false;
        double step = note.Duration / (curve.Length - 1);
        int run = 0;
        for (int k = Math.Max(1, (int)Math.Ceiling((from - note.Time) / step)); k < curve.Length - 1; k++)
        {
            run = Math.Abs((int)curve[k]) >= 92 ? run + 1 : 0;
            if (run >= 3 && run * step >= .10)
                return true;
        }
        return false;
    }

    static Detection Until(Detection n, int stop)
    {
        short[]? curve = null;
        if (n.Cents != null)
        {
            int first = Start(n);
            curve = new short[stop + 1];
            for (int i = 0; i <= stop; i++)
                curve[i] = (short)Math.Round(Position(n, first + i));
        }
        return n with { Duration = stop / (double)Hz, Cents = curve };
    }
}
