using static FretStudio.Rendering.Draw;

namespace FretStudio.Rendering;

internal sealed partial class ScoreView : FrameworkElement
{
    public Score? Song { get; private set; }
    internal PerformanceWindow? Performance { get; private set; }
    public int Page { get; private set; }
    public int Columns { get; private set; } = 4;
    public int Systems { get; private set; } = 1;
    public int Capacity => Columns * Systems;
    public bool OverlapPages { get; private set; }
    public int PageStride => OverlapPages ? Math.Max(1, Capacity - 1) : Capacity;
    public int Pages =>
        Song == null ? 1 : 1 + (Math.Max(0, Song.Bars.Count - Capacity) + PageStride - 1) / PageStride;
    public int First => Page * PageStride;

    int PageAt(int bar) => Math.Min(Pages - 1, bar / PageStride);

    public void Overlap(bool value)
    {
        if (OverlapPages == value)
            return;
        OverlapPages = value;
        Go(PageAt(Active));
    }

    public int Last => Song == null ? 0 : Math.Min(First + Capacity, Song.Bars.Count) - 1;
    public int Active { get; private set; }
    public int Step { get; private set; }
    public int LoopStart { get; private set; } = -1;
    public int LoopEnd { get; private set; } = -1;
    public IReadOnlyList<int> Marks { get; set; } = [];
    public event Action? LayoutUpdatedForPage;
    public event Action<int, int>? Selected;
    public event Action<int, int>? Edit;
    public event Action<int, int>? LoopRequested;
    int notation,
        zoom = 100;
    bool tab => notation != 1;
    bool staff => notation != 2;
    double dpi = 1;
    int? dragFrom;
    int hover = -1;
    readonly List<Cell> cells = [];
    List<Sustain>[]? sustains;
    bool[] gestureRows = [];

    readonly record struct Cell(
        int Index,
        Rect Bounds,
        double Left,
        double Right,
        Spacing Layout,
        double TabTop,
        double Gap
    )
    {
        public double X(int step) => Left + (Right - Left) * Layout.Fraction[step];

        public double X(double step)
        {
            int i = Math.Min(Layout.Fraction.Length - 2, (int)step);
            return X(i) + (X(i + 1) - X(i)) * (step - i);
        }
    }

    // A proportional time grid can put two adjacent sixteenths on top of
    // each other in an otherwise sparse bar. Reserve a minimum per glyph and
    // distribute the rest with a square-root duration rule.
    sealed record Spacing(
        GlyphEvent[] Glyphs,
        double[] Fraction,
        double Width,
        bool High,
        double Above,
        double Below
    )
    {
        public static Spacing Measure(GlyphEvent[] glyphs, int size, int capo)
        {
            var fraction = new double[size + 1];
            double total = 0,
                width = 0;
            int low = 100,
                high = 0;
            foreach (var item in glyphs)
            {
                bool wide = false,
                    accidental = false;
                foreach (var note in item.Notes ?? [])
                {
                    int pitch = item.Bends.Pitch(note, capo);
                    high = Math.Max(high, pitch);
                    low = Math.Min(low, pitch);
                    wide |= note.Fret >= 10;
                    accidental |= pitch % 12 is 1 or 3 or 6 or 8 or 10;
                }
                fraction[item.Step] = total;
                double reserve = wide || accidental ? 23 : 18;
                total += .62 * reserve + 8 * Math.Sqrt(item.Length);
                width += reserve;
            }
            fraction[size] = total;
            foreach (var item in glyphs)
            {
                double point = fraction[item.Step],
                    distance = fraction[item.Step + item.Length] - point;
                for (int i = 0; i < item.Length; i++)
                    fraction[item.Step + i] = (point + distance * i / item.Length) / total;
            }
            fraction[size] = 1;
            int shift = high >= 76 ? 7 : 0;
            double above = Math.Max(0, (Position(high) - shift - 11) * .5);
            double below = Math.Max(0, (shift - Position(low) - 7) * .5);
            return new(glyphs, fraction, width, shift > 0, above, below);
        }
    }

    Spacing[] spacing = [];
    double preferredWidth;
    readonly Dictionary<int, (bool Marked, DrawingGroup Layer)> plainBars = [];
    bool oldDark;

    public ScoreView()
    {
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = false;
        SizeChanged += (_, _) => Reflow();
        MouseLeave += (_, _) =>
        {
            ShowBend(null, default);
            hover = -1;
            InvalidateVisual();
        };
        MouseMove += (_, e) =>
        {
            var point = e.GetPosition(this);
            var cell = PointCell(point);
            ShowBend(dragFrom == null ? cell : null, point);
            int target = cell?.Index ?? -1;
            if (hover != target)
            {
                hover = target;
                InvalidateVisual();
            }
        };
        MouseLeftButtonDown += (_, e) =>
        {
            ShowBend(null, default);
            var pt = e.GetPosition(this);
            if (PointCell(pt) is not Cell cell)
                return;
            if (e.ClickCount == 2)
            {
                Edit?.Invoke(cell.Index, Nearest(cell, pt));
                return;
            }
            dragFrom = cell.Index;
            CaptureMouse();
            e.Handled = true;
        };
        MouseLeftButtonUp += (_, e) =>
        {
            if (dragFrom is not int from)
                return;
            var pt = e.GetPosition(this);
            dragFrom = null;
            ReleaseMouseCapture();
            if (PointCell(pt) is not Cell cell)
            {
                InvalidateVisual();
                return;
            }
            if (from != cell.Index)
                LoopRequested?.Invoke(Math.Min(from, cell.Index), Math.Max(from, cell.Index));
            else
                Selected?.Invoke(cell.Index, Nearest(cell, pt));
            InvalidateVisual();
            e.Handled = true;
        };
        LostMouseCapture += (_, _) =>
        {
            dragFrom = null;
            InvalidateVisual();
        };
        MouseRightButtonUp += (_, e) =>
        {
            var pt = e.GetPosition(this);
            if (PointCell(pt) is Cell cell)
                Edit?.Invoke(cell.Index, Nearest(cell, pt));
            e.Handled = true;
        };
    }

    Cell? PointCell(Point pt)
    {
        foreach (var c in cells)
            if (c.Bounds.Contains(pt))
                return c;
        return null;
    }

    int Nearest(Cell c, Point p)
    {
        if (p.Y < c.Bounds.Top + 26)
            return 0;
        return c.Layout.Glyphs.MinBy(g => Math.Abs(c.X(g.Step) - p.X)).Step;
    }

    internal Rect CellRect(int bar) => cells.FirstOrDefault(c => c.Index == bar).Bounds;

    public void Load(Score song, int mode, int percent, int bar = 0)
    {
        ShowBend(null, default);
        Song = song;
        Page = 0;
        Active = Math.Clamp(bar, 0, song.Bars.Count - 1);
        Step = 0;
        notation = mode;
        zoom = percent;
        LoopStart = LoopEnd = -1;
        Performance = PerformanceWindow.Create(song);
        var timeline = Performance?.Timeline;
        spacing = WrittenPart
            .Engrave(song, timeline)
            .Select(b => Spacing.Measure(b, song.BarSize, song.Capo))
            .ToArray();
        sustains = Sustain.Group(song, timeline);
        gestureRows = sustains.Select(row => row?.Any(n => n.HasLabel) == true).ToArray();
        preferredWidth = Math.Max(193, spacing.Max(s => s.Width) + 26);
        Reflow(true);
    }

    public void Format(int mode, int percent)
    {
        notation = mode;
        zoom = percent;
        Reflow(true);
    }

    public void Loop(int from, int to)
    {
        LoopStart = from;
        LoopEnd = to;
        InvalidateVisual();
    }

    public void Move(int bar, int step, bool follow)
    {
        bool refresh = Active != bar || Step != step;
        if (refresh && Active == bar && bar >= 0 && bar < spacing.Length)
            foreach (var glyph in spacing[bar].Glyphs)
                if (
                    Step >= glyph.Step
                    && step >= glyph.Step
                    && Step < glyph.Step + glyph.Length
                    && step < glyph.Step + glyph.Length
                )
                {
                    refresh = false;
                    break;
                }
        Active = bar;
        Step = step;
        if (follow && Page != PageAt(bar))
            Go(PageAt(bar));
        else if (refresh)
            InvalidateVisual();
    }

    public void Go(int page)
    {
        ShowBend(null, default);
        plainBars.Clear();
        Page = Math.Clamp(page, 0, Pages - 1);
        LayoutUpdatedForPage?.Invoke();
        InvalidateVisual();
    }

    void Reflow(bool force = false)
    {
        ShowBend(null, default);
        if (Song == null)
            return;
        double factor = zoom / 100.0;
        int oldCols = Columns,
            oldRows = Systems,
            anchor = Active >= First && Active <= Last ? Active : First;
        plainBars.Clear();
        double minWidth = preferredWidth * factor;
        Columns = Math.Clamp((int)((ActualWidth - 75 * factor) / minWidth), 1, 6);
        Systems = Math.Clamp(
            (int)(
                ActualHeight
                / (
                    (
                        tab && staff ? 172
                        : staff ? 119
                        : 104
                    ) * factor
                )
            ),
            1,
            5
        );
        if (force || oldCols != Columns || oldRows != Systems)
            Page = PageAt(force ? Active : anchor);
        LayoutUpdatedForPage?.Invoke();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        cells.Clear();
        if (Song == null || ActualWidth < 100 || ActualHeight < 65)
            return;
        double scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (scale != dpi || Theme.Dark != oldDark)
            plainBars.Clear();
        dpi = scale;
        oldDark = Theme.Dark;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        double height = ActualHeight / Systems;
        double maxGap = Math.Min(
            10.8 * zoom / 100,
            height
                / (
                    tab && staff ? 21.5
                    : staff ? 13.85
                    : 10.8
                )
        );
        maxGap = Math.Min(maxGap, ActualWidth / 30);
        double inset = maxGap * (Song.Numerator >= 10 ? 9.4 : 8.0) + 4;
        double width = (ActualWidth - inset - 5) / Columns;
        if (width < 15)
            return;
        for (int i = 0; i < Systems && First + i * Columns < Song.Bars.Count; i++)
        {
            double top = height * i;
            int first = First + i * Columns,
                bars = Math.Min(Columns, Song.Bars.Count - first);
            double above = 0,
                below = 0;
            if (staff)
                for (int j = first; j < first + bars; j++)
                {
                    above = Math.Max(above, spacing[j].Above);
                    below = Math.Max(below, spacing[j].Below);
                }
            // A separate row keeps the technique above its TAB digit,
            // including on a short note with no space for a sustain line.
            double techniques = tab && gestureRows.AsSpan(first, bars).Contains(true) ? 1.65 : 0;
            double total =
                techniques
                + (
                    tab && staff ? 20.45
                    : staff ? 13.2
                    : 10.4
                )
                + above
                + below;
            double g = Math.Min(maxGap, height / (total + .7));
            double free = height - g * total;
            double y = top + Math.Max(0, free * .47);
            double ss = y + (4.63 + above) * g,
                tt = y + ((staff ? 13.56 + above + below : 3.25) + techniques) * g;
            double lower = tab ? tt + 5.7 * g : ss + 4 * g;
            double upper = staff ? ss : tt;
            List<Brush> backgrounds = [];
            for (int c = 0; c < bars; c++)
            {
                int index = first + c;
                double left = inset + c * width;
                var bounds = new Rect(left, top + 2, width, Math.Max(0, height - 4));
                var area = new Cell(
                    index,
                    bounds,
                    left + Math.Min(width * .17, 2.15 * g),
                    left + width - 5,
                    spacing[index],
                    tt,
                    tab ? g : 0
                );
                cells.Add(area);
                bool loop = LoopStart >= 0 && index >= LoopStart && index <= LoopEnd;
                bool drag =
                    dragFrom.HasValue
                    && hover >= 0
                    && index >= Math.Min(dragFrom.Value, hover)
                    && index <= Math.Max(dragFrom.Value, hover);
                var brush = Theme.Brush(
                    drag ? "Pale"
                    : index == Active ? "BarTint"
                    : hover == index ? "Input"
                    : "Paper"
                );
                backgrounds.Add(brush);
                if (drag || index == Active || hover == index)
                    dc.DrawRoundedRectangle(
                        brush,
                        null,
                        new Rect(
                            left + 1,
                            y,
                            width - 2,
                            Math.Min(height - 3, (tab ? lower + g * 1.12 : ss + (8.4 + below) * g) - y)
                        ),
                        7,
                        7
                    );
                if (loop || drag)
                    Line(dc, new Pen(Theme.Brush("BeatLine"), 2), left + 1, y + 1, left + width - 1, y + 1);
            }
            double right = inset + width * bars;
            var rule = new Pen(Theme.Brush("Staff"), Math.Max(.7, .085 * g));
            var barLine = new Pen(Theme.Brush("Body"), Math.Max(.8, .10 * g));
            if (staff)
                for (int k = 0; k <= 4; k++)
                    Line(dc, rule, 5, ss + g * k, right, ss + g * k);
            if (tab)
                for (int k = 0; k < 6; k++)
                    Line(dc, rule, 5, tt + 1.14 * g * k, right, tt + 1.14 * g * k);
            Line(dc, barLine, 5, upper, 5, lower);
            for (int c = 0; c <= bars; c++)
            {
                double x = inset + c * width;
                bool end = c == bars && first + bars == Song.Bars.Count;
                Line(dc, barLine, x, upper, x, lower);
                if (end)
                    Line(dc, new Pen(Theme.Brush("Notes"), g * .34), x - 4, upper, x - 4, lower);
            }
            var ink = Theme.Brush("Notes");
            if (staff)
            {
                Symbol(dc, 0xE052, ink, 5 + g * 2.35, ss + g * 3, g, true);
                Meter(dc, inset - g * (Song.Numerator >= 10 ? 2.48 : 1.8), ss + 2 * g, g);
            }
            if (tab)
            {
                Symbol(dc, 0xE06D, ink, 5 + g * 2.35, tt + 2.85 * g, g * .95, true);
                Meter(dc, inset - g * (Song.Numerator >= 10 ? 2.48 : 1.8), tt + 2.85 * g, g);
            }
            for (int c = 0; c < bars; c++)
            {
                var cell = cells[i * Columns + c];
                var bg = backgrounds[c];
                if (cell.Index == Active || bg != Theme.Brush("Paper"))
                    PaintBar(dc, cell, y, g, ss, tt, bg);
                else
                {
                    bool marked = Marks.Contains(cell.Index);
                    if (!plainBars.TryGetValue(cell.Index, out var cached) || marked != cached.Marked)
                    {
                        var layer = new DrawingGroup();
                        using (var ctx = layer.Open())
                            PaintBar(ctx, cell, y, g, ss, tt, bg);
                        layer.Freeze();
                        cached = (marked, layer);
                        plainBars[cell.Index] = cached;
                    }
                    dc.DrawDrawing(cached.Layer);
                }
            }
        }
    }

    void Meter(DrawingContext dc, double x, double y, double g)
    {
        void Number(int n, double top)
        {
            if (n >= 10)
                Symbol(dc, 0xe080 + n / 10, Theme.Brush("Notes"), x - .89 * g, top, g * .91, true);
            Symbol(
                dc,
                0xe080 + n % 10,
                Theme.Brush("Notes"),
                x + (n >= 10 ? .79 : 0) * g,
                top,
                n >= 10 ? g * .91 : g,
                true
            );
        }
        Number(Song!.Numerator, y - g);
        Number(Song.Denominator, y + g);
    }
}
