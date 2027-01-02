using static FretStudio.Rendering.Draw;
using S = FretStudio.Rendering.StringPalette;

namespace FretStudio.Rendering;

/// <summary>Six string lanes share one musical timeline with the player.
/// Only a small, visible time window is drawn. No UI elements per note.</summary>
internal sealed class FallingNotes : FrameworkElement
{
    PerformanceWindow? performed;
    readonly PlayedFret[] positions = new PlayedFret[192];
    static readonly Pen BarLine = S.Stroke(Theme.Make("#537B879E"), 1.2),
        Beat = S.Stroke(Theme.Make("#2E8993AF"), 1),
        HitGlow = S.Stroke(Theme.Make("#16FFFAEE"), 6),
        HitLine = S.Stroke(Theme.Make("#B9FFF6E9"), 1.6);
    static readonly Brush HeadShade = Theme.Make("#74090B12"),
        LaneMark = Theme.Make("#40414A61"),
        Footer = Theme.Make("#151925"),
        Fade = S.Gradient(true, "#EA1B1E2B", "#001B1E2B");
    static readonly Brush[] Ribbons = S
        .Color.Select(c =>
        {
            var b = new LinearGradientBrush(S.Alpha(c, 19).Color, S.Alpha(c, 157).Color, 90);
            b.Freeze();
            return (Brush)b;
        })
        .ToArray();
    static readonly string[] Numbers = Enumerable.Range(0, 25).Select(i => i.ToString()).ToArray();
    readonly VisibleMeasure[] measures = new VisibleMeasure[32];
    readonly (Rect Bounds, int Bar, int Step)[] picks = new (Rect, int, int)[256];

    // Freeze glyphs once for this view's DPI instead of invoking the
    // WPF text formatter for each digit of every frame.
    readonly DrawingGroup?[] digits = new DrawingGroup?[25];
    readonly Dictionary<int, DrawingGroup> barNumbers = [];
    readonly GestureDrawing.Labels techniques = new();
    static readonly Geometry RibbonShape = Shape(new(-.81, 0), new(.81, 0), new(1, 1), new(-1, 1));

    DrawingGroup Numeral(string value, bool small = false)
    {
        var result = new DrawingGroup();
        using (var label = result.Open())
            Label(label, value, small ? 11 : fontSize, small ? S.Label : S.Ink, 0, small ? 0 : -.45, dpi, !small);
        result.Freeze();
        return result;
    }

    static void Place(DrawingContext dc, DrawingGroup drawing, double x, double y)
    {
        var offset = new TranslateTransform(x, y);
        offset.Freeze();
        dc.PushTransform(offset);
        dc.DrawDrawing(drawing);
        dc.Pop();
    }

    readonly double[] nearest = new double[7];
    int pickCount;
    Score? song;
    PlayOptions options = new();
    int pass,
        preview;
    double position,
        lead;
    bool mirror,
        dense,
        solo;
    int captionBar = -1,
        nextCaption = -1;
    DrawingGroup? captions;
    internal int UpcomingBar => nextCaption;
    internal bool ShowsChords => solo && captions != null;
    double strike,
        top,
        bottomGap,
        spread,
        center,
        horizon,
        pxPerStep,
        headH,
        headW,
        dpi,
        fontSize;
    double prevWidth,
        prevHeight;
    RectangleGeometry? clip;
    DrawingGroup? background;
    public event Action<int, int>? Pick;
    public double Position => position;
    public double Lead => lead;
    public int Shown => pickCount;
    internal double StrikeY => strike;

    internal (Rect Bounds, int Bar, int Step) Marker(int i) => picks[i];

    public FallingNotes()
    {
        SnapsToDevicePixels = false;
        ClipToBounds = true;
        MouseLeftButtonDown += (_, e) =>
        {
            var p = e.GetPosition(this);
            for (int i = pickCount - 1; i >= 0; i--)
                if (picks[i].Bounds.Contains(p))
                {
                    e.Handled = true;
                    Pick?.Invoke(picks[i].Bar, picks[i].Step);
                    break;
                }
        };
        MouseMove += (_, e) =>
        {
            var p = e.GetPosition(this);
            bool hit = false;
            for (int i = 0; i < pickCount; i++)
                hit |= picks[i].Bounds.Contains(p);
            Cursor = hit ? Cursors.Hand : Cursors.Arrow;
        };
    }

    public void Update(
        Score value,
        PlayOptions settings,
        double at,
        int barPass,
        double preRoll,
        bool lefty,
        int range,
        bool standalone,
        PerformanceWindow? timing = null
    )
    {
        bool changed = !ReferenceEquals(song, value) || timing != null && !ReferenceEquals(performed, timing);
        if (
            !changed
            && ReferenceEquals(options, settings)
            && mirror == lefty
            && pass == barPass
            && Math.Abs(at - position) < .0001
            && Math.Abs(lead - preRoll) < .0001
            && preview == range
            && solo == standalone
        )
            return;
        if (changed || mirror != lefty || preview != range)
            background = null;
        // A song keeps one scale across bar boundaries so upcoming notes
        // never change speed unexpectedly when entering a sixteenth run.
        if (changed)
        {
            performed = timing ?? PerformanceWindow.Create(value);
            dense = performed != null || value.Bars.Any(b => b.Hits.Exists(h => h.Length == 1));
        }
        solo = standalone;
        song = value;
        options = settings;
        position = at;
        lead = preRoll;
        pass = barPass;
        mirror = lefty;
        preview = range;
        InvalidateVisual();
    }

    double ScaleAt(double y) => 1 - .22 * Math.Clamp((strike - y) / (strike - top), 0, 1);

    double X(double s, double y) => center + (3.5 - s) * (mirror ? -1 : 1) * spread * ScaleAt(y);

    double Y(double steps) => strike - steps * pxPerStep;

    void Prepare()
    {
        dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        prevWidth = ActualWidth;
        prevHeight = ActualHeight;
        bottomGap = Math.Clamp(ActualHeight * .15, 22, 39);
        center = ActualWidth * .5;
        spread = Math.Min((ActualWidth - 44) / 6, Math.Max(92, ActualHeight * .31));
        top = 3;
        strike = ActualHeight - bottomGap - Math.Clamp(ActualHeight * .065, 9, 19);
        double gap = preview switch
        {
            0 => 23,
            2 => 10.5,
            _ => 14.2,
        };
        if (dense)
            gap = Math.Max(17.5, gap);
        horizon = Math.Min(
            preview switch
            {
                0 => 8,
                2 => 24,
                _ => 16,
            },
            (strike - top) / gap
        );
        pxPerStep = (strike - top) / horizon;
        headH = Math.Min(dense ? pxPerStep - 2 : 2 * pxPerStep - 2, Math.Clamp(pxPerStep * 1.52, 15, 30));
        headW = Math.Min(spread * .64, Math.Clamp(headH * 1.85, 29, 62));
        fontSize = Math.Clamp(headH * .72, 11, 18);
        clip = new(new Rect(RenderSize), 13, 13);
        clip.Freeze();
        Array.Clear(digits);
        barNumbers.Clear();
        captions = null;
        var layer = new DrawingGroup();
        using (var ctx = layer.Open())
        {
            ctx.DrawRectangle(S.Surface, null, new Rect(RenderSize));
            for (int s = 1; s <= 6; s++)
            {
                var tint = S.Alpha(S.Color[s], 9);
                ctx.DrawGeometry(
                    tint,
                    null,
                    Shape(
                        new(X(s + .48, top), 0),
                        new(X(s - .48, top), 0),
                        new(X(s - .48, strike), strike),
                        new(X(s + .48, strike), strike)
                    )
                );
                Line(ctx, S.Stroke(S.Alpha(S.Color[s], 83), 1 + .13 * s), X(s, 0), 0, X(s, strike), strike);
            }
            for (int i = 0; i < 7; i++)
                Line(ctx, S.Stroke(LaneMark, .75), X(.5 + i, 0), 0, X(.5 + i, strike), strike);
            ctx.DrawRectangle(Footer, null, new Rect(0, strike, ActualWidth, ActualHeight - strike));
            for (int s = 1; s <= 6; s++)
            {
                double x = X(s, strike);
                double scale = Math.Clamp(bottomGap * .47, 10.5, 15);
                string note = Guitar.Name(Guitar.Open[s] + song!.Capo, false);
                double y = ActualHeight - bottomGap * .52;
                Label(ctx, s.ToString(), scale, S.Color[s], x - 8, y, dpi, true);
                Label(ctx, note, scale, S.Label, x + 7, y, dpi, true);
                double w = Math.Min(spread * .41, 29);
                ctx.DrawRoundedRectangle(S.Soft[s], null, new Rect(x - w / 2, strike - 4, w, 8), 4, 4);
                ctx.DrawRoundedRectangle(S.Color[s], null, new Rect(x - w / 2 + 2, strike - 1.6, w - 4, 3.2), 2, 2);
            }
        }
        layer.Freeze();
        background = layer;
    }

    protected override void OnRender(DrawingContext dc)
    {
        pickCount = 0;
        if (song == null || ActualHeight < 74 || ActualWidth < 240)
            return;
        if (
            background == null
            || prevWidth != ActualWidth
            || prevHeight != ActualHeight
            || dpi != VisualTreeHelper.GetDpi(this).PixelsPerDip
        )
            Prepare();
        dc.PushClip(clip);
        dc.DrawDrawing(background);
        int n = VisibleMeasure.Fill(measures, song, options, position, pass, lead, horizon + 2);
        for (int i = 0; i < n; i++)
        {
            var m = measures[i];
            for (int p = 0; p < song.BarSize; p += song.Pulse)
            {
                double y = Y(m.Start + p);
                if (y < 0 || y >= strike - .5)
                    continue;
                Line(dc, p == 0 ? BarLine : Beat, X(6.5, y), y, X(.5, y), y);
                if (p == 0 && y > 9 && y < strike - 12 && ActualWidth >= 395)
                {
                    if (!barNumbers.TryGetValue(m.Index, out var text))
                    {
                        if (barNumbers.Count >= 32)
                            barNumbers.Clear();
                        barNumbers[m.Index] = text = Numeral((m.Index + 1).ToString(), true);
                    }
                    Place(dc, text, Math.Max(17, center - spread * 3 - 13), y);
                }
            }
        }
        Line(dc, HitGlow, 0, strike, ActualWidth, strike);
        Line(dc, HitLine, 0, strike, ActualWidth, strike);
        Array.Fill(nearest, double.NegativeInfinity);
        if (performed != null)
        {
            // Up to 25 steps plus six held tones. Draw later attacks
            // first, so the same-string overlap rule remains unchanged.
            int count = performed.Fill(positions, options, position, pass, lead, horizon + 1);
            for (int i = count - 1; i >= 0; i--)
            {
                ref readonly var note = ref positions[i];
                PaintNote(
                    dc,
                    note.Tone,
                    note.Bar,
                    note.Step,
                    note.Due,
                    note.End,
                    performed.Timeline.Guides[note.Index]
                );
            }
        }
        else
            for (int i = n - 1; i >= 0; i--)
            {
                var m = measures[i];
                var list = song.Bars[m.Index].Hits;
                for (int j = list.Count - 1; j >= 0; j--)
                {
                    var h = list[j];
                    double start = m.Start + h.Step,
                        end = start + h.Length;
                    if (i == 0 && lead > 0)
                    {
                        // A count-in may start midway through a measure.
                        if (end <= lead)
                            continue;
                        start = Math.Max(start, lead);
                    }
                    if (end <= 0 || start > horizon + 1)
                        continue;
                    foreach (var t in h.Notes)
                        PaintNote(dc, t, m.Index, h.Step, start, end);
                }
            }
        dc.DrawRectangle(Fade, null, new Rect(0, 0, ActualWidth, Math.Min(26, ActualHeight * .11)));
        if (solo && n > 0 && ActualWidth >= 760 && ActualHeight >= 290)
            DrawChanges(dc);
        else
            captions = null;
        dc.Pop();
    }

    // Only the expanded solo view has no sheet music. Use the empty
    // margins outside the upper strings to cue the chord change and pulse.
    void DrawChanges(DrawingContext dc)
    {
        if (song == null)
            return;
        Span<VisibleMeasure> pair = stackalloc VisibleMeasure[2];
        int n = VisibleMeasure.Fill(pair, song, options, position, pass, 0, song.BarSize);
        if (n == 0)
            return;
        int here = pair[0].Index,
            after = n > 1 ? pair[1].Index : -1;
        double margin = Math.Min(138, center - 2.5 * spread * ScaleAt(92) - headW * .5 - 32);
        if (margin < 64)
            return;
        if (captions == null || here != captionBar || after != nextCaption)
        {
            captionBar = here;
            nextCaption = after;
            var layer = new DrawingGroup();
            using (var labels = layer.Open())
            {
                void Change(int bar, bool future)
                {
                    var chord = song.Bars[bar].Chord;
                    bool empty = string.IsNullOrWhiteSpace(chord);
                    var heading = future
                        ? after == here
                            ? "再练一遍"
                            : "下一小节"
                        : empty
                            ? "当前小节"
                            : $"第 {bar + 1} 小节";
                    var value = empty ? (bar + 1).ToString() : chord;
                    var title = Text(heading, 12, S.Label, dpi);
                    var main = Text(value, empty || future ? 22 : 26, future ? S.Label : S.Paper, dpi, true);
                    foreach (var line in new[] { title, main })
                    {
                        line.MaxLineCount = 1;
                        line.Trimming = TextTrimming.CharacterEllipsis;
                        line.MaxTextWidth = margin;
                        labels.DrawText(
                            line,
                            new Point(future ? ActualWidth - 20 - line.Width : 20, line == title ? 16 : 36)
                        );
                    }
                }
                Change(here, false);
                if (after >= 0)
                    Change(after, true);
            }
            layer.Freeze();
            captions = layer;
        }
        dc.DrawDrawing(captions);
        int pulses = song.BarSize / song.Pulse;
        double part = Math.Min(80, margin) / pulses;
        int pulse = (int)Math.Floor((position - here * song.BarSize - lead) / song.Pulse);
        for (int i = 0; i < pulses; i++)
        {
            Brush b =
                i == pulse ? S.Color[6]
                : i < pulse ? S.Quiet
                : LaneMark;
            dc.DrawRoundedRectangle(b, null, new Rect(20 + i * part, 77, Math.Max(2, part - 3), 3.5), 1.8, 1.8);
        }
    }

    void PaintNote(
        DrawingContext dc,
        Tone tone,
        int bar,
        int step,
        double start,
        double end,
        StringGesture? action = null
    )
    {
        int s = tone.String;
        bool live = start <= 0;
        double y = Y(Math.Max(0, start)),
            x = X(s, y);
        double k = ScaleAt(y),
            width = headW * k,
            height = headH * (.87 + k * .13);
        // Let the next fret take visual priority as it approaches the line.
        // The neck continues to indicate the held note until its release.
        if (live && y - nearest[s] < height + 1.6)
            return;
        nearest[s] = y;
        double tail = Math.Max(-40, Y(end));
        if (tail < y - height * .65)
        {
            double endX = X(s, tail);
            double w = width * .29;
            var map = new MatrixTransform(w, 0, x - endX, y - tail - 2, endX, tail + 2);
            map.Freeze();
            dc.PushTransform(map);
            dc.DrawGeometry(Ribbons[s], null, RibbonShape);
            dc.Pop();
        }
        if (live)
        {
            double glow = Math.Clamp(1 + start, 0, 1);
            dc.DrawRoundedRectangle(
                S.Soft[s],
                null,
                new Rect(x - width * .66, y - height * .69, width * 1.32, height * 1.38),
                13,
                13
            );
            dc.DrawEllipse(S.Faint[s], null, new Point(x, y), width * (.8 + .18 * glow), height * (1 + .22 * glow));
        }
        var rect = new Rect(x - width * .5, y - height * .5, width, height);
        if (pickCount < picks.Length)
            picks[pickCount++] = (rect, bar, step);
        double round = height * .38;
        dc.DrawRoundedRectangle(HeadShade, null, new Rect(rect.Left, rect.Top + 2, width, height), round, round);
        dc.DrawRoundedRectangle(S.Color[s], live ? S.Outlines[0] : null, rect, round, round);
        var label = digits[tone.Fret] ??= Numeral(Numbers[tone.Fret]);
        Place(dc, label, x, y);
        if (action is { Action: not StringAction.Vibrato })
        {
            if (spread * k > width + 35)
                techniques.Draw(dc, new(x, y), s, action.Mark, width * .5, height, ActualWidth, mirror, dpi);
            else if (tail < y - height - 10)
                techniques.Draw(
                    dc,
                    new(x, y - height * .5 - 10),
                    s,
                    action.Mark,
                    0,
                    height,
                    ActualWidth,
                    mirror,
                    dpi,
                    true
                );
        }
    }
}
