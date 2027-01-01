namespace FretStudio.Analysis;

// Read-only plan. The caller loads the real and imaginary channels at
// bit-reversed indices. One complex transform handles two real windows.
internal sealed class Radix2
{
    internal readonly int[] Reverse;
    readonly float[] cos,
        sin;

    internal Radix2(int n)
    {
        if (!int.IsPow2(n) || n < 2)
            throw new ArgumentOutOfRangeException(nameof(n));
        Reverse = new int[n];
        cos = new float[n / 2];
        sin = new float[n / 2];
        for (int i = 1; i < n; i++)
            Reverse[i] = (Reverse[i >> 1] >> 1) | ((i & 1) * (n / 2));
        for (int i = 0; i < n / 2; i++)
        {
            var (s, c) = Math.SinCos(-Math.Tau * i / n);
            cos[i] = (float)c;
            sin[i] = (float)s;
        }
    }

    internal void Transform(Span<float> real, Span<float> imag)
    {
        int n = Reverse.Length;
        for (int width = 1; width < n; width *= 2)
        {
            int stride = n / 2 / width;
            for (int i = 0; i < n; i += 2 * width)
            for (int j = i, k = 0; j < i + width; j++, k += stride)
            {
                int b = j + width;
                float r = real[b] * cos[k] - imag[b] * sin[k];
                float u = real[b] * sin[k] + imag[b] * cos[k];
                real[b] = real[j] - r;
                imag[b] = imag[j] - u;
                real[j] += r;
                imag[j] += u;
            }
        }
    }
}
