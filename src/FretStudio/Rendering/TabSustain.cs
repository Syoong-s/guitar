using static FretStudio.Rendering.Draw;

namespace FretStudio.Rendering;

internal sealed partial class ScoreView
{
    object? shown;

    // Name the trajectory from the recorded attack. A downward interval
    // alone cannot identify the actual fret of a pre-bent string.
    internal static string? BendHint(int line, short[] curve, int fret = 0, bool slide = false)
    {
        if (slide || PlayedTone.Wide(curve))
            return fret > 0
                ? $"{line} 弦 · 建议同弦滑音\n{SlideRoute.Trace(curve, fret).Frets} 品  ·  只拨一次"
                : $"{line} 弦 · 建议同弦滑音";
        var moves = BendMotion.Describe(curve);
        if (moves.Length == 0)
        {
            int direction = 0,
                changes = 0;
            foreach (int v in curve)
            {
                if (Math.Abs(v) < 17 || Math.Sign(v) == direction)
                    continue;
                direction = Math.Sign(v);
                changes++;
            }
            return changes >= 5 ? $"{line} 弦 · 揉弦\n音高在同一次拨弦内反复起伏" : null;
        }
        if (moves[0].To == 0)
        {
            string motion = string.Join(" → ", moves.Select(m => (m.End / 100d).ToString("0.#")));
            return $"{line} 弦 · {fret} 品先预推 {moves[0].End / 100d:0.#} 个半音，再拨弦\n相对按品（半音）  {motion}";
        }
        string label =
            moves[0].End < 0 && fret > 0 && fret + Math.Round(curve.Min() / 100d) == 0 ? "下行至空弦，可用勾弦"
            : moves[0].End < 0 ? "音高下行，可尝试预推回落"
            : moves[0].From > .26 ? "延迟推弦"
            : "推弦";
        string path = string.Join(" → ", moves.Select(m => (m.End / 100d).ToString("+0.#;-0.#;0")));
        return $"{line} 弦 · {label}\n相对起音（半音）  0 → {path}";
    }

    void ShowBend(Cell? target, Point point)
    {
        if (
            tab
            && target is { Gap: > 0 } cell
            && sustains != null
            && cell.Index < sustains.Length
            && sustains[cell.Index] is { } lines
            && Song != null
        )
        {
            int line = 1 + (int)Math.Round((point.Y - cell.TabTop) / (1.14 * cell.Gap));
            foreach (var n in lines)
            {
                bool label =
                    n.HasLabel
                    && Math.Abs(point.Y - cell.TabTop + 1.52 * cell.Gap) < .82 * cell.Gap
                    && Math.Abs(point.X - cell.X(n.Start)) <= 1.4 * cell.Gap;
                var cue = Song.MatchTone ? n.Cue : null;
                object? details = (object?)cue ?? n.Curve;
                if (
                    details == null
                    || !label
                        && (
                            n.String != line
                            || point.X < (n.Start < 0 ? cell.Bounds.Left : cell.X(n.Start) - cell.Gap * .5)
                            || point.X > (n.End >= Song.BarSize ? cell.Bounds.Right : cell.X(n.End))
                        )
                )
                    continue;
                if (!ReferenceEquals(shown, details))
                {
                    shown = details;
                    string? hint =
                        n.Gesture is { } action
                        && (action.ChangesFret || action.Action is StringAction.TremoloBar or StringAction.Vibrato)
                            ? $"{n.String} 弦 · {n.Fret} 品 · {action.Instruction}"
                        : n.Curve == null ? null
                        : BendHint(n.String, n.Curve, n.Fret, n.Slide);
                    if (n.Gesture is { IsBend: true } bend)
                        hint =
                            $"{n.String} 弦 · {n.Fret} 品 · {bend.Instruction}"
                            + (
                                hint?.Contains('\n') == true
                                    ? hint[hint.IndexOf('\n')..]
                                    : "\n箭头后的数字表示半音数"
                            );
                    if (cue != null)
                        hint = (hint == null ? "" : hint + "\n") + cue.Hint(n.String);
                    ToolTip = hint;
                }
                return;
            }
        }
        if (shown == null)
            return;
        shown = null;
        ToolTip = null;
    }

    // Draw one fret per pick, even if notation has split it into tied
    // durations. Split only the line at bar boundaries, never the pitch.
    readonly record struct Sustain(
        int String,
        double Start,
        double End,
        short[]? Curve,
        int Fret = 0,
        bool Slide = false,
        HarmonicCue? Cue = null,
        StringGesture? Gesture = null
    )
    {
        internal bool HasLabel =>
            Start >= 0 && Gesture is { } g && (g.Action != StringAction.Vibrato || g.Amount >= 65);

        internal static List<Sustain>[] Group(Score song, PerformanceMap? timeline)
        {
            int size = song.BarSize;
            var result = new List<Sustain>[song.Bars.Count];
            if (timeline != null)
            {
                var guides = timeline.Guides;
                for (int index = 0; index < timeline.Notes.Length; index++)
                {
                    ref readonly var n = ref timeline.Notes[index];
                    int bar = n.Written / size;
                    double end = Math.Min(song.TotalSteps, n.End);
                    if (end - n.Written < 2.5 && n.Cents == null && end <= (bar + 1) * size)
                        continue;
                    var cue = HarmonicCue.Find(n, timeline);
                    for (int i = bar; i < result.Length && i * size < end; i++)
                        (result[i] ??= []).Add(
                            new(
                                n.String,
                                n.Written - i * size,
                                end - i * size,
                                n.Cents,
                                n.Pitch - Guitar.Open[n.String] - song.Capo,
                                n.Slide,
                                cue,
                                guides[index]
                            )
                        );
                }
            }
            else
            {
                for (int i = 0; i < song.Bars.Count; i++)
                    foreach (var h in song.Bars[i].Hits)
                    {
                        if (h.Length is 1 or 2 or 3 or 4 or 6 or 8 or 12 or 16)
                            continue;
                        foreach (var t in h.Notes)
                            (result[i] ??= []).Add(new(t.String, h.Step, h.End, null));
                    }
            }
            return result;
        }
    }

    void PaintSustains(DrawingContext dc, Cell cell, double top, double g, List<Sustain> lines)
    {
        int size = Song!.BarSize;
        var plain = new Pen(Theme.Brush("BeatLine"), Math.Max(1.6, g * .22));
        var bend = new Pen(Theme.Brush("BeatLine"), Math.Max(1.3, g * .17)) { LineJoin = PenLineJoin.Round };
        var ink = Theme.Brush("AccentText");
        var contour = new Pen(ink, Math.Max(1.35, g * .175))
        {
            LineJoin = PenLineJoin.Round,
            EndLineCap = PenLineCap.Round,
        };
        double edge = cell.Bounds.Left;
        for (int k = 0; k < lines.Count; k++)
        {
            var n = lines[k];
            if (n.HasLabel)
            {
                double next = cell.Bounds.Right;
                for (int j = k + 1; j < lines.Count; j++)
                    if (lines[j].HasLabel && lines[j].Start > n.Start)
                    {
                        next = (cell.X(n.Start) + cell.X(lines[j].Start)) * .5;
                        break;
                    }
                if (cell.X(n.Start) > edge)
                    edge = Badge(dc, n.Gesture!, cell.X(n.Start), top - 1.52 * g, edge, next, g);
            }
            double y = top + (n.String - 1) * 1.14 * g;
            double x0 = n.Start < 0 ? cell.Bounds.Left + 1 : cell.X(n.Start) + .8 * g;
            double x1 = n.End >= size ? cell.Bounds.Right - 1 : cell.X(n.End) - .78 * g;
            if (x1 < x0 + .42 * g)
                continue;
            if (n.Curve is not { Length: >= 2 } curve)
            {
                dc.PushOpacity(.72);
                Line(dc, plain, x0, y, x1, y);
                if (n.End <= size)
                    Line(dc, plain, x1, y - .21 * g, x1, y + .21 * g);
                dc.Pop();
                DrawCue(n, y, x0, x1);
                continue;
            }
            bool slide = n.Slide;
            // Keep the indication inside the space reserved for this
            // string. A full bend is about half the string spacing.
            int steps = Math.Max(2, Math.Min(curve.Length, (int)(x1 - x0)));
            var path = new StreamGeometry();
            double from = Math.Max(n.Start, 0),
                to = Math.Min(n.End, size);
            using (var ctx = path.Open())
            {
                for (int i = 0; i <= steps; i++)
                {
                    double t = from + (to - from) * i / steps;
                    int index = Math.Clamp(
                        (int)Math.Round((curve.Length - 1) * (t - n.Start) / (n.End - n.Start)),
                        0,
                        curve.Length - 1
                    );
                    var point = new Point(
                        Math.Clamp(cell.X(t), x0, x1),
                        y - .48 * g * Math.Tanh(curve[index] / (slide ? 490d : 113d))
                    );
                    if (i == 0)
                        ctx.BeginFigure(point, false, false);
                    else
                        ctx.LineTo(point, true, true);
                }
            }
            path.Freeze();
            dc.DrawGeometry(null, n.Gesture != null ? contour : bend, path);
            DrawCue(n, y, x0, x1);
        }

        void DrawCue(Sustain n, double y, double x0, double x1)
        {
            if (!Song.MatchTone || n.Cue is not { } cue)
                return;
            double step = n.Start + cue.Offset;
            if (step < 0 || step >= size || x1 - x0 < g)
                return;
            if (n.Curve is { Length: >= 2 } curve)
            {
                double ratio = Math.Clamp(cue.Offset / (n.End - n.Start), 0, 1);
                int index = (int)Math.Round(ratio * (curve.Length - 1));
                y -= .48 * g * Math.Tanh(curve[index] / 113d);
            }
            // An open ring on the sustain. No additional fret number.
            double x = Math.Clamp(cell.X(step), x0, x1);
            double radius = Math.Clamp(.29 * g, 2.2, 4.8);
            var ring = new Pen(Theme.Brush("AccentText"), Math.Max(1.4, .16 * g));
            dc.DrawEllipse(null, ring, new Point(x, y), radius, radius);
        }
    }

    double Badge(DrawingContext dc, StringGesture gesture, double x, double y, double left, double right, double g)
    {
        var ink = Theme.Brush("AccentText");
        double size = Math.Clamp(1.13 * g, 8, 13);
        var text = Text(gesture.Mark, size, ink, dpi, true);
        double available = right - left - 2;
        if (text.Width + 5 > available)
        {
            var small = gesture.Mark.TrimEnd('↓', '↗', '↘');
            if (small.Length == 0)
                small = gesture.Mark;
            text = Text(small, Math.Max(7, size * .85), ink, dpi, true);
            if (text.Width + 3 > available)
                text = Text(small[..1], Math.Max(7, size * .90), ink, dpi, true);
        }
        if (text.Width + 2 > available)
            return left;
        double w = Math.Min(text.Width + 6, available),
            h = Math.Min(g * 1.44, size * 1.38);
        double start = Math.Clamp(x - w / 2, left + 1, Math.Max(left + 1, right - w - 1));
        dc.DrawRoundedRectangle(Theme.Brush("Pale"), null, new Rect(start, y - h / 2, w, h), h * .29, h * .29);
        dc.DrawText(text, new Point(start + (w - text.Width) / 2, y - text.Height / 2 - .25));
        return start + w + 1;
    }
}
