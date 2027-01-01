using static FretStudio.Rendering.Draw;

namespace FretStudio.Rendering;

internal sealed partial class ScoreView
{
    // The guitar treble clef sounds an octave below the written note.
    // Diatonic position zero is the bottom staff line, written E4 / sounding E3.
    static int Position(int pitch)
    {
        ReadOnlySpan<int> degree = [0, 0, 1, 1, 2, 3, 3, 4, 4, 5, 5, 6];
        return (pitch / 12) * 7 + degree[pitch % 12] - 30;
    }

    void PaintBar(DrawingContext dc, Cell cell, double y, double g, double ss, double tt, Brush paper)
    {
        var song = Song!;
        var b = song.Bars[cell.Index];
        bool current = cell.Index == Active;
        var ink = Theme.Brush("Notes");
        var accent = Theme.Brush("Accent");
        var text = current ? Theme.Brush("AccentText") : Theme.Brush("Body");
        var glyphs = cell.Layout.Glyphs;
        double gap = cell.Right - cell.Left;
        double labelY = y + 1.29 * g;
        double caption = Math.Clamp(g * 1.35, 10, 16);
        Label(
            dc,
            (cell.Index + 1).ToString(),
            caption,
            current ? text : Theme.Brush("Faint"),
            cell.Bounds.Left + g * .85,
            labelY,
            dpi,
            current,
            false
        );
        bool high = cell.Layout.High;
        if (b.Chord.Length > 0)
        {
            var chord = Draw.Text(b.Chord, Math.Clamp(g * 1.7, 12, 18), text, dpi, true);
            chord.MaxTextWidth = Math.Max(20, gap - (high && staff ? 8 : 5) * g);
            chord.MaxLineCount = 1;
            chord.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(
                chord,
                new Point(cell.Bounds.Left + g * (cell.Index < 99 ? 3.65 : 5), labelY - chord.Height / 2)
            );
        }
        if (high && staff)
            Label(dc, "8va", g * 1.24, Theme.Brush("Muted"), cell.Right - 2.9 * g, labelY, dpi, true);
        if (Marks.Contains(cell.Index))
        {
            double x = cell.Right - g * .4;
            dc.DrawGeometry(
                accent,
                null,
                Shape(
                    new(x - .6 * g, y),
                    new(x + .6 * g, y),
                    new(x + .6 * g, y + 1.8 * g),
                    new(x, y + 1.4 * g),
                    new(x - .6 * g, y + 1.8 * g)
                )
            );
        }
        var states = new Dictionary<int, bool>();
        double X(GlyphEvent h) => cell.X(h.Step);
        double Y(int pitch) => ss + (4 - .5 * (Position(pitch) - (high ? 7 : 0))) * g;
        bool Now(GlyphEvent h) => current && Step >= h.Step && Step < h.Step + h.Length;
        var beams = new Dictionary<int, (bool Down, double Level, bool Second)>();
        // Beam notes sharing a pulse. Slope is kept flat so simultaneous voices
        // and changing string positions remain easy to sight-read at small sizes.
        if (staff)
        {
            for (int i = 0; i < glyphs.Length; )
            {
                int k = i;
                while (
                    k < glyphs.Length
                    && !glyphs[k].Rest
                    && glyphs[k].Length <= 3
                    && glyphs[k].Step / song.Pulse == glyphs[i].Step / song.Pulse
                )
                    k++;
                if (k - i >= 2)
                {
                    var points = glyphs[i..k]
                        .SelectMany(h => h.Notes!.Select(t => Y(h.Bends.Pitch(t, song.Capo))))
                        .ToArray();
                    if (points.Max() - points.Min() > 7.25 * g)
                    {
                        i = k;
                        continue;
                    }
                    bool down = points.Average() < ss + 2 * g;
                    if (points.Max() > ss + 5 * g)
                        down = false;
                    double level = down ? points.Max() + g * 2.88 : points.Min() - g * 2.88;
                    level = Math.Clamp(level, y + 2.54 * g, ss + 6.78 * g);
                    double ex = (down ? -.52 : .52) * g;
                    var beam = new Pen(ink, .48 * g);
                    Line(dc, beam, X(glyphs[i]) + ex, level, X(glyphs[k - 1]) + ex, level);
                    for (int j = i; j < k; j++)
                    {
                        var h = glyphs[j];
                        beams[j] = (down, level, h.Length == 1);
                        if (h.Length != 1)
                            continue;
                        double other =
                            j + 1 < k && glyphs[j + 1].Length == 1 ? X(glyphs[j + 1])
                            : j > i && glyphs[j - 1].Length == 1 ? X(h)
                            : X(h) + (j == k - 1 ? -1 : 1) * g * .92;
                        double y2 = level + (down ? -.76 : .76) * g;
                        Line(dc, beam, X(h) + ex, y2, other + ex, y2);
                    }
                }
                i = Math.Max(k, i + 1);
            }
        }

        if (tab && sustains?[cell.Index] is { } lines)
            PaintSustains(dc, cell, tt, g, lines);
        for (int j = 0; j < glyphs.Length; j++)
        {
            var h = glyphs[j];
            double x = X(h);
            bool live = Now(h);
            var color = live ? accent : ink;
            if (h.Rest)
            {
                if (staff || !tab)
                {
                    int code = h.Length switch
                    {
                        >= 16 => 0xe4e3,
                        >= 8 => 0xe4e4,
                        >= 4 => 0xe4e5,
                        >= 2 => 0xe4e6,
                        _ => 0xe4e7,
                    };
                    bool full = h.Step == 0 && h.Length == song.BarSize;
                    Symbol(
                        dc,
                        full ? 0xe4e3 : code,
                        color,
                        full ? cell.Bounds.Left + cell.Bounds.Width / 2 : x,
                        ss + (full || h.Length >= 16 ? 1 : 2) * g,
                        g,
                        true
                    );
                    if (h.Dotted && !full)
                        dc.DrawEllipse(color, null, new Point(x + .99 * g, ss + 1.5 * g), g * .13, g * .13);
                }
                else
                {
                    dc.DrawRectangle(paper, null, new Rect(x - .8 * g, tt + g * 2, 1.6 * g, 1.7 * g));
                    Symbol(dc, 0xe4e5, color, x, tt + 2.84 * g, g * .55, true);
                }
                continue;
            }
            var tones = h.Notes!;
            if (staff)
            {
                int[] pitches = tones.Select(t => h.Bends.Pitch(t, song.Capo)).Distinct().Order().ToArray();
                int min = Position(pitches[0]) - (high ? 7 : 0),
                    max = Position(pitches[^1]) - (high ? 7 : 0);
                double top = Y(pitches[^1]),
                    bottom = Y(pitches[0]);
                bool beamed = beams.TryGetValue(j, out var group);
                bool down = beamed ? group.Down : (top + bottom) * .5 <= ss + g * 2;
                var ledger = new Pen(ink, Math.Max(1, g * .13));
                for (int a = -2; a >= min; a -= 2)
                    Line(dc, ledger, x - .85 * g, ss + g * (4 - a * .5), x + .85 * g, ss + g * (4 - a * .5));
                for (int a = 10; a <= max; a += 2)
                    Line(dc, ledger, x - .85 * g, ss + g * (4 - a * .5), x + .85 * g, ss + g * (4 - a * .5));
                int? prior = null;
                bool offset = false;
                foreach (int pitch in pitches)
                {
                    int pos = Position(pitch);
                    bool sharp = pitch % 12 is 1 or 3 or 6 or 8 or 10;
                    offset = prior != null && pos - prior <= 1 && !offset;
                    prior = pos;
                    double ny = Y(pitch);
                    double xx = x + (offset ? (down ? -1.03 : 1.03) * g : 0);
                    if (states.GetValueOrDefault(pos) != sharp)
                        Symbol(dc, sharp ? 0xe262 : 0xe261, color, xx - g * 1.23, ny, g * .82, true);
                    states[pos] = sharp;
                    int symbol =
                        h.Length >= 16 ? 0xe0a2
                        : h.Length >= 8 ? 0xe0a3
                        : 0xe0a4;
                    Symbol(dc, symbol, color, xx, ny, g, true);
                    if (h.Dotted)
                        dc.DrawEllipse(
                            color,
                            null,
                            new Point(xx + .94 * g, ny - (pos % 2 == 0 ? .48 : 0) * g),
                            g * .14,
                            g * .14
                        );
                }
                if (h.Length < 16)
                {
                    double stemX = x + g * (down ? -.52 : .52);
                    double tip =
                        beamed ? group.Level
                        : down ? Math.Min(bottom + g * 3, ss + 6.78 * g)
                        : Math.Max(top - g * 3, y + 2.54 * g);
                    Line(dc, new Pen(color, Math.Max(1, g * .128)), stemX, down ? top : bottom, stemX, tip);
                    if (!beamed && h.Length <= 3)
                        Symbol(dc, (h.Length == 1 ? 0xe242 : 0xe240) + (down ? 1 : 0), color, stemX, tip, g);
                }
                void Tie(double start, double end)
                {
                    double ty = bottom + g * .6;
                    var curve = new StreamGeometry();
                    using (var ctx = curve.Open())
                    {
                        ctx.BeginFigure(new(start, ty), false, false);
                        ctx.QuadraticBezierTo(new((start + end) / 2, ty + g), new(end, ty), true, false);
                    }
                    dc.DrawGeometry(null, new Pen(color, g * .13), curve);
                }
                if (h.TieIn && j == 0)
                    Tie(cell.Bounds.Left + 1, x);
                if (h.TieOut)
                    Tie(x, j + 1 < glyphs.Length ? X(glyphs[j + 1]) : cell.Bounds.Right - 1);
            }
            if (tab && !h.TieIn)
            {
                foreach (var tone in tones)
                {
                    double ny = tt + (tone.String - 1) * g * 1.14;
                    double size = Math.Clamp(g * 1.36, 10.5, 16);
                    var ft = Draw.Text(
                        tone.Fret.ToString(),
                        size,
                        live ? Theme.Brush("AccentText") : ink,
                        dpi,
                        true
                    );
                    double w = Math.Max(g * 1.3, ft.Width + g * .41);
                    dc.DrawRoundedRectangle(paper, null, new Rect(x - w / 2, ny - .54 * g, w, g * 1.08), 1.5, 1.5);
                    dc.DrawText(ft, new Point(x - ft.Width / 2, ny - ft.Height / 2 - .28));
                }
            }
        }
    }
}
