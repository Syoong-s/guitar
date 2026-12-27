using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FretStudio.Audio;
using FretStudio.Music;

internal static partial class Program
{
    static void PrepareShifts(bool follow)
    {
        w.Pause();
        SetSize(1440, 900);
        w.ImportFile(Path.Combine(Path.GetDirectoryName(destination)!, "samples", "越岭练习曲.fret"));
        WaitUntil(() => w.ModalTitle == "导入曲谱", "open position study");
        Click("保存到曲谱库");
        Check(w.Song is { Title: "越岭练习曲", Seconds: 30 }, "wrong position study");
        w.ChangeTheme(true);
        w.Prefs.SmartFretboard = follow;
        w.Prefs.LeftHanded = false;
        w.Prefs.BoardEffect = 1;
        w.Prefs.BoardLabels = 1;
        w.Prefs.PreviewNext = true;
        w.Prefs.LookAhead = 1;
        w.ChangeBoardMode(0);
        w.SetSpeed(1);
        w.SetLoop(-1, -1);
        w.Jump(0);
        if (!w.stageExpanded)
            w.ToggleStage();
        w.TogglePlay();
        Pump();
    }

    // Render the same score, position and WPF tree as interactive playback.
    // Each video frame represents exactly 735 samples at the player clock.
    static void ShiftDemo(bool movie)
    {
        PrepareShifts(true);
        var song = w.Song!;
        var board = w.guide!;
        var engine = w.Engine!;
        var output = Path.Combine(Path.GetDirectoryName(destination)!, "shift-movie");
        const int fps = 60;
        if (movie)
            Directory.CreateDirectory(output);
        using var audio = movie ? File.Create(Path.Combine(output, "exercise.f32")) : null;
        var bitmap = movie ? new RenderTargetBitmap(1440, 900, 96, 96, PixelFormats.Pbgra32) : null;
        var samples = new float[Player.Rate / fps];
        var open = board.Center(new(6, 0));
        var previous = board.Window;
        int moving = 0;
        double peak = 0,
            energy = 0;
        var hits = new HashSet<(int, int)>();
        for (int frame = 0; frame < fps * song.Seconds; frame++)
        {
            w.RefreshPractice();
            Pump();
            w.UpdateLayout();
            var state = engine.State;
            int bar = (int)state.Step / song.BarSize;
            var current = song.Bars[bar].At((int)state.Step % song.BarSize);
            Check(
                board.Position == state.Step
                    && current != null
                    && board.Cues.Length > 0
                    && board.Cues[0].Depth == 0
                    && board.Cues[0].Hit == current,
                "score and playback disagree at " + frame
            );
            Check(
                w.scoreView!.Active == bar && w.scoreView.First <= bar && w.scoreView.Last >= bar,
                "page missed current chord"
            );
            hits.Add((bar, current!.Step));
            Check(open == board.Center(new(6, 0)), "open string moved with the neck");
            var pose = board.Window;
            foreach (var cue in board.Cues)
            {
                if (cue.Due > 4)
                    break;
                foreach (var tone in cue.Hit.Notes)
                    Check(board.Hit(board.Center(tone)) == tone, "missed current or upcoming fret at " + frame);
            }
            double delta = Math.Max(Math.Abs(pose.Left - previous.Left), Math.Abs(pose.Right - previous.Right));
            if (delta > .0001)
                moving++;
            peak = Math.Max(peak, delta);
            previous = pose;
            if (frame is 60 or 1020 or 1200 or 1560)
            {
                Console.WriteLine($"t={frame / fps}s window {pose.Left + 1:F1}–{pose.Right:F1}");
                Capture("shift-" + frame / fps, 1440, 900);
            }
            if (frame == 1020)
                Check(board.FirstFret >= 11 && board.LastFret >= 19 && pose.Width <= 9, "no high close-up");
            if (frame == 1200)
                Check(board.FirstFret == 1 && board.LastFret >= 19, "both positions needed for the return");
            if (frame >= 1470 && frame <= 1650)
                Check(pose.Width >= 15, "unnecessary zoom in a brief excursion");
            if (movie)
                SaveFrame(bitmap!, w.Surface, Path.Combine(output, $"frame{frame:0000}.png"));
            engine.Render(samples);
            foreach (var value in samples)
                energy += value * value;
            if (audio != null)
                audio.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
            if (movie && frame % 300 == 0)
                Console.WriteLine($"Rendered {frame} of {song.Seconds * fps}");
        }
        engine.Render(samples);
        Check(
            engine.State.Finished && hits.Count == song.Bars.Sum(b => b.Hits.Count) && energy > 1,
            "incomplete study"
        );
        Check(peak < .75 && moving is > 200 and < 900, "camera stability");
        w.Pause();
        Console.WriteLine(
            $"PASS {hits.Count} attacks, {moving}/1800 moving frames, peak edge delta {peak:F3} frets"
        );
        ShiftControls();
        ShiftFollowing();
    }

    static void ShiftControls()
    {
        var board = w.guide!;
        void Toggle(bool enable, bool cancel = false)
        {
            w.BoardDialog();
            Pump();
            var toggle = Tree(Sheet())
                .OfType<CheckBox>()
                .Single(x => AutomationProperties.GetName(x) == "智能跟随指板");
            toggle.IsChecked = enable;
            if (cancel)
                w.CancelModal();
            else
                Click("应用");
            Pump();
        }
        w.Jump(6);
        Toggle(false, true);
        Check(w.Prefs.SmartFretboard && board.FirstFret >= 11, "cancel changed preference");
        Toggle(false);
        Check(!w.Prefs.SmartFretboard && board.FirstFret == 1 && board.LastFret == 19, "fixed view");
        Toggle(true);
        Check(w.Prefs.SmartFretboard && board.FirstFret >= 11, "restore smart view");
        w.Engine!.Seek(132.2);
        w.TogglePlay();
        Pump();
        var before = board.Window;
        w.SetSpeed(1.1);
        Pump();
        Check(board.Window == before, "instant zoom on speed hotkey");
        var block = new float[Player.Rate / 60];
        for (int i = 0; i < 60; i++)
        {
            if (i is 4 or 9)
                w.SetSpeed(w.Options.Speed + .05);
            w.Engine.Render(block);
            w.RefreshPractice();
            Pump();
            Check(Math.Abs(board.Window.Right - before.Right) < .7, "jump after repeated speed keys");
            before = board.Window;
        }
        w.Pause();
        w.SetSpeed(1);
        foreach (var (width, height) in new[] { (840, 580), (1440, 900) })
        foreach (bool mirror in new[] { false, true })
        foreach (int style in new[] { 0, 1, 2 })
        {
            SetSize(width, height);
            w.Prefs.LeftHanded = mirror;
            w.Prefs.BoardEffect = style;
            w.Engine!.Seek(120.3);
            w.RefreshPractice(true);
            Pump();
            var pose = board.Window;
            Check(pose.Left > 0 && pose.Width > 9, "fractional zoom required");
            for (int s = 1; s <= 6; s++)
            for (int f = board.FirstFret; f <= board.LastFret; f++)
            {
                var tone = new Tone(s, f);
                Check(board.Hit(board.Center(tone)) == tone, "hit during zoom or mirror");
            }
            w.RefreshPractice(true);
            Pump();
            Check(board.Window == pose, "paused neck moved");
            var next = board.Cues[1];
            Check(
                board.Activate(board.Center(next.Hit.Notes[0]))
                    && w.Engine.State.Step == next.Bar * w.Song!.BarSize + next.Hit.Step,
                "seek from moving cue"
            );
            Pump();
        }
        w.SetLoop(6, 7);
        Pump();
        Check(board.FirstFret >= 12 && board.LastFret >= 19, "fit just the selected high passage");
        Console.WriteLine(
            "PASS smart/fixed preference, pause, mirror, three styles, resize, cue click and A-B loop"
        );
    }

    static void ShiftFollowing()
    {
        w.SetLoop(-1, -1);
        w.Jump(0);
        w.StartFollow();
        Click("开启麦克风并开始");
        var session = w.Performance!;
        var board = w.guide!;
        var song = w.Song!;
        var player = new Player(song);
        var raw = new FretMotion(song, w.Options);
        var previous = board.Window;
        var predicted = previous;
        var output = new float[1324];
        var input = new float[662];
        player.Play();
        double peak = 0,
            unfiltered = 0;
        static double Change(FretWindow a, FretWindow b) =>
            Math.Max(Math.Abs(a.Left - b.Left), Math.Abs(a.Right - b.Right));
        // Alternate packet sizes to present exactly 30 ms of audio per
        // UI refresh on average. No physical microphone is opened.
        for (int i = 0; i < 970; i++)
        {
            int n = 661 + i % 2;
            player.Render(output.AsSpan(0, n * 2));
            for (int j = 0; j < n; j++)
                input[j] = .17f * (output[2 * j] + output[2 * j + 1]);
            session.Push(input.AsSpan(0, n));
            w.RefreshLive();
            Pump();
            var p = session.Position;
            Check(board.Position == p.Step, "smoothing delayed a confirmed note");
            foreach (var cue in board.Cues)
                if (cue.Depth == 0)
                    foreach (var note in cue.Hit.Notes)
                        Check(board.Hit(board.Center(note)) == note, "lost current live fret");
            var instant = raw.At(p.Step, p.Pass, p.Fraction);
            peak = Math.Max(peak, Change(previous, board.Window));
            unfiltered = Math.Max(unfiltered, Change(predicted, instant));
            previous = board.Window;
            predicted = instant;
        }
        Check(session.Position.Step == 184 && peak < 1.3 && peak < unfiltered * .6, "live jitter");
        w.Jump(6);
        Pump();
        Check(board.FirstFret >= 11 && board.LastFret >= 19, "immediate manual calibration");
        w.EndPerformance();
        Console.WriteLine(
            $"PASS live input, {session.Position.Matched} attacks, peak {unfiltered:F2} → {peak:F2} frets per 30 ms"
        );
    }
}
