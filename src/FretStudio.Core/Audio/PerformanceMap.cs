using FretStudio.Music;

namespace FretStudio.Audio;

// Preserve exact performance timing separately from the readable rhythm.
// A bar may contain both transcribed hits and manually edited grid hits.
internal sealed class PerformanceMap
{
    internal readonly record struct Note(
        int String,
        int Pitch,
        int Velocity,
        int Written,
        double Gain,
        double Start,
        double End,
        double Seconds,
        short[]? Cents,
        byte[]? Expression,
        byte[]? Harmonics,
        double PlayedFraction,
        bool Slide = false,
        sbyte Pan = 0,
        byte Spread = 0,
        bool Alternate = false,
        byte SampleShift = 0,
        bool TremoloBar = false
    )
    {
        internal int PreBend => Slide ? 0 : PlayedTone.PreBend(Cents);
    }

    readonly int size;
    readonly double[] barTimes;
    internal readonly Note[] Notes;
    readonly int capo;
    StringGesture?[]? guides;
    internal StringGesture?[] Guides => guides ??= StringGesture.Build(Notes, capo);

    internal static PerformanceMap? Build(Score score, Score? partner = null, bool forPlayback = false)
    {
        if (partner == null)
            return score.Bars.Any(b => b.Hits.Any(h => h.Performance != null))
                ? new(score, null, forPlayback)
                : null;
        if (!score.SharesClock(partner))
            throw new InvalidDataException("两份谱的速度、拍号或小节已不一致，请使用单轨练习。");
        return new(score, partner, forPlayback);
    }

    PerformanceMap(Score score, Score? partner, bool forPlayback)
    {
        size = score.BarSize;
        capo = score.Capo;
        barTimes = new double[score.Bars.Count + 1];
        List<Note> list = [];
        for (int bar = 0; bar < score.Bars.Count; bar++)
            barTimes[bar + 1] = barTimes[bar] + 15.0 * size / score.BpmAt(bar);
        void Part(Score song, int offset)
        {
            // Attach picking direction to each string in the score.
            // Auditioning a hit, seeking or repeating a bar must not
            // restart the sequence of sample and phase choices.
            int alternate = 0;
            Span<double> stop = stackalloc double[7];
            stop.Fill(double.NegativeInfinity);
            double volume = partner == null ? 1 : song.EnsembleGain ?? .7;
            for (int bar = 0; bar < song.Bars.Count; bar++)
                foreach (var h in song.Bars[bar].Hits)
                foreach (var t in h.Notes)
                {
                    var n = h.Performance?.FirstOrDefault(a => a.String == t.String);
                    int written = bar * size + h.Step;
                    double start = Math.Max(0, written + (n?.Offset ?? 0));
                    double end = Math.Min(score.TotalSteps, start + (n?.Length ?? h.Length));
                    // Start a fresh stroke after this string has rested for
                    // a full bar. Edits in an earlier phrase then cannot flip
                    // every pick variant and phase to the end of the song.
                    int pick = n is { PickString: > 0 } ? n.PickString : t.String;
                    if (start - stop[pick] >= size)
                        alternate &= ~(1 << pick);
                    stop[pick] = end;
                    int velocity = n?.Velocity ?? h.Velocity;
                    double gain = velocity / 112.0 * .91 / (n == null ? Math.Sqrt(h.Notes.Length) : 1);
                    list.Add(
                        new(
                            t.String + offset,
                            t.Pitch(song.Capo),
                            velocity,
                            written,
                            gain * volume,
                            start,
                            end,
                            0,
                            n?.Curve,
                            n?.Expression,
                            n?.Harmonics,
                            1,
                            n?.Slide != null,
                            n?.Pan ?? 0,
                            n?.Spread ?? 0,
                            (alternate & (1 << pick)) != 0,
                            n?.SampleShift ?? 0,
                            n?.TremoloBar == true
                        )
                    );
                    alternate ^= 1 << pick;
                }
        }
        // Number the partner's strings separately. Its notes must not
        // stop the first guitarist's sustain, even at an exact unison.
        Part(score, 0);
        if (partner != null)
            Part(partner, 6);
        Notes = list.OrderBy(n => n.Start).ToArray();
        // Re-fretting a string stops its last voice. Other strings ring on
        // through the next written hit or across a bar line.
        Span<double> endAt = stackalloc double[13];
        endAt.Fill(score.TotalSteps);
        for (int i = Notes.Length - 1; i >= 0; i--)
        {
            var n = Notes[i];
            double end = Math.Min(n.End, endAt[n.String]);
            double duration = Elapsed(n.Start, end);
            T[]? Truncate<T>(T[]? curve)
            {
                if (curve == null || end >= n.End)
                    return curve;
                // Refretting cuts off the contour. Squeezing its final bend
                // into a shorter note would play a pitch that was never heard.
                int count = (int)Math.Round(curve.Length * duration / Elapsed(n.Start, n.End));
                return count >= 2 ? curve[..Math.Min(count, curve.Length)] : null;
            }
            var curve = Truncate(n.Cents);
            // Only the sampler uses a different centre. The score, the
            // fingers, MusicXML and MIDI keep the physical pre-bend.
            int shift = forPlayback && curve != null ? n.SampleShift : 0;
            if (shift != 0)
                curve = Array.ConvertAll(curve!, c => (short)(c - shift * 100));
            Notes[i] = n with
            {
                Pitch = n.Pitch + shift,
                End = end,
                Seconds = duration,
                Cents = curve,
                Slide = n.Slide && curve?.Any(c => Math.Abs((int)c) >= 65) == true,
                Expression = Truncate(n.Expression),
                PlayedFraction = end < n.End ? duration / Elapsed(n.Start, n.End) : 1,
            };
            endAt[n.String] = n.Start;
        }
    }

    double Time(double step)
    {
        int bar = Math.Min((int)(step / size), barTimes.Length - 2);
        return barTimes[bar] + (step / size - bar) * (barTimes[bar + 1] - barTimes[bar]);
    }

    internal double Elapsed(double from, double to) => Time(to) - Time(from);

    internal int Locate(double step)
    {
        int lo = 0,
            hi = Notes.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (Notes[mid].Start < step)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    internal void Resume(double step, int index, int first, Action<Note> play)
    {
        for (int i = index - 1; i >= 0; i--)
        {
            var n = Notes[i];
            if (n.Written < first || n.Start < step - 128)
                break;
            if (n.End > step)
                play(n);
        }
    }
}
