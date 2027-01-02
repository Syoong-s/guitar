using FretStudio.Analysis;
using FretStudio.Services;

// Standalone diagnostic. Does not start WPF, open audio devices, touch
// the user's library, or need a reference inference on the CPU.
internal static class GpuInferenceTest
{
    internal static void Verify()
    {
        static void Assert(bool ok, string message)
        {
            if (!ok)
                throw new InvalidDataException(message);
        }
        var fast = new InferenceDevice(2, "discrete", 8UL << 30);
        var display = new InferenceDevice(0, "integrated", 512UL << 20);
        Assert(InferenceDevice.Choose([display, fast, fast with { Index = 3 }]) == fast, "DXGI order");
        try
        {
            InferenceDevice.Choose([InferenceDevice.Reference]);
            throw new InvalidOperationException("Missing hardware must not select a CPU session.");
        }
        catch (InferenceUnavailable) { }
        var device = InferenceDevice.Select();
        Assert(device.Accelerated, "DirectML required");
        Console.WriteLine("DirectML · " + device.Name);
        // The portable reference test uses these same independent values
        // measured on the original Spotify graph, including an octave.
        var samples = new float[PitchNetwork.Samples];
        for (int i = 0; i < samples.Length; i++)
        {
            double t = (double)i / PitchNetwork.Rate;
            double Tone(double hz, double at) => t > at && t < at + .45 ? .1 * Math.Sin(Math.Tau * hz * t) : 0;
            samples[i] = (float)(Tone(110, .2) + Tone(220, .2) + Tone(330, .7) + Tone(440, 1.3));
        }
        using var model = new GpuPitch(device);
        for (int i = 0; i < 2; i++)
        {
            model.Predict(samples, default);
            float onset = model.Onsets[1432],
                note = model.Notes[2664];
            Console.WriteLine($"onset={onset:F6}, note={note:F6}");
            Assert(Math.Abs(onset - .736968) < .005, "GPU pitch onset");
            Assert(Math.Abs(note - .7417747) < .005, "GPU pitch sustain");
            Assert(Math.Abs(model.Notes.ToArray().Max() - .7417747) < .005, "GPU pitch maximum");
            model.Predict(new float[PitchNetwork.Samples], default);
        }
        try
        {
            model.Predict(samples, new(true));
            throw new InvalidOperationException("GPU prediction was not canceled.");
        }
        catch (OperationCanceledException) { }
    }
}
