namespace FretStudio.Analysis;

// The technique head predicts displacement relative to the attacked fret.
// Its fourth logit maps to ±300 cents. Verify small movements against the
// harmonic trajectory before applying them to a sustained note.
internal static class PitchCurve
{
    internal static short[]? Decode(StringTrace trace, int first, int pitch, int length, bool bend, PluckMap? model)
    {
        if (model == null)
            return trace.Curve(first, pitch, length, bend);
        length = Math.Min(length, 256);
        float confidence = model.Peak(first, pitch, 1, Math.Min(12, length - 1), PluckMap.Bend);
        bool slide = confidence > .68;
        var physical = trace.Curve(first, pitch, length, slide);
        var notes = new short[length];
        int low = 0,
            high = 0,
            turns = 0,
            sign = 0,
            raised = 0;
        for (int i = 1; i < length; i++)
        {
            int frame = first + i;
            double Read(int j) => 600 * (model.Read(j, pitch, PluckMap.Displacement) - .5);
            double active = model.Read(frame, pitch, PluckMap.Ring);
            double x = .2 * Read(frame - 1) + .6 * Read(frame) + .2 * Read(Math.Min(model.Frames - 1, frame + 1));
            if (physical != null && Math.Abs(physical[i] - x) < 65)
                x = .6 * x + .4 * physical[i];
            if (active < .26)
                x = physical == null ? notes[i - 1] * .85 : physical[i];
            double limit = slide ? 275 : 56;
            x = Math.Clamp(x, -limit, limit);
            notes[i] = (short)Math.Round(Math.Clamp(x, notes[i - 1] - 56, notes[i - 1] + 56));
            if (Math.Abs(notes[i]) >= 68)
                raised++;
            high = Math.Max(high, notes[i]);
            low = Math.Min(low, notes[i]);
            if (Math.Abs(notes[i]) >= 17 && Math.Sign(notes[i]) != sign)
            {
                sign = Math.Sign(notes[i]);
                turns++;
            }
        }
        bool vibrato = high >= 21 && low <= -21 && high - low > 51 && turns >= 4 && physical != null;
        return slide && raised >= 3 || vibrato ? notes : null;
    }
}
