using FretStudio.Music;
using Range = FretStudio.Music.Fingering.PositionRange;

namespace FretStudio.Analysis;

// First choose the playable notes and their real release times. A short
// connecting note can often be played on a neighbouring string to prepare
// the next position. Recheck every overlapping string before moving it.
internal static class PrepareShift
{
    readonly record struct Stroke(int Step, double Seconds, Hit Hit)
    {
        internal double Move(int index, ref Range hand)
        {
            Fretting grip = default;
            foreach (var note in Hit.Notes)
                grip = grip.Add(note, false);
            var prior = hand;
            return prior.Advance(grip, index, Seconds, out hand);
        }
    }

    static double Cost(List<Stroke> strokes, int first, int last)
    {
        Range hand = default;
        double total = 0,
            highest = 0;
        for (int i = first; i <= last; i++)
        {
            var prior = hand;
            double price = strokes[i].Move(i, ref hand);
            // Saturating the first-pass cost keeps a large shift from
            // deleting notes. With the pitches fixed, prefer two shorter
            // moves over a single last-moment leap.
            if (prior.Low > 0 && price > 10)
            {
                double shift = Math.Max(hand.Low - prior.High, prior.Low - hand.High);
                price += 3 * Math.Pow(Math.Max(0, shift - 2), 2);
            }
            highest = Math.Max(price, highest);
            total += price;
        }
        return total + highest;
    }

    // Adjacent sets of strings can play the very same chord. Preserve
    // its picking order, notes, attack offsets and the frets of bends.
    static Tone[]? Neighbor(Hit hit, int delta, int lastFret)
    {
        var notes = new Tone[hit.Notes.Length];
        Fretting grip = default;
        for (int j = 0; j < notes.Length; j++)
        {
            var tone = hit.Notes[j];
            int s = tone.String + delta;
            if (s is < 1 or > 6 || tone.Fret == 0)
                return null;
            int fret = tone.Pitch() - Guitar.Open[s];
            if (fret < 1 || fret > lastFret)
                return null;
            notes[j] = new Tone(s, fret);
            grip = grip.Add(notes[j], false);
        }
        return grip.Reachable() ? notes : null;
    }

    static void Replace(Hit hit, Tone[] tones)
    {
        tones.CopyTo(hit.Notes, 0);
        for (int k = 0; k < tones.Length; k++)
            hit.Performance![k] = hit.Performance[k] with { String = tones[k].String };
    }

    static bool PrepareChord(
        Score score,
        List<Stroke> strokes,
        int i,
        int from,
        int end,
        double[] seconds,
        CancellationToken cancel
    )
    {
        double baseline = Cost(strokes, from, end);
        Tone[]? chosen = null;
        int best = -1;
        for (int j = i; j >= Math.Max(0, i - 3); j--)
        {
            if (j < i && strokes[j + 1].Seconds > .32)
                break;
            var stroke = strokes[j];
            var hit = stroke.Hit;
            if (
                hit.Notes.Length < 2
                || hit.Performance is not { } voices
                || voices.Any(a => a.Slide != null || a.Cents?.Any(c => Math.Abs((int)c) >= 65) == true)
            )
                continue;
            for (int delta = -1; delta <= 1; delta += 2)
            {
                var notes = Neighbor(hit, delta, 24 - score.Capo);
                if (notes == null)
                    continue;
                var saved = (Tone[])hit.Notes.Clone();
                try
                {
                    Replace(hit, notes);
                    double cost = Cost(strokes, from, end) + 6 + notes.Length;
                    if (cost >= baseline || !HeldStrings.CanShift(score, seconds, stroke.Step, voices, cancel))
                        continue;
                    best = j;
                    baseline = cost;
                    chosen = notes;
                }
                finally
                {
                    Replace(hit, saved);
                }
            }
        }
        if (chosen == null)
            return false;
        Replace(strokes[best].Hit, chosen);
        return true;
    }

    internal static void Apply(Score score, double[] seconds, CancellationToken cancel)
    {
        List<Stroke> strokes = [];
        int size = score.BarSize;
        double lastTime = 0;
        for (int b = 0; b < score.Bars.Count; b++)
        {
            double unit = (seconds[b + 1] - seconds[b]) / size;
            foreach (var hit in score.Bars[b].Hits)
            {
                if (Array.TrueForAll(hit.Notes, n => n.Fret == 0))
                    continue;
                double time = seconds[b] + hit.Step * unit;
                strokes.Add(new(b * size + hit.Step, time - lastTime, hit));
                lastTime = time;
            }
        }
        bool changed = false;
        Range hand = default;
        for (int i = 0; i < strokes.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            if (strokes[i].Move(i, ref hand) < 10 || strokes[i].Seconds > .30)
                continue;
            int from = Math.Max(0, i - 6),
                end = Math.Min(strokes.Count - 1, i + 5);
            double baseline = Cost(strokes, from, end);
            int best = -1;
            Tone chosen = default;
            // A note just before the shift may have fixed the hand in
            // place for several following attacks. Try one change at a
            // time and leave chords, slides and repeated picking intact.
            for (int j = i; j >= Math.Max(0, i - 3); j--)
            {
                if (j < i && strokes[j + 1].Seconds > .32)
                    break;
                var stroke = strokes[j];
                var hit = stroke.Hit;
                if (hit.Notes.Length != 1 || hit.Performance is not [var voice] || voice.Slide != null)
                    continue;
                var original = hit.Notes[0];
                int p = original.Pitch();
                if (
                    (j > 0 && strokes[j - 1].Hit.Notes.Any(n => n.Pitch() == p))
                    || (j + 1 < strokes.Count && strokes[j + 1].Hit.Notes.Any(n => n.Pitch() == p))
                )
                    continue;
                for (int s = 1; s <= 6; s++)
                {
                    int f = p - Guitar.Open[s];
                    if (s == original.String || f < 1 || f > 24 - score.Capo || Math.Abs(s - original.String) > 2)
                        continue;
                    if (s > original.String && s >= 5 && voice.Cents?.Any(c => Math.Abs((int)c) >= 65) == true)
                        continue;
                    var trial = new Tone(s, f);
                    try
                    {
                        hit.Notes[0] = trial;
                        double cost = Cost(strokes, from, end) + .35 * Math.Abs(f - original.Fret) + 2;
                        if (cost >= baseline)
                            continue;
                        hit.Performance[0] = voice with { String = s };
                        if (!HeldStrings.CanKeep(score, seconds, stroke.Step, voice, cancel))
                            continue;
                        baseline = cost;
                        best = j;
                        chosen = trial;
                    }
                    finally
                    {
                        hit.Notes[0] = original;
                        hit.Performance[0] = voice;
                    }
                }
            }
            if (best < 0)
            {
                if (!PrepareChord(score, strokes, i, from, end, seconds, cancel))
                    continue;
                changed = true;
            }
            else
            {
                var selected = strokes[best].Hit;
                selected.Notes[0] = chosen;
                selected.Performance![0] = selected.Performance[0] with { String = chosen.String };
            }
            hand = default;
            for (int j = from; j <= i; j++)
                strokes[j].Move(j, ref hand);
        }
        if (changed)
            HeldStrings.Apply(score, seconds, cancel);
    }
}
