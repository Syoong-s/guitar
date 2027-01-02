using Microsoft.ML.OnnxRuntime;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace FretStudio.Services;

// A session lives only during one separation. The practice player loads
// no inference runtime. Quick imports skip the large separator.
internal sealed class GuitarSeparator : IDisposable
{
    static readonly string[] Inputs = ["mix", "spectrum"],
        Outputs = ["wave", "bands"];

    // A canceled DirectML initialization may still be unwinding when the
    // next import starts. Never let two native sessions compete for memory.
    static readonly SemaphoreSlim ImportSlot = new(1, 1);
    readonly InferenceSession session;
    bool direct;

    internal GuitarSeparator(InferenceDevice device) => session = device.Open("GuitarSeparation");

    internal void Separate(HybridBlock block, CancellationToken cancel)
    {
        if (direct)
        {
            Array.Clear(block.Wave);
            return;
        }
        block.Encode(cancel);
        using var mix = OrtValue.CreateTensorValueFromMemory<float>(block.Mix, [1, 2, HybridBlock.Length]);
        using var spectrum = OrtValue.CreateTensorValueFromMemory<float>(
            block.Spectrum,
            [1, 4, HybridBlock.Bins, HybridBlock.Frames]
        );
        using var wave = OrtValue.CreateTensorValueFromMemory<float>(
            block.Wave,
            [1, HybridBlock.Stems, 2, HybridBlock.Length]
        );
        using var bands = OrtValue.CreateTensorValueFromMemory<float>(
            block.Bands,
            [1, HybridBlock.Stems, 4, HybridBlock.Bins, HybridBlock.Frames]
        );
        using var options = new RunOptions();
        using var stop = cancel.Register(() => options.Terminate = true);
        cancel.ThrowIfCancellationRequested();
        try
        {
            session.Run(options, Inputs, [mix, spectrum], Outputs, [wave, bands]);
            block.Decode(cancel);
            if (!block.Consistent())
            {
                // A centered DI with a sustained bend can defeat separation.
                // Keep the original take and run the pitch networks on the
                // same GPU. Do not open a second inference provider.
                if (block.Centered())
                {
                    direct = true;
                    Array.Clear(block.Wave);
                    return;
                }
                throw new InvalidDataException("分离后的音频无法还原原始混音，请改用快速识谱。");
            }
        }
        catch (OnnxRuntimeException) when (cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancel);
        }
    }

    public void Dispose() => session.Dispose();

    internal sealed class Stage(IProgress<int>? progress, int start, int end, int minimum = 0, int maximum = 100)
        : IProgress<int>
    {
        int last = -1;

        public void Report(int value)
        {
            int next =
                start + (end - start) * (Math.Clamp(value, minimum, maximum) - minimum) / (maximum - minimum);
            if (next > last)
                progress?.Report(last = next);
        }
    }

    internal static AnalysisResult Quick(
        Func<float[], int, int, int> read,
        double seconds,
        bool stereo,
        IProgress<int>? progress,
        CancellationToken cancel,
        PitchView view = PitchView.Original
    )
    {
        ImportSlot.Wait(cancel);
        try
        {
            var device = InferenceDevice.Select();
            var decode = new Stage(progress, 0, 15);
            var audio =
                view != PitchView.Original
                    ? GuitarStems.ReadChannel(view, read, seconds, decode, cancel)
                    : GuitarStems.ReadMono(read, seconds, decode, cancel);
            var consensus = PickupNetwork.Direct(
                device,
                audio,
                new Stage(progress, 15, 78),
                cancel,
                checkAttacks: true
            );
            var quiet = consensus.Background(audio, cancel);
            try
            {
                var result = consensus.Decode(audio, stereo, true, [], [], cancel, exclusions: quiet);
                progress?.Report(100);
                return result with { GpuName = device.Name };
            }
            catch (InvalidDataException) when (!quiet.CoversRecording)
            {
                // No trusted attack. Re-check with the independent GPU pitch
                // model using the same audio, including weak solo pickups.
                cancel.ThrowIfCancellationRequested();
                int position = 0;
                int Read(float[] output, int offset, int count)
                {
                    int n = audio.Read(PitchView.Original, position, output.AsSpan(offset, count));
                    position += n;
                    return n;
                }
                using var pitch = new GpuPitch(device);
                var (notes, count) = Transcriber.Detect(
                    Read,
                    audio.Preview.Seconds,
                    new Stage(progress, 78, 100).Report,
                    cancel,
                    false,
                    pitch
                );
                quiet.Filter(notes);
                if (notes.Count == 0)
                    throw new InvalidDataException("未检测到清晰音高。请检查音量或换用吉他独奏片段。");
                progress?.Report(100);
                return new AnalysisResult(
                    notes,
                    Transcriber.EstimateTempo(notes),
                    count / (double)Transcriber.SampleRate
                )
                {
                    Stereo = stereo,
                    PitchOnly = true,
                    GpuName = device.Name,
                };
            }
        }
        catch (Exception e) when (RuntimeFailure(e))
        {
            cancel.ThrowIfCancellationRequested();
            throw GpuError(e);
        }
        finally
        {
            ImportSlot.Release();
        }
    }

    static InferenceUnavailable GpuError(Exception e) =>
        new(
            "无法在显卡上运行识谱模型，已停止。请检查 DirectX 12 显卡驱动、可用显存和 Visual C++ v14 运行库。不会自动切换到 CPU。",
            e
        );

    static bool RuntimeFailure(Exception e) =>
        e
            is OnnxRuntimeException
                or TypeInitializationException
                or DllNotFoundException
                or BadImageFormatException
                or NotSupportedException
                or EntryPointNotFoundException;

    static AnalysisResult Transcribe(
        GuitarStems audio,
        bool stereo,
        InferenceDevice device,
        bool professional,
        bool fallback,
        IProgress<int>? progress,
        CancellationToken cancel
    )
    {
        List<Detection> guide,
            rescued;
        int middle = professional ? 64 : 72;
        bool solo = fallback || audio.LikelySolo || audio.DryInstrument;
        using (var pitch = new GpuPitch(device))
        {
            if (solo)
            {
                // Reuse the original samples from separation. A silent guide
                // is allowed here: bends can defeat the generic pitch model.
                int position = 0;
                int Read(float[] samples, int offset, int count)
                {
                    int n = audio.Read(PitchView.Original, position, samples.AsSpan(offset, count));
                    position += n;
                    return n;
                }
                guide = Transcriber
                    .Detect(
                        Read,
                        audio.Preview.Seconds,
                        new Stage(progress, 55, middle).Report,
                        cancel,
                        false,
                        pitch
                    )
                    .Events;
                rescued = [];
            }
            else
            {
                var views = Ensemble.Detect(audio, stereo, new Stage(progress, 55, middle, 55, 95), cancel, pitch);
                (guide, rescued) = NoteFusion.Merge(audio, views, cancel, allowUnconfirmed: audio.HasGuitarSignal);
            }
        }
        progress?.Report(middle);
        cancel.ThrowIfCancellationRequested();
        var consensus = PickupNetwork.Analyze(
            device,
            audio,
            stereo,
            solo,
            professional,
            new Stage(progress, middle, professional ? 83 : 96),
            cancel
        );
        if (professional && !solo)
            consensus.RecoverInstrument(audio, cancel);
        audio.Keys.Clear();
        // Professional mode already ran both networks on the mix. Only
        // request that second view in standard mode after finding an
        // actual background run in the separated recording.
        NonGuitarRegions? exclusions = null;
        if (!professional && !solo)
        {
            exclusions = consensus.Background(audio, cancel);
            if (!exclusions.Empty)
                exclusions = consensus.Background(audio, cancel, PickupNetwork.Direct(device, audio, null, cancel));
        }
        var parts = professional
            ? PickupNetwork.AnalyzeParts(
                device,
                audio,
                consensus,
                solo,
                new Stage(progress, 83, 92),
                cancel,
                new Stage(progress, 94, 99)
            )
            : null;
        var result = consensus.Decode(
            audio,
            stereo,
            device.Accelerated,
            guide,
            rescued,
            cancel,
            parts,
            professional ? progress : null,
            exclusions
        );
        progress?.Report(100);
        result = result with { GpuName = device.Accelerated ? device.Name : null };
        return fallback ? result with { Separation = result.Separation! with { UsedOriginal = true } } : result;
    }

    internal static AnalysisResult Listen(
        string path,
        IProgress<int>? progress,
        CancellationToken cancel,
        bool preferGpu = true,
        bool professional = false
    )
    {
        ImportSlot.Wait(cancel);
        try
        {
            cancel.ThrowIfCancellationRequested();
            using var file = AudioFiles.Open(path);
            var source = file.ToSampleProvider();
            bool stereo = source.WaveFormat.Channels == 2;
            if (source.WaveFormat.Channels == 1)
                source = new MonoToStereoSampleProvider(source);
            else if (!stereo)
                throw new InvalidDataException("请使用单声道或立体声音频。");
            double seconds = file.TotalTime.TotalSeconds;
            if (seconds > Transcriber.MaxSeconds + .25)
                throw new InvalidDataException("单次支持 20 分钟以内的音频，请分段导入。");
            if (source.WaveFormat.SampleRate != HybridBlock.Rate)
                source = new WdlResamplingSampleProvider(source, HybridBlock.Rate);
            cancel.ThrowIfCancellationRequested();
            GuitarStems audio;
            var device = preferGpu ? InferenceDevice.Select() : InferenceDevice.Reference;
            bool fallback;
            using (var model = new GuitarSeparator(device))
            {
                audio = GuitarStems.Extract(source.Read, seconds, model.Separate, progress, cancel, professional);
                fallback = model.direct;
                if (fallback)
                    audio.DrumFlux.Clear();
            }
            return Transcribe(audio, stereo, device, professional, fallback, progress, cancel);
        }
        catch (Exception e) when (RuntimeFailure(e))
        {
            cancel.ThrowIfCancellationRequested();
            if (!preferGpu)
                throw new IOException("无法运行参考模型。", e);
            throw GpuError(e);
        }
        catch (Exception e)
            when (e
                    is System.Runtime.InteropServices.COMException
                        or FormatException
                        or ArgumentException
                        or InvalidOperationException
            )
        {
            throw new IOException("无法解码音频，请尝试使用 WAV 或 FLAC 文件。", e);
        }
        finally
        {
            ImportSlot.Release();
        }
    }
}
