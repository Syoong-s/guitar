using Microsoft.ML.OnnxRuntime;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace FretStudio.Services;

// A session lives only during one separation. The practice player loads
// no inference runtime. Quick imports use only the small CPU models.
internal sealed class GuitarSeparator : IDisposable
{
    static readonly string[] Inputs = ["mix", "spectrum"],
        Outputs = ["wave", "bands"];

    // A canceled DirectML initialization may still be unwinding when the
    // next import starts. Never let two native sessions compete for memory.
    static readonly SemaphoreSlim ImportSlot = new(1, 1);
    InferenceSession? session;
    internal bool Accelerated { get; private set; }
    bool direct;

    // When a GPU retry is unwinding, its allocations can still overlap the
    // CPU session. The unchanged graph uses smaller CPU temporaries than
    // the optimized one. Prefer that path on smaller machines as well.
    internal static bool CompactMemory =>
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes is > 0 and <= 12L * 1024 * 1024 * 1024;

    static InferenceSession Open(bool gpu, bool retry = false)
    {
        using var runtime = WindowsRuntime.Resolve();
        WindowsRuntime.InitializeInference();
        using SessionOptions options = new()
        {
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8),
            InterOpNumThreads = 1,
            EnableMemoryPattern = false,
            GraphOptimizationLevel =
                !gpu && (retry || CompactMemory)
                    ? GraphOptimizationLevel.ORT_DISABLE_ALL
                    : GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        if (gpu)
        {
            // Fusing the DConv gates on some DirectML drivers produces
            // plausible-looking but numerically invalid finite samples.
            options.AddSessionConfigEntry("ep.dml.disable_graph_fusion", "1");
            options.AppendExecutionProvider_DML(0);
        }
        using var resource = typeof(GuitarSeparator).Assembly.GetManifestResourceStream("GuitarSeparation")!;
        byte[] bytes = GC.AllocateUninitializedArray<byte>(checked((int)resource.Length));
        resource.ReadExactly(bytes);
        return new InferenceSession(bytes, options);
    }

    internal GuitarSeparator(bool preferGpu = true)
    {
        if (preferGpu)
        {
            try
            {
                session = Open(true);
                Accelerated = true;
                return;
            }
            catch (Exception ex) when (CanRetry(ex)) { }
        }
        session = Open(false, preferGpu);
    }

    static bool CanRetry(Exception ex) =>
        ex
            is OnnxRuntimeException
                or DllNotFoundException
                or EntryPointNotFoundException
                or NotSupportedException
                or InvalidDataException;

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
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                session!.Run(options, Inputs, [mix, spectrum], Outputs, [wave, bands]);
                block.Decode(cancel);
                if (!block.Consistent())
                {
                    // A centered DI with a sustained bend can be attenuated
                    // by the separator even on the reference CPU provider.
                    // Never reuse bad stems. Keep the entire original take.
                    if (!Accelerated && block.Centered())
                    {
                        direct = true;
                        Array.Clear(block.Wave);
                        return;
                    }
                    throw new InvalidDataException("分离后的音频无法还原原始混音，请改用快速识谱。");
                }
                return;
            }
            catch (OnnxRuntimeException) when (cancel.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancel);
            }
            catch (Exception ex) when (Accelerated && CanRetry(ex))
            {
                // Reuse the untouched input. Never skip the failed block.
                Dispose();
                cancel.ThrowIfCancellationRequested();
                Accelerated = false;
                session = Open(false, true);
            }
        }
    }

    public void Dispose()
    {
        session?.Dispose();
        session = null;
    }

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
        CancellationToken cancel
    )
    {
        ImportSlot.Wait(cancel);
        try
        {
            var audio = GuitarStems.ReadMono(read, seconds, new Stage(progress, 0, 15), cancel);
            try
            {
                var consensus = PickupNetwork.Direct(audio, new Stage(progress, 15, 78), cancel);
                var result = consensus.Decode(audio, stereo, false, [], [], cancel);
                progress?.Report(100);
                return result;
            }
            catch (Exception ex) when (RuntimeFailure(ex) || ex is InvalidDataException)
            {
                // Keep an independent, fully managed path for systems
                // without the native libraries and for non-guitar sources.
                cancel.ThrowIfCancellationRequested();
                int position = 0;
                int Read(float[] output, int offset, int count)
                {
                    int n = audio.Read(PitchView.Original, position, output.AsSpan(offset, count));
                    position += n;
                    return n;
                }
                return Transcriber.Listen(Read, audio.Preview.Seconds, new Stage(progress, 78, 100), cancel) with
                {
                    Stereo = stereo,
                    PitchOnly = true,
                };
            }
        }
        finally
        {
            ImportSlot.Release();
        }
    }

    static bool RuntimeFailure(Exception e) =>
        e
            is OnnxRuntimeException
                or TypeInitializationException
                or DllNotFoundException
                or BadImageFormatException
                or EntryPointNotFoundException;

    static AnalysisResult Transcribe(
        GuitarStems audio,
        bool stereo,
        bool accelerated,
        bool professional,
        bool fallback,
        IProgress<int>? progress,
        CancellationToken cancel
    )
    {
        List<Detection> guide,
            rescued;
        int middle = professional ? 64 : 72;
        bool solo = fallback || audio.LikelySolo || professional && audio.DryInstrument;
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
                .Detect(Read, audio.Preview.Seconds, new Stage(progress, 55, middle).Report, cancel, false)
                .Events;
            rescued = [];
        }
        else
        {
            var views = Ensemble.Detect(audio, stereo, new Stage(progress, 55, middle, 55, 95), cancel);
            (guide, rescued) = NoteFusion.Merge(audio, views, cancel, allowUnconfirmed: audio.HasGuitarSignal);
        }
        progress?.Report(middle);
        cancel.ThrowIfCancellationRequested();
        var consensus = PickupNetwork.Analyze(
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
        var parts = professional
            ? PickupNetwork.AnalyzeParts(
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
            accelerated,
            guide,
            rescued,
            cancel,
            parts,
            professional ? progress : null
        );
        progress?.Report(100);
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
            bool accelerated,
                fallback;
            using (var model = new GuitarSeparator(preferGpu))
            {
                audio = GuitarStems.Extract(source.Read, seconds, model.Separate, progress, cancel, professional);
                accelerated = model.Accelerated;
                fallback = model.direct;
                if (fallback)
                    audio.DrumFlux.Clear();
            }
            return Transcribe(audio, stereo, accelerated, professional, fallback, progress, cancel);
        }
        catch (Exception e) when (RuntimeFailure(e))
        {
            throw new IOException(
                "无法加载分离模型。请使用完整客户端并检查 Visual C++ v14 运行库，或改用快速识谱。",
                e
            );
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
