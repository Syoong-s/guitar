using FretStudio.Audio;

namespace FretStudio.Music;

// A position in a rendered practice frame. Keep the written location for
// seeking and the actual per-string clock for drawing the attack and tail.
internal readonly record struct PlayedFret(
    int Index,
    Tone Tone,
    int Bar,
    int Step,
    double Grid,
    double Due,
    double End
)
{
    internal double Progress => Math.Clamp(-Due / (End - Due), 0, 1);
}

internal sealed class PerformanceWindow(Score song, PerformanceMap timeline)
{
    internal PerformanceMap Timeline => timeline;

    internal static PerformanceWindow? Create(Score song)
    {
        var map = PerformanceMap.Build(song);
        return map == null ? null : new PerformanceWindow(song, map);
    }

    // A seek into a performance can bring back all six held strings. At a
    // loop boundary the player releases them and starts the new passage.
    // Continuous bars form a single range, including slightly early attacks.
    internal int Fill(
        Span<PlayedFret> result,
        PlayOptions options,
        double position,
        int pass,
        double lead,
        double horizon
    )
    {
        if (result.IsEmpty || position < 0 || position >= song.TotalSteps)
            return 0;
        Span<VisibleMeasure> bars = stackalloc VisibleMeasure[28];
        int size = song.BarSize;
        int count = 0;
        int visible = VisibleMeasure.Fill(bars, song, options, position, pass, lead, horizon + .5);
        int first = options.Loop ? options.LoopFrom * size : 0;
        int last = options.Loop ? (options.LoopTo + 1) * size : song.TotalSteps;
        for (int i = 0; i < visible; )
        {
            var origin = bars[i];
            int next = i + 1;
            while (next < visible && bars[next].Index == bars[next - 1].Index + 1)
                next++;
            int downbeat = origin.Index * size;
            double shift = origin.Start - downbeat;
            int from = i == 0 ? first : downbeat;
            int until = last;
            if (options.Loop && options.PlaysPerBar > 1)
            {
                from = Math.Max(from, downbeat - (origin.Pass > 1 ? 0 : size));
                until = Math.Min(last, downbeat + (origin.Pass == options.PlaysPerBar ? 2 : 1) * size);
            }
            // On a count-in we show the resumed grip at the end of the
            // count. A negative lead advances a live microphone cursor.
            double resume = i == 0 ? position - Math.Min(lead, 0) : downbeat;
            double boundary =
                i != 0 ? origin.Start
                : lead > 0 ? lead
                : double.NegativeInfinity;
            // No note can last more than 128 sixteenths. In particular we
            // never scan from the beginning of a long song on a redraw.
            int index = timeline.Locate(Math.Max(from - .49, resume - 128));
            for (; index < timeline.Notes.Length; index++)
            {
                ref readonly var note = ref timeline.Notes[index];
                if (note.Written >= until || note.Start > horizon - shift)
                    break;
                if (note.Written < from || note.End <= resume)
                    continue;
                double due = Math.Max(boundary, note.Start + shift);
                double end = Math.Min(until, note.End) + shift;
                if (boundary > horizon || end <= due)
                    continue;
                var tone = new Tone(note.String, note.Pitch - Guitar.Open[note.String] - song.Capo);
                result[count++] = new(
                    index,
                    tone,
                    note.Written / size,
                    note.Written % size,
                    note.Written + shift,
                    due,
                    end
                );
                if (count == result.Length)
                    return count;
            }
            i = next;
        }
        return count;
    }

    // The static neck retains the array for change detection. Replace it
    // only at an attack or release, including a re-pick of the same fret.
    readonly int[] playing = new int[6];
    internal Tone[] Grip { get; private set; } = [];
    internal Hit? Single { get; private set; }
    internal PreBends Bends { get; private set; }
    readonly int[] activeNotes = new int[7];

    internal StringGesture? Guide(int line) =>
        activeNotes[line] == 0 ? null : timeline.Guides[activeNotes[line] - 1];

    internal double Displacement(int line, double position)
    {
        if (activeNotes[line] == 0)
            return 0;
        ref readonly var n = ref timeline.Notes[activeNotes[line] - 1];
        if (n.Cents == null || n.Seconds <= 0)
            return 0;
        double elapsed = timeline.Elapsed(n.Start, Math.Clamp(position, n.Start, n.End));
        return StringGesture.Sample(n.Cents, elapsed / n.Seconds);
    }

    internal bool UpdateGrip(PlayOptions options, double position, int pass)
    {
        Span<PlayedFret> active = stackalloc PlayedFret[6];
        int count = Fill(active, options, position, pass, 0, 0);
        bool changed = count != Grip.Length;
        for (int i = 0; i < count; i++)
        {
            changed |= playing[i] != active[i].Index;
            playing[i] = active[i].Index;
        }
        if (!changed)
            return false;
        Grip = count == 0 ? [] : new Tone[count];
        Bends = default;
        Array.Clear(activeNotes);
        for (int i = 0; i < count; i++)
        {
            Grip[i] = active[i].Tone;
            ref readonly var note = ref timeline.Notes[active[i].Index];
            Bends = Bends.With(note.String, note.PreBend);
            activeNotes[note.String] = active[i].Index + 1;
        }
        Single = count == 1 ? song.Bars[active[0].Bar].At(active[0].Step) : null;
        return true;
    }
}
