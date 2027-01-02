using static FretStudio.Rendering.Draw;
using S = FretStudio.Rendering.StringPalette;

namespace FretStudio.Rendering;

// Keep a fixed space beside the beat strip. During a technique the legend
// shows the gesture in words and the measured path, including the release.
// The text and path are frozen for the whole note. Only the playhead moves.
internal sealed partial class GuidedFretboard
{
    sealed record MotionCue(
        short[] Curve,
        StringGesture Guide,
        int Line,
        DrawingGroup Drawing,
        double X,
        double Width,
        double Zero,
        double Scale
    );

    MotionCue? motionCue;

    static string Caption(StringGesture gesture)
    {
        string interval = Math.Abs(gesture.Amount) switch
        {
            50 => "¼ 音",
            100 => "半音",
            200 => "全音",
            _ => (Math.Abs(gesture.Amount) / 100d).ToString(
                "0.#",
                System.Globalization.CultureInfo.InvariantCulture
            ) + " 半音",
        };
        return gesture.Action switch
        {
            StringAction.Bend => "推弦 " + interval + (gesture.Mark.EndsWith('↓') ? " 回落" : ""),
            StringAction.Release => "回落 " + interval,
            StringAction.PreBend => "预推 " + interval,
            StringAction.Slide when gesture.Route is { } route && (route.Returns || route.Across != null) => "滑 "
                + route.Frets.Replace(" ", "")
                + " 品",
            StringAction.Slide => $"滑至 {gesture.Target} 品",
            StringAction.HammerOn => $"击弦至 {gesture.Target} 品",
            StringAction.PullOff => gesture.Target == 0 ? "勾至空弦" : $"勾弦至 {gesture.Target} 品",
            StringAction.TremoloBar => "摇把下压回位",
            _ => "揉弦",
        };
    }

    MotionCue DrawMotion(int line, StringGesture guide, short[] curve)
    {
        double width = LegendWidth;
        var ink = S.Color[line];
        double left = ActualWidth - width + 14;
        double span =
            width >= 220 ? 58
            : width >= 145 ? 40
            : 0;
        double x = ActualWidth - 16 - span;
        double range = Math.Clamp(header * .48, 12, 20);
        int lo = Math.Min(0, (int)curve.Min()),
            hi = Math.Max(0, (int)curve.Max());
        double scale = range / Math.Max(80, hi - lo);
        double zero = .5 * (header + (hi + lo) * scale);
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            string caption = Caption(guide);
            if (width >= 220 && guide.Action != StringAction.TremoloBar)
                caption = $"{line} 弦 · " + caption;
            double available = x - left - (span == 0 ? 0 : 8);
            var label = Text(caption, 12.5, ink, dpi, true);
            if (label.Width > available)
                label = Text(caption, Math.Max(10, 12.5 * available / label.Width), ink, dpi, true);
            if (label.Width > available)
                label = Text(guide.Mark, 12, ink, dpi, true);
            dc.DrawText(label, new Point(left + (available - label.Width) * .5, (header - label.Height) * .5));
            if (span > 0)
            {
                Line(dc, PinEdge, x, zero, x + span, zero);
                var path = new StreamGeometry();
                using (var g = path.Open())
                {
                    g.BeginFigure(new Point(x, zero - scale * curve[0]), false, false);
                    for (int i = 1; i < curve.Length; i++)
                        g.LineTo(new Point(x + span * i / (curve.Length - 1), zero - scale * curve[i]), true, true);
                }
                path.Freeze();
                dc.DrawGeometry(null, S.Stroke(S.Alpha(ink, 180), 1.6), path);
            }
        }
        drawing.Freeze();
        return new(curve, guide, line, drawing, x, span, zero, scale);
    }

    bool PaintGesture(DrawingContext dc)
    {
        if (performed == null || audition != null || ActualWidth < 595)
            return false;
        var timeline = performed.Timeline;
        int chosen = -1;
        foreach (ref readonly var item in Performed)
        {
            if (item.Due > 0)
                break;
            if (timeline.Guides[item.Index] is not { } guide || timeline.Notes[item.Index].Seconds < .16)
                continue;
            if (guide.Action == StringAction.Vibrato && (guide.Amount < 65 || chosen >= 0))
                continue;
            chosen = item.Index;
        }
        if (chosen < 0)
            return false;
        var action = timeline.Guides[chosen]!;
        ref readonly var note = ref timeline.Notes[chosen];
        if (note.Cents is not { Length: >= 2 } curve)
            return false;
        if (!ReferenceEquals(motionCue?.Guide, action) || !ReferenceEquals(motionCue.Curve, curve))
            motionCue = DrawMotion(note.String, action, curve);
        var cue = motionCue;
        dc.DrawDrawing(cue.Drawing);
        if (cue.Width <= 0)
            return true;
        double fraction = Math.Clamp(
            timeline.Elapsed(note.Start, Position - Math.Min(0, lead)) / note.Seconds,
            0,
            1
        );
        double y = cue.Zero - StringGesture.Sample(curve, fraction) * cue.Scale;
        dc.DrawEllipse(S.Color[cue.Line], null, new Point(cue.X + fraction * cue.Width, y), 3.35, 3.35);
        return true;
    }
}
