using Microsoft.ML.OnnxRuntime;

namespace FretStudio.Services;

// Static-shape CQT, contour, pitch and onset heads. Keep the same windows,
// padding and overlap as the portable decoder in the core library.
internal sealed class GpuPitch : IPitchWindow, IDisposable
{
    static readonly string[] Inputs = ["audio"],
        Outputs = ["notes", "onsets"];
    readonly InferenceSession session;
    readonly RunOptions options;
    readonly float[] samples = new float[PitchNetwork.Samples];
    readonly float[] notes = new float[PitchNetwork.Frames * PitchNetwork.Pitches];
    readonly float[] onsets = new float[PitchNetwork.Frames * PitchNetwork.Pitches];
    readonly OrtValue[] input,
        output;

    internal GpuPitch(InferenceDevice device)
    {
        session = device.Open("BasicPitch");
        options = new();
        input = [OrtValue.CreateTensorValueFromMemory<float>(samples, [1, 1, 1, PitchNetwork.Samples])];
        output =
        [
            OrtValue.CreateTensorValueFromMemory<float>(notes, [1, 1, PitchNetwork.Frames, PitchNetwork.Pitches]),
            OrtValue.CreateTensorValueFromMemory<float>(onsets, [1, 1, PitchNetwork.Frames, PitchNetwork.Pitches]),
        ];
    }

    public ReadOnlySpan<float> Notes => notes;
    public ReadOnlySpan<float> Onsets => onsets;

    public void Predict(ReadOnlySpan<float> audio, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (audio.Length != samples.Length)
            throw new ArgumentException("音频窗口长度不正确。");
        audio.CopyTo(samples);
        session.Run(options, Inputs, input, Outputs, output);
        cancel.ThrowIfCancellationRequested();
        for (int i = 0; i < notes.Length; i++)
            if (!(notes[i] >= 0 && notes[i] <= 1 && onsets[i] >= 0 && onsets[i] <= 1))
                throw new InvalidDataException("显卡返回了无效的音高数据。请检查显卡驱动。");
    }

    public void Dispose()
    {
        foreach (var value in output)
            value.Dispose();
        foreach (var value in input)
            value.Dispose();
        options.Dispose();
        session.Dispose();
    }
}
