using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace FretStudio.Analysis;

internal interface IPitchWindow
{
    ReadOnlySpan<float> Notes { get; }
    ReadOnlySpan<float> Onsets { get; }
    void Predict(ReadOnlySpan<float> audio, CancellationToken cancel);
}

/// <summary>
/// Fixed-shape CPU inference for Spotify Basic Pitch (ICASSP 2022).
/// The weights are transposed at build time by tools/pack-model.py. No platform
/// specific inference runtime, worker process or persistent model cache is needed.
/// Instances are reused across overlapping windows of one recording.
/// </summary>
internal sealed class PitchNetwork : IPitchWindow
{
    internal const int Samples = 43844,
        Frames = 172,
        Pitches = 88,
        Hop = 256,
        Rate = 22050;
    const int Bins = 309,
        HarmonicBins = 264;
    static readonly int[] Offsets = [-36, 0, 36, 57, 72, 84, 93, 101];
    readonly float[] real,
        imag,
        filter,
        magnitudes;
    readonly Convolution onsets1,
        contour1,
        contour2,
        notes1,
        notes2,
        onsets2;
    readonly float[] signal = new float[Samples + 256];
    readonly float[] down = new float[Samples / 2];
    readonly float[] cqt = new float[Frames * Bins];
    readonly float[] harmonics = new float[Frames * HarmonicBins * 8];
    readonly float[] combined = new float[Frames * Pitches * 33];

    public PitchNetwork()
    {
        using var stream = typeof(PitchNetwork).Assembly.GetManifestResourceStream("Assets.pitch.bin")!;
        imag = Read(stream, 36 * 256);
        real = Read(stream, 36 * 256);
        filter = Read(stream, 256);
        magnitudes = Read(stream, Bins);
        onsets1 = new(stream, 8, 32, 5, 5, 3, 1, Pitches);
        contour1 = new(stream, 8, 8, 3, 39, 1, 19, HarmonicBins);
        contour2 = new(stream, 8, 1, 5, 5, 1, 2, HarmonicBins);
        notes1 = new(stream, 1, 32, 7, 7, 3, 2, Pitches);
        notes2 = new(stream, 32, 1, 7, 3, 1, 1, Pitches);
        onsets2 = new(stream, 33, 1, 3, 3, 1, 1, Pitches);
        if (stream.Position != stream.Length)
            throw new InvalidDataException("模型参数无效。");
    }

    static float[] Read(Stream stream, int length)
    {
        float[] values = new float[length];
        stream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }

    public ReadOnlySpan<float> Notes => notes2.Output;
    public ReadOnlySpan<float> Onsets => onsets2.Output;

    public void Predict(ReadOnlySpan<float> audio, CancellationToken cancel = default)
    {
        if (audio.Length != Samples)
            throw new ArgumentException("音频窗口长度不正确。");
        Spectrum(audio);
        cancel.ThrowIfCancellationRequested();
        contour1.Run(harmonics);
        contour2.Run(contour1.Output);
        cancel.ThrowIfCancellationRequested();
        notes1.Run(contour2.Output);
        notes2.Run(notes1.Output);
        onsets1.Run(harmonics);
        for (int i = 0; i < Frames * Pitches; i++)
        {
            combined[i * 33] = Notes[i];
            onsets1.Output.AsSpan(i * 32, 32).CopyTo(combined.AsSpan(i * 33 + 1));
        }
        onsets2.Run(combined);
    }

    void Spectrum(ReadOnlySpan<float> audio)
    {
        // Nine octaves share the same 36 complex kernels. Each octave is
        // antialiased and decimated before the next one. Only 309 bins are used.
        float min = float.PositiveInfinity,
            max = float.NegativeInfinity;
        for (int octave = 0; octave <= 8; octave++)
        {
            int n = audio.Length;
            audio.CopyTo(signal.AsSpan(128));
            for (int i = 0; i < 128; i++)
            {
                signal[127 - i] = audio[i + 1];
                signal[128 + n + i] = audio[n - i - 2];
            }
            int start = Bins - 36 * (octave + 1);
            for (int t = 0; t < Frames; t++)
            {
                int input = t * (Hop >> octave);
                for (int k = Math.Max(0, -start); k < 36; k++)
                {
                    int bin = start + k;
                    float re = Dot(signal, input, real, k * 256, 256);
                    float im = Dot(signal, input, imag, k * 256, 256);
                    float mag = magnitudes[bin];
                    float db = MathF.Log((re * re + im * im) * mag * mag + 1e-10f);
                    cqt[t * Bins + bin] = db;
                    min = MathF.Min(min, db);
                    max = MathF.Max(max, db);
                }
            }
            if (octave == 8)
                break;
            Array.Clear(signal, 0, 128);
            Array.Clear(signal, 128 + n, 128);
            for (int i = 0; i < n / 2; i++)
                down[i] = Dot(signal, 1 + i * 2, filter, 0, 256);
            audio = down.AsSpan(0, n / 2);
        }
        float scale = max > min ? 2.480741f / (max - min) : 0;
        for (int t = 0, dest = 0; t < Frames; t++)
        for (int f = 0; f < HarmonicBins; f++)
            foreach (int offset in Offsets)
            {
                int bin = f + offset;
                harmonics[dest++] = (uint)bin < Bins ? (cqt[t * Bins + bin] - min) * scale - .8769183f : 0;
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Dot(float[] x, int start, float[] y, int kernel, int size)
    {
        var sum = Vector<float>.Zero;
        int i = 0;
        for (; i <= size - Vector<float>.Count; i += Vector<float>.Count)
            sum = Vector.MultiplyAddEstimate(
                new Vector<float>(x, start + i),
                new Vector<float>(y, kernel + i),
                sum
            );
        float value = Vector.Sum(sum);
        for (; i < size; i++)
            value += x[start + i] * y[kernel + i];
        return value;
    }

    // NHWC, zero-padded. Hidden layers compute 8 channels in one SIMD
    // accumulator, final layers reduce across the width of each kernel row.
    sealed class Convolution
    {
        readonly int width,
            height,
            step,
            inputs,
            outputs,
            stride,
            rowLength,
            paddedStride,
            pad;
        readonly float[] weights,
            bias,
            padded;
        internal readonly float[] Output;

        internal Convolution(
            Stream stream,
            int inputChannels,
            int outputChannels,
            int h,
            int w,
            int stepX,
            int padding,
            int outputWidth
        )
        {
            inputs = inputChannels;
            outputs = outputChannels;
            height = h;
            step = stepX;
            pad = padding * inputs;
            width = outputWidth;
            stride = width * step * inputs;
            rowLength = inputs * w;
            paddedStride = stride + pad * 2;
            weights = Read(stream, height * rowLength * outputs);
            bias = Read(stream, outputs);
            padded = new float[paddedStride * (Frames + height - 1)];
            Output = new float[Frames * width * outputs];
        }

        public void Run(float[] data)
        {
            for (int t = 0; t < Frames; t++)
                data.AsSpan(t * stride, stride).CopyTo(padded.AsSpan((t + height / 2) * paddedStride + pad));
            if (outputs == 1)
                Reduce();
            else
                Expand();
        }

        void Reduce()
        {
            int dst = 0;
            for (int t = 0; t < Frames; t++)
            for (int f = 0; f < width; f++)
            {
                int src = t * paddedStride + f * step * inputs;
                float s = bias[0];
                for (int row = 0; row < height; row++)
                    s += Dot(padded, src + row * paddedStride, weights, row * rowLength, rowLength);
                Output[dst++] = 1f / (1f + MathF.Exp(-s));
            }
        }

        void Expand()
        {
            // Four neighbouring output positions reuse each filter load.
            ref float w = ref MemoryMarshal.GetArrayDataReference(weights);
            ref float x = ref MemoryMarshal.GetArrayDataReference(padded);
            ref float d = ref MemoryMarshal.GetArrayDataReference(Output);
            int dx = inputs * step;
            for (int t = 0; t < Frames; t++)
            for (int f = 0; f < width; f += 4)
            for (int ch = 0; ch < outputs; ch += 8)
            {
                var a = Vector256.LoadUnsafe(ref bias[ch]);
                var b = a;
                var c = a;
                var e = a;
                int kernel = ch;
                for (int row = 0; row < height; row++)
                {
                    int src = (t + row) * paddedStride + f * dx;
                    for (int i = src; i < src + rowLength; i++, kernel += outputs)
                    {
                        var filter = Vector256.LoadUnsafe(ref w, (nuint)kernel);
                        a = Vector256.MultiplyAddEstimate(filter, Vector256.Create(Unsafe.Add(ref x, i)), a);
                        b = Vector256.MultiplyAddEstimate(filter, Vector256.Create(Unsafe.Add(ref x, i + dx)), b);
                        c = Vector256.MultiplyAddEstimate(
                            filter,
                            Vector256.Create(Unsafe.Add(ref x, i + dx * 2)),
                            c
                        );
                        e = Vector256.MultiplyAddEstimate(
                            filter,
                            Vector256.Create(Unsafe.Add(ref x, i + dx * 3)),
                            e
                        );
                    }
                }
                int dst = (t * width + f) * outputs + ch;
                Vector256.Max(a, Vector256<float>.Zero).StoreUnsafe(ref d, (nuint)dst);
                Vector256.Max(b, Vector256<float>.Zero).StoreUnsafe(ref d, (nuint)(dst + outputs));
                Vector256.Max(c, Vector256<float>.Zero).StoreUnsafe(ref d, (nuint)(dst + outputs * 2));
                Vector256.Max(e, Vector256<float>.Zero).StoreUnsafe(ref d, (nuint)(dst + outputs * 3));
            }
        }
    }
}
