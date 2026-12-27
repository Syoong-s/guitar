namespace FretStudio.Rendering;

/// <summary>String 1 is high E. Numeric string labels and fret numbers are
/// always available even when a player cannot distinguish the colors.</summary>
internal static class StringPalette
{
    public static readonly SolidColorBrush[] Color =
    [
        Theme.Make("#E6EAFA"),
        Theme.Make("#C5A9FF"),
        Theme.Make("#76BCFF"),
        Theme.Make("#5FE1CD"),
        Theme.Make("#F6D36F"),
        Theme.Make("#FFA665"),
        Theme.Make("#FF8189"),
    ];
    public static readonly SolidColorBrush Ink = Theme.Make("#161823"),
        Paper = Theme.Make("#EDF0FA"),
        Label = Theme.Make("#B8BDD0"),
        Quiet = Theme.Make("#838BA2");
    public static readonly Brush Surface = Gradient(true, "#1B1E2B", "#202536", "#202334");
    public static readonly SolidColorBrush[] Soft = Color.Select(c => Alpha(c, 42)).ToArray(),
        Faint = Color.Select(c => Alpha(c, 18)).ToArray();
    public static readonly Pen[] Outlines = Color.Select(c => Stroke(c, 1.5)).ToArray();

    public static SolidColorBrush Alpha(SolidColorBrush b, byte a)
    {
        var c = b.Color;
        var result = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, c.R, c.G, c.B));
        result.Freeze();
        return result;
    }

    public static Pen Stroke(Brush b, double width)
    {
        var p = new Pen(b, width);
        p.Freeze();
        return p;
    }

    public static Brush Gradient(bool vertical, params string[] colors)
    {
        var b = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = vertical ? new(0, 1) : new(1, 0) };
        for (int i = 0; i < colors.Length; i++)
            b.GradientStops.Add(
                new(
                    (System.Windows.Media.Color)ColorConverter.ConvertFromString(colors[i]),
                    i / (double)(colors.Length - 1)
                )
            );
        b.Freeze();
        return b;
    }
}
