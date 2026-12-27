using static FretStudio.Rendering.Draw;
using S = FretStudio.Rendering.StringPalette;

namespace FretStudio.Rendering;

/// <summary>All timing cues are anchored to playable cells. Only the visible
/// attacks and the beat cursor change while the neck stays still.</summary>
internal sealed partial class GuidedFretboard : FrameworkElement
{
    readonly FretCues queue = new();
    readonly (Tone Tone, int Bar, int Step)[] targets = new (Tone, int, int)[6 * FretCues.Capacity];
    readonly double[] edges = new double[25];
    Score? score;
    PlayOptions options = new();
    int pass,
        range,
        style,
        mode,
        capo,
        start,
        frets,
        targetCount;
    int low,
        high,
        firstBar,
        lastBar;
    bool mirror,
        preview,
        extendedForAudition;
    double dpi,
        header,
        row,
        firstRow,
        gutter,
        radius,
        lead;
    Tone? hover,
        audition;
    DrawingGroup? neck,
        captions,
        ticks;
    int tickStep;
    RectangleGeometry? clip;
    int captionBar = -1,
        nextCaption = -1;
    public double Position { get; private set; }
    internal double Lead => lead;
    internal ReadOnlySpan<FretCue> Cues => queue.Visible;
    internal int FirstFret => start + 1;
    internal int LastFret => start + frets;
    internal int TargetCount => targetCount;
    internal int NextBar => queue.NextBar;
    public event Action<int, int>? Seek;
    public event Action<Tone>? Pick;

    public GuidedFretboard()
    {
        Cursor = Cursors.Hand;
        ClipToBounds = true;
        SizeChanged += (_, _) =>
        {
            neck = null;
            hover = null;
            InvalidateVisual();
        };
        MouseMove += (_, e) =>
        {
            var tone = Hit(e.GetPosition(this));
            if (tone == hover)
                return;
            hover = tone;
            Cursor = hover.HasValue ? Cursors.Hand : Cursors.Arrow;
            InvalidateVisual();
        };
        MouseLeave += (_, _) =>
        {
            hover = null;
            InvalidateVisual();
        };
        MouseLeftButtonDown += (_, e) => e.Handled = Activate(e.GetPosition(this));
    }

    // A click directly on an upcoming target seeks to that note. The
    // remaining space in the same cell can still be used for audition.
    internal bool Activate(Point point)
    {
        if (Hit(point) is not Tone tone)
            return false;
        for (int i = 0; i < targetCount; i++)
        {
            var target = targets[i];
            if (tone == target.Tone && (point - Center(tone)).Length <= radius * 1.16)
            {
                Seek?.Invoke(target.Bar, target.Step);
                return true;
            }
        }
        Pick?.Invoke(tone);
        return true;
    }

    public void Update(
        Score song,
        PlayOptions settings,
        double at,
        int barPass,
        double preRoll,
        bool lefty,
        int lookAhead,
        bool showNext,
        int labels,
        int effect,
        Tone? auditionTone
    )
    {
        bool different = !ReferenceEquals(score, song);
        bool geometry = different || mirror != lefty || style != effect || capo != song.Capo || preview != showNext;
        if (audition != auditionTone && (extendedForAudition || auditionTone is Tone cell && !OnNeck(cell)))
            geometry = true;
        if (
            !geometry
            && ReferenceEquals(options, settings)
            && Position == at
            && lead == preRoll
            && pass == barPass
            && range == lookAhead
            && mode == labels
            && audition == auditionTone
        )
            return;

        bool inLoop =
            settings.Loop && at >= settings.LoopFrom * song.BarSize && at < (settings.LoopTo + 1) * song.BarSize;
        int first = inLoop ? settings.LoopFrom : 0,
            last = inLoop ? settings.LoopTo : song.Bars.Count - 1;
        if (different || firstBar != first || lastBar != last)
        {
            firstBar = first;
            lastBar = last;
            ReadHand(song);
            geometry = true;
        }
        if (geometry)
        {
            neck = null;
            hover = null;
            if (different)
                handCache.Clear();
        }
        score = song;
        capo = song.Capo;
        options = settings;
        Position = at;
        pass = barPass;
        lead = preRoll;
        mirror = lefty;
        preview = showNext;
        range = lookAhead;
        mode = labels;
        style = effect;
        audition = auditionTone;
        queue.Update(song, settings, at, pass, preRoll, lookAhead, showNext);
        InvalidateVisual();
    }

    // Fit the entire selected passage once. A new chord or a page turn
    // must not move a target as it arrives. A narrower A/B loop can zoom in.
    void ReadHand(Score song)
    {
        low = 25;
        high = 0;
        for (int i = firstBar; i <= lastBar; i++)
            foreach (var hit in song.Bars[i].Hits)
            foreach (var t in hit.Notes)
            {
                if (t.Fret == 0)
                    continue;
                low = Math.Min(low, t.Fret);
                high = Math.Max(high, t.Fret);
            }
    }

    void FitHand()
    {
        int typical = ActualWidth < 1020 ? 6 : 7;
        frets = Math.Min(24 - capo, Math.Max(typical, high - low + 1));
        int left = high <= frets ? 0 : Math.Min(low - 1, high - frets + 2);
        start = Math.Clamp(left, 0, 24 - capo - frets);
        // A preview may start on a spare fret at the edge of a wide
        // layout, or come from the static board. Keep its cell through a
        // resize, then restore the normal extent when the preview ends.
        extendedForAudition = false;
        if (audition is Tone cell && !OnNeck(cell))
        {
            int end = Math.Max(LastFret, cell.Fret);
            start = Math.Min(start, cell.Fret - 1);
            frets = end - start;
            extendedForAudition = true;
        }
    }

    bool OnNeck(Tone tone) => tone.Fret == 0 || tone.Fret >= FirstFret && tone.Fret <= LastFret;

    double X(double logical) => mirror ? ActualWidth - logical : logical;

    double Y(int s) => firstRow + (s - 1) * row;

    double Scale(double y) => style == 2 ? 1 - .084 * Math.Clamp((Y(6) + .49 * row - y) / (5.98 * row), 0, 1) : 1;

    double Project(double logical, double y) => X((logical - ActualWidth * .5) * Scale(y) + ActualWidth * .5);

    double At(double x, double y) => (X(x) - ActualWidth * .5) / Scale(y) + ActualWidth * .5;

    double Middle(int fret) =>
        fret == 0 ? (gutter + edges[0]) * .5 : (edges[fret - start - 1] + edges[fret - start]) * .5;

    internal Point Center(Tone tone)
    {
        double y = Y(tone.String);
        return new(Project(Middle(tone.Fret), y), y);
    }

    internal Tone? Hit(Point p)
    {
        if (neck == null || p.Y < firstRow - row * .5 || p.Y >= Y(6) + row * .5)
            return null;
        int s = (int)Math.Floor((p.Y - firstRow) / row + .5) + 1;
        if (s < 1 || s > 6)
            return null;
        double x = At(p.X, p.Y);
        if (x < gutter || x > edges[frets])
            return null;
        for (int i = 0; i <= frets; i++)
            if (x <= edges[i])
                return new Tone(s, i == 0 ? 0 : start + i);
        return null;
    }

    void Prepare(double scaleFactor)
    {
        FitHand();
        dpi = scaleFactor;
        double w = ActualWidth,
            h = ActualHeight;
        header = h < 156 ? 0 : Math.Clamp(h * .147, 27, 45);
        double footer = Math.Clamp(h * .108, 16, 32);
        double extra = Math.Clamp(h * .021, 2, 8);
        row = (h - header - footer - 2 * extra) / 6;
        firstRow = header + extra + row * .5;
        gutter = Math.Clamp(w * .065, 45, 70);
        edges[0] = gutter + Math.Clamp(w * .078, 41, 90);
        double width = w - edges[0] - Math.Clamp(w * .019, 10, 25);
        for (int i = 1; i <= frets; i++)
        {
            double x = i / (double)frets;
            edges[i] = edges[0] + width * (x + .18 * x * (1 - x));
        }
        radius = Math.Min(Math.Min(row * .437, 20), (edges[frets] - edges[frets - 1]) * .39);
        clip = new RectangleGeometry(new Rect(RenderSize), 13, 13);
        clip.Freeze();
        captions = ticks = null;
        glyphs.Clear();
        neck = new DrawingGroup();
        using (var dc = neck.Open())
            PaintNeck(dc);
        neck.Freeze();
    }

    protected override void OnRender(DrawingContext dc)
    {
        targetCount = 0;
        if (score == null || ActualHeight < 80 || ActualWidth < 285)
            return;
        double scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (neck == null || dpi != scale)
            Prepare(scale);
        dc.PushClip(clip);
        dc.DrawDrawing(neck);
        if (header > 0)
            PaintPulse(dc);
        if (hover is Tone over && OnNeck(over))
            dc.DrawEllipse(Hover, S.Outlines[0], Center(over), radius, radius);
        if (audition is Tone picked)
            PaintTone(dc, picked, 0, 0, false, null);
        else
            PaintCues(dc);
        dc.Pop();
    }
}
