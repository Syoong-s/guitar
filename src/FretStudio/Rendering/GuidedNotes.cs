using static FretStudio.Rendering.Draw;
using S = FretStudio.Rendering.StringPalette;

namespace FretStudio.Rendering;

internal sealed partial class GuidedFretboard
{
    static readonly string[] Numbers = Enumerable.Range(0, 25).Select(i => i.ToString()).ToArray();
    static readonly Brush Face = Theme.Make("#151C28"),
        Lift = Theme.Make("#74020812");
    static readonly Pen Shine = S.Stroke(Theme.Make("#9FFFFFFF"), .85);
    static readonly Brush[] ShinePads = S.Color.Select(c => S.Alpha(c, 80)).ToArray();
    static readonly Brush[] Halo = S
        .Color.Select(c =>
        {
            var glow = new RadialGradientBrush(S.Alpha(c, 144).Color, S.Alpha(c, 0).Color);
            glow.Freeze();
            return (Brush)glow;
        })
        .ToArray();

    static Brush[] Trails(bool left) =>
        S
            .Color.Select(c =>
            {
                var glow = new LinearGradientBrush(
                    S.Alpha(c, 225).Color,
                    S.Alpha(c, 0).Color,
                    new Point(left ? 1 : 0, 0),
                    new Point(left ? 0 : 1, 0)
                );
                glow.Freeze();
                return (Brush)glow;
            })
            .ToArray();

    static readonly Brush[] ToLeft = Trails(true),
        ToRight = Trails(false);
    static readonly Pen[] Trace = S.Color.Select(c => S.Stroke(c, .167)).ToArray();
    static readonly Pen[] Rim = S.Color.Select(c => S.Stroke(S.Alpha(c, 96), 1.35)).ToArray();
    static readonly Geometry[] Arcs = Enumerable
        .Range(0, 65)
        .Select(i =>
        {
            var g = new StreamGeometry();
            using (var line = g.Open())
            {
                line.BeginFigure(new(0, -1), false, false);
                double a = Math.Max(.01, Math.Min(6.28, i * Math.Tau / 64));
                line.ArcTo(
                    new Point(Math.Sin(a), -Math.Cos(a)),
                    new Size(1, 1),
                    0,
                    a > Math.PI,
                    SweepDirection.Clockwise,
                    true,
                    false
                );
            }
            g.Freeze();
            return (Geometry)g;
        })
        .ToArray();

    readonly Dictionary<(string Value, int Size, Brush Ink, bool Bold), DrawingImage> glyphs = [];
    readonly Dictionary<Hit, int[]> handCache = [];

    int[] Hand(FretCue cue)
    {
        if (!handCache.TryGetValue(cue.Hit, out var hand))
        {
            if (handCache.Count >= 64)
                handCache.Clear();
            hand = PracticeGuide.Fingers(cue.Hit.Notes, score!.Bars[cue.Bar]);
            handCache.Add(cue.Hit, hand);
        }
        return hand;
    }

    void PaintCues(DrawingContext dc)
    {
        Span<uint> occupied = stackalloc uint[7];
        occupied.Clear();
        var visible = queue.Visible;
        int next = visible.Length > 0 && visible[0].Depth == 0 ? 1 : 0;
        double incoming = next < visible.Length ? visible[next].Progress : 0;
        foreach (var cue in visible)
        {
            var fingers = mode == 3 && cue.Depth <= 1 ? Hand(cue) : null;
            foreach (var tone in cue.Hit.Notes)
            {
                uint bit = 1u << tone.Fret;
                if ((occupied[tone.String] & bit) != 0)
                    continue;
                double opacity = VisibilityOf(tone.Fret);
                if (opacity < .001)
                    continue;
                occupied[tone.String] |= bit;
                bool repeats = cue.Depth == 0 && visible.Length > 1 && visible[1].Hit.Notes.AsSpan().Contains(tone);
                if (cue.Depth > 0 && opacity >= .5)
                    targets[targetCount++] = (tone, cue.Bar, cue.Hit.Step);
                if (opacity < 1)
                {
                    dc.PushClip(frettedArea);
                    dc.PushOpacity(opacity);
                }
                PaintTone(
                    dc,
                    tone,
                    cue.Depth,
                    repeats || cue.Depth > 1 ? incoming : cue.Progress,
                    repeats,
                    fingers
                );
                if (opacity < 1)
                {
                    dc.Pop();
                    dc.Pop();
                }
            }
        }
    }

    // Reuse vector text at arbitrary fractional positions. A moving fret
    // must never make its screen coordinate part of the glyph cache key.
    void Glyph(DrawingContext dc, string value, int size, Brush color, Point pt, bool bold = true)
    {
        double pad = size * 1.4;
        var key = (value, size, color, bold);
        if (!glyphs.TryGetValue(key, out var glyph))
        {
            var group = new DrawingGroup();
            using (var g = group.Open())
            {
                g.DrawRectangle(Brushes.Transparent, null, new Rect(-pad, -pad, 2 * pad, 2 * pad));
                Label(g, value, size, color, 0, 0, dpi, bold);
            }
            glyph = new DrawingImage(group);
            glyph.Freeze();
            if (glyphs.Count >= 192)
                glyphs.Clear();
            glyphs.Add(key, glyph);
        }
        dc.DrawImage(glyph, new Rect(pt.X - pad, pt.Y - pad, 2 * pad, 2 * pad));
    }

    static void Clockwise(DrawingContext dc, Point p, double r, int s, double progress)
    {
        var transform = new MatrixTransform(r, 0, 0, r, p.X, p.Y);
        transform.Freeze();
        dc.PushTransform(transform);
        dc.DrawGeometry(null, Trace[s], Arcs[(int)Math.Round(progress * 64)]);
        dc.Pop();
    }

    // Approach from both sides of this fret only. No light or number
    // travels to another string, even on a fully voiced chord.
    void Approach(DrawingContext dc, Tone tone, Point p, double phase, bool sounding)
    {
        int s = tone.String;
        double edge = tone.Fret == 0 ? nut : edges[tone.Fret];
        double half = (edge - Middle(tone.Fret)) * Scale(p.Y) - 2;
        double available = half - radius;
        if (available < 5)
            return;
        double offset = sounding ? 0 : .77 * available * (1 - phase);
        double trail = Math.Min(available - offset, radius * (sounding ? 3.9 : 2.85));
        if (sounding)
            dc.PushOpacity(Math.Max(.05, .84 - phase * 1.45));
        double left = p.X - radius - offset,
            right = p.X + radius + offset;
        double h = Math.Clamp(radius * .24, 1.75, 3.75);
        dc.DrawRoundedRectangle(ToLeft[s], null, new Rect(left - trail, p.Y - h * .5, trail, h), h * .5, h * .5);
        dc.DrawRoundedRectangle(ToRight[s], null, new Rect(right, p.Y - h * .5, trail, h), h * .5, h * .5);
        if (sounding)
            dc.Pop();
        else
        {
            double glow = Math.Min(radius * .85, trail + 2);
            double tip = Math.Clamp(radius * .19, 1.8, 3);
            dc.DrawEllipse(Halo[s], null, new(left, p.Y), glow, glow * .78);
            dc.DrawEllipse(Halo[s], null, new(right, p.Y), glow, glow * .78);
            dc.DrawEllipse(S.Color[s], null, new(left, p.Y), tip, tip);
            dc.DrawEllipse(S.Color[s], null, new(right, p.Y), tip, tip);
        }
    }

    void PaintTone(DrawingContext dc, Tone tone, int depth, double phase, bool repeats, int[]? hand)
    {
        var p = Center(tone);
        int s = tone.String;
        double r = radius;
        if (depth >= 2)
        {
            double distance = depth - 2 - phase;
            double a = .84 - .14 * distance;
            r *= 1.16 - .14 * distance + (depth == 2 ? phase * phase * .32 : 0);
            dc.PushOpacity(a);
            dc.DrawEllipse(Face, Rim[s], p, r * .52, r * .52);
            dc.DrawEllipse(S.Color[s], null, p, r * .23, r * .23);
            dc.Pop();
            return;
        }

        bool active = depth == 0;
        if (style == 1)
            Approach(dc, tone, p, phase, active && !repeats);
        if (style == 2)
        {
            // Project the wood and shade the pad. Keep its center on
            // the playable cell, including while the ring is closing.
            double lip = Math.Clamp(row * .08, 1, 3.5);
            dc.DrawEllipse(Lift, null, new(p.X, p.Y + lip + .7), r, r);
            dc.DrawEllipse(ShinePads[s], null, new(p.X, p.Y + lip), r, r);
        }
        if (active)
        {
            double reach = (1.36 + (repeats ? 0 : 1 - phase) * .92) * r;
            dc.DrawEllipse(Halo[s], null, p, reach * 1.37, reach);
            dc.DrawEllipse(Lift, null, new(p.X, p.Y + .7), r + 1, r + 1);
            if (repeats)
            {
                double rim = Math.Min(r + 1.5, row * .446);
                dc.DrawEllipse(Face, Rim[s], p, rim, rim);
                Clockwise(dc, p, rim, s, phase);
                r = rim * .72;
            }
            dc.DrawEllipse(S.Color[s], Shine, p, r, r);
        }
        else
        {
            dc.DrawEllipse(Halo[s], null, p, r * (1 + phase), r * (1 + phase));
            double outline = r * (.9 + .09 * phase);
            dc.DrawEllipse(Face, Rim[s], p, outline, outline);
            dc.PushOpacity(.26 + phase * .72);
            dc.DrawEllipse(ShinePads[s], null, p, outline - 1, outline - 1);
            dc.Pop();
            Clockwise(dc, p, outline, s, phase);
            r *= .93;
        }
        string value = mode switch
        {
            0 => Guitar.Names[tone.Pitch(capo) % 12],
            2 => "",
            3 => hand != null && hand[s] >= 0 ? Numbers[hand[s]] : "",
            _ => Numbers[tone.Fret],
        };
        if (value.Length > 0 && r >= 5.25)
        {
            int size = Math.Clamp((int)Math.Round(r * (value.Length > 1 ? 1.04 : 1.33)), 8, 18);
            Glyph(dc, value, size, active ? S.Ink : S.Color[s], new(p.X, p.Y - .42));
        }
    }
}
