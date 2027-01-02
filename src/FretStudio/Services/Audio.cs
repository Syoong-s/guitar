using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace FretStudio.Services;

internal sealed class PlayerOutput(Player player, bool forceMono = false) : IWaveProvider
{
    public WaveFormat WaveFormat { get; } = new(Player.Rate, 16, player.Stereo && !forceMono ? 2 : 1);
    float[] samples = [];
    readonly Lock gate = new();

    // WaveOut has several buffers in flight. Keep their musical positions
    // to draw what is audible now instead of the next queued attack.
    readonly record struct Block(long Start, int Length, List<Player.ClockPoint> Points);

    // Swap lists under the presentation lock. The render thread never
    // edits a list while it can still be read by the UI.
    List<Player.ClockPoint> rendering = new(4);

    readonly Block[] blocks = new Block[8];
    long frames;
    int cursor;

    internal PlayState At(long frame, PlayState fallback)
    {
        lock (gate)
        {
            for (int i = 1; i <= blocks.Length; i++)
            {
                var b = blocks[(cursor - i) & 7];
                if (frame < b.Start || frame >= b.Start + b.Length)
                    continue;
                int offset = (int)(frame - b.Start);
                for (int j = b.Points.Count - 1; j >= 0; j--)
                    if (b.Points[j].Frame <= offset)
                        return b.Points[j].At(offset);
            }
        }
        return fallback;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        int length = count / WaveFormat.BlockAlign;
        int size = length * WaveFormat.Channels;
        if (samples.Length < size)
            samples = new float[size];
        player.Render(samples.AsSpan(0, size), WaveFormat.Channels == 2, rendering);
        lock (gate)
        {
            int slot = cursor++ & 7;
            var expired = blocks[slot].Points;
            blocks[slot] = new(frames, length, rendering);
            rendering = expired ?? new(4);
            frames += length;
        }
        for (int i = 0; i < size; i++)
        {
            int n = (int)(samples[i] * 32767);
            buffer[offset + 2 * i] = (byte)n;
            buffer[offset + 2 * i + 1] = (byte)(n >> 8);
        }
        return size * 2;
    }
}

// Open the Windows mixer only while audio is needed. The engine can also
// run with the silent test sink on machines without a playback device.
internal sealed class Sound : IDisposable
{
    WaveOutEvent? output;
    Player? active;
    PlayerOutput? provider;

    public PlayState Presented(PlayState fallback)
    {
        // The last buffer may still be playing after Render has reached the end.
        if (output == null || provider == null || !(fallback.Running || fallback.Finished))
            return fallback;
        try
        {
            // About half a display frame will elapse before presentation.
            return provider.At(output.GetPosition() / provider.WaveFormat.BlockAlign + Player.Rate / 120, fallback);
        }
        catch (NAudio.MmException)
        {
            return fallback;
        }
        catch (InvalidOperationException)
        {
            return fallback;
        }
    }

    public Exception? Error { get; private set; }
    public bool IsOpen => output != null;

    public void Start(Player player)
    {
        if (active == player && output?.PlaybackState == PlaybackState.Playing)
            return;
        Dispose();
        Error = null;
        try
        {
            var wave = new WaveOutEvent { DesiredLatency = 66, NumberOfBuffers = 3 };
            active = player;
            output = wave;
            wave.PlaybackStopped += (_, e) =>
            {
                if (e.Exception != null && wave == output)
                    Error = e.Exception;
            };
            provider = new PlayerOutput(player);
            try
            {
                wave.Init(provider);
            }
            catch (NAudio.MmException e)
                when (e.Result == NAudio.MmResult.WaveBadFormat && provider.WaveFormat.Channels == 2)
            {
                provider = new PlayerOutput(player, true);
                wave.Init(provider);
            }
            wave.Play();
        }
        catch (Exception e)
        {
            Dispose();
            player.Pause();
            throw new IOException("无法打开扬声器，请检查 Windows 输出设备。", e);
        }
    }

    public void Dispose()
    {
        var sink = output;
        output = null;
        provider = null;
        active = null;
        if (sink == null)
            return;
        try
        {
            sink.Stop();
        }
        finally
        {
            sink.Dispose();
        }
    }
}

internal enum SourceChannel
{
    Mix,
    Left,
    Right,
    Side,
    Guitar,
    Professional,
}

internal static class AudioFiles
{
    public static WaveStream Open(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".wav" => new WaveFileReader(path),
            ".aif" or ".aiff" => new AiffFileReader(path),
            ".mp3" => (WaveStream?)TaggedMp3.Open(path) ?? new MediaFoundationReader(path),
            _ => new MediaFoundationReader(path),
        };

    internal static ISampleProvider SelectChannel(ISampleProvider source, SourceChannel channel)
    {
        if (source.WaveFormat.Channels == 1)
        {
            if (channel != SourceChannel.Mix)
                throw new InvalidDataException("此文件只有一个声道。");
            return source;
        }
        if (source.WaveFormat.Channels != 2)
            throw new InvalidDataException("请使用单声道或立体声音频。");
        // The side signal (L-R)/2 attenuates sources present equally in both
        // channels. It is a user-selected option, not instrument separation.
        var (left, right) = channel switch
        {
            SourceChannel.Left => (1f, 0f),
            SourceChannel.Right => (0f, 1f),
            SourceChannel.Side => (.5f, -.5f),
            _ => (.5f, .5f),
        };
        return new StereoToMonoSampleProvider(source) { LeftVolume = left, RightVolume = right };
    }

    public static AnalysisResult Listen(
        string path,
        IProgress<int>? progress,
        CancellationToken cancel,
        SourceChannel channel = SourceChannel.Mix
    )
    {
        if (channel is SourceChannel.Guitar or SourceChannel.Professional)
            return GuitarSeparator.Listen(
                path,
                progress,
                cancel,
                professional: channel == SourceChannel.Professional
            );
        try
        {
            using var stream = Open(path);
            bool stereo = stream.WaveFormat.Channels == 2;
            var view = stereo
                ? channel switch
                {
                    SourceChannel.Left => PitchView.Left,
                    SourceChannel.Right => PitchView.Right,
                    SourceChannel.Side => PitchView.Side,
                    _ => PitchView.Original,
                }
                : PitchView.Original;
            var input = stream.ToSampleProvider();
            if (view == PitchView.Original)
                input = SelectChannel(input, channel);
            if (input.WaveFormat.SampleRate != Transcriber.SampleRate)
                input = new WdlResamplingSampleProvider(input, Transcriber.SampleRate);
            return GuitarSeparator.Quick(input.Read, stream.TotalTime.TotalSeconds, stereo, progress, cancel, view);
        }
        catch (Exception e)
            when (e
                    is not (
                        OperationCanceledException
                        or InvalidDataException
                        or IOException
                        or UnauthorizedAccessException
                    )
            )
        {
            throw new InvalidDataException("Windows 无法解码此音频。请检查文件，或尝试导入标准 MP3、PCM WAV。", e);
        }
    }
}

// Open only after the user presses Start. Each capture owns its scratch
// buffers so a late callback from a disconnected input cannot reach a new session.
internal sealed class Microphone : IDisposable
{
    volatile WaveInEvent? mic;

    public static List<string> Devices()
    {
        List<string> result = [];
        int count = WaveInEvent.DeviceCount;
        for (int i = 0; i < count; i++)
        {
            string name = WaveInEvent.GetCapabilities(i).ProductName.Trim();
            if (string.IsNullOrEmpty(name))
                name = "音频输入";
            var title = name;
            for (int n = 2; result.Contains(title); n++)
                title = $"{name} ({n})";
            result.Add(title);
        }
        return result;
    }

    public delegate void StreamSamples(ReadOnlySpan<float> samples);

    public void Start(Action<PitchReading?> update, Action<Exception> failed, string input = "")
    {
        var work = new float[Tuner.Samples];
        int used = 0;
        void Read(ReadOnlySpan<float> audio)
        {
            var source = mic;
            if (source == null)
                return;
            foreach (float value in audio)
            {
                work[used++] = value;
                if (used < work.Length)
                    continue;
                var reading = Tuner.Detect(work);
                Array.Copy(work, work.Length / 2, work, 0, work.Length / 2);
                used = work.Length / 2;
                Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    if (mic == source)
                        update(reading);
                });
            }
        }
        StartStream(Read, failed, input);
    }

    public void StartStream(StreamSamples receive, Action<Exception> failed, string input)
    {
        if (mic != null)
            return;
        var devices = Devices();
        if (devices.Count == 0)
            throw new IOException("未发现输入设备。请连接麦克风或声卡后重试。");
        int index = input.Length == 0 ? -1 : devices.IndexOf(input);
        if (input.Length != 0 && index < 0)
            throw new IOException("上次的输入设备不可用，请重新选择或使用系统默认输入。");
        (int Rate, int Channels)[] formats =
        [
            (ScoreFollower.Rate, 1),
            (48000, 1),
            (44100, 1),
            (48000, 2),
            (44100, 2),
        ];
        foreach (var format in formats)
        {
            try
            {
                Open(index, format.Rate, format.Channels, receive, failed);
                return;
            }
            catch (NAudio.MmException e) when (e.Result == NAudio.MmResult.WaveBadFormat)
            {
                // A permission or disconnect error must never switch inputs.
            }
        }
        throw new IOException("此设备不支持常用的麦克风格式。请改用 Windows 默认输入或其他声卡。");
    }

    void Open(int index, int rate, int channels, StreamSamples receive, Action<Exception> failed)
    {
        var source = new WaveInEvent
        {
            DeviceNumber = index,
            BufferMilliseconds = 20,
            NumberOfBuffers = 4,
            WaveFormat = new WaveFormat(rate, 16, channels),
        };
        var decoder = new InputPcm(rate, channels, receive);
        mic = source;
        source.DataAvailable += (_, e) =>
        {
            if (mic != source)
                return;
            decoder.Push(e.Buffer.AsSpan(0, e.BytesRecorded));
        };
        source.RecordingStopped += (_, e) =>
        {
            if (mic == source)
                Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    if (mic == source)
                        failed(e.Exception ?? new IOException("麦克风已断开，请检查输入设备。"));
                });
        };
        try
        {
            source.StartRecording();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        var source = mic;
        mic = null;
        if (source == null)
            return;
        try
        {
            source.StopRecording();
        }
        finally
        {
            source.Dispose();
        }
    }
}
