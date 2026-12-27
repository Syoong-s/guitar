using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FretStudio;
using FretStudio.Audio;

internal static partial class Program
{
    static void PrepareSong()
    {
        w.Pause();
        SetSize(1280, 810);
        w.Navigate(MainWindow.View.Practice);
        if (w.stageExpanded)
            w.ToggleStage();
        w.ChangeTheme(false);
        w.Prefs.PreviewNext = true;
        w.ChangeBoardMode(0);
        w.SetSpeed(1);
        w.SetLoop(-1, -1);
        w.Jump(0);
        Pump();
        w.TogglePlay();
    }

    static void SaveFrame(RenderTargetBitmap pixels, Visual visual, string file)
    {
        pixels.Clear();
        pixels.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(pixels));
        using var output = File.Create(file);
        encoder.Save(output);
    }

    // Render only the test window. Export only the original exercise's
    // generated playback as mono float32, 44.1 kHz, little-endian.
    // Drive the UI at exact sample offsets, including the input-only section.
    // The desktop test host has no microphone or loudspeaker connection.
    static void Film()
    {
        PrepareSong();
        var output = Path.Combine(Path.GetDirectoryName(destination)!, "movie");
        Directory.CreateDirectory(output);
        var pixels = new RenderTargetBitmap(1280, 810, 96, 96, PixelFormats.Pbgra32);
        var song = w.Song!;
        Check(song.Title == "海岸晨光" && song.Bpm == 88, "demo needs clean sample library");
        var reference = new Player(song) { Volume = .72 };
        reference.Play();
        const int fps = 30,
            follow = 327,
            rest = 409,
            resume = rest + 72,
            report = 655 + 72,
            slow = report + 89,
            end = slow + 102;
        using var audio = File.Create(Path.Combine(output, "exercise.f32"));
        var block = new float[Player.Rate / fps];
        var input = new float[ScoreFollower.Rate / fps];
        var stopwatch = Stopwatch.StartNew();
        int firstPage = 0;
        for (int frame = 0; frame < end; frame++)
        {
            if (frame == 123)
                KeyPress(Key.D);
            if (frame == 245)
            {
                w.Prefs.BoardEffect = 2;
                w.ChangeTheme(true);
            }
            if (frame == follow)
            {
                w.Pause();
                w.ChangeTheme(false);
                w.Prefs.BoardEffect = 1;
                w.ChangeBoardMode(0);
                w.ToggleStage();
                w.Jump(4);
                KeyPress(Key.T);
                Click("开启麦克风并开始");
                firstPage = w.scoreView!.Page;
            }
            if (frame == report)
            {
                Check(
                    w.Performance != null && w.scoreView!.Page > firstPage && w.scoreView.Active >= 7,
                    "movie follow turn"
                );
                Check(w.Performance!.Review() is { Pauses.Length: 1 }, "one pause identified in movie");
                w.Pause();
                Click("回顾");
            }
            if (frame == slow)
            {
                Click("慢练本节");
                w.TogglePlay();
            }
            if (frame < follow || frame >= slow)
                w.RefreshPractice();
            else if (frame < report)
                w.RefreshLive();
            if (frame == resume - 10)
                Check(w.Performance!.Position.State == TrackingState.Paused, "movie pause");
            if (frame == 100)
                Check(w.Engine!.State.Running, "movie playback stopped");
            if (frame == 175)
                Check(w.stageExpanded && w.guide!.ActualHeight > 285, "movie stage");
            if (frame == 310)
                Check(w.scoreView!.IsVisible && w.guide!.ActualWidth > 900, "movie perspective");
            Pump();
            w.UpdateLayout();
            SaveFrame(pixels, w.Surface, Path.Combine(output, $"frame{frame:0000}.png"));
            if (frame % 100 == 0)
                Console.WriteLine($"Rendered {frame} at {stopwatch.Elapsed.TotalSeconds:0.0}s");
            if (frame < follow || frame >= slow)
                w.Engine!.Render(block);
            if (frame >= rest && frame < resume || frame >= report && frame < slow)
                Array.Clear(block);
            else if (frame < report)
                reference.Render(block);
            foreach (int cut in new[] { rest, report, end })
            {
                if (frame < cut - 3 || frame >= cut)
                    continue;
                for (int j = 0; j < block.Length; j++)
                    block[j] *= (float)(
                        .5 - .5 * Math.Cos(Math.PI * ((cut - frame) - (double)j / block.Length) / 3)
                    );
            }
            if (frame >= follow && frame < report)
            {
                for (int i = 0; i < input.Length; i++)
                    input[i] = (block[2 * i] + block[2 * i + 1]) * .17f;
                w.Performance!.Push(input);
            }
            audio.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(block.AsSpan()));
        }
        Check(w.Options is { Loop: true, Speed: < 1 } && w.Engine!.State.Running, "movie slow measure");
        w.Pause();
        Console.WriteLine(
            $"PASS {end} desktop frames, 30 fps, both themes, pause, score following, page turn, review, slow loop"
        );
    }

    static void RealPresentation()
    {
        Check(!w.Testing && w.Prefs.Volume == 0 && w.Engine!.Volume == 0, "silent Windows test");
        PrepareSong();
        Check(w.LastPresentation.HasValue, "clock not attached");
        WaitUntil(() => w.LastPresentation > TimeSpan.Zero && w.guide!.Position > 2, "no WPF composition frames");
        var first = w.LastPresentation;
        var at = w.guide!.Position;
        WaitUntil(() => w.LastPresentation > first && w.guide.Position > at + 2, "motion not advancing");
        Check(w.guide.Position <= w.Engine!.State.Step, "ahead of output clock");
        w.ChangeBoardMode(2);
        Check(w.LastPresentation == null && w.Engine.State.Running, "hidden lanes kept rendering");
        w.ChangeBoardMode(0);
        WaitUntil(() => w.LastPresentation > TimeSpan.Zero, "clock not restored");
        w.WindowState = WindowState.Minimized;
        Pump();
        Check(w.LastPresentation == null, "minimized view kept rendering");
        w.WindowState = WindowState.Normal;
        WaitUntil(() => w.LastPresentation > TimeSpan.Zero, "restored view not animating");
        w.Pause();
        Check(w.LastPresentation == null && !w.Engine.State.Running, "pause retained rendering callback");
        Console.WriteLine(
            "PASS actual WPF rendering clock, silent Windows output, collapse, minimize, resume, pause"
        );
    }

    // Exercise real WPF layout, score invalidation and drawing commands in
    // a hidden window. This measures CPU preparation, not GPU/display FPS.
    static void MotionProfile(bool split, bool? smart = null)
    {
        if (smart is bool follow)
            PrepareShifts(follow);
        else
        {
            PrepareSong();
            if (split)
                w.ChangeBoardMode(3);
            w.ToggleStage();
        }
        using var host = Process.GetCurrentProcess();
        var samples = new float[Player.Rate / 60];
        void DrawFrame()
        {
            w.Engine!.Render(samples);
            w.RefreshPractice();
            w.UpdateLayout();
            Pump();
        }
        for (int i = 0; i < 180; i++)
            DrawFrame();
        long live = GC.GetTotalMemory(true);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var startTime = host.TotalProcessorTime;
        var timer = Stopwatch.StartNew();
        double[] intervals = new double[1200];
        for (int i = 0; i < intervals.Length; i++)
        {
            var t = Stopwatch.GetTimestamp();
            DrawFrame();
            intervals[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        }
        timer.Stop();
        var cpu = host.TotalProcessorTime - startTime;
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        long after = GC.GetTotalMemory(true);
        host.Refresh();
        Array.Sort(intervals);
        Check(
            w.scoreView!.Active >= 7
                && (split ? w.waterfall!.Shown > 0 : w.guide!.Cues.Length > 0)
                && w.Engine!.State.Running,
            "motion advanced"
        );
        var n = intervals.Length;
        Console.WriteLine(
            $"PASS {n} frames, UI thread {allocated / (1024.0 * n):0.00} KiB/frame, elapsed {timer.Elapsed.TotalMilliseconds / n:0.00} ms/frame, P95 {intervals[n * 95 / 100]:0.00} ms, CPU {cpu.TotalMilliseconds / n:0.00} ms/frame"
        );
        Console.WriteLine(
            $"Managed live {live / 1048576.0:0.00} -> {after / 1048576.0:0.00} MiB, process working set {host.WorkingSet64 / 1048576.0:0.0} MiB"
        );
        w.Pause();
    }
}
