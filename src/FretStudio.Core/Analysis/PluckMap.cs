namespace FretStudio.Analysis;

// Scores are probabilities for each pitch on a 20 ms raster. Retain only
// the central predictions from each window. One byte per prediction keeps
// multi-view analysis bounded even for a twenty-minute import.
internal sealed class PluckMap(int frames)
{
    internal const int Hz = 50,
        Pitches = 49,
        Heads = 4;
    internal const int Pick = 0,
        Ring = 1,
        Bend = 2,
        Displacement = 3;

    // The recovery network returns two onset checks in the last
    // two channels in place of the direct model's pitch-bend heads.
    internal const int RecoveryWindow = 2,
        RecoveryPick = 3;
    internal int Frames => frames;
    readonly byte[] data = new byte[checked(frames * Pitches * Heads)];

    internal float Read(int frame, int pitch, int head = Pick)
    {
        if ((uint)frame >= frames || (uint)(pitch - 40) >= Pitches)
            return 0;
        return data[(head * frames + frame) * Pitches + pitch - 40] / 255f;
    }

    internal float Peak(int frame, int pitch, int from, int to, int head = Pick)
    {
        float best = 0;
        for (int i = from; i <= to; i++)
            best = Math.Max(best, Read(frame + i, pitch, head));
        return best;
    }

    internal void Window(int first, Span<float> target) => PartSupport.Window(data, frames, first, target);

    internal void Append(int first, ReadOnlySpan<float> logits)
    {
        int count = Math.Min(PickupFeatures.Valid, frames - first) * Pitches;
        for (int head = 0; head < Heads; head++)
        {
            int src = (head * PickupFeatures.Frames + PickupFeatures.Context) * Pitches;
            int dst = (head * frames + first) * Pitches;
            for (int j = 0; j < count; j++)
            {
                float z = logits[src + j];
                if (!float.IsFinite(z))
                    throw new InvalidDataException("拨弦模型返回无效结果。");
                data[dst + j] = (byte)MathF.Round(255 / (1 + MathF.Exp(-z)));
            }
        }
    }
}
