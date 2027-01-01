using static FretStudio.Analysis.PickupFeatures;
using static FretStudio.Analysis.PluckMap;

namespace FretStudio.Analysis;

// Calibrate the individual models on their common 20 ms pitch grid.
// Capture a complete window after the first pass, so its context also
// includes frames from the adjacent blocks, independent of worker order.
internal sealed class PartSupport(int frames)
{
    internal const int Inputs = 2 * PartMap.Heads + 5 * PluckMap.Heads;
    internal const int Outputs = 11;
    internal const int Plane = PickupFeatures.Frames * Pitches;

    // Only the two pairs of role heads and the three attack windows
    // are consumed during decoding. Discard the auxiliary predictions.
    const int First = (int)PartHead.Lead;
    readonly byte[] notes = new byte[checked((Outputs - First) * frames * Pitches)];

    internal static void Window(ReadOnlySpan<byte> data, int frames, int first, Span<float> target)
    {
        int origin = first - Context;
        int begin = Math.Max(origin, 0);
        int length = (Math.Min(frames, origin + PickupFeatures.Frames) - begin) * Pitches;
        int offset = (begin - origin) * Pitches;
        for (int head = 0; head < target.Length / Plane; head++)
        {
            var dest = target.Slice(head * Plane, Plane);
            if (length < Plane)
                dest.Clear();
            var source = data.Slice((head * frames + begin) * Pitches, length);
            for (int j = 0; j < source.Length; j++)
                dest[offset + j] = source[j] / 255f;
        }
    }

    internal static void Gather(PartEvidence parts, PluckConsensus consensus, int first, Span<float> tensor)
    {
        const int size = PartMap.Heads * Plane;
        const int picks = PluckMap.Heads * Plane;
        parts.Stage.Window(first, tensor[..size]);
        parts.Isolated!.Window(first, tensor.Slice(size, size));
        parts.Recovery!.Window(first, tensor.Slice(2 * size, picks));
        consensus.TechniqueWindow(first, tensor[(2 * size + picks)..]);
    }

    internal void Append(int first, ReadOnlySpan<float> logits)
    {
        int count = Math.Min(Valid, frames - first) * Pitches;
        for (int head = First; head < Outputs; head++)
        {
            int source = head * Plane + Context * Pitches;
            int dest = ((head - First) * frames + first) * Pitches;
            PartMap.Copy(logits[source..], notes.AsSpan(dest, count));
        }
    }

    float Peak(int frame, int pitch, int head, int from, int to)
    {
        if ((uint)(pitch - 40) >= Pitches)
            return 0;
        int offset = (head - First) * frames * Pitches + pitch - 40;
        byte peak = 0;
        for (int t = Math.Max(0, frame + from); t <= Math.Min(frame + to, frames - 1); t++)
            peak = Math.Max(peak, notes[offset + t * Pitches]);
        return peak / 255f;
    }

    internal float Peak(int frame, int pitch, PartHead head, int from = -2, int to = 2)
    {
        if ((int)head < First || (int)head >= PartMap.Heads)
            throw new ArgumentOutOfRangeException(nameof(head));
        return Peak(frame, pitch, (int)head, from, to);
    }

    // The model targets the neighbourhood of a stroke as well as
    // the exact frame. Do not credit the same stroke twice.
    internal float Likelihood(int frame, int pitch, GuitarPart part = GuitarPart.Mix, int radius = 0) =>
        Peak(frame, pitch, PartMap.Heads + (int)part, -radius, radius);
}

internal sealed partial class PluckConsensus
{
    internal void TechniqueWindow(int first, Span<float> tensor)
    {
        const int size = PluckMap.Heads * PartSupport.Plane;
        contour!.Window(first, tensor[..size]);
        direct!.Window(first, tensor.Slice(size, size));
        wide!.Window(first, tensor.Slice(2 * size, size));
        mixContour!.Window(first, tensor.Slice(3 * size, size));
    }
}
