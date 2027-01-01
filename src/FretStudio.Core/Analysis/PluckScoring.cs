using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

internal sealed partial class PluckConsensus
{
    // Compare each candidate with the evidence available in the selected
    // mode. These margins rank hypotheses, they are not probabilities.
    // A small negative margin can still be auditioned in the full chord
    // version, but never retriggers a held note in the recommended tab.
    (double Margin, double Support, bool MixStroke) RateAttack(
        Proposal p,
        Pulse pulse,
        StringTrace trace,
        double rise,
        double relativeLevel,
        double bp,
        bool ringing,
        Detection? octaveBelow
    )
    {
        double support = pulse.Support(p.Time);
        // A swung pickup or a syncopated bass can be off the main
        // subdivision. Strong, corroborated evidence overrides the grid.
        if (
            support < 0
            && (!ringing || p.Repeated)
            && p.Score > .92
            && p.Body > .8
            && (rise > 4 || p.Repeated)
            && (p.InGuitar > .91 || p.Mix > .93 || (bp > .74 && p.Shape > .88))
        )
            support = Math.Max(support, -.008);
        if (p.Repeated && p.Score > .9 && (p.Shape > .89 || bp > .57 || p.Mix > .95))
            support = Math.Max(support, .05);
        double live = 1 - pulse.Clarity;
        double value = p.Score + support;
        // On unmetered material favour an independent, pitch-matched
        // observation. Weak activity on the keyboard bed alone is not
        // sufficient to promote a note on a different instrument.
        double required =
            solo ? (expert == null ? .785 : .82)
            : expert == null ? .892 + .055 * live
            : .91 + .022 * live;
        if (!solo)
        {
            value +=
                live
                * (
                    Math.Clamp((bp - .52) * .19, -.082, .048)
                    + Math.Clamp((rise - 3) * .0035, -.046, .02)
                    - .12 * Math.Max(0, .75 - p.InGuitar)
                    - (expert != null ? .10 * Math.Max(0, .7 - p.Context) : 0)
                    - .09 * Math.Max(0, .65 - p.Body)
                );
            if (relativeLevel < -25)
                value -= live * .09;
            if (contour != null)
            {
                double shape = Math.Max(p.Shape, p.Isolated * .94);
                value += Math.Clamp(.095 * (shape - .80), -.032, .018);
                if (p.InGuitar > .75 && p.Body > .72 && (p.Mix > .85 || bp > .55))
                    value += .036 * pulse.Clarity;
                if (ringing && p.InGuitar > .93 && p.Shape > .92 && !p.Repeated && bp < .55)
                    value -= live * .035;
                // Recover an attack concealed by the accompaniment
                // without admitting a note based on the full mix alone.
                if (
                    expert != null
                    && p.Body > .74
                    && bp > .44
                    && p.InGuitar > .6
                    && shape > .6
                    && p.Mix > .68
                    && !ringing
                )
                    value += .065;
                if (
                    expert != null
                    && bp > .44
                    && p.Mix > .9
                    && p.Body > .58
                    && (shape > .73 || p.Isolated > .64)
                    && !ringing
                )
                    value = Math.Max(value, .79 * p.Mix + .18 * shape + .045 * bp + Math.Min(support, 0));
                // A masked note still registers in the original and
                // on the isolated string. Require independent support
                // from both models before relaxing the threshold.
                if (
                    expert != null
                    && shape > .73
                    && p.Body > .66
                    && p.InGuitar > .6
                    && !ringing
                    && p.Mix > .85
                    && mixContour?.Peak(p.Frame, p.Pitch, -2, 2) > .91
                    && support > .04
                    && (bp > .42 || p.Isolated > .8)
                )
                    value = Math.Max(
                        value,
                        .4 * p.Mix
                            + .27 * shape
                            + .16 * p.Score
                            + .11 * mixContour.Peak(p.Frame, p.Pitch, -2, 2)
                            + .10 * bp
                            + support
                    );
                if (p.Isolated < .22 && bp < .35 && p.InGuitar < .43)
                    value -= .07 * live;
                if (
                    expert == null
                    && shape > .78
                    && p.Score > .78
                    && p.Body > .67
                    && (bp > .48 || rise > 6)
                    && (p.Repeated || !ringing)
                )
                    value += .052;
                if (expert == null && shape < .46 && bp < .45)
                    value -= .075;
                if (expert == null && p.Repeated && p.Score > .85 && shape > .85)
                    value += .08;
                if (p.Score > .98 && shape > .96 && p.Mix > .94 && p.Body > .9 && bp > .36 && !ringing)
                    value = Math.Max(value, p.Score + Math.Min(support, 0));
            }
        }
        if (solo && contour != null && ringing && p.Shape < .62 && !p.Repeated && bp < .64)
            value -= .12;
        bool mixStroke =
            p.Repeated
            && p.Mix > .92
            && mixContour?.Peak(p.Frame, p.Pitch, -1, 1) > .9
            && (p.LostInStem || p.StereoOnly || p.Body > .6 && (p.Mix > .96 || p.Shape > .85));
        if (mixStroke)
            value = Math.Max(value, required + .06);
        // A loud effect return by itself is not a new string.
        if (
            expert != null
            && contour != null
            && !p.Repeated
            && bp < .35
            && p.Isolated < .22
            && p.Shape < .48
            && p.Mix < .85
        )
            value -= .07;
        // When the fundamental has a clean attack, a simultaneous
        // octave without its own context is often just its partial.
        if (expert != null && octaveBelow is { } lower && p.Context < .73 && p.Shape < .92 && bp < .65)
        {
            if (
                p.Time - lower.Time < .032
                && lower.Strength > .70
                && !p.Repeated
                && (
                    trace.Level(p.Frame + 2, p.Pitch) < trace.Level(p.Frame + 2, p.Pitch - 12) - 5
                    || pulse.Support(p.Time) < 0
                        && lower.Strength > .83
                        && lower.Duration > .4
                        && p.Context < .65
                        && bp < .6
                )
            )
                value -= .19;
        }
        return (value - required, support, mixStroke);
    }

    readonly record struct Pulse(double Frequency, double Phase, double Clarity)
    {
        internal double Support(double time)
        {
            if (Clarity <= 0)
                return 0;
            double at = time * Frequency - Phase;
            double error = Math.Abs(at - Math.Round(at)) / Frequency;
            return (Math.Clamp((.052 - error) / .036, 0, 1) * .35 - .26) * Clarity;
        }

        // This prior turns itself off for live, drifting, or rubato
        // performances. A steady underlying pulse can rescue weak attacks.
        internal static Pulse Find(List<Proposal> notes, CancellationToken cancel)
        {
            if (notes.Count < 16 || notes[^1].Time - notes[0].Time < 5)
                return default;
            int frames = notes[^1].Frame + 1;
            var weight = new double[frames];
            double total = 0;
            foreach (var n in notes)
            {
                double w = Math.Max(0, n.Score - .71);
                weight[n.Frame] += w * w;
                total += w * w;
            }
            if (total < .35)
                return default;
            double best = 0;
            Pulse result = default;
            for (int i = 55; i <= 210; i++)
            {
                cancel.ThrowIfCancellationRequested();
                double freq = i / 30d,
                    x = 0,
                    y = 0;
                for (int j = 0; j < frames; j++)
                {
                    if (weight[j] == 0)
                        continue;
                    var (s, c) = Math.SinCos(Math.Tau * freq * j / Hz);
                    x += weight[j] * c;
                    y += weight[j] * s;
                }
                double strength = Math.Sqrt(x * x + y * y) / total;
                double value = strength * (1.18 - .0021 * i);
                if (value <= best)
                    continue;
                result = new(freq, Math.Atan2(y, x) / Math.Tau, Math.Clamp((strength - .36) / .38, 0, 1));
                best = value;
            }
            return result;
        }
    }

    sealed class Guide(List<Detection> notes)
    {
        readonly List<Detection>[] index = Enumerable
            .Range(40, Pitches)
            .Select(p => notes.Where(n => n.Pitch == p).OrderBy(n => n.Time).ToList())
            .ToArray();
        readonly int[] cursor = new int[Pitches];

        internal double Near(Proposal p) => Near(p.Time, p.Pitch);

        internal double Near(double time, int pitch)
        {
            int k = pitch - 40;
            var matches = index[k];
            while (cursor[k] < matches.Count && matches[cursor[k]].Time < time - .055)
                cursor[k]++;
            double best = 0;
            for (int j = cursor[k]; j < matches.Count && matches[j].Time <= time + .055; j++)
                best = Math.Max(best, matches[j].Strength);
            return best;
        }
    }

    // A note on a different bus alone cannot start a guitar part when
    // the guitar stem is virtually silent. Leave space for separation
    // spill in either direction near confirmed guitar phrases.
    sealed class Presence
    {
        readonly bool[] heard;

        internal Presence(GuitarStems audio, List<Detection> notes, CancellationToken cancel)
        {
            const int block = Transcriber.SampleRate / 10;
            heard = new bool[audio.Preview.Samples / block + 1];
            var guitar = new float[2 * block];
            var mix = new float[block];
            for (int i = 0; i < heard.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                int pos = i * block;
                int count = audio.Preview.ReadStereo(pos, guitar);
                audio.Read(PitchView.Original, pos, mix);
                double signal = 0,
                    total = 0;
                for (int j = 0; j < count; j += 4)
                {
                    double l = guitar[2 * j],
                        r = guitar[2 * j + 1];
                    signal += .5 * (l * l + r * r);
                    total += mix[j] * mix[j];
                }
                heard[i] = signal > Math.Max(total * .0008, count * 1e-9);
            }
            foreach (var n in notes)
                if (n.Strength >= NoteFusion.Floor)
                    heard[Math.Min(heard.Length - 1, (int)(n.Time * 10))] = true;
        }

        internal bool Nearby(double time)
        {
            int at = (int)(time * 10);
            for (int i = Math.Max(at - 13, 0); i < Math.Min(at + 14, heard.Length); i++)
                if (heard[i])
                    return true;
            return false;
        }
    }
}
