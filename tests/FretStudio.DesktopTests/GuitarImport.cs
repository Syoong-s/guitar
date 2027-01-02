using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FretStudio;
using FretStudio.Music;
using FretStudio.Rendering;
using FretStudio.Services;

internal static partial class Program
{
    static void CheckRecordingSeek(double? target = null)
    {
        Pump();
        Check(MainWindow.ParseClock("05:06", out var a) && a == 306, "recording minutes");
        Check(MainWindow.ParseClock("5：06.5", out var b) && b == 306.5, "localized time");
        Check(MainWindow.ParseClock("306,5", out var c) && c == b, "fractional seconds");
        foreach (var invalid in new[] { "NaN", "10:60", "1:2:3", "Infinity", "-1", "20:01", "1:" })
            Check(!MainWindow.ParseClock(invalid, out _), "reject time " + invalid);
        Check(MainWindow.RecordingClock(59.98) == "01:00.0", "round seconds into next minute");
        var input = Tree(Sheet()).OfType<TextBox>().Single(t => t.Name == "RecordingTime");
        var seek = Tree(Sheet()).OfType<Slider>().Single(t => t.Name == "RecordingSeek");
        var preview = Tree(Sheet()).OfType<ScoreView>().Single();
        var song = preview.Song!;
        var requested = target ?? seek.Minimum + .5 * (seek.Maximum - seek.Minimum);
        input.Text = MainWindow.RecordingClock(requested);
        var e = new KeyEventArgs(
            Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(w)!,
            Environment.TickCount,
            Key.Enter
        )
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        input.RaiseEvent(e);
        Pump();
        int cue = preview.Active * song.BarSize + preview.Step;
        Check(e.Handled && Math.Abs(seek.Value - requested) < .32, "typed recording time");
        Check(Math.Abs(song.TimeAt(cue) + seek.Minimum - seek.Value) < .001, "preview at original time");
        seek.Value = seek.Minimum;
        Pump();
        Check(preview.Active == 0 && preview.Step == 0, "drag back to intro");
        seek.Value = requested;
        Pump();
        Check(Math.Abs(seek.Value - requested) < .32, "seek with slider");
    }

    // A recording with clear pitches but no guitar should offer a
    // deliberate retry instead of silently saving the other instruments.
    static void GuitarFallback(string path, bool missingRuntime)
    {
        SetSize(840, 580);
        w.Prefs.Volume = 0;
        w.ChangeTheme(true);
        w.ImportFile(path, SourceChannel.Guitar);
        WaitUntil(() => w.ModalTitle != "正在深度识谱", "reject backing", 600);
        if (missingRuntime)
        {
            Check(w.ModalTitle == "操作未完成", "missing GPU failure");
            Check(
                Tree(Sheet()).OfType<TextBlock>().Any(t => t.Text.Contains("不会自动切换到 CPU")),
                "GPU policy not visible"
            );
            Check(
                !Tree(Sheet()).OfType<TextBlock>().Any(t => t.Text.Contains("改用快速识谱")),
                "unavailable GPU offered a retry"
            );
            Capture("gpu-error-dark", 840, 580, true);
            w.CancelModal();
            return;
        }
        Check(w.ModalTitle == "未能分离吉他", "missing retry");
        string message = "没有找到可信的吉他声部";
        Check(Tree(Sheet()).OfType<TextBlock>().Any(t => t.Text.Contains(message)), "unexpected audio failure");
        Capture("isolation-retry-dark", 840, 580, true);
        Click("改用快速识谱");
        WaitUntil(() => w.ModalTitle != "正在识谱", "quick fallback", 180);
        Check(w.ModalTitle == "选择识谱结果", "quick fallback not usable");
        Check(!Tree(Sheet()).OfType<TextBlock>().Any(t => t.Text == "听吉他"), "stale preview after retry");
        Click("左右混合");
        Click("标准识谱");
        Click("重新识谱");
        WaitUntil(() => w.ModalTitle != "正在深度识谱", "failed reanalysis", 600);
        Check(w.ModalTitle == "选择识谱结果", "previous candidates lost");
        Capture("isolation-kept-dark", 840, 580, true);
        w.CancelModal();
        Console.WriteLine("PASS no-guitar and explicit fallback");
    }

    // Opt-in with a local path. "device" exercises both audio sources
    // silently on the default output device without opening the microphone.
    static void GuitarImport(string path, bool device)
    {
        SetSize(1240, 840);
        w.Prefs.Volume = 0;
        w.ImportFile(path, SourceChannel.Guitar);
        w.CancelModal();
        Check(!w.ModalOpen, "cancel guitar import");
        w.ImportFile(path, SourceChannel.Guitar);
        WaitUntil(
            () =>
                w.ModalTitle != "正在深度识谱" || Tree(Sheet()).OfType<TextBlock>().Any(b => b.Text.Contains('%')),
            "separation progress",
            120
        );
        if (w.ModalTitle == "正在深度识谱")
            Capture("isolation-progress", 1240, 840, true);
        WaitUntil(() => w.ModalTitle != "正在深度识谱", "guitar import", 1500);
        Check(w.ModalTitle == "选择识谱结果", "missing candidates");
        Capture("isolation-results", 1240, 840, true);
        ScoreView Preview() => Tree(Sheet()).OfType<ScoreView>().Single();
        var song = Preview().Song!;
        Check(song.Count > 0, "no notes");
        Check(song.Sound == GuitarSound.Clean, "new score should use a clean electric guitar");
        CheckRecordingSeek(song.Seconds > 355 ? 306 : null);
        Capture("isolation-seek", 1240, 840, true);
        Click("过载");
        Check(song.Sound == GuitarSound.Overdrive, "preview sound");
        bool review = song.Bars.Any(b => b.Note.StartsWith("待核对", StringComparison.Ordinal));
        if (review)
        {
            Click("下一处待核对");
            Check(
                song.Bars[Preview().Active].Note.StartsWith("待核对", StringComparison.Ordinal),
                "check point lost"
            );
            Capture("isolation-check", 1240, 840, true);
        }
        if (device && Tree(Sheet()).OfType<TextBlock>().Any(t => t.Text == "听吉他"))
        {
            int start = Preview().Active * song.BarSize + Preview().Step;
            Click("听吉他");
            WaitUntil(() => Preview().Active * song.BarSize + Preview().Step >= start + 2, "isolated playback");
            Click("听原音");
            WaitUntil(() => Preview().Active * song.BarSize + Preview().Step >= start + 2, "source switch");
            Click("停止原音");
            Click("对听");
            WaitUntil(() => Preview().Active * song.BarSize + Preview().Step >= start + 2, "stereo comparison");
            Click("停止");
        }
        if (Tree(Sheet()).OfType<TextBlock>().Any(t => t.Text == "对照快速谱"))
        {
            int originalStep = Preview().Active * song.BarSize + Preview().Step;
            Click("对照快速谱");
            WaitUntil(() => w.ModalTitle != "正在识谱", "compare against direct mix", 600);
            Check(w.ModalTitle == "选择识谱结果", "quick comparison failed");
            var direct = Preview().Song!;
            Check(!ReferenceEquals(song, direct), "quick comparison did not change the result");
            Check(direct.Sound == song.Sound, "tone lost on comparison");
            Capture("isolation-direct", 1240, 840, true);
            Click("切回标准谱");
            int cue = Preview().Active * song.BarSize + Preview().Step;
            Check(ReferenceEquals(song, Preview().Song), "lost costly separation");
            Check(cue == originalStep, "A/B cue drift");
            Click("切回快速谱");
            Check(ReferenceEquals(direct, Preview().Song), "lost cached mix");
            Click("切回标准谱");
            Check(
                ReferenceEquals(song, Preview().Song) && cue == Preview().Active * song.BarSize + Preview().Step,
                "repeated A/B drift"
            );
        }
        Click("标准识谱");
        Capture("isolation-source", 1240, 840, true);
        Click("取消");
        Click("标准识谱");
        Click("专业识谱");
        Click("重新识谱");
        WaitUntil(() => w.ModalTitle != "正在深度识谱", "professional import", 1500);
        Check(w.ModalTitle == "选择识谱结果", "professional result");
        var pro = Preview().Song!;
        Check(
            pro.Sound == song.Sound && pro.Bars.SelectMany(b => b.Hits).Any(h => h.Performance != null),
            "performed notes missing"
        );
        Capture("professional-result", 1280, 850, true);
        CheckRecordingSeek(pro.Seconds > 355 ? 306 : null);
        Capture("professional-seek", 1280, 850, true);
        Click("切回标准谱");
        Check(ReferenceEquals(song, Preview().Song), "lost standard");
        Click("切回专业谱");
        Check(ReferenceEquals(pro, Preview().Song), "lost professional");
        song = pro;
        Click("试听曲谱");
        Click("停止试听");
        if (song.VariableTempo)
        {
            Click("固定速度");
            Click("重新排谱");
            WaitUntil(() => w.ModalTitle == "选择识谱结果", "fixed tempo reflow", 90);
            Check(!Preview().Song!.VariableTempo, "disable timing map");
            Click("跟随原速");
            Click("重新排谱");
            WaitUntil(() => w.ModalTitle == "选择识谱结果", "variable tempo reflow", 90);
            Check(Preview().Song!.VariableTempo, "timing map not restored");
        }
        Click("保存所选曲谱");
        Check(w.Song?.Count == song.Count, "score not saved");
        var copy = w.Store!.Read(w.Song!.Id);
        Check(Math.Abs(copy.Seconds - song.Seconds) < .00001, "saved score clock");
        Check(copy.Sound == GuitarSound.Overdrive, "saved tone");
        w.SpeedDialog();
        Click("电吉他清音");
        Click("应用");
        Check(w.Store.Read(w.Song.Id).Sound == GuitarSound.Clean, "practice tone changes persist");
        Capture("isolation-practice", 1280, 850);
        Console.WriteLine($"PASS guitar import {song.Bars.Count} bars {song.Count} notes");
    }
}
