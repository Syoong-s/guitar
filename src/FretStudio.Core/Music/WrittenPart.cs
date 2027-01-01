using FretStudio.Audio;

namespace FretStudio.Music;

// The practice staff shows the attack rhythm and the TAB below it shows
// individual ringing strings. For export, split every overlapping voice
// into tied chords. Both use the same performed end, rounded to the grid.
internal static class WrittenPart
{
    internal static GlyphEvent[][] Engrave(Score song, PerformanceMap? performance, bool allStrings = false)
    {
        int size = song.BarSize;
        if (performance == null)
            return song.Bars.Select(b => GlyphEvent.Build(b, size).ToArray()).ToArray();
        var bars = new GlyphEvent[song.Bars.Count][];
        var notes = performance.Notes;
        var on = new int[7];
        var off = new int[7];
        var tones = new Tone[7];
        PreBends bends = default;
        int next = 0;
        for (int bar = 0; bar < bars.Length; bar++)
        {
            List<GlyphEvent> events = [];
            int origin = bar * size;
            for (int at = origin; at < origin + size; )
            {
                if (!allStrings && next < notes.Length && notes[next].Written == at)
                    Array.Clear(off);
                int heldUntil = at;
                while (next < notes.Length && notes[next].Written == at)
                {
                    var n = notes[next++];
                    int line = n.String;
                    tones[line] = new(line, n.Pitch - Guitar.Open[line] - song.Capo);
                    bends = bends.With(line, n.PreBend);
                    on[line] = at;
                    off[line] = Math.Max(at + 1, (int)Math.Round(n.End));
                    heldUntil = Math.Max(heldUntil, off[line]);
                }
                // Write one duration per attacked chord on the compact
                // staff. Never tie one attack into the next attack.
                int boundary = next < notes.Length ? notes[next].Written : song.TotalSteps;
                if (!allStrings && heldUntil > at)
                    for (int line = 1; line <= 6; line++)
                        if (off[line] > at)
                            off[line] = Math.Min(heldUntil, boundary);
                int end = Math.Min(origin + size, boundary);
                int from = 0,
                    to = 0,
                    mask = 0;
                List<Tone>? chord = null;
                PreBends sounding = default;
                for (int line = 1; line <= 6; line++)
                    if (off[line] > at)
                    {
                        end = Math.Min(end, off[line]);
                        (chord ??= []).Add(tones[line]);
                        sounding = sounding.With(line, bends[line]);
                        mask |= 1 << line;
                        if (on[line] < at)
                            from |= 1 << line;
                    }
                for (int line = 1; line <= 6; line++)
                    if (off[line] > end)
                        to |= 1 << line;
                foreach (var part in GlyphEvent.Parts(at - origin, end - origin, chord?.ToArray()))
                {
                    events.Add(
                        part with
                        {
                            TieIn = part.TieIn || mask != 0 && mask == from,
                            TieOut = part.TieOut || mask != 0 && mask == to,
                            Bends = sounding,
                            FromStrings = from,
                            ToStrings = to,
                        }
                    );
                }
                at = end;
            }
            bars[bar] = events.ToArray();
        }
        return bars;
    }
}
