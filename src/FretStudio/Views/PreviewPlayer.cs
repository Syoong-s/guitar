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
        Button? source;
        Player? audition;
        WaveOutEvent? output;
        WaveStream? stream;
        public int Cue { get; private set; }

        public PreviewPlayer(MainWindow owner, Button play, Func<Score> selected, ScoreView? surface = null)
        {
            this.owner = owner;
            this.play = play;
            this.surface = surface;
            get = selected;
            play.Click += (_, _) =>
            {
                if (audition != null)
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

        public void SetCue(int step)
        {
            Stop();
            var score = get();
            Cue = Math.Clamp(step, 0, score.TotalSteps - 1);
            surface?.Move(Cue / score.BarSize, Cue % score.BarSize, true);
        }

        public void Original(Button button, string file, double origin)
        {
            source = button;
            button.Click += (_, _) =>
            {
                bool stop = output != null;
                Stop();
                if (stop)
                    return;
                try
                {
                    var score = get();
                    stream = AudioFiles.Open(file);
                    double seconds = origin + Cue * 15.0 / score.Bpm;
                    if (seconds >= stream.TotalTime.TotalSeconds)
                        throw new InvalidDataException("这个位置已超出原音长度，请选择较早的小节。");
                    if (stream.CanSeek && seconds > 0)
                        stream.CurrentTime = TimeSpan.FromSeconds(seconds);
                    output = new WaveOutEvent { DesiredLatency = 100, NumberOfBuffers = 3 };
                    var provider = new VolumeSampleProvider(stream.ToSampleProvider())
                    {
                        Volume = (float)owner.Prefs.Volume,
                    };
                    output.Init(new SampleToWaveProvider16(provider));
                    output.Play();
                    button.Content = H(new Controls.Icon("square", 14).Space(r: 7), Txt("停止原音", 13));
                    owner.auxTick = () =>
                    {
                        if (output.PlaybackState != PlaybackState.Playing)
                        {
                            Stop();
                            return;
                        }
                        double time = stream.CurrentTime.TotalSeconds - .10;
                        int step = Math.Clamp((int)((time - origin) * score.Bpm / 15), 0, score.TotalSteps - 1);
                        surface?.Move(step / score.BarSize, step % score.BarSize, true);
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

        void Play()
        {
            Stop();
            try
            {
                var score = get();
                audition = new Player(score) { Volume = owner.Prefs.Volume };
                audition.Seek(Cue);
                audition.Play();
                if (!owner.Testing)
                    owner.sound.Start(audition);
                play.Content = H(new Controls.Icon("square", 14).Space(r: 6), Txt("停止试听", 13));
                owner.auxTick = () =>
                {
                    if (audition == null)
                        return;
                    var state = audition.State;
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
            owner.clock.Stop();
            owner.auxTick = null;
            audition?.Pause();
            audition = null;
            owner.sound.Dispose();
            output?.Stop();
            output?.Dispose();
            stream?.Dispose();
            stream = null;
            output = null;
            play.Content = H(
                new Controls.Icon("play", 15).Space(r: 7),
                Txt(surface == null ? "试听" : "试听曲谱", 13)
            );
            if (source != null)
                source.Content = H(new Controls.Icon("headphones", 15).Space(r: 7), Txt("听原音", 13));
        }

        public void Dispose() => Stop();
    }
}
