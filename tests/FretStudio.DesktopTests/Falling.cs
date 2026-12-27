using System.Buffers.Binary;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using FretStudio;
using FretStudio.Audio;
using FretStudio.Music;
using FretStudio.Services;

internal static partial class Program
{
    static void Stage()
    {
        SetSize(1250, 840);
        w.Navigate(MainWindow.View.Practice);
        w.Jump(0);
        w.SetLoop(-1, -1);
        w.Prefs.ShowBoard = true;
        w.Prefs.PreviewNext = true;
        w.Prefs.LookAhead = 1;
        w.ChangeBoardMode(3);
        Pump();
        var rail = w.waterfall!;
        var neck = w.board!;
        Check(neck.IsVisible && rail.IsVisible && rail.Shown > 3, "dual falling view");
        var song = w.Song!;
        foreach (var tone in song.Bars[0].Hits[0].Notes)
            Check(neck.Hit(neck.Center(tone)) == tone, "open and fretted strings");
        double Before(int target)
        {
            for (int i = 0; i < rail.Shown; i++)
            {
                var (area, bar, step) = rail.Marker(i);
                if (step == target && bar == 0)
                    return area.Top + area.Height * .5;
            }
            throw new InvalidOperationException("missing falling note");
        }
        var y = Before(2);
        Check(y < rail.StrikeY && Math.Abs(Before(0) - rail.StrikeY) < .01, "first notes at line");
        w.Engine!.Seek(.65);
        w.RefreshPractice();
        Pump();
        Check(Before(2) > y && Before(2) < rail.StrikeY, "continuous fall between song steps");
        w.Jump(0, 2);
        Pump();
        Check(Math.Abs(Before(2) - rail.StrikeY) < .01, "falls exactly on time");
        w.Engine.Seek(11.28);
        w.RefreshPractice(true);
        KeyPress(Key.D);
        Capture("split", 1280, 810);
        Check(
            w.scoreView!.IsVisible
                && w.stageExpanded
                && rail.ActualHeight > 500
                && neck.ActualHeight < rail.ActualHeight * .6,
            "expanded score and neck"
        );
        KeyPress(Key.R);
        Capture("stage", 1280, 810);
        Check(
            !rail.IsVisible
                && !neck.IsVisible
                && w.guide!.IsVisible
                && w.guide.ActualHeight > 280
                && w.scoreView.IsVisible,
            "one playable surface in presentation view"
        );
        KeyPress(Key.R);
        Capture("waterfall", 1280, 810);
        Check(rail.IsVisible && !neck.IsVisible && !w.scoreView.IsVisible, "falling view only");
        Check(rail.ShowsChords && rail.UpcomingBar == 1, "show next chord without the score");
        w.SetLoop(0, 0);
        Pump();
        Check(rail.UpcomingBar == 0, "chord cue honors loop");
        w.SetLoop(-1, -1);
        w.Engine.Seek(11.28);
        w.RefreshPractice(true);
        w.ChangeTheme(true);
        Capture("waterfall-dark", 1050, 740);
        KeyPress(Key.Escape);
        KeyPress(Key.R);
        Capture("neck", 1250, 830);
        Check(!rail.IsVisible && neck.IsVisible, "neck only");
        KeyPress(Key.R);
        w.ChangeTheme(false);
        Check(rail.IsVisible && neck.IsVisible && !w.stageExpanded, "both again");
        w.SetLoop(0, 1, 0, 2);
        w.Jump(0, song.BarSize - 2);
        Pump();
        Check(
            Enumerable.Range(0, rail.Shown).Any(i => rail.Marker(i) is { Bar: 0, Step: 0 }),
            "lookahead wraps bar pass"
        );
        w.SetLoop(-1, -1);
        w.Jump(0);
        w.BoardDialog();
        Click("远");
        Click("应用");
        Check(w.Prefs.LookAhead == 2, "fall distance preference");
        w.BoardDialog();
        Click("标准");
        Click("应用");
        w.Jump(0);
        w.ChangeBoardMode(0);
        Console.WriteLine("PASS falling notes timing, clickable frets, drill preview, stage modes");
    }

    static void CheckInputFormats()
    {
        foreach (var rate in new[] { 22050, 44100, 48000 })
        foreach (var channels in new[] { 1, 2 })
        {
            // Use an unconnected first input for stereo interfaces.
            int frame = channels * 2;
            byte[] source = new byte[rate * frame];
            for (int i = 0; i < rate; i++)
            {
                short sample = (short)(14000 * Math.Sin(Math.Tau * Guitar.Hertz(50) * i / rate));
                BinaryPrimitives.WriteInt16LittleEndian(source.AsSpan(i * frame + frame - 2), sample);
            }
            var pcm = new float[ScoreFollower.Rate + 8];
            int written = 0;
            var adapter = new InputPcm(rate, channels, data =>
            {
                data.CopyTo(pcm.AsSpan(written));
                written += data.Length;
            });
            int block = frame * 1661;
            for (int off = 0; off < source.Length; off += block)
                adapter.Push(source.AsSpan(off, Math.Min(source.Length - off, block)));
            var note = Tuner.Detect(pcm.AsSpan(3300, Tuner.Samples));
            Check(
                Math.Abs(written - ScoreFollower.Rate) < 4
                    && note is { Midi: 50, Cents: > -5 and < 5 }
                    && pcm.Max() > .16f
                    && pcm.Min() < -.16f,
                $"input format {rate}/{channels}: {written} samples, {note}"
            );
        }
        Console.WriteLine("PASS mono and stereo packet conversion at 22.05, 44.1 and 48 kHz");
    }

    static void LiveFollow()
    {
        CheckInputFormats();
        SetSize(1280, 820);
        w.Navigate(MainWindow.View.Practice);
        w.ChangeBoardMode(0);
        var song = w.Song!;
        w.SetLoop(-1, -1);
        w.Jump(0);
        w.Prefs.AutoPage = false;
        KeyPress(Key.T);
        Check(w.ModalTitle == "演奏跟随" && w.Performance == null, "no mic until explicit consent");
        Click("选择输入设备");
        Check(w.ModalTitle == "选择输入设备", "input selection");
        Click("USB Audio · 吉他拾音器");
        Click("高");
        Click("开启麦克风并开始");
        var session = w.Performance!;
        Check(
            session != null && w.Prefs.InputSensitivity == 2 && w.Prefs.InputName.StartsWith("USB Audio"),
            "selected device"
        );
        var view = w.scoreView!;
        Check(view.OverlapPages && view.First == 0 && !w.Engine!.State.Running, "live starts silently");
        var expected = view.Capacity - 1;
        var player = new Player(song, new(Speed: .72));
        player.Play();
        var frames = new float[882];
        var input = new float[441];
        void Send()
        {
            player.Render(frames);
            for (int j = 0; j < input.Length; j++)
                input[j] = (frames[j * 2] + frames[j * 2 + 1]) * .11f;
            session!.Push(input);
            w.RefreshLive();
        }
        for (int i = 0; i < 2000 && view.Page == 0; i++)
            Send();
        Check(view.Page == 1 && view.First == expected && view.Active == expected, "live overlap and auto turn");
        for (int i = 0; i < 36; i++)
            Send();
        Capture("tracking", 1280, 820);
        Check(
            view.Active == expected && view.Step > 0 && w.guide!.Position > 0 && w.guide.Cues.Length > 0,
            "position and fingertip linked"
        );
        var step = session!.Position.Step;
        session.Push(new float[ScoreFollower.Rate * 2]);
        w.RefreshLive();
        Check(session.Position.State == TrackingState.Paused && step == session.Position.Step, "paused in silence");
        w.ChangeTheme(true);
        Capture("tracking-pause", 850, 580);
        w.ChangeTheme(false);
        for (int j = 0; j < 40; j++)
            Send();
        var review = session.Review();
        Console.WriteLine(
            $"Resumed step={step}->{session.Position.Step}, bar={expected}, state={session.Position.State}, matched={review?.Matched}, stops={string.Join(" / ", review?.Pauses ?? [])}"
        );
        Check(
            review != null && review.Pauses.Length == 1 && review.Pauses[0].Bar == expected,
            "pause review from real samples"
        );
        Check(Math.Abs(session.Position.Step - player.State.Step) <= 4, "resume without walking through silence");
        w.Jump(1);
        Check(w.Performance == session && session.Position.Step == song.BarSize, "manual correction keeps mic");
        KeyPress(Key.Space);
        Check(w.Performance == null && !view.OverlapPages && !w.Engine!.State.Running, "space releases input");
        Click("回顾");
        Check(w.ModalTitle == "本次跟随回顾", "open review");
        Click("慢练本节");
        Check(
            w.Options.Loop
                && w.Options.LoopFrom == expected
                && w.Options.LoopTo == expected
                && w.Options.Speed == review!.PracticeSpeed(song.Bpm)
                && !w.Engine!.State.Running,
            "one-click slow review"
        );
        w.SetLoop(-1, -1);
        w.SetSpeed(1);
        var old = view.Active;
        Send();
        Check(view.Active == old, "late disconnected sample ignored");
        w.Jump(0);
        KeyPress(Key.T);
        Click("选择输入设备");
        Click("Windows 默认输入");
        Click("标准");
        Click("逐音练习");
        Click("开启麦克风并开始");
        Check(w.Performance == null && !w.ModalOpen, "separate wait-for-note option");
        KeyPress(Key.Escape);
        w.Jump(0);
        KeyPress(Key.T);
        Click("开启麦克风并开始");
        w.SettingsDialog();
        Check(w.Performance == null, "settings releases mic");
        w.CloseModal();
        w.Prefs.AutoPage = true;
        w.Jump(0);
        KeyPress(Key.T);
        Click("开启麦克风并开始");
        w.WindowState = WindowState.Minimized;
        Pump();
        Check(w.Performance == null, "minimize releases input");
        w.WindowState = WindowState.Normal;
        Pump();
        w.TunerDialog();
        Click("选择输入设备");
        Click("内置麦克风");
        Check(w.ModalTitle == "调音器" && w.Prefs.InputName == "内置麦克风", "tuner device selection");
        Click("开启麦克风");
        Check(Button("关闭麦克风").IsEnabled, "tuner active");
        w.WindowState = WindowState.Minimized;
        Pump();
        w.WindowState = WindowState.Normal;
        Pump();
        Check(Button("开启麦克风").IsEnabled, "tuner suspended");
        Click("选择输入设备");
        Click("Windows 默认输入");
        w.CloseModal();
        w.Pause();
        Console.WriteLine(
            "PASS start and stop, sample-driven tracking at 72%, automatic page overlap, silent pause, manual anchor, privacy"
        );
    }
}
