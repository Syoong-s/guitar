using System.Numerics;
using FretStudio.Music;

namespace FretStudio.Audio;

public enum TrackingState
{
    Listening,
    Tracking,
    Paused,
    Searching,
    Finished,
}

/// <summary>Only confirmed onsets can change Step. The fractional offset
/// animates the interval to the next onset, without causing page turns.</summary>
public readonly record struct LivePosition(
    TrackingState State,
    int Step,
    int Pass,
    int Round,
    int Events,
    double Bpm,
    double Fraction,
    float Level,
    int Heard,
    int Matched,
    int Relocations,
    double SoundTime
)
{
    // Monotonic input clock, including intervals of silence.
    public double AudioTime { get; init; }
}

/// <summary>A small beam of plausible score positions, updated at plucks.
/// Each path keeps its own estimate of seconds per sixteenth. An isolated
/// extra note can be ignored and missing notes can be crossed.</summary>
public sealed partial class ScoreFollower
{
    public const int Rate = GuitarListener.Rate;

    // Step is printed on the page. Offset includes each requested practice
    // pass, so a repeated bar has its own successive positions on the clock.
    readonly record struct Cue(int Step, int Offset, int Pass, bool Strumming, bool ChordRun, ulong Notes);

    readonly GuitarListener listener;
    readonly PracticeStats stats;

    public SessionReview? Review() => stats.Snapshot();

    readonly GuitarListener.OnAttack handler;
    readonly Cue[] cues;
    readonly bool loop,
        autoLocate;
    readonly int size,
        span;
    readonly double basePeriod;
    int cursor,
        anchor,
        events,
        missed,
        heard,
        matched,
        relocations,
        aligned;
    double last,
        period,
        lastEvent = -10,
        crest,
        lastQuiet;

    public bool HasNotes => cues.Length != 0;
    public int Count => cues.Length;
    public int Attacks { get; private set; }

    public ScoreFollower(
        Score song,
        PlayOptions options,
        int startStep = 0,
        int sensitivity = 1,
        bool autoLocate = true
    )
    {
        options = options.For(song);
        loop = options.Loop;
        size = song.BarSize;
        int from = loop ? options.LoopFrom : 0;
        int to = loop ? options.LoopTo : song.Bars.Count - 1;
        int passes = options.PlaysPerBar;
        span = (to - from + 1) * passes * size;
        basePeriod = 15.0 / (song.Bpm * options.Speed);
        int n = 0;
        for (int b = from; b <= to; b++)
            n += song.Bars[b].Hits.Count * passes;
        cues = new Cue[n];
        n = 0;
        for (int b = from; b <= to; b++)
        for (int p = 0; p < passes; p++)
            foreach (var hit in song.Bars[b].Hits)
            {
                ulong notes = 0;
                foreach (var tone in hit.Notes)
                    notes |= 1UL << (hit.AttackPitch(tone, song.Capo) - GuitarListener.First);
                int virtualStep = ((b - from) * passes + p) * size + hit.Step;
                cues[n++] = new Cue(b * size + hit.Step, virtualStep, p + 1, false, false, notes);
            }
        MarkStrumming();
        stats = new PracticeStats(song.Bars.Count);
        listener = new GuitarListener(sensitivity);
        handler = Accept;
        this.autoLocate = autoLocate;
        Locate(startStep);
    }

    // Repeated voicings qualify for the rhythm model. Only a continuous
    // run of chords also gets the stronger phase prior after a pause.
    // This distinction protects alternating bass and broken chords.
    void MarkStrumming()
    {
        for (int i = 0; i < cues.Length; i++)
        {
            int repeated = 0,
                chords = 0;
            for (int j = Math.Max(1, i - 4); j <= Math.Min(cues.Length - 1, i + 4); j++)
                if (BitOperations.PopCount(cues[j].Notes) >= 3)
                {
                    chords++;
                    if (cues[j].Notes == cues[j - 1].Notes)
                        repeated++;
                }
            if (repeated >= 2)
                cues[i] = cues[i] with { Strumming = true, ChordRun = chords >= 8 };
        }
    }

    Cue At(int index) => cues[index % cues.Length];

    Cue Current => At(cursor < 0 ? anchor : cursor);
    bool CanAdvance => loop || cursor + 1 < cues.Length;

    public void Locate(int step)
    {
        listener.CancelPending();
        aligned = 0;
        heard = 0;
        anchor = 0;
        while (anchor < cues.Length && cues[anchor].Step < step)
            anchor++;
        if (anchor == cues.Length)
            anchor = Math.Max(0, cues.Length - 1);
        cursor = -1;
        missed = 0;
        last = -1;
        period = basePeriod;
        crest = 0;
        history = 0;
        voteCount = 0;
        localMatches = 0;
        restartRemaining = 0;
        lastEvent = -10;
        lastQuiet = listener.Time;
        events++;
        ResetBeam();
    }

    public void Push(ReadOnlySpan<float> audio) => listener.Push(audio, handler);

    int Offset(int index) => At(index).Offset + index / cues.Length * span;

    public LivePosition Position
    {
        get
        {
            if (!HasNotes)
                return new(TrackingState.Finished, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            var current = Current;
            double age = listener.Time - last;
            bool quiet = listener.Time - listener.LastSound > .38;
            bool atEnd = !loop && cursor == cues.Length - 1;
            var state =
                atEnd && age > Math.Clamp(period * 3, .55, 1.5) ? TrackingState.Finished
                : missed >= 3 && !quiet ? TrackingState.Searching
                : cursor < 0 ? TrackingState.Listening
                : quiet || age > Math.Max(1.65, period * 12) ? TrackingState.Paused
                : TrackingState.Tracking;
            double fraction = 0;
            if (cursor >= 0 && !atEnd)
            {
                int gap = Offset(cursor + 1) - Offset(cursor);
                double elapsed = Math.Max(0, Math.Min(listener.Time, listener.LastSound + .16) - last - .08);
                fraction = Math.Min(gap - Math.Min(.5, gap * .28), elapsed / period);
            }
            return new LivePosition(
                state,
                current.Step,
                current.Pass,
                Math.Max(cursor, 0) / cues.Length,
                events,
                15 / period,
                fraction,
                listener.Level,
                heard,
                matched,
                relocations,
                listener.LastSound
            )
            {
                AudioTime = listener.Time,
            };
        }
    }

    bool Interrupted(double time, bool newQuiet)
    {
        // At half speed a written gap can already contain a short silence.
        bool paused =
            cursor >= 0
            && CanAdvance
            && newQuiet
            && time - last
                > period * (Offset(cursor + 1) - Offset(cursor))
                    + (
                        aligned < 5 ? 1.4
                        : Current.ChordRun ? .50
                        : .40
                    );
        bool interruption = paused || time - lastEvent > Math.Max(1.45, period * 10);
        // A missed pick immediately before a written rest shouldn't reset
        // the clock. Look for a plausible next entrance on the same pulse.
        if (interruption && cursor >= 0 && !(paused && Current.ChordRun && aligned >= 8))
        {
            for (int j = cursor + 1; j <= cursor + 4 && (loop || j < cues.Length); j++)
            {
                int gap = Offset(j) - Offset(j - 1);
                double span = period * (Offset(j) - Offset(cursor));
                if (gap >= 6 && Math.Abs(span - (time - last)) < .16 + .125 * span)
                {
                    interruption = false;
                    break;
                }
            }
        }
        return interruption;
    }

    internal void Accept(double time, ReadOnlySpan<float> values)
    {
        if (!HasNotes)
            return;
        Attacks++;
        int strongest = 0;
        ulong peaks = 0;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] > values[strongest])
                strongest = i;
            if (values[i] >= .71f)
                peaks |= 1UL << i;
        }
        heard = GuitarListener.First + strongest;

        // Consume a quiet interval once, even when one strum fires several
        // transients. A short break need not invalidate the current pulse.
        bool newQuiet = listener.LastQuiet > lastQuiet;
        lastQuiet = listener.LastQuiet;
        bool interruption = Interrupted(time, newQuiet);
        bool breakInSound = cursor >= 0 && newQuiet && time - lastEvent > .64;
        bool strumming = Current.Strumming;
        bool strongerStart =
            strumming
            && history is > 0 and < 10
            && cursor >= anchor
            && cursor - anchor <= 2
            && time - times[0] < 1.1
            && crest > 0
            && listener.Activity > 3 * crest;

        // Activity is the spectral rise before normalization. Soft resonances
        // carry less evidence. Direct pitch-only inputs do not have a level.
        crest = Math.Max(listener.Activity, crest / (1 + .5 * (time - lastEvent)));
        double weak = crest > 0 ? Math.Max(0, 1 - (strumming ? 1.85 : 2.4) * listener.Activity / crest) : 0;
        Remember(time, values, peaks, weak, interruption, breakInSound);
        lastEvent = time;

        // Do not convert time spent in silence to unheard score notes.
        if (interruption && cursor >= 0)
            ResetBeam(suspended: true);
        var sound = new Observation(
            time,
            weak,
            history <= 1 ? 10 : time - times[(history - 2) % History],
            strumming,
            Current.ChordRun,
            interruption,
            peaks
        );
        used = 0;
        if (
            breakInSound
            && !interruption
            && CanAdvance
            && time - last > period * (Offset(cursor + 1) - Offset(cursor)) + (Current.ChordRun ? .5 : .17)
        )
        {
            float strength = Fit(At(cursor + 1).Notes, values);
            if (strength >= .38f)
                Propose(new Path(cursor + 1, time, period, 2.45 * strength - .95 - .8 * weak, 1, strength));
        }
        // A ringing string when the microphone opens can imitate the first
        // chord. Give a much stronger re-strike a chance to reset its phase.
        if (strongerStart)
        {
            float strength = Fit(cues[anchor].Notes, values);
            if (strength >= .34f)
            {
                var start = new Path(anchor, time, basePeriod, 1.65 + strength, 1, strength);
                Propose(start);
                Seed(start);
            }
        }
        for (int i = 0; i < count; i++)
            Extend(beam[i], sound, values);
        if (used == 0)
        {
            ResetBeam(suspended: true);
            missed++;
            return;
        }
        (beam, work) = (work, beam);
        count = used;
        var best = beam[0];
        for (int i = 0; i < count; i++)
            beam[i] = beam[i] with { Score = beam[i].Score - best.Score };
        Confirm(time, best, strongerStart, strumming);
    }

    // Neither the clock nor a tentative search result can turn the page.
    void Confirm(double time, Path best, bool strongerStart, bool strumming)
    {
        int advance = best.Index - (cursor < 0 ? anchor - 1 : cursor);
        bool tooFar =
            cursor >= 0
            && advance > 1
            && Offset(best.Index) - Offset(cursor) > Math.Max(4, (time - last) / period * 1.65 + 2.0)
            && !(
                strumming
                && best.Pulse >= 3
                && best.Run >= 3
                && Offset(best.Index) - Offset(cursor) <= (time - last) / best.Period * 1.45 + 4
            );
        bool steady =
            advance >= 1
            && cursor >= 0
            && advance <= 14
            && Math.Abs((time - last) - (Offset(best.Index) - Offset(cursor)) * period) < .055 + period * 1.45;
        bool trusted =
            !best.Skipped
            && advance > 0
            && !tooFar
            && best.Fit >= (steady ? .36f : .425f)
            && (steady || advance == 1 || best.Run >= 2 || advance <= 4 && best.Fit >= .58f && cursor >= 0);
        localMatches = (localMatches << 1) | (trusted && best.Fit >= .63f && (steady || advance == 1) ? 1u : 0u);
        if (autoLocate && history >= (restartRemaining > 0 ? 3 : 4) && TryRelocate(time))
            return;
        if (strongerStart && best.Index == cursor && best.Time == time)
        {
            last = time;
            missed = 0;
        }
        else if (trusted)
            Commit(best.Index, time, best.Period);
        else
            missed++;
    }

    void Commit(int index, double time, double pace, bool relocation = false)
    {
        double expected = cursor < 0 || relocation ? 0 : (Offset(index) - Offset(cursor)) * period;
        stats.Add(At(index).Step / size, 15 / pace, expected, time - last);
        cursor = index;
        period = pace;
        last = time;
        events++;
        matched++;
        aligned = relocation ? 1 : aligned + 1;
        missed = 0;
    }
}
