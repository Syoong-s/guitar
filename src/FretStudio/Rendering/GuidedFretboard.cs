using static FretStudio.Rendering.Draw;
using S = FretStudio.Rendering.StringPalette;

namespace FretStudio.Rendering;

/// <summary>The fret wires, timing cues and hit tests share one projection.
/// Open strings, the legend and the beat cursor stay in screen space.</summary>
internal sealed partial class GuidedFretboard : FrameworkElement
{
    PerformanceWindow? performed;
    readonly PlayedFret[] positions = new PlayedFret[6 * FretCues.Capacity];
    int count;
    internal ReadOnlySpan<PlayedFret> Performed => positions.AsSpan(0, count);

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
        targetCount;
    int low,
        high;
    bool mirror,
        preview,
        smart;
    FretMotion? motion;
    FretWindow window,
        planned;
    double dpi,
        header,
        row,
        firstRow,
        gutter,
        nut,
        end,
        radius,
        lead;
    Tone? hover,
        audition;
    DrawingGroup? neck,
        strings,
        legend,
        posts,
        captions,
        ticks;
    int tickStep;
    RectangleGeometry? clip;
    Geometry? frettedArea;
    int captionBar = -1,
        nextCaption = -1;
    public double Position { get; private set; }
    internal double Lead => lead;
    internal ReadOnlySpan<FretCue> Cues => queue.Visible;
    internal int FirstFret => (int)Math.Ceiling(window.Left - 1e-7) + 1;
    internal int LastFret => (int)Math.Floor(window.Right + 1e-7);
    internal FretWindow Window => window;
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
        Tone? auditionTone,
        bool smartView = true,
        double? audioTime = null,
        bool playing = false,
        PerformanceWindow? timing = null
    )
    {
        bool different = !ReferenceEquals(score, song) || timing != null && !ReferenceEquals(performed, timing);
        if (different)
            performed = timing ?? PerformanceWindow.Create(song);
        bool geometry = different || mirror != lefty || style != effect || capo != song.Capo || preview != showNext;
        bool passage =
            different
            || capo != song.Capo
            || settings.LoopFrom != options.LoopFrom
            || settings.LoopTo != options.LoopTo;
        bool replan = passage || smart != smartView || settings.PlaysPerBar != options.PlaysPerBar;
        if (replan)
        {
            smart = smartView;
            if (passage)
                ReadHand(song, settings);
            // Narrow passages already fit the fixed board. Keep their
            // exact layout and skip the motion plan altogether.
            motion = smart && high - low + 1 > 9 ? new FretMotion(song, settings, performed?.Timeline) : null;
        }
        else if (motion != null)
            motion = motion.AtTempo(song, settings, Position, pass, playing);
        var view = motion?.At(at, barPass, Math.Max(0, -preRoll), audioTime) ?? default;
        if (
            !geometry
            && !replan
            && ReferenceEquals(options, settings)
            && Position == at
            && lead == preRoll
            && pass == barPass
            && range == lookAhead
            && mode == labels
            && audition == auditionTone
            && planned == view
        )
            return;
        planned = view;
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
        count = 0;
        if (performed != null)
        {
            double horizon = !showNext
                ? 0
                : (
                    lookAhead switch
                    {
                        0 => 8,
                        2 => 24,
                        _ => 16,
                    }
                ) + Math.Max(0, preRoll);
            count = performed.Fill(positions, settings, at, barPass, preRoll, horizon);
        }
        InvalidateVisual();
    }

    void ReadHand(Score song, PlayOptions settings)
    {
        low = 25;
        high = 0;
        int first = settings.Loop ? settings.LoopFrom : 0;
        int last = settings.Loop ? settings.LoopTo : song.Bars.Count - 1;
        for (int i = first; i <= last; i++)
            foreach (var hit in song.Bars[i].Hits)
            foreach (var t in hit.Notes)
            {
                if (t.Fret == 0)
                    continue;
                if (hit.SlideOn(t.String) is { } motion)
                {
                    var (from, to) = motion.SlideRange(t.Fret);
                    low = Math.Min(low, from);
                    high = Math.Max(high, to);
                }
                else
                {
                    low = Math.Min(low, t.Fret);
                    high = Math.Max(high, t.Fret);
                }
            }
    }

    FretWindow FitHand()
    {
        int typical = ActualWidth < 1020 ? 6 : 7;
        int frets = Math.Min(24 - capo, Math.Max(typical, high - low + 1));
        int left = high <= frets ? 0 : Math.Min(low - 1, high - frets + 2);
        int start = Math.Clamp(left, 0, 24 - capo - frets);
        var view = motion != null ? planned : new FretWindow(start, start + frets);
        // A preview may start on a spare fret at the edge of a wide
        // layout, or come from the static board. Keep its cell through a
        // resize, then restore the normal extent when the preview ends.
        if (audition is Tone { Fret: > 0 } cell)
            view = new(Math.Min(view.Left, cell.Fret - 1), Math.Max(view.Right, cell.Fret));
        return view;
    }

    bool OnNeck(Tone tone) => tone.Fret == 0 || tone.Fret >= FirstFret && tone.Fret <= LastFret;

    double X(double logical) => mirror ? ActualWidth - logical : logical;

    double Y(int s) => firstRow + (s - 1) * row;

    double Scale(double y) => style == 2 ? 1 - .084 * Math.Clamp((Y(6) + .49 * row - y) / (5.98 * row), 0, 1) : 1;

    double Project(double logical, double y) => X((logical - ActualWidth * .5) * Scale(y) + ActualWidth * .5);

    double At(double x, double y) => (X(x) - ActualWidth * .5) / Scale(y) + ActualWidth * .5;

    double Middle(int fret) => fret == 0 ? (gutter + nut) * .5 : (edges[fret - 1] + edges[fret]) * .5;

    // Fade partial cells at the margins. Do not let a cropped position
    // intrude into the permanently visible open-string column.
    double VisibilityOf(int fret) =>
        fret == 0 ? 1 : Math.Clamp((Math.Min(fret - window.Left, window.Right - fret + 1) - .65) / .35, 0, 1);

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
        if (x < gutter || x > end)
            return null;
        if (x <= nut)
            return new Tone(s, 0);
        for (int i = Math.Max(1, (int)window.Left + 1); i <= 24 - capo; i++)
            if (x <= edges[i])
                return VisibilityOf(i) >= .5 ? new Tone(s, i) : null;
        return null;
    }

    void ProjectFrets(FretWindow view)
    {
        window = view;
        posts = null;
        hover = null;
        for (int i = 0; i <= 24 - capo; i++)
        {
            double x = (i - view.Left) / view.Width;
            edges[i] = nut + (end - nut) * (x + .18 * x * (1 - x));
        }
        double narrow = (end - nut) / view.Width * (.82 + .18 / view.Width);
        radius = Math.Min(Math.Min(row * .437, 20), narrow * .39);
    }

    void Prepare(double scaleFactor)
    {
        dpi = scaleFactor;
        double w = ActualWidth,
            h = ActualHeight;
        header = h < 156 ? 0 : Math.Clamp(h * .147, 27, 45);
        double footer = Math.Clamp(h * .108, 16, 32);
        double extra = Math.Clamp(h * .021, 2, 8);
        row = (h - header - footer - 2 * extra) / 6;
        firstRow = header + extra + row * .5;
        gutter = Math.Clamp(w * .065, 45, 70);
        nut = gutter + Math.Clamp(w * .078, 41, 90);
        end = w - Math.Clamp(w * .019, 10, 25);
        ProjectFrets(FitHand());
        clip = new RectangleGeometry(new Rect(RenderSize), 13, 13);
        clip.Freeze();
        captions = ticks = null;
        glyphs.Clear();
        neck = new DrawingGroup();
        using (var dc = neck.Open())
            PaintNeck(dc);
        neck.Freeze();
        strings = new DrawingGroup();
        using (var dc = strings.Open())
            PaintStrings(dc);
        strings.Freeze();
        legend = new DrawingGroup();
        using (var dc = legend.Open())
            PaintLegend(dc);
        legend.Freeze();
        motionCue = null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        targetCount = 0;
        if (score == null || ActualHeight < 80 || ActualWidth < 285)
            return;
        double scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (neck == null || dpi != scale)
            Prepare(scale);
        else
        {
            var view = FitHand();
            if (view != window)
                ProjectFrets(view);
        }
        dc.PushClip(clip);
        dc.DrawDrawing(neck);
        if (posts == null && window.Left == FirstFret - 1 && window.Right == LastFret)
        {
            posts = new DrawingGroup();
            using (var g = posts.Open())
                PaintPosts(g);
            posts.Freeze();
        }
        if (posts != null)
            dc.DrawDrawing(posts);
        else
            PaintPosts(dc);
        dc.DrawDrawing(strings);
        if (header > 0)
        {
            PaintPulse(dc);
            if (!PaintGesture(dc))
                dc.DrawDrawing(legend);
        }
        if (hover is Tone over && OnNeck(over))
            dc.DrawEllipse(Hover, S.Outlines[0], Center(over), radius, radius);
        if (audition is Tone picked)
            PaintTone(dc, picked, 0, 0, false, null);
        else
            PaintCues(dc);
        dc.Pop();
    }
}
