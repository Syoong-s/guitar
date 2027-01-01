using System.Runtime.InteropServices;
using FretStudio.Music;

namespace FretStudio.Audio;

/// <summary>Lazy sample banks. Alternating electric pick attacks share the same tuning.</summary>
internal static class Instrument
{
    internal sealed record Sample(int Key, short[] Data);

    static readonly Lazy<Sample[]> Nylon = new(() => Load("nylon")),
        Clean = new(() => Load("clean")),
        Drive = new(() => Load("drive"));

    static Sample[] Bank(GuitarSound sound) =>
        sound switch
        {
            GuitarSound.Nylon => Nylon.Value,
            GuitarSound.Overdrive => Drive.Value,
            _ => Clean.Value,
        };

    internal static void Prepare(GuitarSound sound) => _ = Bank(sound);

    static Sample[] Load(string name)
    {
        using var stream = typeof(Instrument).Assembly.GetManifestResourceStream($"Assets.{name}.bin")!;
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
        var lookup = new Sample[256];
        for (int key = 0; key < 128; key++)
        {
            var first = samples.MinBy(s => Math.Abs(s.Key - key))!;
            lookup[key] = first;
            lookup[key + 128] = samples.Last(s => s.Key == first.Key);
        }
        return lookup;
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

        // pack-electric.py aligns the end to the steady part at 1.5 s.
        // The last PCM value repeats the first loop sample for interpolation.
        const int LoopStart = 33075;
        int loopSize;
        double decay,
            decayStep;
        short[]? contour;
        byte[]? pressure;
        double volumeStep,
            volumePhase;
        double bendStep,
            phase;
        int tail;
        ElectricString fitted;
        internal float Mid,
            Side,
            Ambient;
        static readonly double[] Scale = Enumerable
            .Range(-PlayedTone.SlideLimit, PlayedTone.SlideLimit * 2 + 1)
            .Select(i => Math.Pow(2, i / 1200d))
            .ToArray();
        public bool Active => sample != null;

        public void Start(
            int key,
            double gain,
            int duration,
            int offset,
            GuitarSound sound = GuitarSound.Nylon,
            bool alternate = false,
            short[]? bend = null,
            int skipped = 0,
            byte[]? expression = null,
            byte[]? harmonics = null,
            double fraction = 1,
            sbyte pan = 0,
            byte spread = 0
        )
        {
            Mid = 1;
            Side = Ambient = 0;
            if (harmonics != null && (pan != 0 || spread != 0))
            {
                float power = Math.Clamp(pan * .01f, -.97f, .97f);
                Ambient = Math.Min(.53f, spread * .0099f);
                float dry = .5f * MathF.Sqrt(1 - Ambient * Ambient);
                float left = dry * MathF.Sqrt(1 - power),
                    right = dry * MathF.Sqrt(1 + power);
                Mid = right + left;
                Side = right - left;
            }
            fitted.Start(harmonics, key, skipped, duration, fraction, alternate, PlayedTone.Wide(bend));
            var basis = Bank(sound)[key + (alternate ? 128 : 0)];
            sample = basis.Data;
            ratio = .5 * Math.Pow(2, (key - basis.Key) / 12.0);
            cursor = skipped * ratio;
            loopSize = sound == GuitarSound.Nylon ? 0 : sample.Length - LoopStart - 1;
            if (loopSize > 0 && cursor >= sample.Length - 1)
                cursor = LoopStart + (cursor - LoopStart) % loopSize;
            // Continue the note, never its pick. Keep long bends audible
            // at practice speeds, including a seek into the middle of one.
            double hold = LoopStart / ratio;
            decayStep =
                (sound == GuitarSound.Overdrive ? .54 : .76)
                / Math.Max(2.6 * Player.Rate, duration + skipped - hold);
            decay = (skipped - hold) * decayStep;
            contour = bend;
            bendStep = (bend?.Length - 1 ?? 0) / (double)Math.Max(1, duration + skipped);
            phase = skipped * bendStep;
            pressure = expression;
            volumeStep = (expression?.Length - 1 ?? 0) / (double)Math.Max(1, duration + skipped);
            volumePhase = skipped * volumeStep;
            tail = skipped > 0 ? 160 : 0;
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
            if (loopSize > 0 && cursor >= sample.Length - 1)
                cursor -= loopSize;
            int i = (int)cursor;
            if (i + 1 >= sample.Length || remaining <= 0)
            {
                sample = null;
                return 0;
            }
            float value = sample[i] + (float)(cursor - i) * (sample[i + 1] - sample[i]);
            double pitchRatio = 1;
            if (contour is { Length: >= 2 } curve)
            {
                int point = Math.Min(curve.Length - 2, (int)phase);
                double u = Math.Min(1, phase - point);
                pitchRatio =
                    (1 - u) * Scale[PlayedTone.SlideLimit + curve[point]]
                    + u * Scale[PlayedTone.SlideLimit + curve[point + 1]];
                phase += bendStep;
            }
            cursor += ratio * pitchRatio;
            if (fitted.Active)
                value = fitted.Next((float)pitchRatio, value);
            if (pressure is { Length: >= 2 } dynamics)
            {
                int point = Math.Min(dynamics.Length - 2, (int)volumePhase);
                double u = Math.Min(1, volumePhase - point);
                float env = (float)(((1 - u) * dynamics[point] + u * dynamics[point + 1]) / 127);
                value *= fitted.Active ? env * (1.04f - .04f * env) : env;
                volumePhase += volumeStep;
            }
            if (tail > 0)
                value *= 1 - tail-- / 160f;
            if (!fitted.Active && loopSize > 0 && (decay += decayStep) > 0)
                value *= (float)(1 - decay);
            if (remaining < Fade)
                value *= remaining / (float)Fade;
            remaining--;
            return value * volume;
        }

        // A fitted string already contains the measured release. Use
        // just enough ramp to suppress a click on the final samples.
        int Fade => fitted.Active ? 375 : Release;

        public void ReleaseNow() => remaining = Math.Min(remaining, Fade);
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
    readonly Instrument.Voice[] voices;
    readonly Score? partner;
    internal bool Paired => partner != null;
    readonly Score score;
    readonly PerformanceMap? performance;
    readonly GuitarRoom? room;
    readonly GuitarImage? image;
    internal bool Stereo => image != null;
    readonly bool[] alternate = new bool[12];
    int scheduled;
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

    public Player(Score s, PlayOptions? settings = null, Score? partner = null)
    {
        score = s;
        this.partner = partner;
        performance = PerformanceMap.Build(s, partner, forPlayback: true);
        voices = new Instrument.Voice[partner == null ? 12 : 24];
        room = s.HasTone || partner?.HasTone == true ? new GuitarRoom() : null;
        if (room != null && performance?.Notes.Any(n => n.Pan != 0 || n.Spread != 0) == true)
            image = new();
        Instrument.Prepare(s.MatchTone ? GuitarSound.Clean : s.Sound);
        if (partner != null)
            Instrument.Prepare(partner.MatchTone ? GuitarSound.Clean : partner.Sound);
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

    PlayState Snapshot() =>
        new(
            running,
            position,
            count,
            repeats,
            options.Speed,
            finished,
            running || voices.Any(v => v.Active) || clickIndex < click.Length || room?.Active == true,
            barPass,
            count > 0 ? (count - 1) * score.Pulse + countRemaining : 0
        );

    public PlayState State
    {
        get
        {
            lock (gate)
                return Snapshot();
        }
    }

    // A callback can contain part of a count-in, a new tempo or a repeat.
    // Remember each change at the frame on which the player actually made it.
    internal readonly record struct ClockPoint(int Frame, PlayState State, double StepsPerFrame)
    {
        internal PlayState At(int frame)
        {
            if (!State.Running)
                return State;
            double elapsed = (frame - Frame) * StepsPerFrame;
            return State.LeadSteps > 0
                ? State with
                {
                    LeadSteps = Math.Max(0, State.LeadSteps - elapsed),
                }
                : State with
                {
                    Step = State.Step + elapsed,
                };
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
            if (value.MuteGuitar && !options.MuteGuitar)
            {
                room?.Reset();
                image?.Reset();
                foreach (ref var voice in voices.AsSpan())
                    voice.ReleaseNow();
            }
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
    double SamplesPerStep => 15.0 * Rate / (score.BpmAt((int)position / score.BarSize) * options.Speed);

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
        if (performance != null)
        {
            next = (int)Math.Ceiling(position);
            scheduled = performance.Locate(position);
            if (!options.MuteGuitar)
                performance.Resume(position, scheduled, Start, PlayNote);
            return;
        }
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
        room?.Reset();
        image?.Reset();
        Array.Clear(voices);
        Array.Clear(alternate);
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

    // Click audition is a performance of this written attack. Keep the
    // selected guitarist's stagger, dynamics and pitch paths without
    // advancing the practice cursor or triggering the companion score.
    internal void AuditionHit(int bar, Hit hit, Tone? single = null)
    {
        if (performance == null || hit.Performance == null)
        {
            Audition(single is Tone only ? [only] : hit.Notes, hit.Velocity);
            return;
        }
        lock (gate)
        {
            if (running)
                return;
            Silence();
            int step = bar * score.BarSize + hit.Step;
            int first = performance.Locate(step - .5);
            double start = -1,
                unit = Rate / options.Speed;
            for (int i = first; i < performance.Notes.Length; i++)
            {
                var note = performance.Notes[i];
                if (note.Start > step + .5)
                    break;
                if (note.Written != step || note.String > 6 || single is Tone tone && note.String != tone.String)
                    continue;
                if (start < 0)
                    start = note.Start;
                int delay = Math.Max(0, (int)Math.Ceiling(unit * performance.Elapsed(start, note.Start) - 1e-8));
                int length = (int)Math.Round(unit * note.Seconds);
                if (length > 0)
                    StartVoice(note, length, 0, delay);
            }
        }
    }

    void Strike(Hit hit, double length)
    {
        double gain = hit.Velocity / 112.0 * .91 / Math.Sqrt(hit.Notes.Length);
        int duration = (int)
            Math.Min(
                Rate * (score.Sound == GuitarSound.Nylon ? 6 : 60),
                SamplesPerStep * length + Math.Min(.21 * Rate, SamplesPerStep * 1.5)
            );
        foreach (var t in hit.Notes)
        {
            int i = t.String - 1;
            voices[i + 6] = voices[i];
            voices[i + 6].ReleaseNow();
            int delay = hit.Notes.Length < 4 ? 0 : (6 - t.String) * 160;
            voices[i].Start(t.Pitch(score.Capo), gain, duration, delay, score.Sound, alternate[i]);
            alternate[i] = !alternate[i];
        }
    }

    void PlayNote(PerformanceMap.Note n)
    {
        double unit = Rate / options.Speed;
        int skipped = n.Start < position ? (int)(unit * performance!.Elapsed(n.Start, position)) : 0;
        int count = (int)Math.Round(unit * n.Seconds) - skipped;
        if (count < 1)
            return;
        // A strum may start just before a written downbeat. Seeking or
        // looping exactly there should still include its attack.
        if (n.Written == (int)position && position - n.Written < .001)
            skipped = 0;
        StartVoice(n, count, skipped, 0);
    }

    // HarmonicFit compresses peaks into MIDI velocity for editing and
    // export. Undo most of that compression when playing a fitted string.
    // Limit the inverse near velocity 127, where one step spans a large
    // range of input levels. Other instruments retain their usual gain.
    static double FittedGain(int velocity)
    {
        double height = velocity <= 91 ? velocity : 91 + 36 * Math.Log(36.0 / Math.Max(1, 127 - velocity));
        double scale = Math.Pow(height / 77, .19) * height / Math.Max(1, velocity);
        return 1 + .95f * (Math.Clamp(scale, .71, 2.16) - 1);
    }

    void StartVoice(PerformanceMap.Note n, int count, int skipped, int delay)
    {
        var source = n.String > 6 ? partner! : score;
        int stringIndex = n.String - 1;
        int i = n.String > 6 ? stringIndex + 6 : stringIndex;
        voices[i + 6] = voices[i];
        voices[i + 6].ReleaseNow();
        voices[i]
            .Start(
                n.Pitch,
                n.Gain * (source.MatchTone && n.Harmonics != null ? FittedGain(n.Velocity) : 1),
                count,
                delay,
                source.MatchTone ? GuitarSound.Clean : source.Sound,
                n.Alternate,
                n.Cents,
                skipped,
                n.Expression,
                source.MatchTone ? n.Harmonics : null,
                n.PlayedFraction,
                n.Pan,
                n.Spread
            );
    }

    void RepeatAt(int step)
    {
        if (performance == null)
            return;
        room?.Reset();
        image?.Reset();
        scheduled = performance.Locate(step - .49);
        foreach (ref var voice in voices.AsSpan())
            voice.ReleaseNow();
    }

    static float[] Pulse(double hz)
    {
        var result = new float[Rate / 24];
        for (int i = 0; i < result.Length; i++)
            result[i] = (float)(.36 * Math.Sin(2 * Math.PI * i * hz / Rate) * Math.Exp(-110.0 * i / Rate));
        return result;
    }

    // For tuning use a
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
                RepeatAt(next);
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
            RepeatAt(Start);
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
        if (!options.MuteGuitar && performance == null)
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

    public void Render(Span<float> output) => Render(output, false);

    static float Limit(float sample)
    {
        // Ease coincident string peaks up to full scale without clipping.
        float limited = sample / (1 + .32f * Math.Abs(sample));
        float excess = Math.Abs(limited) - .88f;
        return excess > 0 ? MathF.CopySign(.88f + .12f * excess / (.12f + excess), limited) : limited;
    }

    // A stereo frame still advances the score by exactly one sample.
    internal void Render(Span<float> output, bool stereo) => Render(output, stereo, null);

    internal void Render(Span<float> output, bool stereo, List<ClockPoint>? clock)
    {
        if (stereo && (output.Length & 1) != 0)
            throw new ArgumentException("请提供完整的左右声道采样。", nameof(output));
        lock (gate)
        {
            bool fitted = (score.MatchTone || partner?.MatchTone == true) && !options.MuteGuitar;
            if (!fitted)
                room?.Reset();
            bool wide = stereo && fitted && image != null;
            if (!wide)
                image?.Reset();
            double delta = 1 / SamplesPerStep;
            clock?.Clear();
            clock?.Add(new(0, Snapshot(), delta));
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
                            // The current frame consumed the last sample of the count.
                            clock?.Add(new((stereo ? i / 2 : i) + 1, Snapshot(), delta));
                        }
                    }
                    else
                    {
                        if (position >= next)
                        {
                            Trigger();
                            delta = 1 / SamplesPerStep;
                            clock?.Add(new(stereo ? i / 2 : i, Snapshot(), delta));
                        }
                        if (running)
                        {
                            if (performance != null)
                                while (
                                    scheduled < performance.Notes.Length
                                    && position + 1e-10 >= performance.Notes[scheduled].Start
                                )
                                {
                                    var note = performance.Notes[scheduled++];
                                    if (
                                        !options.MuteGuitar
                                        && note.Written < End
                                        && (
                                            barPass >= options.PlaysPerBar
                                            || note.Written < (playingBar + 1) * score.BarSize
                                        )
                                    )
                                        PlayNote(note);
                                }
                            position += delta;
                        }
                    }
                }
                float sample = 0,
                    side = 0,
                    ambient = 0;
                for (int j = 0; j < voices.Length; j++)
                {
                    ref var v = ref voices[j];
                    if (!v.Active)
                        continue;
                    float value = v.Next();
                    if (wide)
                    {
                        sample += value * v.Mid;
                        side += value * v.Side;
                        ambient += value * v.Ambient;
                    }
                    else
                        sample += value;
                }
                if (wide)
                    side = .95f * side + image!.Next(ambient);
                if (room != null && fitted)
                    sample = room.Next(sample);
                if (clickIndex < click.Length)
                    sample += click[clickIndex++];
                float gain = level * 1.32f;
                output[i] = Limit((sample - side) * gain);
                if (stereo)
                    output[++i] = Limit((sample + side) * gain);
            }
            // A buffer can end exactly on a repeat. Publish the new step
            // and pass together so the display never visits the following
            // measure for one frame. Leave the attack for the next sample.
            if (running && count == 0 && options.Loop && position >= next)
                ResolveBar();
        }
    }

    internal static int WaveFrames(Score song) => checked((int)Math.Ceiling((song.Seconds + .4) * Rate));

    public static void ExportWav(
        Score song,
        Stream output,
        CancellationToken token = default,
        Score? partner = null
    ) => RenderWave(song, output, token, partner, null);

    internal static void RenderWave(
        Score song,
        Stream output,
        CancellationToken token,
        Score? partner,
        Action<int>? progress
    )
    {
        token.ThrowIfCancellationRequested();
        long samples = WaveFrames(song);
        var player = new Player(song, partner: partner) { Volume = .92 };
        bool stereo = player.Stereo && (song.MatchTone || partner?.MatchTone == true);
        short channels = stereo ? (short)2 : (short)1;
        samples *= channels;
        int bytes = checked((int)samples * 2);
        using var file = new BinaryWriter(output, System.Text.Encoding.ASCII, true);
        file.Write("RIFF"u8);
        file.Write(bytes + 36);
        file.Write("WAVEfmt "u8);
        file.Write(16);
        file.Write((short)1);
        file.Write(channels);
        file.Write(Rate);
        file.Write(Rate * 2 * channels);
        file.Write((short)(2 * channels));
        file.Write((short)16);
        file.Write("data"u8);
        file.Write(bytes);
        player.Play();
        float[] buffer = new float[8192];
        short[] shorts = new short[buffer.Length];
        int previous = -1;
        for (long start = 0; start < samples; start += buffer.Length)
        {
            token.ThrowIfCancellationRequested();
            int n = (int)Math.Min(buffer.Length, samples - start);
            player.Render(buffer.AsSpan(0, n), stereo);
            for (int i = 0; i < n; i++)
                shorts[i] = (short)(buffer[i] * 32767);
            file.Write(MemoryMarshal.AsBytes(shorts.AsSpan(0, n)));
            if (progress != null)
            {
                int percent = (int)(100 * (start + n) / samples);
                if (percent > previous)
                    progress(previous = percent);
            }
        }
    }
}
