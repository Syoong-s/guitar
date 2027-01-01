using Microsoft.ML.OnnxRuntime;
using static FretStudio.Analysis.PickupFeatures;

namespace FretStudio.Services;

internal enum PickupModel
{
    Attack,
    Context,
    Technique,
    Parts,
    Stage,
    Tracking,
    Recovery,
    Confidence,
}

// Small CPU network. The large separator is already disposed before this
// session is opened. Reuse all scratch tensors across views and windows.
internal sealed class PickupNetwork : IDisposable
{
    static readonly string[] Inputs = ["spectrum"],
        Outputs = ["logits"],
        PartOutputs = ["logits", "mask"];
    readonly InferenceSession session;

    internal PickupNetwork(PickupModel model, bool compact = false)
    {
        using var runtime = WindowsRuntime.Resolve();
        WindowsRuntime.InitializeInference();
        using SessionOptions options = new()
        {
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableCpuMemArena = !compact,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        var name = model switch
        {
            PickupModel.Attack => "GuitarPickup",
            PickupModel.Context => "GuitarContext",
            PickupModel.Technique => "GuitarTechnique",
            PickupModel.Parts => "GuitarParts",
            PickupModel.Stage => "GuitarStage",
            PickupModel.Tracking => "GuitarTracking",
            PickupModel.Recovery => "GuitarRecovery",
            PickupModel.Confidence => "GuitarConfidence",
            _ => throw new ArgumentOutOfRangeException(nameof(model)),
        };
        using var resource = typeof(PickupNetwork).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException("缺少本地识谱模型。");
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)resource.Length));
        resource.ReadExactly(bytes);
        session = new InferenceSession(bytes, options);
    }

    public void Dispose() => session.Dispose();

    internal readonly Dictionary<PitchView, PluckMap> Maps = [];

    // Without stem separation the context head is a better primary
    // detector. The technique pass supplies both a vote and pitch movement.
    internal static PluckConsensus Direct(GuitarStems audio, IProgress<int>? progress, CancellationToken cancel)
    {
        using var context = new PickupNetwork(PickupModel.Context, true);
        using var technique = new PickupNetwork(PickupModel.Technique, true);
        int workers = Math.Clamp(Environment.ProcessorCount / 2, 1, GuitarSeparator.CompactMemory ? 2 : 4);
        Run(audio, [(PitchView.Original, [context, technique])], workers, progress, cancel);
        return new PluckConsensus(context.Maps, technique.Maps, true, technique.Maps);
    }

    internal static PluckConsensus Analyze(
        GuitarStems audio,
        bool stereo,
        bool solo,
        bool professional,
        IProgress<int>? progress,
        CancellationToken cancel
    )
    {
        using var attack = new PickupNetwork(PickupModel.Attack);
        using var technique = new PickupNetwork(PickupModel.Technique);
        using var context = professional ? new PickupNetwork(PickupModel.Context) : null;
        List<(PitchView Source, PickupNetwork[] Models)> jobs = [];
        if (context == null)
            jobs.Add((solo ? PitchView.Original : PitchView.Combined, [attack, technique]));
        else if (solo)
            jobs.Add((PitchView.Original, [attack, context, technique]));
        else
        {
            jobs.Add((PitchView.Combined, [attack, context, technique]));
            jobs.Add((PitchView.Instruments, [attack, context, technique]));
            jobs.Add((PitchView.Original, [context, technique]));
            jobs.Add((PitchView.Center, [technique]));
            if (stereo && audio.HasInstrumentWidth)
                jobs.Add((PitchView.Side, [attack]));
        }
        int workers = Math.Clamp(Environment.ProcessorCount / 2, 1, GuitarSeparator.CompactMemory ? 3 : 6);
        Run(audio, jobs, workers, progress, cancel);
        return new PluckConsensus(attack.Maps, context?.Maps, solo, technique.Maps);
    }

    static void ConfirmParts(
        PartEvidence parts,
        PluckConsensus consensus,
        int workers,
        IProgress<int>? progress,
        CancellationToken cancel
    )
    {
        using var model = new PickupNetwork(PickupModel.Confidence, GuitarSeparator.CompactMemory);
        int blocks = (parts.Stage.Frames + Valid - 1) / Valid;
        int next = -1,
            done = 0;
        void Analyze(int _)
        {
            var tensor = new float[PartSupport.Inputs * PartSupport.Plane];
            var logits = new float[PartSupport.Outputs * PartSupport.Plane];
            using var input = OrtValue.CreateTensorValueFromMemory<float>(
                tensor,
                [1, PartSupport.Inputs, Frames, PluckMap.Pitches]
            );
            using var output = OrtValue.CreateTensorValueFromMemory<float>(
                logits,
                [1, PartSupport.Outputs, Frames, PluckMap.Pitches]
            );
            using var options = new RunOptions();
            OrtValue[] x = [input],
                y = [output];
            string[] names = ["evidence"];
            while (true)
            {
                int i = Interlocked.Increment(ref next);
                if (i >= blocks)
                    break;
                cancel.ThrowIfCancellationRequested();
                int first = i * Valid;
                PartSupport.Gather(parts, consensus, first, tensor);
                model.session.Run(options, names, x, Outputs, y);
                parts.Support!.Append(first, logits);
                lock (parts)
                {
                    if ((++done & 7) == 0 || done == blocks)
                        progress?.Report(90 + 10 * done / blocks);
                }
            }
        }
        Parallel.For(
            0,
            Math.Min(workers, blocks),
            new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = workers },
            Analyze
        );
    }

    // Run one 4-channel observation of the isolated instrument, then reuse
    // that spectrum in a second network. The ten channels are two stereo
    // views (including and excluding effects), plus the original mono mix.
    internal static PartEvidence AnalyzeParts(
        GuitarStems audio,
        PluckConsensus consensus,
        bool solo,
        IProgress<int>? progress,
        CancellationToken cancel,
        IProgress<int>? review = null
    )
    {
        cancel.ThrowIfCancellationRequested();
        using var model = new PickupNetwork(PickupModel.Parts);
        using var stage = solo ? null : new PickupNetwork(PickupModel.Stage);
        using var recovery = solo ? null : new PickupNetwork(PickupModel.Recovery, GuitarSeparator.CompactMemory);
        int total = (audio.Preview.Samples + 440) / 441;
        var parts = new PartEvidence(new PartMap(total, true), solo ? null : new PartMap(total, true))
        {
            Pan = !solo && audio.HasInstrumentWidth ? new PartPan(total) : null,
            Recovery = solo ? null : new PluckMap(total),
            Support = solo ? null : new PartSupport(total),
        };
        int blocks = (total + Valid - 1) / Valid;
        int workers = Math.Clamp(Environment.ProcessorCount / 2, 1, GuitarSeparator.CompactMemory ? 2 : 5);
        int next = -1,
            done = 0;
        void Analyze(int id)
        {
            var features = new PickupFeatures();
            const int channel = Bins * Frames;
            var inputBuffer = new float[(solo ? 4 : StageChannels) * channel];
            var isolated = inputBuffer.AsMemory(solo ? 0 : 4 * channel, 4 * channel);
            var logits = new float[PartMap.Heads * Frames * PluckMap.Pitches];
            var mask = new float[Frames * Bins];
            using var x = OrtValue.CreateTensorValueFromMemory<float>(
                OrtMemoryInfo.DefaultInstance,
                isolated,
                [1, 4, Frames, Bins]
            );
            using var full = solo
                ? null
                : OrtValue.CreateTensorValueFromMemory<float>(inputBuffer, [1, StageChannels, Frames, Bins]);
            using var y = OrtValue.CreateTensorValueFromMemory<float>(
                logits,
                [1, PartMap.Heads, Frames, PluckMap.Pitches]
            );
            using var z = OrtValue.CreateTensorValueFromMemory<float>(mask, [1, Frames, Bins]);
            // Reuse the stage buffers after the pan and mask have been
            // committed. Only the quantized note evidence survives a block.
            using var views = solo
                ? null
                : OrtValue.CreateTensorValueFromMemory<float>(
                    OrtMemoryInfo.DefaultInstance,
                    inputBuffer.AsMemory(0, RecoveryChannels * channel),
                    [1, RecoveryChannels, Frames, Bins]
                );
            using var picks = solo
                ? null
                : OrtValue.CreateTensorValueFromMemory<float>(
                    OrtMemoryInfo.DefaultInstance,
                    logits.AsMemory(0, PluckMap.Heads * Frames * PluckMap.Pitches),
                    [1, PluckMap.Heads, Frames, PluckMap.Pitches]
                );
            using var options = new RunOptions();
            OrtValue[] input = [x],
                output = [y, z];
            OrtValue[] combined = full == null ? [] : [full];
            OrtValue[] separated = views == null ? [] : [views],
                recovered = picks == null ? [] : [picks];
            while (true)
            {
                int i = Interlocked.Increment(ref next);
                if (i >= blocks)
                    break;
                cancel.ThrowIfCancellationRequested();
                int start = i * Valid;
                var left = solo ? PitchView.Original : PitchView.Left;
                var right = solo ? PitchView.Original : PitchView.Right;
                if (features.PrepareStereo(audio, left, right, start, isolated.Span, cancel))
                {
                    model.session.Run(options, Inputs, input, PartOutputs, output);
                    (solo ? parts.Stage : parts.Isolated!).Append(start, logits, mask);
                }
                else
                {
                    // Zero magnitude maps to -1, zero pan maps to 0. Do
                    // not leave the previous block in the reused tensor.
                    isolated.Span[..(2 * channel)].Fill(-1);
                    isolated.Span[(2 * channel)..].Clear();
                }
                if (stage != null && features.PrepareStage(audio, start, inputBuffer, cancel))
                {
                    stage.session.Run(options, Inputs, combined, PartOutputs, output);
                    parts.Stage.Append(start, logits, mask);
                    parts.Pan?.Append(start, parts.Stage, inputBuffer);
                }
                // Even a completely masked block can contain a weak
                // guitar in the effects bus or in the original mixture.
                if (recovery != null && features.PrepareRecovery(audio, start, inputBuffer, cancel))
                {
                    recovery.session.Run(options, Inputs, separated, Outputs, recovered);
                    parts.Recovery!.Append(start, logits);
                }
                lock (parts)
                {
                    int prior = 100 * done / blocks;
                    if (100 * ++done / blocks > prior)
                        progress?.Report((solo ? 100 : 90) * done / blocks);
                }
            }
        }
        try
        {
            Parallel.For(
                0,
                Math.Min(workers, blocks),
                new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = workers },
                Analyze
            );
            if (parts.Support != null)
                ConfirmParts(parts, consensus, workers, progress, cancel);
        }
        catch (AggregateException ex)
        {
            cancel.ThrowIfCancellationRequested();
            throw new InvalidDataException("吉他声部分析失败。请尝试标准识谱。", ex);
        }
        bool checkingPair = false;
        IProgress<int>? Review(GuitarPart part)
        {
            if (review == null)
                return null;
            if (!checkingPair)
                return review;
            return part switch
            {
                GuitarPart.Lead => new GuitarSeparator.Stage(review, 40, 60),
                GuitarPart.Rhythm => new GuitarSeparator.Stage(review, 60, 80),
                _ => new GuitarSeparator.Stage(review, 80, 100),
            };
        }
        return parts with
        {
            Track = (clip, part, token) => TrackNotes(clip, audio, workers, Review(part), token),
            Check = (lead, rhythm, token) =>
            {
                checkingPair = true;
                using var check = new PickupNetwork(PickupModel.Technique);
                Run(
                    audio,
                    [(PitchView.Left, [check]), (PitchView.Right, [check])],
                    workers,
                    new GuitarSeparator.Stage(review, 0, 40),
                    token,
                    [lead, rhythm]
                );
                return new VoiceChecks(check.Maps[PitchView.Left], check.Maps[PitchView.Right]);
            },
        };
    }

    // Re-check the actual review recording, including its soft notes and
    // moving pitches. Retain one compact map at a time for long recordings.
    static PitchField TrackNotes(
        GuitarPreview clip,
        GuitarStems audio,
        int workers,
        IProgress<int>? progress,
        CancellationToken token
    )
    {
        var field = new PitchField((clip.Samples + 440) / 441);
        using var tracker = new PickupNetwork(PickupModel.Tracking);
        Run(audio, [(PitchView.Center, [tracker])], workers, progress, token, [clip], field);
        return field;
    }

    // Parallelize independent windows, never individual operators. Process
    // all heads on a source window before reusing its spectrum. Workers own
    // their scratch tensors and write disjoint intervals of the byte maps.
    internal static void Run(
        GuitarStems audio,
        List<(PitchView Source, PickupNetwork[] Models)> jobs,
        int workers,
        IProgress<int>? progress,
        CancellationToken cancel,
        GuitarPreview[]? parts = null,
        PitchField? field = null
    )
    {
        int total = (audio.Preview.Samples + 440) / 441;
        int blocks = (total + Valid - 1) / Valid;
        int heads = field == null ? PluckMap.Heads : PitchField.Heads;
        if (field == null)
            foreach (var (source, models) in jobs)
            foreach (var model in models)
                model.Maps.Add(source, new PluckMap(total));
        int work = blocks * jobs.Sum(j => j.Models.Length);
        int next = -1,
            done = 0,
            last = -1;
        void Worker(int id)
        {
            var features = new PickupFeatures();
            var logits = new float[heads * Frames * PluckMap.Pitches];
            using var a = OrtValue.CreateTensorValueFromMemory<float>(features.Spectrum, [1, 2, Frames, Bins]);
            using var b = OrtValue.CreateTensorValueFromMemory<float>(logits, [1, heads, Frames, PluckMap.Pitches]);
            OrtValue[] input = [a],
                output = [b];
            using var options = new RunOptions();
            while (true)
            {
                int index = Interlocked.Increment(ref next);
                if (index >= blocks * jobs.Count)
                    break;
                cancel.ThrowIfCancellationRequested();
                int frame = index % blocks * Valid;
                var (source, models) = jobs[index / blocks];
                if (features.Prepare(audio, source, frame, cancel, part: parts?[index / blocks]))
                    foreach (var model in models)
                    {
                        cancel.ThrowIfCancellationRequested();
                        model.session.Run(options, Inputs, input, Outputs, output);
                        if (field == null)
                            model.Maps[source].Append(frame, logits);
                        else
                            field.Append(frame, logits);
                    }
                if (progress == null)
                    continue;
                lock (jobs)
                {
                    done += models.Length;
                    int percent = done * 100 / work;
                    if (percent > last)
                        progress.Report(last = percent);
                }
            }
        }
        try
        {
            Parallel.For(
                0,
                Math.Min(workers, blocks * jobs.Count),
                new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = workers },
                Worker
            );
        }
        catch (AggregateException ex)
        {
            cancel.ThrowIfCancellationRequested();
            throw new InvalidDataException("拨弦分析失败。请尝试快速识谱。", ex);
        }
    }
}
