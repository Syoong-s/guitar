using FretStudio.Audio;

namespace FretStudio.Music;

internal enum StringAction : byte
{
    Bend,
    PreBend,
    Release,
    Slide,
    HammerOn,
    PullOff,
    TremoloBar,
    Vibrato,
}

// Keep the order of travel. A peak alone would tell the player to stop
// on the highest fret even when the recording returns to the attack.
internal readonly record struct SlideRoute(int From, int First, int? Across, bool Returns)
{
    internal static SlideRoute Trace(short[] path, int from)
    {
        int up = 0,
            down = 0;
        for (int i = 1; i < path.Length; i++)
        {
            if (path[i] > path[up])
                up = i;
            if (path[i] < path[down])
                down = i;
        }
        int stop = Math.Abs((int)path[up]) >= Math.Abs((int)path[down]) ? up : down;
        int first = stop;
        int? across = null;
        int Fret(int i) => from + (int)Math.Round(path[i] / 100d);
        if (path[up] >= 75 && path[down] <= -75 && Fret(down) > 0 && Fret(up) <= 24)
        {
            first = Math.Min(up, down);
            stop = Math.Max(up, down);
            across = Fret(stop);
        }
        bool returns =
            Math.Abs((int)path[0]) <= 48
            && Math.Abs((int)path[^1]) <= 40
            && Math.Abs((int)path[stop]) >= 75
            && stop < path.Length - 1;
        return new(from, Fret(first), across, returns);
    }

    internal string Frets =>
        $"{From} → {First}" + (Across is int other ? $" → {other}" : "") + (Returns ? $" → {From}" : "");

    internal string Mark
    {
        get
        {
            string direction = First > From ? "↗" : "↘";
            string reverse = First > From ? "↘" : "↗";
            return direction
                + First
                + (Across is int other ? reverse + other : "")
                + (
                    Returns
                        ? Across.HasValue
                            ? direction
                            : reverse
                        : ""
                );
        }
    }
}

// One performance guide for the TAB, both necks and the falling lanes.
// Derive the text once, never in the animation loop. Cents are heard
// pitch. Only a slide or a legato fret change moves along the fingerboard.
internal sealed record StringGesture(StringAction Action, int Amount, int Target, string Mark, string Instruction)
{
    internal SlideRoute? Route { get; init; }
    internal bool Legato => Action is StringAction.HammerOn or StringAction.PullOff;
    internal bool ChangesFret => Action == StringAction.Slide || Legato;
    internal bool IsBend => Action is StringAction.Bend or StringAction.PreBend or StringAction.Release;

    // Legato switches contact between two stationary fingers. Never ask
    // for a passing fret between them, even on a slow practice loop.
    internal double Travel(double cents) => Travel(cents, Legato ? Amount / 100 : 0);

    internal static double Travel(double cents, int legatoStep) =>
        legatoStep == 0 ? cents / 100d
        : cents * Math.Sign(legatoStep) >= Math.Abs(legatoStep) * 50 ? legatoStep
        : 0;

    // Use the same quarter-tone decision as the guide when assigning
    // fingers. A small intentional bend also requires a fretted string.
    internal static bool NeedsFinger(short[]? curve, double seconds)
    {
        if (curve == null)
            return false;
        int high = 0;
        foreach (int c in curve)
        {
            if (Math.Abs(c) >= 65)
                return true;
            high = Math.Max(high, c);
        }
        return high >= 48 && Read(curve, false, 7, seconds)?.IsBend == true;
    }

    internal static double Sample(short[]? path, double fraction)
    {
        if (path is not { Length: >= 2 })
            return 0;
        double at = Math.Clamp(fraction, 0, 1) * (path.Length - 1);
        int left = Math.Min((int)at, path.Length - 2);
        return path[left] + (path[left + 1] - path[left]) * (at - left);
    }

    // A hammer-on or pull-off has two stable frets separated by a very
    // brief change. A smooth ramp through the interval is a different
    // gesture, even with the same start and destination. Insist on
    // sufficient time resolution to tell the two apart.
    internal static int LegatoStep(short[]? curve, double seconds)
    {
        if (
            curve is not { Length: >= 7 }
            || seconds < .115
            || seconds > (curve.Length - 1) * .035
            || Math.Abs((int)curve[0]) > 27
        )
            return 0;
        int target = (int)Math.Round(curve[^1] / 100d);
        if (target == 0 || Math.Abs(target) > 4 || Math.Abs(curve[^1] - target * 100) > 24)
            return 0;
        int low = 0,
            high = curve.Length - 1;
        while (low + 1 < curve.Length && Math.Abs((int)curve[low + 1]) < 30)
            low++;
        while (high > 0 && Math.Abs(curve[high - 1] - target * 100) < 30)
            high--;
        double period = seconds / (curve.Length - 1);
        if (low * period < .043 || (curve.Length - 1 - high) * period < .043 || (high - low) * period > .047)
            return 0;
        for (int i = low + 1; i <= high; i++)
            if ((curve[i] - curve[i - 1]) * Math.Sign(target) < -12)
                return 0;
        // A 30-cent tolerance at each end can hide most of a one-fret
        // slide. Measure how much of the entire interval is crossed in
        // 20 ms centered on the change, regardless of its pitch span.
        int middle = low + 1;
        while (middle < high && curve[middle] * Math.Sign(target) < 50 * Math.Abs(target))
            middle++;
        int prior = curve[middle - 1];
        double fraction = (50.0 * target - prior) / (curve[middle] - prior);
        double center = (middle - 1 + fraction) / (curve.Length - 1);
        double radius = .010 / seconds;
        double move = Sample(curve, center + radius) - Sample(curve, center - radius);
        if (move * Math.Sign(target) < 45 * Math.Abs(target))
            return 0;
        return target;
    }

    // Wide electric vibrato often oscillates above the fretted pitch,
    // without crossing zero. Count complete peaks at plausible spacing.
    static bool Cyclic(short[] path, double seconds, int maximum)
    {
        if (seconds < .42 || path.Length < 12 || maximum is < 57 or > 155 || path[0] > 44)
            return false;
        int peak = 0,
            low = path[0],
            index = 0,
            last = -1,
            waves = 0;
        int depth = Math.Max(36, maximum / 3);
        for (int i = 1; i < path.Length; i++)
        {
            int v = path[i];
            if (v >= peak)
            {
                peak = v;
                index = i;
            }
            if (peak - v < depth)
            {
                low = Math.Min(low, v);
                continue;
            }
            if (peak - low >= depth && peak >= maximum * .54)
            {
                // A MIDI tick can shift an endpoint by a fraction of a
                // millisecond. Do not turn that into a different technique
                // when the pitch samples represent the same 300 ms cycle.
                double periodMs = Math.Round(1000 * (index - last) * seconds / (path.Length - 1));
                waves = last >= 0 && periodMs is >= 85 and <= 300 ? waves + 1 : 1;
                last = index;
                if (waves >= 3)
                    return true;
            }
            peak = low = v;
        }
        return false;
    }

    // A sustained bend has a pitch center. Measuring a vibrato by its
    // highest sample can overstate the requested bend by a quarter tone.
    // Brief peaks still use the measured maximum. Never edit the curve.
    static double HeldPeak(short[] path, int peak, double seconds)
    {
        if (peak < 75 || path.Length < 8 || seconds < .24)
            return peak;
        int min = peak - Math.Min(45, peak / 3);
        int run = 0,
            total = 0,
            longest = 0,
            sum = 0;
        foreach (int x in path)
        {
            if (x < min)
            {
                run = total = 0;
                continue;
            }
            total += x;
            if (++run > longest)
            {
                longest = run;
                sum = total;
            }
        }
        return longest >= 5 && (longest - 1) * seconds >= .13 * (path.Length - 1) ? sum / (double)longest : peak;
    }

    static bool Returned(short[] path, int peak, double seconds)
    {
        if (peak >= 65 && path[^1] < peak - 56)
            return true;
        if (seconds < .16 || path.Length < 8)
            return false;
        // Ignore at most 25 ms of damping noise after a stable return.
        double dt = seconds / (path.Length - 1);
        int limit = Math.Min(35, peak / 3);
        int at = path.Length - 1;
        while (at > 0 && Math.Abs((int)path[at]) > limit)
            if ((path.Length - at--) * dt > .025)
                return false;
        int last = at;
        while (at >= 0 && Math.Abs((int)path[at]) <= limit)
            at--;
        return last - at >= 3 && (last - at) * dt >= .05 && Array.IndexOf(path, (short)peak) <= at;
    }

    internal static StringGesture? Read(short[]? path, bool slide, int fret, double seconds, bool arm = false)
    {
        if (path is not { Length: >= 2 })
            return null;
        int high = 0,
            low = 0,
            turns = 0,
            side = 0,
            held = 0;
        foreach (int v in path)
        {
            high = Math.Max(high, v);
            low = Math.Min(low, v);
            if (Math.Abs(v) >= 45)
                held++;
            if (Math.Abs(v) >= 18 && Math.Sign(v) != side)
            {
                side = Math.Sign(v);
                turns++;
            }
        }
        if (arm)
            return new(StringAction.TremoloBar, low, fret, "摇", "摇把下压后回位 · 保持指型");
        int step = LegatoStep(path, seconds);
        if (step != 0 && fret + step is >= 0 and <= 24)
        {
            int end = fret + step;
            return step > 0
                ? new(StringAction.HammerOn, 100 * step, end, $"H{end}", $"击弦至 {end} 品 · 不再拨弦")
                : new(
                    StringAction.PullOff,
                    100 * step,
                    end,
                    $"P{end}",
                    end == 0 ? "勾弦至空弦" : $"勾弦至 {end} 品 · 不再拨弦"
                );
        }
        // No left-hand pitch instruction for the drift of an open string.
        // Open-string legato and a confirmed common bridge dip are above.
        if (fret == 0)
            return null;
        if (slide || PlayedTone.Wide(path))
        {
            var route = SlideRoute.Trace(path, fret);
            int end = route.First;
            if (end < 1 || end > 24 || end == fret)
                return null;
            return new StringGesture(
                StringAction.Slide,
                (end - fret) * 100,
                end,
                route.Mark,
                $"同弦滑音 {route.Frets} 品 · 只拨一次"
            )
            {
                Route = route,
            };
        }
        if (turns >= 5 && high - low >= 49 && high <= 85 && low >= -85 || low >= -37 && Cyclic(path, seconds, high))
            return new(StringAction.Vibrato, Math.Max(high, -low), fret, "≈", "揉弦 · 保持按品");
        bool pre = path[0] >= 65;
        bool down = !pre && -low > high;
        int peak = Math.Max(high, -low);
        bool returns = !pre && !down && peak >= 48 && Returned(path, high, seconds);
        if (!pre && peak < 65)
        {
            // A deliberate quarter bend has a clear rise and a held
            // target. Ordinary tuning offsets never need a TAB marker.
            if (
                high < 48
                || low < -20
                || Math.Abs((int)path[0]) > 25
                || high - path[0] < 36
                || held < 3
                || seconds < .16
                || held * seconds / path.Length < .065
                || path[^1] < 42 && !returns
            )
                return null;
        }
        int initial = pre || down || path[0] is < 5 or > 30 ? 0 : path[0];
        double requested = pre ? path[0] : (down ? peak : HeldPeak(path, peak, seconds)) - initial;
        int amount = Math.Max(50, (int)Math.Round(requested / 50d) * 50);
        string value = (amount / 100d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        string interval = amount switch
        {
            50 => "四分之一音",
            100 => "半音",
            200 => "全音",
            _ => $"{value} 个半音",
        };
        if (pre)
        {
            bool release = path.Min() <= path[0] - 60;
            return new(
                StringAction.PreBend,
                amount,
                fret,
                "预" + value,
                "预推" + interval + "再拨弦" + (release ? "，随后回落" : "")
            );
        }
        if (down)
            return new(
                StringAction.Release,
                -amount,
                fret,
                "↓" + value,
                "音高下行 " + interval + " · 可尝试预推回落"
            );
        return new(
            StringAction.Bend,
            amount,
            fret,
            "↑" + value + (returns ? "↓" : ""),
            "推弦 " + interval + (returns ? "，随后回落" : "")
        );
    }

    internal static StringGesture?[] Build(PerformanceMap.Note[] notes, int capo)
    {
        var result = new StringGesture?[notes.Length];
        for (int i = 0; i < notes.Length; i++)
        {
            ref readonly var n = ref notes[i];
            int line = (n.String - 1) % 6 + 1;
            int fret = n.Pitch - Guitar.Open[line] - capo;
            result[i] = Read(n.Cents, n.Slide, fret, n.Seconds, n.TremoloBar);
        }
        return result;
    }
}
