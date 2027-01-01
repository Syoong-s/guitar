using System.Windows.Automation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace FretStudio;

internal sealed partial class MainWindow
{
    // A cue is shared by the score and the local recording. Keep it separate
    // from the moving playhead so a second listen starts at the same place.
    sealed class PreviewPlayer : IDisposable
    {
        readonly MainWindow owner;
        readonly Button play;
        readonly Func<Score> get;
        readonly ScoreView? surface;
        Button? source,
            guitar,
            comparison,
            activeSource,
            duet;
        Score? lead,
            rhythm;

        sealed class StemProvider(GuitarPreview clip, int start) : ISampleProvider
        {
            int position = start;
            public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Transcriber.SampleRate, 2);

            public int Read(float[] buffer, int offset, int count)
            {
                int frames = clip.ReadStereo(position, buffer.AsSpan(offset, count));
                position += frames;
                return frames * 2;
            }
        }

        Player? audition;
        WaveOutEvent? output;
        RecordingSource? recording;
        RecordingSource.Start? recent;
        public int Cue { get; private set; }
        public Action<double>? PositionChanged { get; set; }

        public PreviewPlayer(MainWindow owner, Button play, Func<Score> selected, ScoreView? surface = null)
        {
            this.owner = owner;
            this.play = play;
            this.surface = surface;
            get = selected;
            play.Click += (_, _) =>
            {
                if (audition is { Paired: false })
                    Stop();
                else
                    Play();
            };
            if (surface != null)
                surface.Selected += (bar, step) =>
                {
                    SetCue(bar * get().BarSize + step);
                    Play();
                };
        }

        public void Duo(Button button, Score solo, Score backing)
        {
            duet = button;
            lead = solo;
            rhythm = backing;
            button.Click += (_, _) =>
            {
                if (audition?.Paired == true)
                    Stop();
                else
                    Play(true);
            };
        }

        public void SetCue(int step)
        {
            if (audition != null || activeSource != null)
                Stop();
            var score = get();
            Cue = Math.Clamp(step, 0, score.TotalSteps - 1);
            surface?.Move(Cue / score.BarSize, Cue % score.BarSize, true);
            PositionChanged?.Invoke(score.TimeAt(Cue));
        }

        public void Original(Button button, string file, double origin)
        {
            source = button;
            Listen(button, origin, seconds => new RecordingSource(file, seconds, recent));
        }

        public void Isolated(Button button, Func<GuitarPreview> selected, double origin)
        {
            guitar = button;
            Listen(button, origin, seconds =>
            {
                var clip = selected();
                if (seconds >= clip.Seconds)
                    throw new InvalidDataException("这个位置已超出分离音频的长度。");
                return new StemProvider(clip, (int)(seconds * Transcriber.SampleRate));
            });
        }

        public void Compare(Button button, Func<GuitarPreview> selected, double origin)
        {
            comparison = button;
            button.ToolTip = "戴上耳机，左耳听分离吉他，右耳听谱面回放。两边从同一位置开始。";
            Listen(button, origin, _ => new ComparisonSource(get(), Cue, selected(), origin));
        }

        string listenLabel = "听吉他";

        public void Part(GuitarPart part)
        {
            listenLabel = part switch
            {
                GuitarPart.Lead => "听主音",
                GuitarPart.Rhythm => "听节奏",
                _ => "听吉他",
            };
            if (guitar == null)
                return;
            guitar.Content = H(new Controls.Icon("guitar", 15).Space(r: 7), Txt(listenLabel, 13));
            AutomationProperties.SetName(guitar, listenLabel);
            guitar.ToolTip = part == GuitarPart.Mix ? "试听吉他合轨" : "单独试听所选声部的分离录音";
        }

        void Listen(Button button, double origin, Func<double, ISampleProvider> open)
        {
            button.Click += async (_, _) =>
            {
                bool stop = activeSource == button;
                Stop();
                if (stop)
                    return;
                try
                {
                    var score = get();
                    double seconds = origin + score.TimeAt(Cue);
                    var input = open(seconds);
                    activeSource = button;
                    if (button == guitar)
                        AutomationProperties.SetName(button, "停止吉他");
                    button.Content = H(
                        new Controls.Icon("square", 14).Space(r: 7),
                        Txt(
                            button == guitar ? "停止吉他"
                                : button == comparison ? "停止"
                                : "停止原音",
                            13
                        )
                    );
                    if (input is RecordingSource opening)
                    {
                        recording = opening;
                        try
                        {
                            await opening.Ready;
                        }
                        catch (Exception) when (recording != opening)
                        {
                            return;
                        }
                        if (recording != opening)
                            return;
                        recent = opening.Prefix;
                    }
                    output = new WaveOutEvent { DesiredLatency = 100, NumberOfBuffers = 3 };
                    var provider = new VolumeSampleProvider(input) { Volume = (float)owner.Prefs.Volume };
                    var sink = new SampleToWaveProvider16(provider);
                    int bytes = sink.WaveFormat.AverageBytesPerSecond;
                    output.Init(sink);
                    output.Play();
                    owner.auxTick = () =>
                    {
                        try
                        {
                            if (output?.PlaybackState != PlaybackState.Playing)
                            {
                                var failure = recording?.Error;
                                Stop();
                                if (failure != null)
                                    owner.Warn(Friendly(failure));
                                return;
                            }
                            double time = seconds + output.GetPosition() / (double)bytes;
                            PositionChanged?.Invoke(time - origin);
                            int step = Math.Clamp(
                                (int)(score.StepAt(time - origin) + 1e-6),
                                0,
                                score.TotalSteps - 1
                            );
                            surface?.Move(step / score.BarSize, step % score.BarSize, true);
                        }
                        catch (Exception e) when (e is NAudio.MmException or InvalidOperationException)
                        {
                            Stop();
                            owner.Warn(Friendly(e));
                        }
                    };
                    owner.clock.Start();
                }
                catch (Exception ex)
                {
                    Stop();
                    owner.Warn(Friendly(ex));
                }
            };
        }

        void Play(bool together = false)
        {
            Stop();
            try
            {
                var score = together ? lead! : get();
                audition = new Player(score, partner: together ? rhythm : null) { Volume = owner.Prefs.Volume };
                audition.Seek(Cue);
                audition.Play();
                if (!owner.Testing)
                    owner.sound.Start(audition);
                if (together)
                {
                    duet!.Content = H(new Controls.Icon("square", 13).Space(r: 6), Txt("停止合奏", 12));
                    AutomationProperties.SetName(duet, "停止合奏");
                }
                else
                    play.Content = H(new Controls.Icon("square", 14).Space(r: 6), Txt("停止试听", 13));
                owner.auxTick = () =>
                {
                    if (audition == null)
                        return;
                    var state = owner.sound.Presented(audition.State);
                    PositionChanged?.Invoke(score.TimeAt(state.Step));
                    int step = Math.Clamp((int)state.Step, 0, score.TotalSteps - 1);
                    surface?.Move(step / score.BarSize, step % score.BarSize, true);
                    if (!state.Audible)
                        Stop();
                };
                owner.clock.Start();
            }
            catch (Exception ex)
            {
                Stop();
                owner.Warn(Friendly(ex));
            }
        }

        public void Stop()
        {
            bool wasPlaying = audition != null || activeSource != null;
            owner.clock.Stop();
            owner.auxTick = null;
            audition?.Pause();
            audition = null;
            owner.sound.Dispose();
            recording?.Dispose();
            recording = null;
            output?.Stop();
            output?.Dispose();
            output = null;
            play.Content = H(
                new Controls.Icon("play", 15).Space(r: 7),
                Txt(surface == null ? "试听" : "试听曲谱", 13)
            );
            activeSource = null;
            if (duet != null)
            {
                duet.Content = H(new Controls.Icon("play", 14).Space(r: 6), Txt("双谱合奏", 12));
                AutomationProperties.SetName(duet, "双谱合奏");
            }
            if (guitar != null)
            {
                guitar.Content = H(new Controls.Icon("guitar", 15).Space(r: 7), Txt(listenLabel, 13));
                AutomationProperties.SetName(guitar, listenLabel);
            }
            if (source != null)
                source.Content = H(new Controls.Icon("headphones", 15).Space(r: 7), Txt("听原音", 13));
            if (comparison != null)
                comparison.Content = H(new Controls.Icon("audio-lines", 15).Space(r: 7), Txt("对听", 13));
            if (wasPlaying && PositionChanged != null)
            {
                var score = get();
                surface?.Move(Cue / score.BarSize, Cue % score.BarSize, true);
                PositionChanged(score.TimeAt(Cue));
            }
        }

        public void Dispose()
        {
            Stop();
            recent = null;
        }
    }
}
