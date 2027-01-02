using static FretStudio.Analysis.HybridBlock;

namespace FretStudio.Analysis;

internal enum PitchView
{
    Center,
    Left,
    Right,
    Effects,
    Original,
    Combined,
    Side,
    Instruments,
    StageLeft,
    StageRight,
}

// Keep compact, independently releasable stereo PCM chunks. A duet keeps
// the guitar bus and one part. No decoded files on disk while auditioning.
internal sealed class GuitarPreview
{
    internal const int Chunk = GuitarStems.Stride / 2;
    internal readonly List<short[]> Left = [],
        Right = [];
    internal int Samples { get; private set; }
    internal double Seconds => (double)Samples / Transcriber.SampleRate;
    internal PerformanceReview? Review { get; set; }
    internal Dictionary<(int Frame, int Pitch), float[]>? SharedPicks { get; set; }
    GuitarPreview? subtract;

    // A third PCM copy can reach 101 MiB on a twenty-minute import.
    // Materialize the residual only for the frames read by the player.
    internal GuitarPreview Difference(GuitarPreview lead)
    {
        if (lead.Samples != Samples || subtract != null || lead.subtract != null)
            throw new ArgumentException("吉他声部长度不一致。", nameof(lead));
        var other = new GuitarPreview { Samples = Samples, subtract = lead };
        other.Left.AddRange(Left);
        other.Right.AddRange(Right);
        return other;
    }

    internal void Append(short[] left, short[] right)
    {
        if (subtract != null || Samples % Chunk != 0 || left.Length != right.Length || left.Length is 0 or > Chunk)
            throw new InvalidDataException("吉他录音分块不完整。");
        Left.Add(left);
        Right.Add(right);
        Samples += left.Length;
    }

    internal int ReadStereo(int position, Span<float> destination)
    {
        int frames = Math.Min(Samples - position, destination.Length / 2);
        if (frames <= 0)
            return 0;
        int offset = 0;
        while (offset < frames)
        {
            int chunk = position / Chunk,
                index = position % Chunk;
            int n = Math.Min(frames - offset, Chunk - index);
            var l = Left[chunk];
            var r = Right[chunk];
            var sl = subtract?.Left[chunk];
            var sr = subtract?.Right[chunk];
            for (int j = 0; j < n; j++)
            {
                destination[2 * offset] = (l[index + j] - (sl?[index + j] ?? 0)) / 32768f;
                destination[2 * offset + 1] = (r[index + j] - (sr?[index + j] ?? 0)) / 32768f;
                offset++;
            }
            position += n;
        }
        return frames;
    }
}

internal sealed class GuitarStems
{
    // Even stride maintains the 2:1 resampler phase across 25% overlap.
    internal const int Stride = Length * 3 / 4 & ~1;
    const int Fade = Length - Stride;
    internal readonly GuitarPreview Preview = new();
    internal readonly List<short[]> Effects = [],
        Original = [],
        Keys = [],
        Side = [];
    internal readonly List<float> DrumFlux = [];
    double lastPower,
        drumPower,
        sideEnergy,
        totalEnergy,
        mixEnergy,
        differenceEnergy,
        drumEnergy,
        residualEnergy,
        voiceEnergy,
        stereoEnergy,
        instrumentEnergy;
    internal bool HasInstrumentWidth => stereoEnergy > .011 * instrumentEnergy;
    internal bool HasNarrowImage => stereoEnergy > .001 * instrumentEnergy && differenceEnergy > .001 * mixEnergy;
    float previous;
    int drumSamples;

    internal bool HasWidth => sideEnergy > .002 * totalEnergy;
    internal bool HasGuitarSignal => totalEnergy > Math.Max(.012 * mixEnergy, Preview.Samples * 2e-8);

    // The six-stem model can split a single picked instrument between
    // bass, guitar and other. Only trust the original on a nearly centered
    // source with audible guitar, little residual, no vocal and few drums.
    internal bool LikelySolo =>
        !HasWidth
        && totalEnergy > .05 * mixEnergy
        && residualEnergy < .23 * mixEnergy
        && voiceEnergy < .006 * mixEnergy
        && DrumFlux.Count(f => f > .45f) < .002 * DrumFlux.Count;

    // Dry, centered instrument recordings can be routed almost entirely
    // to bass, piano or "other". Test the *input* channels, not the width
    // of those estimates. A mono master with percussion or singing still
    // needs separation. Allow slight L/R differences
    // from a short stereo effect only if the guitar stem is effectively
    // empty and both vocal and drum estimates are exceptionally quiet.
    internal bool DryInstrument =>
        mixEnergy > Preview.Samples * 2e-8
        && (
            differenceEnergy < .00012 * mixEnergy
            || !HasGuitarSignal
                && differenceEnergy < .003 * mixEnergy
                && voiceEnergy < .00005 * mixEnergy
                && drumEnergy < .0001 * mixEnergy
        )
        && voiceEnergy < .0015 * mixEnergy
        && drumEnergy < .006 * mixEnergy
        && DrumFlux.Count(f => f > .45f) < .006 * DrumFlux.Count;

    internal NonGuitarRegions.StereoContext? CenterCheck { get; private set; }

    internal static GuitarStems ReadChannel(
        PitchView view,
        Func<float[], int, int, int> read,
        double seconds,
        IProgress<int>? progress,
        CancellationToken cancel
    )
    {
        var center = new NonGuitarRegions.StereoContext(view);
        List<short[]>? sides = view == PitchView.Side ? null : [];
        short[]? silence = null;
        // By the time the next two chunks have started we know whether
        // the first can be recycled. Keep chunk indices sample-aligned.
        short[]? Retire(int index)
        {
            if (sides == null || index < 0 || center.NeedsSide(index))
                return null;
            var previous = sides[index];
            sides[index] = silence ??= new short[GuitarPreview.Chunk];
            return previous;
        }
        var stereo = new float[8192];
        int Select(float[] samples, int offset, int count)
        {
            int n = read(stereo, 0, Math.Min(count * 2, stereo.Length));
            if ((n & 1) != 0)
                throw new InvalidDataException("立体声录音缺少声道采样。");
            center.Append(stereo.AsSpan(0, n), samples.AsSpan(offset, n / 2));
            if (sides != null && n > 0)
            {
                if (offset == 0)
                    sides.Add(Retire(sides.Count - 2) ?? new short[GuitarPreview.Chunk]);
                var side = sides[^1];
                for (int j = 0; j < n; j += 2)
                    side[offset++] = Pcm((stereo[j] - stereo[j + 1]) * .5f);
            }
            return n / 2;
        }
        var result = ReadMono(Select, seconds, progress, cancel);
        center.Finish();
        if (sides != null)
        {
            Retire(sides.Count - 2);
            Retire(sides.Count - 1);
            if (sides.Any(chunk => chunk != silence))
                result.Side.AddRange(sides);
        }
        result.CenterCheck = center;
        return result;
    }

    // One short per frame. Reuse the same chunk references for the two
    // preview channels. Direct analysis never allocates stems or blends them.
    internal static GuitarStems ReadMono(
        Func<float[], int, int, int> read,
        double seconds,
        IProgress<int>? progress,
        CancellationToken cancel
    )
    {
        if (seconds > Transcriber.MaxSeconds + .25)
            throw new InvalidDataException("单次支持 20 分钟以内的音频，请分段导入。");
        var audio = new GuitarStems();
        var buffer = new float[GuitarPreview.Chunk];
        while (true)
        {
            int count = 0;
            while (count < buffer.Length)
            {
                cancel.ThrowIfCancellationRequested();
                int n = read(buffer, count, buffer.Length - count);
                if (n == 0)
                    break;
                count += n;
                if (audio.Preview.Samples + count > Transcriber.MaxSeconds * Transcriber.SampleRate)
                    throw new InvalidDataException("音频超过 20 分钟，请分段导入。");
            }
            if (count == 0)
                break;
            var chunk = new short[count];
            for (int i = 0; i < count; i++)
            {
                if (!float.IsFinite(buffer[i]))
                    throw new InvalidDataException("音频包含无效采样。");
                chunk[i] = Pcm(buffer[i]);
            }
            audio.Original.Add(chunk);
            audio.Preview.Append(chunk, chunk);
            if (seconds > 0)
                progress?.Report((int)Math.Clamp(100 * audio.Preview.Seconds / seconds, 0, 100));
            if (count < buffer.Length)
                break;
        }
        if (audio.Preview.Samples == 0)
            throw new InvalidDataException("没有读取到音频。");
        return audio;
    }

    internal static GuitarStems Extract(
        Func<float[], int, int, int> read,
        double seconds,
        Action<HybridBlock, CancellationToken> separate,
        IProgress<int>? progress,
        CancellationToken cancel,
        bool detail = false
    )
    {
        cancel.ThrowIfCancellationRequested();
        var output = new GuitarStems();
        var block = new HybridBlock();
        var ensemble = detail ? new SeparationPass() : null;
        var buffer = new float[2 * Length];
        var tails = new float[Stems * 2 * Fade];
        int remaining = 0,
            received = 0;
        while (true)
        {
            int n = remaining;
            while (n < buffer.Length)
            {
                cancel.ThrowIfCancellationRequested();
                int readNow = read(buffer, n, buffer.Length - n);
                if (readNow == 0)
                    break;
                received += readNow;
                if (received > Rate * 2 * Transcriber.MaxSeconds)
                    throw new InvalidDataException("音频超过 20 分钟，请分段导入。");
                n += readNow;
            }
            if (n % 2 != 0)
                throw new InvalidDataException("立体声音频数据不完整。");
            if (n == 0)
                break;
            int frames = n / 2;
            Array.Clear(buffer, n, buffer.Length - n);
            float peak = 0;
            for (int i = 0; i < Length; i++)
            {
                float l = buffer[2 * i],
                    r = buffer[2 * i + 1];
                block.Mix[i] = l;
                block.Mix[i + Length] = r;
                peak = Math.Max(peak, Math.Max(Math.Abs(l), Math.Abs(r)));
            }
            if (!float.IsFinite(peak))
                throw new InvalidDataException("音频包含无效采样。");
            if (peak > .0001f && n > remaining)
            {
                separate(block, cancel);
                ensemble?.Combine(block, frames, separate, cancel);
            }
            else
                Array.Clear(block.Wave);
            // Blend all stems with the same weights, including vocals and
            // drums. If the last read ended exactly on a window, flush its tail.
            for (int c = 0; c < Stems * 2; c++)
            {
                var channel = block.Wave.AsSpan(c * Length, Length);
                var tail = tails.AsSpan(c * Fade, Fade);
                if (remaining > 0)
                {
                    if (n == remaining)
                        tail.CopyTo(channel);
                    else
                        for (int i = 0; i < Fade; i++)
                            channel[i] = tail[i] + (channel[i] - tail[i]) * (i / (Fade - 1f));
                }
                channel[Stride..].CopyTo(tail);
            }
            output.Append(block, frames == Length ? Stride : frames, detail);
            if (seconds > 0)
                progress?.Report((int)Math.Clamp(55 * output.Preview.Seconds / seconds, 0, 55));
            if (frames < Length)
                break;
            remaining = 2 * Fade;
            buffer.AsSpan(Stride * 2).CopyTo(buffer);
        }
        if (output.Preview.Samples == 0)
            throw new InvalidDataException("没有读取到音频。");
        return output;
    }

    void Append(HybridBlock block, int frames, bool detail)
    {
        var wave = block.Wave;
        int count = (frames + 1) / 2;
        var left = new short[count];
        var right = new short[count];
        var other = new short[count];
        var mix = new short[count];
        var keys = detail ? new short[count] : [];
        var side = detail ? new short[count] : [];
        for (int i = 0; i < frames; i++)
        {
            float d = wave[i] + wave[Length + i];
            double high = d - previous;
            previous = d;
            drumPower += d * d + high * high * 9;
            if (++drumSamples == Rate / 100)
            {
                // Positive log-energy difference, 10 ms hop, aligned with the original file.
                double value = Math.Log(1 + drumPower * 50);
                DrumFlux.Add((float)Math.Max(0, value - lastPower));
                lastPower = value;
                drumPower = 0;
                drumSamples = 0;
            }
            if ((i & 1) != 0)
                continue;
            int j = i / 2;
            float l = LowPass(wave, 2 * Guitar * Length, i, frames);
            float r = LowPass(wave, (2 * Guitar + 1) * Length, i, frames);
            left[j] = Pcm(l);
            right[j] = Pcm(r);
            totalEnergy += l * l + r * r;
            sideEnergy += (l - r) * (l - r);
            float fxL = LowPass(wave, 2 * Other * Length, i, frames),
                fxR = LowPass(wave, (2 * Other + 1) * Length, i, frames);
            other[j] = Pcm(.5f * (fxL + fxR));
            if (detail)
            {
                float piano =
                    .5f
                    * (
                        LowPass(wave, 2 * Piano * Length, i, frames)
                        + LowPass(wave, (2 * Piano + 1) * Length, i, frames)
                    );
                float width = .5f * (l - r + fxL - fxR),
                    center = .5f * (l + r + fxL + fxR);
                keys[j] = Pcm(piano);
                side[j] = Pcm(width);
                stereoEnergy += width * width;
                instrumentEnergy += center * center;
            }
            float inL = LowPass(block.Mix, 0, i, frames);
            float inR = LowPass(block.Mix, Length, i, frames);
            mix[j] = Pcm(.5f * (inL + inR));
            differenceEnergy += (inL - inR) * (inL - inR);
            drumEnergy += .25 * d * d;
            double original = mix[j] / 32768.0;
            double residual = original - (l + r) * .5 - other[j] / 32768.0;
            double vocal = .5 * (wave[2 * Voice * Length + i] + wave[(2 * Voice + 1) * Length + i]);
            mixEnergy += original * original;
            residualEnergy += residual * residual;
            voiceEnergy += vocal * vocal;
        }
        // The final partial model window can exceed the stride. Split it
        // once so every chunk except the last has exactly Chunk samples.
        const int chunk = GuitarPreview.Chunk;
        if (count > chunk)
        {
            Preview.Append(left[..chunk], right[..chunk]);
            Effects.Add(other[..chunk]);
            Original.Add(mix[..chunk]);
            Preview.Append(left[chunk..], right[chunk..]);
            Effects.Add(other[chunk..]);
            Original.Add(mix[chunk..]);
            if (detail)
            {
                Keys.Add(keys[..chunk]);
                Keys.Add(keys[chunk..]);
                Side.Add(side[..chunk]);
                Side.Add(side[chunk..]);
            }
        }
        else
        {
            Preview.Append(left, right);
            Effects.Add(other);
            Original.Add(mix);
            if (detail)
            {
                Keys.Add(keys);
                Side.Add(side);
            }
        }
    }

    static short Pcm(float value) => (short)Math.Clamp(MathF.Round(value * 32768), -32768, 32767);

    // Symmetric 15-tap half-band FIR. No delay is introduced into the note grid.
    static float LowPass(float[] audio, int start, int i, int frames)
    {
        int k = start + i;
        if (i < 7 || i >= frames - 7)
            return audio[k];
        return .50187292f * audio[k]
            + .30494752f * (audio[k - 1] + audio[k + 1])
            - .06841178f * (audio[k - 3] + audio[k + 3])
            + .01617925f * (audio[k - 5] + audio[k + 5])
            - .00365145f * (audio[k - 7] + audio[k + 7]);
    }

    // Fade the effects bus in only over corroborated notes, never over a
    // complete song. Use the maximum mask so chords do not multiply gain.
    internal void Blend(
        List<Detection> notes,
        CancellationToken cancel,
        bool stereo = false,
        PartEvidence? parts = null,
        Action<float[]>? sustain = null
    )
    {
        if (notes.Count == 0 && parts == null)
            return;
        float[] mask = new float[(int)(Preview.Seconds * 100) + 2];
        if (parts != null)
            EffectBlend.Extend(mask, parts, cancel);
        foreach (var note in notes)
        {
            double start = note.Time * 100,
                end = start + Math.Clamp(note.Duration * 100, 10, 110);
            for (int i = Math.Max(0, (int)start - 4); i < Math.Min(end + 9, mask.Length); i++)
                mask[i] = Math.Max(
                    mask[i],
                    (float)Math.Clamp(Math.Min((i - start + 4) / 4, (end + 9 - i) / 9), 0, 1)
                );
        }
        sustain?.Invoke(mask);
        for (int c = 0; c < Effects.Count; c++)
        {
            cancel.ThrowIfCancellationRequested();
            var l = Preview.Left[c];
            var r = Preview.Right[c];
            var o = Effects[c];
            var side = stereo && c < Side.Count ? Side[c] : null;
            for (int j = 0; j < o.Length; j++)
            {
                double frame = (c * GuitarPreview.Chunk + j) * (100.0 / Transcriber.SampleRate);
                int k = (int)frame;
                float w = mask[k] + (mask[k + 1] - mask[k]) * (float)(frame - k);
                if (w <= 0)
                    continue;
                // Side stores the difference of the guitar + effects bus.
                // Subtract the guitar difference before restoring effects.
                float width = side == null ? 0 : side[j] - .5f * (l[j] - r[j]);
                l[j] = (short)Math.Clamp(l[j] + (int)MathF.Round((o[j] + width) * w), -32768, 32767);
                r[j] = (short)Math.Clamp(r[j] + (int)MathF.Round((o[j] - width) * w), -32768, 32767);
            }
        }
    }

    internal int Read(PitchView view, int position, Span<float> samples)
    {
        int n = Math.Clamp(Preview.Samples - position, 0, samples.Length);
        int offset = 0;
        while (offset < n)
        {
            int chunk = position / GuitarPreview.Chunk,
                index = position % GuitarPreview.Chunk;
            var a = view switch
            {
                PitchView.Right => Preview.Right[chunk],
                PitchView.Effects => Effects[chunk],
                PitchView.Original => Original[chunk],
                PitchView.Side => Side[chunk],
                _ => Preview.Left[chunk],
            };
            var b = Preview.Right[chunk];
            int count = Math.Min(n - offset, a.Length - index);
            if (view is PitchView.StageLeft or PitchView.StageRight)
            {
                int sign = view == PitchView.StageRight ? -1 : 1;
                var effects = Effects[chunk];
                var side = Side[chunk];
                for (int j = 0; j < count; j++)
                    samples[offset + j] =
                        (a[index + j] + b[index + j] + 2 * (effects[index + j] + sign * side[index + j])) / 65536f;
            }
            else if (view == PitchView.Instruments)
            {
                var effects = Effects[chunk];
                var piano = Keys[chunk];
                for (int j = 0; j < count; j++)
                    samples[offset + j] =
                        (a[index + j] + b[index + j] + 2 * (effects[index + j] + piano[index + j])) / 65536f;
            }
            else if (view == PitchView.Combined)
            {
                var effects = Effects[chunk];
                for (int j = 0; j < count; j++)
                    samples[offset + j] = (a[index + j] + b[index + j] + 2 * effects[index + j]) / 65536f;
            }
            else if (view == PitchView.Center)
                for (int j = 0; j < count; j++)
                    samples[offset + j] = (a[index + j] + b[index + j]) / 65536f;
            else
                for (int j = 0; j < count; j++)
                    samples[offset + j] = a[index + j] / 32768f;
            position += count;
            offset += count;
        }
        return offset;
    }
}
