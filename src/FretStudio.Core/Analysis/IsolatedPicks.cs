using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

internal sealed partial class NonGuitarRegions
{
    readonly List<StringCue> picks = [];

    // The mix alone may rescue a single pick bracketed on both sides by
    // confirmed effects. Never promote all of its detections to the tab.
    void RememberPicks(Slice[] slices)
    {
        for (int i = 1; i < spans.Count; ++i)
        {
            int from = spans[i - 1].End,
                to = spans[i].Start;
            if (to - from is < Rate / 10 or > MaxPickGap)
                continue;
            StringCue pick = default;
            for (int j = Math.Max(0, from / Hop - 1); j < slices.Length && j * Hop < to; ++j)
            {
                var cue = slices[j].Cue;
                if (!cue.Clear || !cue.Strong || cue.Start < from - Rate / Hz || cue.Start >= to)
                    continue;
                if (pick.Clear && (pick.Pitch != cue.Pitch || Math.Abs(pick.Start - cue.Start) > Rate / 20))
                {
                    pick = default;
                    break;
                }
                // A single attack near a block boundary can be confirmed
                // twice. Prefer the sustain checked against the stereo
                // envelope over a shorter vote from the following block.
                if (!pick.Panned || cue.Panned)
                    pick = cue;
            }
            if (
                pick.Clear
                && pick.Start <= from + Hop
                && pick.End - pick.Start is >= Rate / 10 and <= MaxPickLength
            )
                picks.Add(pick with { Start = Math.Max(from, pick.Start), End = Math.Min(to, pick.End) });
        }
    }

    internal void RestorePicks(List<Detection> notes, CancellationToken cancel, bool addMissing = true)
    {
        int first = 0,
            count = notes.Count;
        foreach (var pick in picks)
        {
            cancel.ThrowIfCancellationRequested();
            double start = pick.Start / (double)Rate,
                end = pick.End / (double)Rate;
            while (first < count && notes[first].Time < start - .10)
                ++first;
            int present = -1;
            for (int j = first; j < count && notes[j].Time < end; ++j)
                if (notes[j].Strength >= NoteFusion.Floor)
                {
                    if (present >= 0)
                    {
                        present = -2;
                        break;
                    }
                    present = j;
                }
            if (present == -1 && addMissing && end - start >= .08)
                notes.Add(new(start, end - start, pick.Pitch, .82) { Restored = true });
            if (present < 0)
                continue;
            // Sustain the same string through a separation dropout. Do
            // not change a chord, a new attack or a moving pitch.
            var note = notes[present];
            if (
                note.Pitch == pick.Pitch
                && Math.Abs(note.Time - start) <= .08
                && end > note.Time + note.Duration + .04
                && !note.Slide
                && !note.TremoloBar
                && note.Cents?.Any(c => Math.Abs((int)c) > 45) != true
            )
                notes[present] = ChordSustain.ExtendString(
                    note,
                    end - note.Time,
                    note.Cents is { Length: > 0 } curve ? curve[^1] * .01 : 0
                );
        }
        if (notes.Count != count)
            notes.Sort((a, b) => a.Time != b.Time ? a.Time.CompareTo(b.Time) : a.Pitch.CompareTo(b.Pitch));
    }

    // In a dropout, opening the gate on an empty stem would give a note
    // with no audible reference. Recover only its harmonic bands. Keep
    // the stereo difference intact and leave a healthy stem alone.
    internal void RestorePartials(GuitarStems audio, Detection[] notes, CancellationToken cancel)
    {
        if (picks.Count == 0 || audio.Original.Count == 0)
            return;
        const int step = Size / 4,
            half = Size / 2;
        var re = new float[Size];
        var im = new float[Size];
        var real = new float[Size];
        var imaginary = new float[Size];
        var mask = new float[half + 1];
        var wave = new float[Size * 2];
        var sum = new float[MaxPickLength];
        int j = 0;
        foreach (var pick in picks)
        {
            cancel.ThrowIfCancellationRequested();
            // The longer single-channel entries have no separated stem.
            if (pick.End - pick.Start > MaxPickLength)
                continue;
            double onset = pick.Start / (double)Rate;
            while (j < notes.Length && notes[j].Time < onset - .08)
                ++j;
            if (j == notes.Length || notes[j].Time > onset + .08 || notes[j].Pitch != pick.Pitch)
                continue;
            Array.Clear(mask);
            Array.Clear(sum);
            double root = Music.Guitar.Hertz(pick.Pitch);
            for (int h = 1; h <= 14 && root * h < 3400; ++h)
            {
                double hz = h * root;
                double center = hz * Size / Rate,
                    width = (9 + .010 * hz) * Size / Rate;
                for (int k = Math.Max(1, (int)(center - 3 * width)); k <= center + 3 * width; ++k)
                {
                    double d = (k - center) / width;
                    mask[k] = Math.Max(mask[k], (float)Math.Exp(-.5 * d * d));
                }
            }
            for (int pos = pick.Start - Size + step; pos < pick.End; pos += step)
            {
                cancel.ThrowIfCancellationRequested();
                int skip = Math.Max(-pos, 0);
                Array.Clear(real);
                Array.Clear(wave);
                audio.Read(PitchView.Original, pos + skip, real.AsSpan(skip));
                audio.Preview.ReadStereo(pos + skip, wave.AsSpan(skip * 2));
                for (int k = 0; k < Size; ++k)
                {
                    re[Plan.Reverse[k]] = Window[k] * real[k];
                    im[Plan.Reverse[k]] = .5f * Window[k] * (wave[2 * k] + wave[2 * k + 1]);
                }
                // Pack the mix and the centre of the stem in one FFT.
                Plan.Transform(re, im);
                double original = 0,
                    separated = 0;
                Array.Clear(real);
                Array.Clear(imaginary);
                for (int k = 1; k < half; ++k)
                {
                    float w = mask[k];
                    if (w == 0)
                        continue;
                    int m = Size - k;
                    float a = .5f * (re[k] + re[m]),
                        b = .5f * (im[k] - im[m]);
                    float c = .5f * (im[k] + im[m]),
                        d = .5f * (re[m] - re[k]);
                    original += (a * a + b * b) * w;
                    separated += (c * c + d * d) * w;
                    real[Plan.Reverse[k]] = real[Plan.Reverse[m]] = w * (a - c);
                    imaginary[Plan.Reverse[k]] = w * (d - b);
                    imaginary[Plan.Reverse[m]] = -imaginary[Plan.Reverse[k]];
                }
                if (original < 1e-5 || separated >= .25 * original)
                    continue;
                Plan.Transform(real, imaginary);
                double ratio = 4 * separated / original;
                double gain = .83 * (1 - ratio * ratio) / (Size * 1.5);
                for (int k = Math.Max(0, pick.Start - pos); k < Size && pos + k < pick.End; ++k)
                    sum[pos + k - pick.Start] += (float)(real[k] * Window[k] * gain);
            }
            for (int i = pick.Start; i < pick.End; ++i)
            {
                int c = i / GuitarPreview.Chunk,
                    offset = i % GuitarPreview.Chunk;
                var left = audio.Preview.Left[c];
                var right = audio.Preview.Right[c];
                double fade = Math.Min(1, Math.Min((i - pick.Start) * 100.0 / Rate, (pick.End - i) * 25.0 / Rate));
                double delta = sum[i - pick.Start] * fade * 32768;
                left[offset] = Add(left[offset], delta);
                if (left != right)
                    right[offset] = Add(right[offset], delta);
            }
        }
    }
}
