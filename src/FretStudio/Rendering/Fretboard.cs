using static FretStudio.Rendering.Draw;
using S = FretStudio.Rendering.StringPalette;

namespace FretStudio.Rendering;

/// <summary>A playable six-string neck. Marker and string colors are shared
/// with the falling notes, including in left-handed view.</summary>
internal sealed class Fretboard : FrameworkElement
{
    static readonly Brush Fret = Theme.Make("#606E7D94"),
        Inlay = Theme.Make("#52687690"),
        Nut = Theme.Make("#CED4E1"),
        Highlight = Theme.Make("#66FFFFFF"),
        Shade = Theme.Make("#940F121A"),
        Footer = Theme.Make("#171B27");
    static readonly Pen[] Strings = Enumerable
        .Range(0, 7)
        .Select(i => S.Stroke(S.Alpha(S.Color[i], 124), .75 + .18 * i))
        .ToArray();
    static readonly Pen[] NextRim = S.Color.Select(c => S.Stroke(c, 1.5)).ToArray();
    Tone[] held = [],
        upcoming = [];
    int[] fingers = [];
    PreBends bends;
    DrawingGroup? background;
    Tone? hover;
    int shift,
        capo,
        mode;
    bool lefty;
    int visible = 12;
    double dpi;
    double Base => ActualHeight - Math.Clamp(ActualHeight * .15, 22, 39);
    double Top => Math.Max(10, Base * .118);
    double Bottom => Base - Top;
    double StringGap => (Bottom - Top) / 5;
    double Zero => ActualWidth < 450 ? 51 : 66;
    double Usable => ActualWidth - Zero - 12;
    public event Action<Tone>? Pick;
    internal ReadOnlySpan<Tone> Held => held;
    internal int FirstFret => shift + 1;
    internal int LastFret => shift + visible;

    public Fretboard()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = false;
        ClipToBounds = true;
        MouseLeftButtonDown += (_, e) =>
        {
            if (Hit(e.GetPosition(this)) is Tone tone)
            {
                Pick?.Invoke(tone);
                e.Handled = true;
            }
        };
        MouseMove += (_, e) =>
        {
            var hit = Hit(e.GetPosition(this));
            if (hit != hover)
            {
                hover = hit;
                InvalidateVisual();
            }
        };
        MouseLeave += (_, _) =>
        {
            hover = null;
            InvalidateVisual();
        };
        SizeChanged += (_, _) =>
        {
            background = null;
            Adjust();
            InvalidateVisual();
        };
    }

    public void Set(
        Tone[] tones,
        int key,
        int style,
        bool mirror,
        Tone[] next,
        int[] hand,
        PreBends preBends = default
    )
    {
        if (
            held.AsSpan().SequenceEqual(tones)
            && mode == style
            && key == capo
            && lefty == mirror
            && upcoming.AsSpan().SequenceEqual(next)
            && bends == preBends
            && fingers.AsSpan().SequenceEqual(hand)
        )
            return;
        if (capo != key || lefty != mirror)
            background = null;
        held = tones;
        upcoming = next;
        fingers = hand;
        bends = preBends;
        capo = key;
        mode = style;
        lefty = mirror;
        Adjust();
        InvalidateVisual();
    }

    void Adjust()
    {
        int old = shift,
            oldVisible = visible,
            min = 25,
            max = 0;
        void Include(Tone t)
        {
            if (t.Fret == 0)
                return;
            min = Math.Min(min, t.Fret);
            max = Math.Max(max, t.Fret);
        }
        foreach (var t in held)
            Include(t);
        foreach (var t in upcoming)
            Include(t);
        int typical =
            ActualWidth < 390 ? 7
            : ActualWidth < 560 ? 9
            : 12;
        visible = Math.Min(24 - capo, Math.Max(typical, max - min + 1));
        // A small amount of hysteresis keeps a high phrase from moving
        // sideways at each note. An open string never forces a shift.
        if (max > 0 && (max > shift + visible || min <= shift || oldVisible != visible))
        {
            shift = max <= visible ? 0 : Math.Min(min - 1, max - visible + 2);
        }
        shift = Math.Clamp(shift, 0, 24 - visible - capo);
        if (old != shift || oldVisible != visible)
        {
            background = null;
            hover = null;
        }
    }

    double X(double logical) => lefty ? ActualWidth - logical : logical;

    double Edge(int n) => Zero + n * Usable / visible;

    double CenterX(int fret) => X(fret == 0 ? Zero * .635 : Edge(fret - shift) - Usable / visible * .5);

    double Y(int s) => Top + (s - 1) * StringGap;

    internal Point Center(Tone tone) => new(CenterX(tone.Fret), Y(tone.String));

    internal Tone? Hit(Point pt)
    {
        if (ActualHeight < 60 || ActualWidth < 140 || pt.Y > Base || pt.Y < 0)
            return null;
        int s = Math.Clamp((int)Math.Round((pt.Y - Top) / StringGap) + 1, 1, 6);
        double x = X(pt.X);
        if (x < Zero)
            return new Tone(s, 0);
        int fret = (int)((x - Zero) * visible / Usable) + 1;
        return fret <= visible ? new Tone(s, fret + shift) : null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualHeight < 60 || ActualWidth < 140)
            return;
        var scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (background == null || scale != dpi)
        {
            dpi = scale;
            var layer = new DrawingGroup();
            using (var neck = layer.Open())
                PaintNeck(neck);
            layer.Freeze();
            background = layer;
        }
        dc.DrawDrawing(background);
        foreach (var t in upcoming)
        {
            if (held.Contains(t))
                continue;
            double r = Math.Clamp(StringGap * .35, 4.5, 10.5);
            var p = Center(t);
            dc.DrawEllipse(S.Ink, NextRim[t.String], p, r, r);
            dc.DrawEllipse(S.Soft[t.String], null, p, r - 1, r - 1);
        }
        if (hover is Tone hovered && !held.Contains(hovered))
            dc.DrawEllipse(Highlight, S.Outlines[0], Center(hovered), 8, 8);
        foreach (var t in held)
        {
            var p = Center(t);
            double r = Math.Clamp(StringGap * .45, 6.5, 16);
            if (t.Fret > 0)
                r = Math.Min(r, Usable / visible * .55 + 2.6);
            dc.DrawEllipse(S.Faint[t.String], null, p, r * 1.56, r * 1.56);
            dc.DrawEllipse(Shade, null, new(p.X, p.Y + 1.5), r + 1.4, r + 1.4);
            dc.DrawEllipse(S.Color[t.String], null, p, r, r);
            string value = mode switch
            {
                0 => Guitar.Name(bends.Pitch(t, capo), false),
                2 => "",
                3 => fingers.Length > t.String && fingers[t.String] >= 0 ? fingers[t.String].ToString() : "",
                _ => t.Fret.ToString(),
            };
            if (value != "")
                Label(
                    dc,
                    value,
                    Math.Clamp(r * (value.Length > 1 ? 1.07 : 1.32), 8.5, 16),
                    S.Ink,
                    p.X,
                    p.Y - .4,
                    dpi,
                    true
                );
        }
    }

    void PaintNeck(DrawingContext dc)
    {
        dc.PushClip(new RectangleGeometry(new Rect(RenderSize), 13, 13));
        dc.DrawRectangle(S.Surface, null, new Rect(RenderSize));
        dc.DrawRectangle(Footer, null, new Rect(0, Base, ActualWidth, ActualHeight - Base));
        double y = Base + (ActualHeight - Base) * .5,
            font = Math.Clamp((ActualHeight - Base) * .46, 10, 14);
        bool tiny = Usable / visible < 20;
        for (int i = 1; i <= visible; i++)
        {
            double x = X(Edge(i)),
                center = CenterX(i + shift);
            int physical = i + shift + capo;
            if (physical % 12 is 3 or 5 or 7 or 9 or 0)
            {
                double r = Math.Clamp(StringGap * .16, 2.3, 4.3);
                if (physical % 12 == 0)
                {
                    dc.DrawEllipse(Inlay, null, new(center, Y(2) + StringGap * .5), r, r);
                    dc.DrawEllipse(Inlay, null, new(center, Y(4) + StringGap * .5), r, r);
                }
                else
                    dc.DrawEllipse(Inlay, null, new(center, Y(3) + StringGap * .5), r, r);
            }
            dc.DrawRoundedRectangle(Fret, null, new Rect(x - .85, Top * .52, 1.7, Base - Top * 1.04), .86, .86);
            if (!tiny || (i + shift) % 2 == 0)
                Label(dc, (i + shift).ToString(), tiny ? 10 : font, S.Label, center, y, dpi);
        }
        double start = Zero * .64;
        for (int s = 1; s <= 6; s++)
        {
            double yy = Y(s);
            Line(dc, Strings[s], X(start + 11), yy, X(Edge(visible)), yy);
            Label(dc, s.ToString(), Math.Clamp(StringGap * .65, 9, 14), S.Color[s], X(Zero * .23), yy, dpi, true);
            Label(
                dc,
                Guitar.Name(Guitar.Open[s] + capo, false),
                Math.Clamp(StringGap * .59, 9, 14),
                S.Label,
                X(start),
                yy,
                dpi,
                true
            );
        }
        dc.DrawRoundedRectangle(
            shift > 0 ? Fret : Nut,
            null,
            new Rect(X(Zero) - 1.55, Top * .5, 3.1, Base - Top),
            1.5,
            1.5
        );
        Label(dc, "0", font, S.Label, X(start), y, dpi);
        dc.Pop();
    }
}
