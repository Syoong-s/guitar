using System.Numerics;

namespace FretStudio.Analysis;

// Basic Pitch can hear a note in several views. Associate observations by
// pitch AND attack time, not by file-wide channel ranking or by pitch alone.
internal static class NoteFusion
{
    internal const double Floor = .55;
    const int Rate = Transcriber.SampleRate;
    const int Size = 2048,
        Harmonics = 6;

    sealed class Proposal
    {
        internal readonly Detection[] Notes = new Detection[5];
        internal Detection Guitar,
            Other,
            Original;
        internal double Time => Guitar.Strength > 0 ? Guitar.Time : Other.Time;
        internal bool Anchor;
    }

    static List<Proposal> Group(Dictionary<PitchView, List<Detection>> views, CancellationToken cancel)
    {
        var list = new List<Proposal>();
        foreach (
            var pitch in views
                .SelectMany(pair => pair.Value.Select(n => (PitchView: pair.Key, Note: n)))
                .GroupBy(v => v.Note.Pitch)
        )
        {
            cancel.ThrowIfCancellationRequested();
            Proposal? item = null;
            double first = -1;
            foreach (var (view, note) in pitch.OrderBy(v => v.Note.Time))
            {
                if (item == null || note.Time - first > .063 || item.Notes[(int)view].Strength > 0)
                {
                    item = new Proposal();
                    first = note.Time;
                    list.Add(item);
                }
                item.Notes[(int)view] = note;
                if (view == PitchView.Original)
                    item.Original = note;
                else if (view == PitchView.Effects)
                    item.Other = note;
                else if (note.Strength > item.Guitar.Strength)
                    item.Guitar = note;
            }
        }
        list.RemoveAll(p =>
            p.Guitar.Strength < .31
            && (p.Other.Strength < .37 || p.Other.Strength < .5 && p.Original.Strength < .35)
        );
        list.Sort((a, b) => a.Time.CompareTo(b.Time));
        return list;
    }

    // Matched filters for six partials of one pitch. Evaluate only attacks
    // with network support. SIMD dot products avoid a second full-track STFT.
    sealed class HarmonicBank
    {
        readonly float[][] kernels = new float[2 * Harmonics][];

        internal HarmonicBank(int midi)
        {
            double omega = Math.Tau * 440 * Math.Pow(2, (midi - 69) / 12.0) / Rate;
            for (int h = 0; h < Harmonics; h++)
            {
                float[] a = kernels[2 * h] = new float[Size],
                    b = kernels[2 * h + 1] = new float[Size];
                for (int j = 0; j < Size; j++)
                {
                    double w = (1 - Math.Cos(Math.Tau * j / (Size - 1))) / Size;
                    var (s, c) = Math.SinCos(omega * (h + 1) * j);
                    a[j] = (float)(w * c);
                    b[j] = (float)(w * s);
                }
            }
        }

        internal double Magnitude(ReadOnlySpan<float> signal) => Magnitude(signal, out _);

        internal double Magnitude(ReadOnlySpan<float> signal, out double fundamental)
        {
            fundamental = 0;
            double sum = 0;
            var x = System.Runtime.InteropServices.MemoryMarshal.Cast<float, Vector<float>>(signal);
            foreach (var kernel in kernels)
            {
                var y = System.Runtime.InteropServices.MemoryMarshal.Cast<float, Vector<float>>(kernel);
                Vector<float> accum = default;
                for (int j = 0; j < x.Length; j++)
                    accum += x[j] * y[j];
                double dot = Vector.Sum(accum);
                sum += dot * dot;
                if (ReferenceEquals(kernel, kernels[1]))
                    fundamental = sum;
            }
            return Math.Sqrt(sum);
        }
    }

    static readonly HarmonicBank[] Banks = Enumerable.Range(40, 49).Select(p => new HarmonicBank(p)).ToArray();

    sealed class Evidence
    {
        readonly float[] left = new float[Size],
            right = new float[Size],
            effects = new float[Size],
            mix = new float[Size];
        internal double Guitar,
            Other,
            Remainder,
            Level,
            FxLevel,
            MixLevel,
            Rise,
            EffectsRise,
            Fundamental;

        static double Rms(ReadOnlySpan<float> data)
        {
            double sum = 0;
            foreach (float s in data)
                sum += s * s;
            return Math.Sqrt(sum / data.Length);
        }

        internal void Read(GuitarStems audio, int pitch, double time)
        {
            int at = (int)(time * Rate);
            var filter = Banks[pitch - 40];
            void Load(PitchView view, float[] buffer, int pos)
            {
                int n = audio.Read(view, pos, buffer);
                buffer.AsSpan(n).Clear();
            }

            double power = 0,
                previousFx = 0;
            if (at >= Size)
            {
                Load(PitchView.Left, left, at - Size);
                Load(PitchView.Right, right, at - Size);
                Load(PitchView.Effects, effects, at - Size);
                previousFx = filter.Magnitude(effects);
                double prevL = filter.Magnitude(left),
                    prevR = filter.Magnitude(right);
                power = (prevL * prevL + prevR * prevR) * .5;
            }
            Load(PitchView.Left, left, at);
            Load(PitchView.Right, right, at);
            Load(PitchView.Original, mix, at);
            Load(PitchView.Effects, effects, at);
            double l = filter.Magnitude(left, out double fLeft),
                r = filter.Magnitude(right, out double fRight);
            Fundamental = (fLeft + fRight) / (l * l + r * r + 1e-7);
            Guitar = Math.Sqrt(.5 * (l * l + r * r));
            Other = filter.Magnitude(effects);
            EffectsRise = 10 * Math.Log10((Other * Other + 1e-7) / (previousFx * previousFx + 1e-7));
            Rise = 10 * Math.Log10((Guitar * Guitar + 1e-7) / (power + 1e-7));
            l = Rms(left);
            r = Rms(right);
            Level = Math.Sqrt(.5 * (l * l + r * r));
            FxLevel = Rms(effects);
            MixLevel = Rms(mix);
            // The residual includes voice, piano, drums, bass and separation error.
            for (int j = 0; j < Size; j++)
                mix[j] -= .5f * (left[j] + right[j]) + effects[j];
            Remainder = filter.Magnitude(mix);
        }
    }

    // Estimate a local upper quantile every two seconds. Changes in gain,
    // distortion or arrangement in one section should not erase another.
    static double[] Calibration(List<Proposal> list, double seconds)
    {
        var map = new double[(int)(seconds / 2) + 2];
        var neighborhood = new List<double>();
        int left = 0;
        for (int i = 0; i < map.Length; i++)
        {
            neighborhood.Clear();
            while (left < list.Count && list[left].Time < i * 2 - 4)
                left++;
            for (int j = left; j < list.Count && list[j].Time < i * 2 + 4; j++)
                if (list[j].Anchor)
                    neighborhood.Add(list[j].Guitar.Strength);
            if (neighborhood.Count < 10)
                continue;
            neighborhood.Sort();
            double local = neighborhood[(int)(neighborhood.Count * .85)];
            map[i] = Math.Clamp((.71 - local) * .45, -.045, .068);
        }
        return map;
    }

    // Gain is relative RMS. Guitar and Other measure the corresponding
    // share of harmonic energy at the proposed pitch. Rises are in dB.
    readonly record struct Measurement(
        double Gain,
        double FxGain,
        double Salience,
        double Onset,
        double Guitar,
        double Other,
        double EffectsRise,
        double Fundamental
    );

    static double GuitarConfidence(
        List<Proposal> list,
        Measurement[] measurements,
        int i,
        int first,
        double correction
    )
    {
        var p = list[i];
        var m = measurements[i];
        double original = p.Original.Strength;
        double confidence = 0;
        if (m.Gain > .016 && p.Guitar.Strength > .315)
        {
            double center = p.Notes[(int)PitchView.Center].Strength,
                left = p.Notes[(int)PitchView.Left].Strength,
                right = p.Notes[(int)PitchView.Right].Strength;
            double agreement = Math.Max(Math.Min(left, right), Math.Min(center, Math.Max(left, right)));
            double stereo = left + right == 0 ? 0 : Math.Clamp(.08 * (agreement - .4), -.04, .023);
            confidence =
                p.Guitar.Strength
                + correction
                + stereo
                + Math.Clamp((original - .43) * .16, -.045, .06)
                + Math.Clamp((m.Onset - 6) * .004, -.08, .04)
                + Math.Clamp((m.Guitar - .45) * .13, -.16, 0)
                + Math.Clamp((m.Salience - .22) * .25, -.06, 0);
            // In a quieter passage, several simultaneous fundamentals
            // can each fall just below the cutoff. Check the attack and
            // channel agreement, and avoid reinforcing the harmonics
            // of a single loud note.
            if (
                confidence < Floor
                && correction > 0
                && m.Onset > 3
                && m.Guitar > .47
                && m.Gain > .07
                && p.Guitar.Strength >= .39
                && m.Salience > .16
                && m.Fundamental > .12
                && agreement > .32
            )
            {
                double loudest = 0;
                int together = 0;
                for (int j = first; j < list.Count && list[j].Time <= p.Time + .043; j++)
                {
                    var q = measurements[j];
                    loudest = Math.Max(loudest, list[j].Guitar.Strength);
                    if (
                        list[j].Guitar.Strength >= .4
                        && q.Onset > 4
                        && q.Guitar > .47
                        && q.Salience > .16
                        && list[j].Guitar.Pitch != p.Guitar.Pitch
                    )
                        together++;
                }
                if (together >= 1 && loudest < .74)
                {
                    double extra = Math.Clamp(
                        (m.Onset - 2) * .004 + (m.Guitar - .50) * .11 + .022 * Math.Min(2, together),
                        0,
                        .119
                    );
                    confidence += extra;
                }
            }
        }

        return confidence;
    }

    static int Count(int[] counts, int second, int radius)
    {
        int total = 0;
        for (int j = Math.Max(0, second - radius); j <= Math.Min(counts.Length - 1, second + radius); j++)
            total += counts[j];
        return total;
    }

    static double EffectsConfidence(Proposal p, Measurement m, int[] anchors, int[] transitions)
    {
        // Never use the original mix alone. An attack on "other" must be
        // near a recognized guitar phrase and have its own partials.
        if (p.Other.Strength <= .37 || m.Other <= .22 || m.FxGain <= .05)
            return 0;
        int nearby = Count(anchors, (int)p.Time, 7);
        if (nearby == 0)
            return 0;
        int support = Count(transitions, (int)p.Time, 2);
        double original = p.Original.Strength,
            effect = 0;
        if (original > .35 && (nearby >= 2 || support >= 5))
            effect = .55 * p.Other.Strength + .45 * original + Math.Clamp((m.Other - .58) * .19, -.16, .04);
        // When guitar moves predominantly to "other", require several
        // independently confirmed attacks in the same short passage.
        if (
            p.Other.Strength >= .50
            && m.Other > .31
            && m.FxGain > Math.Max(m.Gain * 1.2, .09)
            && support >= (nearby >= 2 ? 3 : 5)
        )
        {
            double match = Math.Max(p.Guitar.Strength, original);
            double local =
                .79 * p.Other.Strength
                + .21 * match
                + Math.Clamp((m.EffectsRise - 4) * .005, -.09, .054)
                + Math.Clamp((m.Other - .52) * .18, -.05, .038);
            effect = Math.Max(local, effect);
        }
        return effect;
    }

    internal static (List<Detection> Notes, List<Detection> Recovered) Merge(
        GuitarStems audio,
        Dictionary<PitchView, List<Detection>> views,
        CancellationToken cancel,
        bool allowUnconfirmed = false
    )
    {
        cancel.ThrowIfCancellationRequested();
        var list = Group(views, cancel);
        var evidence = new Evidence();
        var hits = new List<Detection>();
        var rescued = new List<Detection>();
        var anchors = new int[(int)audio.Preview.Seconds + 2];
        var measurements = new Measurement[list.Count];
        var transitions = new int[anchors.Length];
        int index = 0;
        foreach (var p in list)
        {
            cancel.ThrowIfCancellationRequested();
            int pitch = p.Guitar.Strength > 0 ? p.Guitar.Pitch : p.Other.Pitch;
            evidence.Read(audio, pitch, p.Time);
            double total = evidence.Guitar + evidence.Other + evidence.Remainder + 1e-6;
            double gain = evidence.Guitar >= .00015 ? evidence.Level / (evidence.MixLevel + 1e-6) : 0;
            double fx = evidence.Other >= .00025 ? evidence.FxLevel / (evidence.MixLevel + 1e-6) : 0;
            measurements[index++] = new(
                gain,
                fx,
                evidence.Guitar / (evidence.Level + 1e-6),
                evidence.Rise,
                evidence.Guitar / total,
                evidence.Other / total,
                evidence.EffectsRise,
                evidence.Fundamental
            );
            if (
                fx > .075
                && evidence.Other > .35 * total
                && p.Other.Strength > .49
                && (p.Original.Strength > .36 || p.Guitar.Strength > .35)
            )
                transitions[(int)p.Time]++;
            if (gain > .016 && p.Guitar.Strength > .38)
            {
                p.Anchor = true;
                if (p.Guitar.Strength > .49)
                    anchors[(int)p.Time]++;
            }
        }
        var adjustment = Calibration(list, audio.Preview.Seconds);
        int first = 0;
        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            var m = measurements[i];
            while (list[first].Time < p.Time - .043)
                first++;
            double a = p.Time / 2;
            int k = (int)a;
            double correction = adjustment[k] + (adjustment[k + 1] - adjustment[k]) * (a - k);
            if (i % 256 == 0)
                cancel.ThrowIfCancellationRequested();
            double confidence = GuitarConfidence(list, measurements, i, first, correction);
            double effect = EffectsConfidence(p, m, anchors, transitions);
            if (Math.Max(effect, confidence) < .415)
                continue;
            var selected = effect > confidence ? p.Other : p.Guitar;
            var hit = selected with { Strength = Math.Min(1, Math.Max(effect, confidence)) };
            if (confidence < Floor && effect >= Floor)
                rescued.Add(hit);
            hits.Add(hit);
        }
        if (!allowUnconfirmed && !hits.Any(n => n.Strength >= Floor))
            throw new InvalidDataException(
                "没有找到可信的吉他声部。独奏、合成音色或音量很低的录音可改用快速识谱。"
            );
        hits.Sort((a, b) => a.Time.CompareTo(b.Time));
        return (hits, rescued);
    }
}
