using System.Runtime.InteropServices;
using FretStudio.Music;

namespace FretStudio.Audio;

/// <summary>Eight real nylon-string notes expanded into a small reference table on first playback.</summary>
internal static class Instrument
{
    internal sealed record Sample(int Key, short[] Data);

    static readonly Sample[] Bank = Load();

    static Sample[] Load()
    {
        using var stream = typeof(Instrument).Assembly.GetManifestResourceStream("Assets.nylon.bin")!;
        using var reader = new BinaryReader(stream);
        var samples = new List<Sample>();
        while (stream.Position < stream.Length)
        {
            int midi = reader.ReadInt32(),
                length = reader.ReadInt32();
            var pcm = new short[length];
            stream.ReadExactly(MemoryMarshal.AsBytes(pcm.AsSpan()));
            samples.Add(new(midi, pcm));
        }
        return Enumerable.Range(0, 128).Select(m => samples.MinBy(s => Math.Abs(s.Key - m))!).ToArray();
    }

    internal struct Voice
    {
        short[]? sample;
        double cursor,
            ratio;
        float volume;
        int remaining,
            delay;
        const int Release = 1100;
        public bool Active => sample != null;

        public void Start(int key, double gain, int duration, int offset)
        {
            var basis = Bank[key];
            sample = basis.Data;
            ratio = .5 * Math.Pow(2, (key - basis.Key) / 12.0);
            cursor = 0;
            volume = (float)(gain / 32768);
            remaining = duration;
            delay = offset;
        }

        public float Next()
        {
            if (sample == null)
                return 0;
            if (delay > 0)
            {
                delay--;
                return 0;
            }
            int i = (int)cursor;
            if (i + 1 >= sample.Length || remaining <= 0)
            {
                sample = null;
                return 0;
            }
            float value = sample[i] + (float)(cursor - i) * (sample[i + 1] - sample[i]);
            cursor += ratio;
            if (remaining < Release)
                value *= remaining / (float)Release;
            remaining--;
            return value * volume;
        }

        public void ReleaseNow() => remaining = Math.Min(remaining, Release);
    }
}

public sealed record PlayOptions(
    double Speed = 1,
    bool Click = false,
    bool CountIn = false,
    int LoopFrom = -1,
    int LoopTo = -1,
    int Increase = 0,
    bool MuteGuitar = false,
    int PlaysPerBar = 1
)
{
    public bool Loop => LoopFrom >= 0 && LoopTo >= LoopFrom;

    public PlayOptions For(Score s) =>
        this with
        {
            Speed = Math.Clamp(Speed, .25, 2),
            LoopFrom = Loop && LoopFrom < s.Bars.Count ? LoopFrom : -1,
            LoopTo = Loop ? Math.Min(s.Bars.Count - 1, LoopTo) : -1,
            Increase = Math.Clamp(Increase, 0, 20),
            PlaysPerBar = Loop && LoopFrom < s.Bars.Count ? Math.Clamp(PlaysPerBar, 1, 4) : 1,
        };
}

public readonly record struct PlayState(
    bool Running,
    double Step,
    int CountDown,
    int Repeats,
    double Speed,
    bool Finished,
    bool Audible,
    int BarPass,
    double LeadSteps
);

/// <summary>
/// One sample clock drives all notes, bar transitions, count-in and clicks.
/// The view only polls snapshots. No UI timer is used to schedule music.
/// </summary>
public sealed class Player
{
    public const int Rate = 44100;
    readonly Lock gate = new();
    readonly Instrument.Voice[] voices = new Instrument.Voice[12];
    readonly Score score;
    PlayOptions options;
    int next,
        count,
        repeats,
        playingBar,
        barPass = 1;
    double position,
        countRemaining;
    int clickIndex;
    float[] click = [];
    bool running,
        finished;
    float level = .72f;
    static readonly float[] strong = Pulse(1560),
        weak = Pulse(1040);

    public Player(Score s, PlayOptions? settings = null)
    {
        score = s;
        options = (settings ?? new()).For(s);
        if (options.Loop)
            Seek(options.LoopFrom * s.BarSize);
    }

    public double Volume
    {
        get
        {
            lock (gate)
                return level;
        }
        set
        {
            lock (gate)
                level = (float)Math.Clamp(value, 0, 1);
        }
    }
    public PlayState State
    {
        get
        {
            lock (gate)
                return new(
                    running,
                    position,
                    count,
                    repeats,
                    options.Speed,
                    finished,
                    running || voices.Any(v => v.Active) || clickIndex < click.Length,
                    barPass,
                    count > 0 ? (count - 1) * score.Pulse + countRemaining : 0
                );
        }
    }

    public void Configure(PlayOptions value)
    {
        lock (gate)
        {
            value = value.For(score);
            bool loopChanged =
                value.LoopFrom != options.LoopFrom
                || value.LoopTo != options.LoopTo
                || value.PlaysPerBar != options.PlaysPerBar;
            options = value;
            if (loopChanged)
            {
                repeats = 0;
                barPass = 1;
                if (options.Loop && (position < Start || position >= End))
                    Seek(Start);
            }
        }
    }

    int Start => options.Loop ? options.LoopFrom * score.BarSize : 0;
    int End => options.Loop ? (options.LoopTo + 1) * score.BarSize : score.TotalSteps;
    double SamplesPerStep => 15.0 * Rate / (score.Bpm * options.Speed);

    public void Play()
    {
        lock (gate)
        {
            if (running)
                return;
            if (position < Start || position >= End || finished)
                Seek(Start);
            running = true;
            finished = false;
            if (options.CountIn)
            {
                count = score.BarSize / score.Pulse;
                countRemaining = score.Pulse;
                Tick(true);
            }
            else
                Resume();
        }
    }

    void Resume()
    {
        int step = (int)position;
        playingBar = step / score.BarSize;
        next = step;
        if (step >= score.TotalSteps)
            return;
        Hit? h = score.Bars[step / score.BarSize].At(step % score.BarSize);
        // Starting on the exact onset lets Trigger schedule the attack. A seek
        // inside a held note should sound only its remaining duration.
        if (Math.Abs(position - step) < 1e-6 && (h == null || h.Step == step % score.BarSize))
            return;
        next++;
        if (h != null && !options.MuteGuitar)
            Strike(h, Math.Max(.25, h.End - position % score.BarSize));
    }

    public void Pause()
    {
        lock (gate)
        {
            running = false;
            count = 0;
            Silence();
        }
    }

    public void Seek(double step)
    {
        lock (gate)
        {
            Silence();
            count = 0;
            finished = false;
            barPass = 1;
            position = Math.Clamp(step, 0, score.TotalSteps);
            if (options.Loop && running && (position < Start || position >= End))
                position = Start;
            next = (int)Math.Ceiling(position);
            if (running && position < End)
                Resume();
        }
    }

    void Silence()
    {
        Array.Clear(voices);
        clickIndex = click.Length;
    }

    public void Audition(Tone[] tones, int velocity = 94)
    {
        lock (gate)
        {
            if (running)
                return;
            Silence();
            Strike(new(0, 4, tones, velocity), Rate * 1.8 / SamplesPerStep);
        }
    }

    void Strike(Hit hit, double length)
    {
        double gain = hit.Velocity / 112.0 * .91 / Math.Sqrt(hit.Notes.Length);
        int duration = (int)
            Math.Min(Rate * 6, SamplesPerStep * length + Math.Min(.21 * Rate, SamplesPerStep * 1.5));
        foreach (var t in hit.Notes)
        {
            int i = t.String - 1;
            voices[i + 6] = voices[i];
            voices[i + 6].ReleaseNow();
            int delay = hit.Notes.Length < 4 ? 0 : (6 - t.String) * 160;
            voices[i].Start(t.Pitch(score.Capo), gain, duration, delay);
        }
    }

    static float[] Pulse(double hz)
    {
        var result = new float[Rate / 24];
        for (int i = 0; i < result.Length; i++)
            result[i] = (float)(.36 * Math.Sin(2 * Math.PI * i * hz / Rate) * Math.Exp(-110.0 * i / Rate));
        return result;
    }

    // The practice instrument uses natural nylon samples. For tuning, use a
    // mathematically stable A440 reference independent of a sample's attack.
    public void Reference(int midi)
    {
        if (midi is < 40 or > 88)
            throw new ArgumentOutOfRangeException(nameof(midi));
        var samples = new float[2 * Rate];
        double delta = Math.Tau * Guitar.Hertz(midi) / Rate;
        for (int i = 0; i < samples.Length; i++)
        {
            double a = delta * i;
            double envelope =
                Math.Min(1, i / (Rate * .008))
                * Math.Exp(-i / (Rate * 1.25))
                * Math.Min(1, (samples.Length - i) / (Rate * .10));
            samples[i] = (float)(envelope * (.30 * Math.Sin(a) + .08 * Math.Sin(2 * a) + .035 * Math.Sin(3 * a)));
        }
        lock (gate)
        {
            if (running)
                return;
            Silence();
            click = samples;
            clickIndex = 0;
        }
    }

    void Tick(bool accent)
    {
        click = accent ? strong : weak;
        clickIndex = 0;
    }

    void ResolveBar()
    {
        // Keep the fractional overshoot so bar-by-bar practice never slips
        // against the metronome. Increase speed only after the entire range.
        if (options.PlaysPerBar > 1 && next >= (playingBar + 1) * score.BarSize)
        {
            if (barPass < options.PlaysPerBar)
            {
                next -= score.BarSize;
                position -= score.BarSize;
                barPass++;
            }
            else
                barPass = 1;
        }
        if (next >= End)
        {
            if (!options.Loop)
            {
                position = End;
                running = false;
                finished = true;
                return;
            }
            position = Start + (position - End);
            next = Start;
            repeats++;
            if (options.Increase > 0 && options.Speed < 1)
                options = options with { Speed = Math.Min(1, options.Speed + options.Increase / 100.0) };
        }
        playingBar = next / score.BarSize;
    }

    void Trigger()
    {
        ResolveBar();
        if (!running)
            return;
        int step = next % score.BarSize;
        if (options.Click && step % score.Pulse == 0)
            Tick(step == 0);
        if (!options.MuteGuitar)
        {
            foreach (var h in score.Bars[playingBar].Hits)
                if (h.Step == step)
                {
                    Strike(h, h.Length);
                    break;
                }
        }
        next++;
    }

    public void Render(Span<float> output)
    {
        lock (gate)
        {
            double delta = 1 / SamplesPerStep;
            for (int i = 0; i < output.Length; i++)
            {
                if (running)
                {
                    if (count > 0)
                    {
                        countRemaining -= delta;
                        if (countRemaining <= 0)
                        {
                            countRemaining += score.Pulse;
                            if (--count == 0)
                                Resume();
                            else
                                Tick(false);
                        }
                    }
                    else
                    {
                        if (position >= next)
                        {
                            Trigger();
                            delta = 1 / SamplesPerStep;
                        }
                        if (running)
                            position += delta;
                    }
                }
                float sample = clickIndex < click.Length ? click[clickIndex++] : 0;
                for (int j = 0; j < voices.Length; j++)
                    if (voices[j].Active)
                        sample += voices[j].Next();
                sample *= level * 1.32f;
                // Smooth limiting avoids clicks when strumming several strings.
                output[i] = sample / (1 + .32f * Math.Abs(sample));
                output[i] = Math.Clamp(output[i], -1, 1);
            }
            // A buffer can end exactly on a repeat. Publish the new step
            // and pass together so the display never visits the following
            // measure for one frame. Leave the attack for the next sample.
            if (running && count == 0 && options.Loop && position >= next)
                ResolveBar();
        }
    }

    public static void ExportWav(Score song, Stream output, CancellationToken token = default)
    {
        long samples = (long)Math.Ceiling((song.Seconds + .4) * Rate);
        int bytes = checked((int)samples * 2);
        using var file = new BinaryWriter(output, System.Text.Encoding.ASCII, true);
        file.Write("RIFF"u8);
        file.Write(bytes + 36);
        file.Write("WAVEfmt "u8);
        file.Write(16);
        file.Write((short)1);
        file.Write((short)1);
        file.Write(Rate);
        file.Write(Rate * 2);
        file.Write((short)2);
        file.Write((short)16);
        file.Write("data"u8);
        file.Write(bytes);
        var player = new Player(song) { Volume = .92 };
        player.Play();
        float[] buffer = new float[8192];
        short[] shorts = new short[buffer.Length];
        for (long start = 0; start < samples; start += buffer.Length)
        {
            token.ThrowIfCancellationRequested();
            int n = (int)Math.Min(buffer.Length, samples - start);
            player.Render(buffer.AsSpan(0, n));
            for (int i = 0; i < n; i++)
                shorts[i] = (short)(buffer[i] * 32767);
            file.Write(MemoryMarshal.AsBytes(shorts.AsSpan(0, n)));
        }
    }
}
