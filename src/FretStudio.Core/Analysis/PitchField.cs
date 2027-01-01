namespace FretStudio.Analysis;

// Only the professional decoder uses this map. The first five planes are
// indexed by the pitch at the start of a note. Five more form a 20-cent
// grid of the actual pitches sounding at each moment. The final six
// estimate string probabilities at one quarter the temporal resolution.
internal sealed class PitchField(int frames)
{
    internal const int Heads = 16,
        Positions = 5 * PluckMap.Pitches;
    const int Width = PluckMap.Pitches;
    readonly byte[] field = new byte[checked(frames * 10 * Width)];
    readonly int rows = (frames + 3) / 4;
    readonly byte[] strings = new byte[checked(6 * ((frames + 3) / 4) * Width)];
    internal int Frames => frames;
    internal const int Attack = 0,
        Sustain = 1,
        Motion = 2,
        Shift = 3,
        Offset = 4;

    internal void Append(int first, ReadOnlySpan<float> logits)
    {
        int count = Math.Min(frames - first, PickupFeatures.Valid) * Width;
        for (int h = 0; h < 10; h++)
        {
            int i = (h * PickupFeatures.Frames + PickupFeatures.Context) * Width;
            int dst = (h * frames + first) * Width;
            for (int j = 0; j < count; j++)
            {
                float v = logits[i + j];
                if (!float.IsFinite(v))
                    throw new InvalidDataException("逐音复核模型返回了无效数值。");
                field[dst + j] = (byte)MathF.Round(255 / (1 + MathF.Exp(-v)));
            }
        }
        // The network broadcasts each string estimate over four frames.
        // The context and advance both begin at multiples of four.
        for (int s = 0; s < 6; s++)
        {
            int pos = ((10 + s) * PickupFeatures.Frames + PickupFeatures.Context) * Width;
            int dst = (s * rows + first / 4) * Width;
            for (int j = 0; j < count; j += 4 * Width)
            for (int p = 0; p < Width; p++)
            {
                float v = logits[pos + j + p];
                if (!(v >= 0 && v <= 1.00001f))
                    throw new InvalidDataException("逐弦复核模型返回了无效数值。");
                strings[dst++] = (byte)MathF.Round(255 * v);
            }
        }
    }

    // Blend the initial transient and the first part of the sustain.
    // Store a compact negative log-likelihood relative to the best
    // string. A neutral value is harmless for rests and missing evidence.
    internal int Fingering(Detection note)
    {
        int pitch = note.Pitch - 40;
        int start = NotePath.Start(note);
        int end = Math.Min(start + Math.Min(18, NotePath.Steps(note)), frames);
        Span<float> scores = stackalloc float[6];
        scores.Clear();
        for (int t = start; t < end; t++)
        {
            float weight = .1f + Read(t, note.Pitch, Sustain);
            for (int s = 0; s < 6; s++)
                scores[s] += strings[(s * rows + t / 4) * Width + pitch] * weight;
        }
        float best = 0,
            total = 0;
        foreach (float x in scores)
        {
            best = Math.Max(x, best);
            total += x;
        }
        if (best <= 0)
            return 0;
        int packed = 0;
        for (int s = 0; s < 6; s++)
        {
            float penalty = MathF.Log((best + .065f * total) / (scores[s] + .065f * total));
            packed |= (int)Math.Clamp(MathF.Round(penalty * 10), 0, 31) << (s * 5);
        }
        return packed;
    }

    internal float Read(int frame, int pitch, int head)
    {
        if ((uint)frame >= frames || (uint)(pitch - 40) >= Width)
            return 0;
        return field[(head * frames + frame) * Width + pitch - 40] / 255f;
    }

    internal float Peak(int frame, int pitch, int head, int from = -2, int to = 2)
    {
        float best = 0;
        for (int i = from; i <= to; i++)
            best = Math.Max(best, Read(frame + i, pitch, head));
        return best;
    }

    internal float At(int frame, int position)
    {
        if ((uint)position >= Positions || (uint)frame >= frames)
            return 0;
        return field[((5 + position % 5) * frames + frame) * Width + position / 5] / 255f;
    }

    internal float Sound(int frame, int pitch, int cents = 0)
    {
        int j = 5 * (pitch - 40) + 2 + (int)MathF.Round(cents * .05f);
        return Math.Max(At(frame, j), Math.Max(At(frame, j - 1), At(frame, j + 1)));
    }
}
