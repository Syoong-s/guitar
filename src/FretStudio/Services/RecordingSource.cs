using NAudio.Wave;

namespace FretStudio.Services;

// Windows MP3 DMOs can be apartment-bound. Open, seek, read and close
// on one worker. Only decoded samples reach WaveOut or the UI thread.
internal sealed class RecordingSource : ISampleProvider, IDisposable
{
    // Keep only the last cue. Its first two seconds can play immediately
    // during A/B comparisons while a fresh decoder catches up.
    internal sealed record Start(
        string Path,
        DateTime Modified,
        long Size,
        long Frame,
        int Rate,
        int Channels,
        float[] Samples
    );

    readonly object gate = new();
    readonly float[] ring = new float[32768];
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int head,
        available,
        prefixRead;
    bool stopped,
        ended;
    Exception? error;

    internal Task Ready => ready.Task;
    internal Start? Prefix { get; private set; }
    public WaveFormat WaveFormat { get; private set; } = null!;

    internal Exception? Error
    {
        get
        {
            lock (gate)
                return error;
        }
    }

    internal RecordingSource(string path, double seconds, Start? previous = null)
    {
        var worker = new Thread(() => Decode(path, seconds, previous))
        {
            IsBackground = true,
            Name = "Recording preview",
        };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }

    // Some Windows codecs report a successful seek but deliver frame zero.
    // Use exactly the same sequential decode as the transcription pass.
    bool Skip(WaveStream stream, long frames)
    {
        if (frames == 0)
            return true;
        int align = stream.WaveFormat.BlockAlign;
        var scratch = new byte[65536 / align * align];
        long remaining = checked(frames * align);
        while (remaining > 0)
        {
            lock (gate)
                if (stopped)
                    return false;
            int n = stream.Read(scratch, 0, (int)Math.Min(remaining, scratch.Length));
            if (n == 0)
                throw new InvalidDataException("这个位置已超出原音长度，请选择较早的小节。");
            remaining -= n;
        }
        return true;
    }

    bool PositionAt(string path, long frame, WaveStream stream, ISampleProvider input, Start? previous)
    {
        if (stream is not MediaFoundationReader && stream.CanSeek)
        {
            long offset = checked(frame * stream.WaveFormat.BlockAlign);
            if (offset >= stream.Length)
                throw new InvalidDataException("这个位置已超出原音长度，请选择较早的小节。");
            if (offset != 0)
                stream.Position = offset;
            return true;
        }
        var file = new FileInfo(path);
        int rate = WaveFormat.SampleRate,
            channels = WaveFormat.Channels;
        if (
            previous != null
            && previous.Frame == frame
            && previous.Rate == rate
            && previous.Channels == channels
            && previous.Path == path
            && previous.Modified == file.LastWriteTimeUtc
            && previous.Size == file.Length
        )
        {
            Prefix = previous;
            ready.TrySetResult();
            return Skip(stream, frame + previous.Samples.Length / channels);
        }
        if (!Skip(stream, frame))
            return false;
        var prefix = new float[channels * Math.Min(rate * 2, 262144 / channels)];
        int length = 0;
        while (length < prefix.Length)
        {
            lock (gate)
                if (stopped)
                    return false;
            int n = input.Read(prefix, length, Math.Min(8192, prefix.Length - length));
            if (n == 0)
                break;
            length += n;
        }
        if (length == 0 || length % channels != 0)
            throw new InvalidDataException("此处没有完整的原音采样，请选择较早的位置。");
        if (length < prefix.Length)
            Array.Resize(ref prefix, length);
        Prefix = new(path, file.LastWriteTimeUtc, file.Length, frame, rate, channels, prefix);
        ready.TrySetResult();
        return true;
    }

    void Decode(string path, double seconds, Start? previous)
    {
        try
        {
            lock (gate)
                if (stopped)
                    return;
            using var stream = AudioFiles.Open(path);
            var input = stream.ToSampleProvider();
            WaveFormat = input.WaveFormat;
            int channels = WaveFormat.Channels;
            if (channels is not (1 or 2))
                throw new InvalidDataException("请使用单声道或立体声音频。");
            long frame = checked((long)Math.Round(seconds * WaveFormat.SampleRate));
            if (frame < 0)
                throw new InvalidDataException("试听位置不能早于录音起点。");
            if (!PositionAt(path, frame, stream, input, previous))
                return;
            int tail = 0;
            while (true)
            {
                int room;
                lock (gate)
                {
                    while (!stopped && ring.Length - available < channels)
                        Monitor.Wait(gate);
                    if (stopped)
                        return;
                    room = Math.Min(4096, Math.Min(ring.Length - available, ring.Length - tail));
                }

                // This span cannot be consumed until the lock publishes it.
                int n = input.Read(ring, tail, room - room % channels);
                if (n == 0)
                    break;
                if (n % channels != 0)
                    throw new InvalidDataException("原音包含不完整的声道采样。");
                tail = (tail + n) % ring.Length;
                lock (gate)
                {
                    available += n;
                    Monitor.PulseAll(gate);
                }
                ready.TrySetResult();
            }
            if (!ready.Task.IsCompleted)
                throw new InvalidDataException("此处没有可播放的原音，请选择较早的位置。");
        }
        catch (Exception ex)
        {
            lock (gate)
                error = ex;
            ready.TrySetException(ex);
        }
        finally
        {
            lock (gate)
            {
                ended = true;
                Monitor.PulseAll(gate);
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int total = 0;
        lock (gate)
        {
            if (!stopped && Prefix?.Samples is { } first && prefixRead < first.Length)
            {
                total = Math.Min(count, first.Length - prefixRead);
                Array.Copy(first, prefixRead, buffer, offset, total);
                prefixRead += total;
            }
            while (total < count)
            {
                while (!stopped && !ended && available == 0)
                    Monitor.Wait(gate);
                if (stopped || available == 0)
                    break;
                int n = Math.Min(count - total, Math.Min(available, ring.Length - head));
                Array.Copy(ring, head, buffer, offset + total, n);
                head = (head + n) % ring.Length;
                available -= n;
                total += n;
                Monitor.PulseAll(gate);
            }
        }
        return total;
    }

    public void Dispose()
    {
        // Both ends can be blocked: cancel the reader before stopping WaveOut.
        lock (gate)
        {
            stopped = true;
            Monitor.PulseAll(gate);
        }
        ready.TrySetCanceled();
    }
}
