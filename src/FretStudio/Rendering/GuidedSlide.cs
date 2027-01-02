using S = FretStudio.Rendering.StringPalette;

namespace FretStudio.Rendering;

internal sealed partial class GuidedFretboard
{
    void PaintSlide(
        DrawingContext dc,
        Tone origin,
        Tone target,
        StringGesture action,
        short[] path,
        double progress
    )
    {
        int s = origin.String;
        var start = Center(origin);
        var finish = Center(target);
        var across = action.Route?.Across;
        var opposite = across is int far ? Center(new(s, far)) : start;
        double cents = StringGesture.Sample(path, progress);
        double fret = Math.Clamp(
            origin.Fret + action.Travel(cents),
            Math.Min(1, Math.Min(origin.Fret, target.Fret)),
            24 - capo
        );
        var a = Center(new(s, (int)fret));
        var b = Center(new(s, (int)Math.Ceiling(fret)));
        var point = new Point(a.X + (b.X - a.X) * (fret - (int)fret), a.Y);
        double h = Math.Clamp(radius * .26, 2, 4);
        bool clip = origin.Fret != 0 && target.Fret != 0;
        if (clip)
            dc.PushClip(frettedArea);
        if (!action.Legato)
        {
            dc.DrawRoundedRectangle(
                ShinePads[s],
                null,
                new Rect(Math.Min(opposite.X, finish.X), start.Y - h / 2, Math.Abs(finish.X - opposite.X), h),
                h / 2,
                h / 2
            );
            dc.DrawRoundedRectangle(
                point.X < start.X ? ToRight[s] : ToLeft[s],
                null,
                new Rect(Math.Min(start.X, point.X), start.Y - h / 2, Math.Abs(point.X - start.X), h),
                h / 2,
                h / 2
            );
        }
        double r = radius * .85;
        dc.DrawEllipse(Face, Rim[s], start, r, r);
        if (across.HasValue)
            dc.DrawEllipse(Face, Rim[s], opposite, r, r);
        dc.DrawEllipse(Face, Rim[s], finish, r, r);
        dc.DrawEllipse(ShinePads[s], null, finish, r, r);
        dc.DrawEllipse(Halo[s], null, point, 2 * r, 1.65 * r);
        dc.DrawEllipse(S.Color[s], Shine, point, r * .75, r * .75);
        if (mode != 2 && r >= 5.25)
        {
            int size = Math.Clamp((int)Math.Round(r * 1.12), 8, 17);
            void Mark(Tone tone, Point p)
            {
                string text = mode == 0 ? Guitar.Names[tone.Pitch(capo) % 12] : Numbers[tone.Fret];
                bool near = Math.Abs(p.X - point.X) < r * .65;
                Glyph(dc, text, size, near ? S.Ink : S.Color[s], new(p.X, p.Y - .42));
            }
            Mark(origin, start);
            Mark(target, finish);
            if (across is int other)
                Mark(new(s, other), opposite);
        }
        if (clip)
            dc.Pop();
    }
}
