using static FretStudio.Analysis.NotePath;

namespace FretStudio.Analysis;

internal sealed partial class PartialSpectrum
{
    // The separator can route several seconds of electric guitar into a
    // different stem. The pitch maps still hear the original recording,
    // but fitting only the nearly empty stem makes those notes inaudible.
    // Work on the fit's spectral peaks after all note decisions are final.
    // Neither the isolated PCM nor the note list is altered here.
    internal QuietPicks? RecoverQuietPicks(
        IReadOnlyList<Detection> notes,
        GuitarStems source,
        PartEvidence evidence,
        CancellationToken cancel
    )
    {
        if (source.Original.Count == 0 || evidence.Support == null || evidence.Recovery == null)
            return null;

        List<Detection> possible = [];
        foreach (var n in notes)
        {
            cancel.ThrowIfCancellationRequested();
            if (n.Velocity > 10 || n.Strength < .82 || n.Duration < .085 || n.Slide)
                continue;
            int at = Start(n),
                p = n.Pitch;
            int stop = Math.Min(Frames, at + Math.Min(10, Steps(n)));
            if (at < 0 || stop - at < 4)
                continue;
            int quiet = 0;
            for (int t = at; t < stop; t++)
                if (Level(t) < .046f * Reference)
                    quiet++;
            if (
                quiet < (stop - at) * .75
                || evidence.Stage.Peak(at, p, PartHead.Attack) < .84f
                || evidence.Stage.Peak(at, p, PartHead.Sound, 1, 5) < .8f
                || evidence.Support.Likelihood(at, p, GuitarPart.Mix, 2) < .82f
                || evidence.Recovery.Peak(at, p, -2, 2) < .68f
            )
                continue;
            possible.Add(n);
        }
        return RecoverFromMix(possible, source.Original, cancel);
    }

    // Look for a passage, not a single quiet pluck. Never keep the mix or
    // another full-song spectrogram in the saved score or the review UI.
    internal QuietPicks? RecoverFromMix(List<Detection> possible, List<short[]> original, CancellationToken cancel)
    {
        if (possible.Count < 2)
            return null;
        QuietPicks? recovered = null;
        GuitarPreview? mono = null;
        PartialSpectrum? raw = null;
        int from = 0;
        for (int i = 0; i < possible.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var n = possible[i];
            bool close = false;
            for (int direction = -1; direction <= 1; direction += 2)
            for (int j = i + direction; (uint)j < possible.Count; j += direction)
            {
                double gap = Math.Abs(possible[j].Time - n.Time);
                if (gap > 1.2)
                    break;
                if (gap < .09)
                    continue;
                close = true;
                break;
            }
            if (!close)
                continue;
            int start = Start(n);
            int end = Math.Min(Frames, start + Math.Min(100, Steps(n)));
            if (end - start < 4)
                continue;
            if (raw == null || end > from + raw.Frames)
            {
                if (mono == null)
                {
                    mono = new();
                    foreach (var chunk in original)
                        mono.Append(chunk, chunk);
                }
                from = Math.Max(0, start - 5);
                raw = new PartialSpectrum(mono, cancel, from, Math.Min(250, Frames - from));
            }
            if (!PresentInMix(n, start - from, end - from, raw))
                continue;
            float scale = Math.Min(.68f, .50f * Reference / raw.Reference);
            bool changed = false;
            for (int t = start; t < end; t++)
            {
                float amount = Math.Clamp((.06f - Level(t) / Reference) * 22, 0, 1);
                if (amount < .1f)
                    continue;
                float f = Frequency(n, t);
                for (int h = 1; h <= 12; h++)
                {
                    var peak = raw.Partial(t - from, f, h);
                    if (peak.Level < .014f * raw.Reference)
                        continue;
                    float level = Math.Min(.46f, peak.Level * scale / Reference) * amount;
                    if (level <= .007f)
                        continue;
                    (recovered ??= new()).Include(t, peak with { Level = level });
                    changed = true;
                }
            }
            if (changed)
                recovered!.Confirm(start, n.Pitch);
        }
        return recovered;
    }

    static float Frequency(Detection n, int frame) =>
        Hertz(NotePath.Bin(n.Pitch)) * MathF.Pow(2, Position(n, frame) / 1200);

    Peak Partial(int t, float f, int h)
    {
        float hz = f * h * (1 + .000012f * (h * h - 1));
        return Find(t, hz, Math.Min(.33f * f, 4.2f + .012f * hz));
    }

    // Require energy near the fundamental or second harmonic plus another
    // partial, including an odd one. A lone octave is insufficient.
    static bool PresentInMix(Detection n, int first, int end, PartialSpectrum raw)
    {
        int good = 0;
        int length = Math.Min(10, end - first);
        float before = 0,
            after = 0;
        for (int j = -3; j < length; j++)
        {
            if (first + j < 0)
                continue;
            float f = Frequency(n, Start(n) + Math.Max(j, 0));
            int hits = 0;
            bool low = false,
                odd = false;
            float energy = 0;
            for (int h = 1; h <= 7; h++)
            {
                float level = raw.Partial(first + j, f, h).Level;
                if (level < .027f * raw.Reference)
                    continue;
                hits++;
                low |= h <= 2;
                odd |= (h & 1) != 0;
                energy += level * level;
            }
            if (j < 0)
                before += energy;
            else if (low && odd && hits >= 2)
            {
                good++;
                after += energy;
            }
        }
        return good >= Math.Max(3, length / 2)
            && after > Math.Max(.012f * raw.Reference * raw.Reference * length, before * length * .4f);
    }
}

// Retain only accepted peaks, in the same units as PerformanceReview.
// Sharing them with the primary spectrum can promote a spurious octave
// and change which string gets chosen for a chord.
internal sealed class QuietPicks
{
    readonly HashSet<(int Frame, int Pitch)> confirmed = [];
    readonly Dictionary<int, List<PartialSpectrum.Peak>> extra = [];

    internal void Confirm(int start, int pitch) => confirmed.Add((start, pitch));

    internal void Include(int frame, PartialSpectrum.Peak peak)
    {
        if (!extra.TryGetValue(frame, out var row))
            extra.Add(frame, row = []);
        for (int i = 0; i < row.Count; i++)
            if (row[i].Hz == peak.Hz)
            {
                if (peak.Level > row[i].Level)
                    row[i] = peak;
                return;
            }
        row.Add(peak);
    }

    sealed class WithPeaks(IStringSpectrum stem, QuietPicks picks) : IStringSpectrum
    {
        public float Reference => stem.Reference;
        public int Frames => stem.Frames;

        public ReadOnlySpan<byte> Noise(int frame) => stem.Noise(frame);

        public ReadOnlySpan<PartialSpectrum.Peak> Read(int frame, Span<PartialSpectrum.Peak> buffer)
        {
            var basis = stem.Read(frame, buffer);
            if (!picks.extra.TryGetValue(frame, out var row))
                return basis;
            // The retained stem peaks are sorted loudest first. Preserve
            // them when the instrument reappears during a held note.
            int count = Math.Min(basis.Length, buffer.Length - Math.Min(row.Count, buffer.Length));
            basis[..count].CopyTo(buffer);
            for (int i = 0; i < row.Count && count < buffer.Length; i++)
                buffer[count++] = row[i];
            return buffer[..count];
        }
    }

    internal HashSet<(int Frame, int Pitch)>? Balance(
        List<Detection> played,
        PerformanceReview stem,
        CancellationToken cancel
    )
    {
        List<Detection> masked = [];
        List<int> indices = [];
        for (int i = 0; i < played.Count; i++)
        {
            var d = played[i];
            if (d.Velocity <= 10 && confirmed.Contains((Start(d), d.Pitch)))
            {
                masked.Add(d);
                indices.Add(i);
            }
        }
        HarmonicFit.Apply(masked, new WithPeaks(stem, this), cancel);
        HashSet<(int Frame, int Pitch)>? used = null;
        for (int i = 0; i < masked.Count; i++)
        {
            var d = masked[i];
            if (d.Harmonics == null || d.Velocity <= played[indices[i]].Velocity + 2)
                continue;
            played[indices[i]] = d with { Velocity = Math.Min(42, d.Velocity) };
            (used ??= []).Add((Start(d), d.Pitch));
        }
        return used;
    }
}
