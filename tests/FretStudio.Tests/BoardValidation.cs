using System.Text.Json;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Music;

static partial class Program
{
    // Check every interval between contact changes independently of
    // HeldStrings' event queue. Changes can be shorter than a video frame.
    static int VerifyHand(string path)
    {
        var song = Files.ReadScore(path);
        var map = PerformanceMap.Build(song) ?? throw new InvalidDataException("需要含分弦演奏时间的弦页谱。");
        var times = new SortedSet<double>();
        var starts = new double[map.Notes.Length];
        var bends = new bool[starts.Length];
        for (int k = 0; k < starts.Length; k++)
        {
            ref readonly var n = ref map.Notes[k];
            double start = starts[k] = map.Elapsed(0, n.Start);
            times.Add(start);
            times.Add(start + n.Seconds);
            bool moving = n.Slide || map.Guides[k]?.ChangesFret == true;
            bends[k] = !moving && !n.TremoloBar && StringGesture.NeedsFinger(n.Cents, n.Seconds);
            if (!moving || n.Cents is not { Length: >= 2 } c)
                continue;
            // Include every sampled point and all half-fret boundaries.
            // This covers rounding midpoints and a direct legato switch.
            double step = n.Seconds / (c.Length - 1);
            for (int j = 1; j < c.Length; j++)
            {
                times.Add(start + step * j);
                int a = c[j - 1],
                    b = c[j];
                int first = 1 + (int)Math.Floor(Math.Min(a, b) / 50d);
                for (int x = 50 * first; x < Math.Max(a, b); x += 50)
                    times.Add(start + step * (j - 1 + (double)(x - a) / (b - a)));
            }
        }
        var active = new List<int>(6);
        int next = 0,
            intervals = 0,
            issues = 0,
            maxSpan = 0,
            nearNut = 0;
        double previous = 0;
        foreach (double end in times)
        {
            double begin = previous;
            previous = end;
            if (end - begin < 1e-8)
                continue;
            double at = (begin + end) / 2;
            while (next < starts.Length && starts[next] <= at)
                active.Add(next++);
            active.RemoveAll(k => starts[k] + map.Notes[k].Seconds <= at);
            if (active.Count == 0)
                continue;
            intervals++;
            Fretting shape = default;
            int low = 25,
                high = 0;
            bool conflict = false;
            foreach (int k in active)
            {
                ref readonly var n = ref map.Notes[k];
                int fret = n.Pitch - Guitar.Open[n.String] - song.Capo;
                var guide = map.Guides[k];
                if (n.Slide || guide?.ChangesFret == true)
                {
                    double cents = StringGesture.Sample(n.Cents, (at - starts[k]) / n.Seconds);
                    fret += (int)Math.Round(guide?.Travel(cents) ?? cents / 100);
                }
                conflict |= shape.Uses(n.String) || fret < 0 || fret + song.Capo > 24 || fret == 0 && bends[k];
                shape = shape.Add(new(n.String, fret), bends[k]);
                if (fret > 0)
                {
                    low = Math.Min(low, fret);
                    high = Math.Max(high, fret);
                }
            }
            maxSpan = Math.Max(maxSpan, high - low);
            if (low <= 3)
                nearNut = Math.Max(nearNut, high - low);
            if ((conflict || !shape.Reachable()) && ++issues <= 5)
                Console.Error.WriteLine($"Invalid grip at {at:F5}s, frets {low}–{high}");
        }
        Console.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    intervals,
                    issues,
                    maxSpan,
                    nearNut,
                }
            )
        );
        return issues == 0 ? 0 : 1;
    }

    // Compare the visible frets against a forward-only simulation of six
    // strings. Include silences and every frame of the tempo map. The older
    // written-step display is measured against exactly the same clock.
    static int VerifyBoard(string path)
    {
        var song = Files.ReadScore(path);
        var window = PerformanceWindow.Create(song)
            ?? throw new InvalidDataException("需要含分弦演奏时间的弦页谱。");
        var map = window.Timeline;
        var options = new PlayOptions();
        var motion = new FretMotion(song, options, map);
        Span<PlayedFret> positions = stackalloc PlayedFret[6 * FretCues.Capacity];
        Span<int> playing = stackalloc int[7];
        playing.Fill(-1);
        const int fps = 60;
        int steps = song.BarSize,
            frames = 0,
            sounded = 0,
            across = 0,
            pastRest = 0,
            currentRest = 0,
            pastWrong = 0,
            currentWrong = 0,
            hidden = 0,
            index = 0,
            previewWrong = 0;
        var previous = motion.At(0);
        double maxMove = 0;
        var secs = song.Seconds;
        for (int frame = 0; frame / (double)fps < secs; frame++)
        {
            double at = song.StepAt(frame / (double)fps);
            if (at >= song.TotalSteps)
                break;
            frames++;
            var view = motion.At(at);
            maxMove = Math.Max(
                maxMove,
                Math.Max(Math.Abs(previous.Left - view.Left), Math.Abs(previous.Right - view.Right))
            );
            previous = view;
            int bar = (int)at / steps,
                local = (int)at % steps;
            var old = song.Bars[bar].At(local);
            while (index < map.Notes.Length && map.Notes[index].Start <= at)
            {
                playing[map.Notes[index].String] = index;
                index++;
            }
            int count = window.Fill(positions, options, at, 1, 0, 24);
            int held = 0;
            while (held < count && positions[held].Due <= 0)
                held++;
            int expected = 0;
            bool before = true,
                now = true,
                carry = false,
                cropped = false;
            for (int s = 1; s <= 6; s++)
            {
                int noteIndex = playing[s];
                if (noteIndex < 0)
                    continue;
                ref readonly var n = ref map.Notes[noteIndex];
                if (n.End <= at)
                    continue;
                expected++;
                carry |= n.Written / steps < bar;
                var tone = new Tone(s, n.Pitch - Guitar.Open[s] - song.Capo);
                before &= old != null && old.Notes.AsSpan().Contains(tone);
                bool found = false;
                foreach (var shown in positions[..held])
                    found |=
                        shown.Index == noteIndex && shown.Tone == tone && Math.Abs(shown.End + at - n.End) < 1e-8;
                now &= found;
                cropped |= !Inside(view, tone.Fret);
                if (n.Slide && n.Cents != null)
                    foreach (var cents in n.Cents)
                        cropped |= !Inside(view, tone.Fret + (int)Math.Round(cents / 100d));
            }
            bool upcoming = true;
            for (int j = held; j < count; j++)
            {
                int k = index + (j - held);
                upcoming &=
                    k < map.Notes.Length
                    && positions[j].Index == k
                    && Math.Abs(positions[j].Due + at - map.Notes[k].Start) < 1e-8;
            }
            int following = index + (count - held);
            if (
                count < positions.Length
                && following < map.Notes.Length
                && map.Notes[following].Start < at + 24 - 1e-8
            )
                upcoming = false;
            if (!upcoming)
                previewWrong++;
            if (carry)
                across++;
            if (cropped)
                hidden++;
            if (!before || (old?.Notes.Length ?? 0) != expected)
                pastWrong++;
            if (!now || expected != held)
                currentWrong++;
            if (expected > 0)
            {
                sounded++;
                if (old == null)
                    pastRest++;
                if (held == 0)
                    currentRest++;
            }
        }
        Console.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    fps,
                    frames,
                    sounded,
                    across,
                    pastRest,
                    currentRest,
                    pastWrong,
                    currentWrong,
                    previewWrong,
                    hidden,
                    maxMove,
                }
            )
        );
        return currentWrong + previewWrong + hidden == 0 ? 0 : 1;

        static bool Inside(FretWindow range, int fret) =>
            fret == 0 || range.Left <= fret - 1 + 1e-6 && range.Right >= fret - 1e-6;
    }
}
