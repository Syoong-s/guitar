using static FretStudio.Rendering.Draw;

namespace FretStudio.Rendering;

/// <summary>One editable measure, with every sixteenth represented even during rests.</summary>
internal sealed class TabGrid : FrameworkElement
{
    public required Score Score { get; set; }
    public int BarIndex,
        Step,
        String = 1;
    public event Action<int, int>? Select;
    public event Action<int, int>? Erase;
    const double Left = 39,
        Top = 34;
    readonly double Row;
    double Size => (ActualWidth - Left - 5) / Score.BarSize;

    public TabGrid(bool compact = false)
    {
        Row = compact ? 22 : 25;
        Height = Top + 6 * Row + 6;
        SnapsToDevicePixels = false;
        Cursor = Cursors.Hand;
        Focusable = true;
        MouseDown += (_, e) =>
        {
            if (Score == null)
                return;
            Focus();
            var pt = e.GetPosition(this);
            int step = Math.Clamp((int)((pt.X - Left) / Size), 0, Score.BarSize - 1);
            int str = Math.Clamp((int)((pt.Y - Top) / Row) + 1, 1, 6);
            if (e.ChangedButton == MouseButton.Right)
                Erase?.Invoke(step, str);
            else
                Select?.Invoke(step, str);
            e.Handled = true;
        };
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 100)
            return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var soft = Theme.Brush("Line");
        var dark = Theme.Brush("Text");
        var muted = Theme.Brush("Muted");
        var line = new Pen(soft, 1);
        var bold = new Pen(Theme.Brush("Switch"), 1);
        int beat = 16 / Score.Denominator;
        var bar = Score.Bars[BarIndex];
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        for (int j = 0; j < Score.BarSize; j++)
        {
            double x = Left + j * Size;
            Brush? bg =
                j == Step ? Theme.Brush("Pale")
                : j / beat % 2 == 1 ? Theme.Brush("Soft")
                : null;
            if (bg != null)
                dc.DrawRectangle(bg, null, new Rect(x, Top, Size, 6 * Row));
            string division =
                j % beat == 0 ? (j / beat + 1).ToString()
                : j % beat == beat / 2 ? "&"
                : j % 4 == 1 ? "e"
                : "a";
            Label(
                dc,
                division,
                j % beat == 0 ? 14 : 12,
                j == Step ? Theme.Brush("AccentText")
                    : j % beat == 0 ? dark
                    : muted,
                x + Size * .5,
                17,
                dpi,
                j % beat == 0
            );
            Line(dc, j % beat == 0 ? bold : line, x, Top, x, Top + Row * 6);
        }
        for (int n = 1; n <= 6; n++)
        {
            double y = Top + (n - .5) * Row;
            Label(
                dc,
                Guitar.Name(Guitar.Open[n] + Score.Capo, false),
                13,
                n == String ? Theme.Brush("AccentText") : muted,
                17,
                y,
                dpi,
                true
            );
            Line(dc, new Pen(Theme.Brush("Switch"), .65 + n * .08), Left, y, ActualWidth - 5, y);
        }
        DrawHolds(dc);
        foreach (var h in bar.Hits)
        foreach (var n in h.Notes)
        {
            if (h.Step == Step && n.String == String)
                continue;
            double x = Left + (h.Step + .5) * Size,
                y = Top + (n.String - .5) * Row;
            double width = Math.Min(Size - 1, n.Fret > 9 ? 23 : 18);
            dc.DrawRoundedRectangle(Theme.Brush("Paper"), null, new Rect(x - width / 2, y - 9, width, 18), 4, 4);
            Label(dc, n.Fret.ToString(), Math.Min(14, Size * .8), dark, x, y - .4, dpi, true);
        }
        var chosen = bar.Hits.Find(n => n.Step == Step)?.Notes.FirstOrDefault(n => n.String == String) ?? default;
        double cx = Left + (Step + .5) * Size,
            cy = Top + (String - .5) * Row,
            w = Math.Min(Size - 1, 27);
        dc.DrawRoundedRectangle(Theme.Brush("AccentText"), null, new Rect(cx - w / 2, cy - 10, w, 20), 6, 6);
        Label(
            dc,
            chosen.String > 0 ? chosen.Fret.ToString() : "+",
            Math.Min(14, Size * .8),
            Theme.Brush("Paper"),
            cx,
            cy - .3,
            dpi,
            true
        );
        Line(dc, bold, ActualWidth - 5, Top, ActualWidth - 5, Top + Row * 6);
    }

    void DrawHolds(DrawingContext dc)
    {
        // Include tails entering from earlier bars. No performed duration
        // exceeds 128 grid units, regardless of the length of the song.
        int size = Score.BarSize;
        var pen = new Pen(Theme.Brush("BeatLine"), 2);
        Span<double> stop = stackalloc double[7];
        stop.Fill(size);
        for (int b = BarIndex; b >= 0 && (BarIndex - b - 1) * size <= 128; b--)
        {
            var hits = Score.Bars[b].Hits;
            for (int i = hits.Count - 1; i >= 0; i--)
            {
                var hit = hits[i];
                double at = (b - BarIndex) * size + hit.Step;
                foreach (var n in hit.Notes)
                {
                    if (hit.Performance?.FirstOrDefault(p => p.String == n.String) is { } p)
                    {
                        double to = Math.Min(stop[n.String], at + p.Offset + p.Length);
                        double x = Left + Math.Max(0, at + .5) * Size;
                        double end = Left + to * Size;
                        double y = Top + (n.String - .5) * Row;
                        if (end > x + 4)
                        {
                            Line(dc, pen, x, y, end, y);
                            if (to < size)
                                Line(dc, pen, end, y - 3, end, y + 3);
                        }
                    }
                    stop[n.String] = at;
                }
            }
        }
    }
}
