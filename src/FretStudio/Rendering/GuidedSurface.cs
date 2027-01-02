using static FretStudio.Rendering.Draw;
using S = FretStudio.Rendering.StringPalette;

namespace FretStudio.Rendering;

internal sealed partial class GuidedFretboard
{
    static readonly Brush Deck = S.Gradient(true, "#141821", "#202735", "#1C2230", "#171D2A", "#131822"),
        Glass = S.Gradient(false, "#143E92A2", "#07394369", "#0C635684"),
        StringShade = Theme.Make("#A40B1019"),
        Post = Theme.Make("#798D9FBC"),
        PostEdge = Theme.Make("#39DFE9FC"),
        OpenTint = Theme.Make("#35080C14"),
        NutBright = Theme.Make("#C7D2E2"),
        Pin = Theme.Make("#8295A7C0"),
        Hover = Theme.Make("#23F0F5FF"),
        Pulse = Theme.Make("#FF8155"),
        PulsePast = Theme.Make("#B8FF9C7A"),
        PulseRest = Theme.Make("#464F61"),
        PulseRail = Theme.Make("#818C9F"),
        PulseFill = Theme.Make("#1BFF9776");
    static readonly Pen HeaderRule = S.Stroke(Theme.Make("#23000000"), 1),
        StringGlint = S.Stroke(Theme.Make("#50F1F4FA"), .55),
        PinEdge = S.Stroke(Theme.Make("#22414F69"), 1.15),
        CueKey = S.Stroke(S.Paper, 1.4),
        FretShadow = S.Stroke(StringShade, 2.3),
        FretFace = S.Stroke(Post, 1.6),
        FretShine = S.Stroke(PostEdge, .8),
        NutShadow = S.Stroke(StringShade, 5),
        NutFace = S.Stroke(NutBright, 3.4),
        NutShine = S.Stroke(S.Paper, .9);
    static readonly Pen[] Wire = Enumerable
        .Range(0, 7)
        .Select(s => S.Stroke(S.Alpha(S.Color[s], 111), .8 + .19 * s))
        .ToArray();

    double LegendWidth =>
        ActualWidth < 595 ? 20
        : !preview ? 94
        : ActualWidth >= 775 ? 230
        : 161;

    void PaintNeck(DrawingContext dc)
    {
        double w = ActualWidth,
            h = ActualHeight;
        dc.DrawRectangle(Deck, null, new Rect(RenderSize));
        dc.DrawRectangle(Glass, null, new Rect(RenderSize));
        double top = firstRow - .49 * row,
            bottom = Y(6) + .49 * row;
        Point EdgeAt(double u, double y) => new(Project(u, y), y);
        Geometry Panel(double a, double b) =>
            Shape(EdgeAt(a, top), EdgeAt(b, top), EdgeAt(b, bottom), EdgeAt(a, bottom));
        if (header > 0)
        {
            dc.DrawRectangle(OpenTint, null, new Rect(0, 0, w, header));
            Line(dc, HeaderRule, 0, header, w, header);
        }
        dc.DrawGeometry(OpenTint, null, Panel(gutter, nut));
        frettedArea = Panel(nut, end);
        double labelY = bottom + (h - bottom) * .47;
        Label(dc, Numbers[0], Math.Clamp(row * .6, 10.75, 13), S.Paper, Project(Middle(0), bottom), labelY, dpi);
    }

    // All contact points use the same fractional boundaries as Hit and
    // Center. The strings and open notes are drawn on separate frozen layers.
    void PaintPosts(DrawingContext dc)
    {
        double top = firstRow - .49 * row,
            bottom = Y(6) + .49 * row;
        double labelY = bottom + (ActualHeight - bottom) * .47;
        void WireAt(double x, Pen pen) => Line(dc, pen, Project(x, top), top, Project(x, bottom), bottom);
        void PostAt(double x)
        {
            WireAt(x + .9, FretShadow);
            WireAt(x, FretFace);
            WireAt(x - .6, FretShine);
        }
        PostAt(nut);
        PostAt(end);
        if (window.Left < .6)
        {
            dc.PushOpacity(Math.Clamp(1 - window.Left / .6, 0, 1));
            WireAt(nut + 1, NutShadow);
            WireAt(nut, NutFace);
            WireAt(nut - .85, NutShine);
            dc.Pop();
        }

        double spacing = (end - nut) * .82 / window.Width;
        double r = Math.Clamp(row * .16, 2.2, 5);
        int size = (int)Math.Round(Math.Clamp(row * .6, 10.75, 13));
        for (int fret = Math.Max(1, (int)window.Left + 1); fret <= Math.Min(24 - capo, window.Right + 1); fret++)
        {
            double x = edges[fret];
            double wire = Math.Clamp(Math.Min(x - nut, end - x) / 10, 0, 1);
            if (wire > .001)
            {
                if (wire < 1)
                    dc.PushOpacity(wire);
                PostAt(x);
                if (wire < 1)
                    dc.Pop();
            }
            double opacity = VisibilityOf(fret);
            if (opacity < .001)
                continue;
            if (opacity < 1)
                dc.PushOpacity(opacity);
            double mid = Middle(fret);
            bool inlay = (fret + capo) % 12 is 3 or 5 or 7 or 9 or 0;
            if (inlay)
            {
                void Dot(double y) => dc.DrawEllipse(Pin, PinEdge, new(Project(mid, y), y), r, r);
                if ((fret + capo) % 12 == 0)
                {
                    Dot(Y(2) + row / 2);
                    Dot(Y(4) + row / 2);
                }
                else
                    Dot(Y(3) + row / 2);
            }
            double ink = fret % 2 == 0 ? 1 : Math.Clamp((spacing - 15) / 6, 0, 1);
            if (ink > 0)
            {
                if (ink < 1)
                    dc.PushOpacity(ink);
                Glyph(dc, Numbers[fret], size, inlay ? S.Paper : S.Label, new(Project(mid, bottom), labelY), inlay);
                if (ink < 1)
                    dc.Pop();
            }
            if (opacity < 1)
                dc.Pop();
        }
    }

    void PaintStrings(DrawingContext dc)
    {
        double size = Math.Clamp(row * .6, 10.75, 14);
        for (int s = 1; s <= 6; s++)
        {
            double y = Y(s);
            double begin = Project(gutter, y),
                finish = Project(end, y);
            var underneath = S.Stroke(StringShade, Wire[s].Thickness + .8);
            Line(dc, underneath, begin, y + 1.18, finish, y + 1.18);
            Line(dc, Wire[s], begin, y, finish, y);
            double edge = y - .4 * Wire[s].Thickness;
            Line(dc, StringGlint, begin, edge, finish, edge);
            Label(dc, Numbers[s], size, S.Color[s], Project(gutter * .27, y), y - .35, dpi, true);
            Label(
                dc,
                Guitar.Name(Guitar.Open[s] + capo, false),
                size,
                S.Label,
                Project(gutter * .68, y),
                y - .35,
                dpi,
                true
            );
        }
    }

    void PaintLegend(DrawingContext dc)
    {
        double w = ActualWidth;
        if (header <= 0 || w < 595)
            return;
        double cy = header * .5,
            x0 = w - LegendWidth + 18;
        dc.DrawEllipse(S.Paper, null, new(x0, cy), 4.5, 4.5);
        Label(dc, "当前", 11.5, S.Paper, x0 + 27, cy, dpi);
        if (!preview)
            return;
        dc.DrawEllipse(null, CueKey, new(x0 + 65, cy), 4.5, 4.5);
        Label(dc, "下一音", 11.5, S.Label, x0 + 97, cy, dpi);
        if (w < 775)
            return;
        dc.DrawEllipse(null, CueKey, new(x0 + 141, cy), 6.1, 6.1);
        dc.DrawEllipse(S.Paper, null, new(x0 + 141, cy), 3.1, 3.1);
        Label(dc, "再拨", 11.5, S.Label, x0 + 170, cy, dpi);
    }

    // The beat strip belongs to the same surface. Repeated attacks keep
    // separate ticks even when they occupy exactly the same string and fret.
    void PaintPulse(DrawingContext dc)
    {
        var song = score!;
        double y = header / 2,
            w = ActualWidth;
        double from = Math.Clamp(w * .195, w >= 595 ? 166 : 125, 202);
        double to = w - LegendWidth;
        if (captions == null || captionBar != queue.Bar || nextCaption != queue.NextBar)
        {
            ticks = null;
            captionBar = queue.Bar;
            nextCaption = queue.NextBar;
            captions = new DrawingGroup();
            using (var g = captions.Open())
            {
                string Name(int index)
                {
                    string chord = song.Bars[index].Chord;
                    return chord.Length > 0 ? chord : $"第 {index + 1} 节";
                }
                var current = Text(Name(captionBar), Math.Clamp(header * .43, 13, 17), S.Paper, dpi, true);
                current.MaxTextWidth = from - 28;
                current.MaxLineCount = 1;
                current.Trimming = TextTrimming.CharacterEllipsis;
                g.DrawText(current, new(18, y - current.Height / 2));
                double x = 18 + current.Width + 17;
                if (nextCaption >= 0 && from - x > 39)
                {
                    // A partial bar number or chord can suggest a wrong
                    // change. Fall back to a complete number on narrow necks.
                    double available = from - x - 23;
                    double font = Math.Clamp(header * .37, 11, 14);
                    var next = Text(Name(nextCaption), font, S.Label, dpi, true);
                    if (next.Width > available)
                        next = Text((nextCaption + 1).ToString(), font, S.Label, dpi, true);
                    if (next.Width <= available)
                    {
                        var pen = S.Stroke(S.Quiet, 1.25);
                        Line(g, pen, x - 2, y - 3.6, x + 1.6, y);
                        Line(g, pen, x + 1.6, y, x - 2, y + 3.6);
                        g.DrawText(next, new(x + 15, y - next.Height / 2));
                    }
                }
            }
            captions.Freeze();
        }
        dc.DrawDrawing(captions);
        int size = song.BarSize;
        double width = (to - from) / size;
        double now = Math.Clamp(queue.LocalStep, 0, size);
        double xNow = from + now * width;
        dc.DrawRectangle(PinEdge.Brush, null, new Rect(from, y - .65, to - from, 1.3));
        dc.DrawRectangle(PulseFill, null, new Rect(from, y - .8, xNow - from, 1.6));
        // The cursor moves at display rate. Only rebuild the tick drawing
        // when another sixteenth has actually elapsed.
        int step = queue.LocalStep < 0 ? -1 : (int)now;
        if (ticks == null || tickStep != step)
        {
            int onsets = 0;
            foreach (var hit in song.Bars[queue.Bar].Hits)
                onsets |= 1 << hit.Step;
            tickStep = step;
            ticks = new DrawingGroup();
            using (var g = ticks.Open())
            {
                for (int i = 0; i < size; i++)
                {
                    double x = from + i * width;
                    bool beat = i % song.Pulse == 0;
                    bool attack = (onsets & (1 << i)) != 0;
                    double height =
                        beat ? 13
                        : attack ? 8
                        : 3;
                    var color =
                        i <= step ? PulsePast
                        : beat || attack ? PulseRail
                        : PulseRest;
                    g.DrawRoundedRectangle(color, null, new Rect(x - 1.5, y - height * .5, 3, height), 1.5, 1.5);
                }
            }
            ticks.Freeze();
        }
        dc.DrawDrawing(ticks);
        if (queue.LocalStep < 0)
            return;
        dc.DrawRoundedRectangle(PulseFill, null, new Rect(xNow - 6, y - 10, 12, 20), 6, 6);
        dc.DrawRoundedRectangle(Pulse, null, new Rect(xNow - 2, y - 8, 4, 16), 2, 2);
    }
}
