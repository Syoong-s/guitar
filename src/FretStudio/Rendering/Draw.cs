using System.Globalization;

namespace FretStudio.Rendering;

internal static class Draw
{
    internal static readonly Typeface Normal = new(
        new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal
    );
    internal static readonly Typeface Bold = new(
        new FontFamily("Segoe UI, Microsoft YaHei UI"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal
    );
    static readonly GlyphTypeface Music = LoadMusic();
    static readonly Dictionary<int, Geometry> Symbols = [];

    static GlyphTypeface LoadMusic()
    {
        var family = new FontFamily(new Uri("pack://application:,,,/FretStudio;component/Assets/"), "./#Bravura");
        var face = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        if (!face.TryGetGlyphTypeface(out var glyph))
            throw new InvalidOperationException("无法装入内置的 Bravura 制谱字体。");
        return glyph;
    }

    internal static void Symbol(
        DrawingContext dc,
        int code,
        Brush brush,
        double x,
        double y,
        double space,
        bool center = false
    )
    {
        if (!Symbols.TryGetValue(code, out var outline))
        {
            outline = Music.GetGlyphOutline(Music.CharacterToGlyphMap[code], 400, 400);
            outline.Freeze();
            Symbols[code] = outline;
        }
        double scale = space / 100;
        if (center)
            x -= (outline.Bounds.X + outline.Bounds.Width / 2) * scale;
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, x, y));
        dc.DrawGeometry(brush, null, outline);
        dc.Pop();
    }

    public static FormattedText Text(string s, double size, Brush color, double dpi, bool bold = false) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, bold ? Bold : Normal, size, color, dpi);

    public static void Label(
        DrawingContext dc,
        string s,
        double size,
        Brush color,
        double x,
        double y,
        double dpi,
        bool bold = false,
        bool center = true
    )
    {
        var ft = Text(s, size, color, dpi, bold);
        dc.DrawText(ft, new Point(x - (center ? ft.Width / 2 : 0), y - ft.Height / 2));
    }

    public static void Line(DrawingContext dc, Pen p, double x, double y, double endX, double endY) =>
        dc.DrawLine(p, new Point(x, y), new Point(endX, endY));

    public static Geometry Shape(params Point[] points)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(points[0], true, true);
            for (int i = 1; i < points.Length; i++)
                ctx.LineTo(points[i], true, false);
        }
        g.Freeze();
        return g;
    }
}
