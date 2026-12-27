using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FretStudio;
using FretStudio.Audio;
using FretStudio.Rendering;

internal static partial class Program
{
    static void KeyPress(Key key)
    {
        var e = new KeyEventArgs(
            Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(w)!,
            Environment.TickCount,
            key
        )
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        w.RaiseEvent(e);
        Pump();
        Check(e.Handled, "unhandled key " + key);
    }

    static void Keys()
    {
        SetSize(1190, 810);
        var song = w.Song!;
        w.Jump(0);
        KeyPress(Key.PageDown);
        Check(w.scoreView!.Page == 1, "PageDown");
        KeyPress(Key.Home);
        KeyPress(Key.Right);
        Check(w.scoreView.Active == 1, "next measure");
        KeyPress(Key.Left);
        Check(w.scoreView.Active == 0, "previous measure");
        KeyPress(Key.L);
        Check(w.Options.Loop && w.Options.LoopFrom == 0 && w.Options.LoopTo == 0, "loop shortcut");
        KeyPress(Key.Right);
        Check(w.Options.LoopFrom == 1 && w.Options.LoopTo == 1, "shift one-bar loop");
        KeyPress(Key.L);
        Check(!w.Options.Loop, "leave loop");
        KeyPress(Key.Up);
        Check(w.Options.Speed == 1.05, "tempo up");
        KeyPress(Key.Down);
        Check(w.Options.Speed == 1, "tempo down");
        KeyPress(Key.M);
        Check(w.Options.Click, "click on");
        KeyPress(Key.M);
        KeyPress(Key.G);
        Check(!w.board!.IsVisible && !w.guide!.IsVisible && !w.waterfall!.IsVisible, "hide fretboard");
        KeyPress(Key.G);
        KeyPress(Key.F);
        Capture("focus", 1190, 810);
        KeyPress(Key.Escape);
        KeyPress(Key.N);
        Check(w.ModalOpen, "notes dialog key");
        KeyPress(Key.Escape);
        KeyPress(Key.E);
        Check(w.ModalTitle == "编辑曲谱", "editor shortcut");
        KeyPress(Key.Escape);
        KeyPress(Key.F1);
        Check(w.ModalTitle == "快捷键", "help key");
        KeyPress(Key.Escape);
        w.Jump(0);
        KeyPress(Key.Space);
        Check(w.Engine!.State.Running, "space play");
        int first = w.scoreView.Capacity;
        w.Engine.Render(new float[(int)(Player.Rate * (first * song.BarSize + 1) * 15.0 / song.Bpm)]);
        w.RefreshPractice();
        Check(w.scoreView.Page == 1 && w.scoreView.Active == first, "automatic page turn");
        Capture("live", 1190, 810);
        KeyPress(Key.Space);
        Check(!w.Engine.State.Running, "space pause");
        w.Prefs.AutoPage = false;
        w.Jump(0);
        KeyPress(Key.Space);
        KeyPress(Key.PageDown);
        Check(w.Engine.State.Step == 0 && w.scoreView.Page == 1, "manual page while audio continues");
        KeyPress(Key.Escape);
        w.Prefs.AutoPage = true;
        w.Jump(0);
        w.SpeedDialog();
        Pump();
        var count = Tree(Sheet())
            .OfType<CheckBox>()
            .First(c => System.Windows.Automation.AutomationProperties.GetName(c) == "预备拍");
        count.IsChecked = true;
        Click("应用");
        KeyPress(Key.Space);
        Check(w.Engine.State.CountDown == 4, "countdown begins");
        Capture("preroll", 1190, 810);
        w.Engine.Render(new float[(int)(Player.Rate * song.BarSize * 15.0 / song.Bpm) + 500]);
        w.RefreshPractice();
        Check(w.Engine.State.CountDown == 0, "countdown ends");
        KeyPress(Key.Space);
        w.Prefs.CountIn = false;
        w.OpenSong(song.Id);
        w.Jump(0);
        Console.WriteLine("PASS routed keyboard events, count-in, automatic and independent manual paging");
    }

    static void Profile()
    {
        var source = Path.Combine(Path.GetDirectoryName(destination)!, "load.mp3");
        using var current = Process.GetCurrentProcess();
        void Log(string name)
        {
            current.Refresh();
            Console.WriteLine(
                $"{name}: working set {current.WorkingSet64 / 1048576.0:F1} MiB, private {current.PrivateMemorySize64 / 1048576.0:F1} MiB, peak set {current.PeakWorkingSet64 / 1048576.0:F1} MiB"
            );
        }
        SetSize(1320, 900);
        Log("Practice");
        var timer = Stopwatch.StartNew();
        double stall = 0,
            last = 0;
        w.ImportFile(source);
        while (w.ModalTitle == "正在识谱" && timer.Elapsed.TotalSeconds < 150)
        {
            Pump();
            double now = timer.Elapsed.TotalMilliseconds;
            stall = Math.Max(stall, now - last);
            last = now;
            Thread.Sleep(10);
        }
        Check(w.ModalTitle == "选择识谱结果", "long track import " + w.ModalTitle);
        Log("Candidates");
        Console.WriteLine(
            $"Import completed in {timer.Elapsed.TotalSeconds:F1}s. Longest desktop pump gap {stall:F0}ms."
        );
        Click("保存所选曲谱");
        var song = w.Song!;
        Check(song.Seconds > 1100 && song.Count > 2000 && song.Bpm == 88, "unexpected long recording result");
        Check(w.Store.Read(song.Id).Count == song.Count, "read long score");
        Console.WriteLine(
            $"{song.Bars.Count} bars with {song.Count} notes, {new FileInfo(w.Store.ScoreFile(song.Id)).Length} bytes."
        );
        w.Jump(song.Bars.Count - 1);
        w.TogglePlay();
        w.Engine!.Render(new float[4 * Player.Rate]);
        w.RefreshPractice(true);
        Check(w.Engine.State.Finished, "end of long score");
        w.Pause();
        Pump();
        Log("Opened and played end");
    }
}
