using S = FretStudio.Rendering.StringPalette;

namespace FretStudio.Rendering;

// The badge names the destination or gives the pitch interval in
// semitones. Its color always belongs to the string being played.
internal static class GestureDrawing
{
    static readonly Brush Pad = Theme.Make("#FF101720");
    static readonly Pen[] Rim = S.Color.Select(c => S.Stroke(S.Alpha(c, 160), 1)).ToArray();
    static readonly Pen[] Strings = S.Color.Select(c => S.Stroke(S.Alpha(c, 205), 1.6)).ToArray();
    static readonly Pen[] Light = S.Color.Select(c => S.Stroke(S.Alpha(c, 56), 4.5)).ToArray();

    // Anchor both sides of the string to the original, stationary fret.
    // Bend towards the center of the neck. The arrow indicates pitch,
    // so mirroring the fret order never reverses its musical meaning.
    internal static Point Deflect(
        DrawingContext dc,
        Point origin,
        int line,
        double cents,
        double row,
        double radius
    )
    {
        if (Math.Abs(cents) < 3)
            return origin;
        double extent = Math.Min(.235 * row, .72 * radius);
        double direction = line <= 3 ? 1 : -1;
        var p = origin + new Vector(0, direction * extent * Math.Tanh(cents / 125));
        double length = radius * 3.3;
        foreach (int side in Sides)
        {
            var end = new Point(origin.X + side * length, origin.Y);
            dc.DrawLine(Light[line], p, end);
            dc.DrawLine(Strings[line], p, end);
        }
        return p;
    }

    static ReadOnlySpan<int> Sides => [-1, 1];

    // Frozen labels are shared by the neck and falling notes. Keep only
    // a small fixed vocabulary in the cache and never key on position.
    internal sealed class Labels
    {
        readonly Dictionary<(int Line, string Mark), DrawingImage> cache = [];
        double scale;

        // Fit the badge in the nearest gap between visible finger positions.
        // The caller supplies a small scratch span, never the note queue.
        internal static double Fit(
            double preferred,
            double length,
            double width,
            Span<(double Left, double Right)> reserved
        )
        {
            reserved.Sort();
            double edge = 1,
                best = double.NaN,
                distance = double.MaxValue;
            for (int i = 0; i <= reserved.Length; i++)
            {
                double right = i < reserved.Length ? reserved[i].Left : width - 1;
                double last = Math.Min(width - 1, right) - length;
                if (last >= edge)
                {
                    double x = Math.Clamp(preferred, edge, last);
                    double delta = Math.Abs(preferred - x);
                    if (delta == 0)
                        return x;
                    if (delta < distance)
                        (best, distance) = (x, delta);
                }
                if (i < reserved.Length)
                    edge = Math.Max(edge, reserved[i].Right);
            }
            return best;
        }

        internal void Draw(
            DrawingContext dc,
            Point point,
            int line,
            string mark,
            double radius,
            double row,
            double width,
            bool left,
            double dpi,
            bool centered = false,
            Span<(double Left, double Right)> reserved = default
        )
        {
            if (scale != dpi)
            {
                cache.Clear();
                scale = dpi;
            }
            if (!cache.TryGetValue((line, mark), out var image))
            {
                var group = new DrawingGroup();
                using (var g = group.Open())
                {
                    var text = Rendering.Draw.Text(mark, 11.5, S.Color[line], dpi, true);
                    double w = Math.Max(19, Math.Ceiling(text.Width) + 7);
                    g.DrawRoundedRectangle(Pad, Rim[line], new Rect(0, 0, w, 16), 5, 5);
                    g.DrawText(text, new Point((w - text.Width) * .5, (16 - text.Height) * .5 - .25));
                }
                group.Freeze();
                image = new DrawingImage(group);
                image.Freeze();
                if (cache.Count >= 160)
                    cache.Clear();
                cache.Add((line, mark), image);
            }
            double height = Math.Clamp(row * .74, 13, 18),
                length = height * image.Width / image.Height;
            if (width < length + 2 * radius + 4)
                return;
            double Preferred(double w) => left ? point.X - radius - w - 2 : point.X + radius + 2;
            double x = Preferred(length);
            if (!reserved.IsEmpty)
            {
                x = Fit(x, length, width, reserved);
                if (double.IsNaN(x) && height > 13)
                {
                    height = 13;
                    length = height * image.Width / image.Height;
                    x = Fit(Preferred(length), length, width, reserved);
                }
                if (double.IsNaN(x))
                    return;
            }
            else if (x < 1 || x + length > width - 1)
                x = left ? point.X + radius + 2 : point.X - radius - length - 2;
            if (centered)
                x = point.X - length * .5;
            dc.DrawImage(
                image,
                new Rect(Math.Clamp(x, 1, width - length - 1), point.Y - height * .5, length, height)
            );
        }
    }
}
