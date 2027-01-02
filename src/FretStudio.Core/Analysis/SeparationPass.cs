using static FretStudio.Analysis.HybridBlock;

namespace FretStudio.Analysis;

// A second view of each professional block. Changing the alignment of
// the network's strided layers and reversing the stereo image decorrelates
// some of its errors, particularly around transients. Keep the same model
// session and FFT buffers. Only one extra set of output samples is live.
internal sealed class SeparationPass
{
    const int Offset = 10717;
    const int BlendEnd = Length - Offset;
    const int Fade = Rate / 4;
    float[]? first;
    readonly float[] edge = new float[2 * Offset];

    internal void Combine(
        HybridBlock block,
        int frames,
        Action<HybridBlock, CancellationToken> separate,
        CancellationToken cancel
    )
    {
        cancel.ThrowIfCancellationRequested();
        // A cleared bank signals that the separator has fallen back to
        // the original DI. Never reintroduce stems after such a fallback.
        if (block.Wave.AsSpan().IndexOfAnyExcept(0f) < 0)
            return;
        first ??= new float[block.Wave.Length];
        block.Wave.CopyTo(first, 0);
        // Circular shift is reversible without keeping a second input.
        // Zero just the wrap in the network input and restore those
        // samples from the original tail before the caller decimates it.
        for (int s = 0; s < 2; s++)
        {
            var channel = block.Mix.AsSpan(s * Length, Length);
            channel[BlendEnd..].CopyTo(edge.AsSpan(s * Offset));
            channel[..BlendEnd].CopyTo(channel[Offset..]);
            channel[..Offset].Clear();
        }
        Swap(block.Mix);
        try
        {
            separate(block, cancel);
            cancel.ThrowIfCancellationRequested();
        }
        finally
        {
            Swap(block.Mix);
            for (int s = 0; s < 2; s++)
            {
                var channel = block.Mix.AsSpan(s * Length, Length);
                channel[Offset..].CopyTo(channel);
                edge.AsSpan(s * Offset, Offset).CopyTo(channel[BlendEnd..]);
            }
        }
        if (block.Wave.AsSpan().IndexOfAnyExcept(0f) < 0)
            return;
        // A common linear crossfade for every source preserves their sum.
        // The second observation has no right context at its end.
        for (int s = 0; s < Stems * 2; s++)
        {
            cancel.ThrowIfCancellationRequested();
            int p = s * Length,
                q = (s ^ 1) * Length + Offset;
            int count = Math.Min(frames, BlendEnd);
            for (int i = 0; i < count; i++)
            {
                float w = .5f * Math.Min(1, (BlendEnd - i) * (1f / Fade));
                first[p + i] += w * (block.Wave[q + i] - first[p + i]);
            }
        }
        first.CopyTo(block.Wave, 0);
    }

    static void Swap(float[] mix)
    {
        for (int i = 0; i < Length; i++)
            (mix[i], mix[i + Length]) = (mix[i + Length], mix[i]);
    }
}
