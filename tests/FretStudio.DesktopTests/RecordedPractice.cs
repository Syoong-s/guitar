using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using FretStudio;
using FretStudio.Audio;
using FretStudio.Services;
using NAudio.Wave;

internal static partial class Program
{
    // Optional integration suite for local WAV/grid pairs. Use the real
    // input adapter and window. In test mode no microphone handle is opened.
    static void RecordedPractice(string directory, bool paced, int speed)
    {
        if (speed is < 25 or > 200)
            throw new ArgumentOutOfRangeException(nameof(speed));
        var files = Directory.GetFiles(directory, "*.grid").Order().ToArray();
        Check(files.Length > 0, "missing references");
        SetSize(1280, 820);
        w.Navigate(MainWindow.View.Practice);
        w.ChangeBoardMode(0);
        w.Prefs.AutoLocate = w.Prefs.OverlapPages = true;
        w.Prefs.InputSensitivity = 1;
        w.Prefs.AutoPage = false;
        var original = w.Song!.Id;
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        var mode = paced ? "paced" : "recorded";
        string suffix = speed == 100 ? "" : $"-at-{speed}";
        using var report = new StreamWriter(Path.Combine(destination, mode + "-" + name + suffix + ".csv"));
        report.WriteLine("clip,hz,channels,bars_per_page,turns,on_time,early,late,missing,deltas_ms,relocations");
        int hits = 0,
            turns = 0,
            updates = 0;
        foreach (var file in files)
        {
            var stamps = new Dictionary<int, double>();
            var song = GridReference.Read(file, stamps);
            w.Store.Store(song);
            w.OpenSong(song.Id);
            if (w.Options.Speed != speed / 100.0)
                w.SetSpeed(speed / 100.0);
            w.Jump(0);
            // The regular desktop suite tests T. Recorded sweeps invoke
            // its handler directly, independently of live modifier keys.
            w.StartFollow();
            Click("开启麦克风并开始");
            var live = w.Performance!;
            var view = w.scoreView!;
            Check(
                live is not null && view.OverlapPages && view.First == 0 && view.Capacity > 1,
                "start live input"
            );
            var expected = stamps
                .Keys.Order()
                .GroupBy(s => Math.Min(view.Pages - 1, s / (song.BarSize * view.PageStride)))
                .Where(g => g.Key > 0)
                .ToDictionary(g => g.Key, g => stamps[g.First()]);
            var actual = new Dictionary<int, double>();
            using var reader = new WaveFileReader(Path.ChangeExtension(file, ".wav"));
            var format = reader.WaveFormat;
            Check(format.BitsPerSample == 16 && format.Encoding == WaveFormatEncoding.Pcm, "PCM WAV required");
            var adapter = new InputPcm(format.SampleRate, format.Channels, live!.Push);
            var packet = new byte[format.AverageBytesPerSecond / 50];
            int bytes;
            if (paced)
            {
                Console.WriteLine($"Timing {song.Title} for {reader.TotalTime.TotalSeconds:F1} s");
                updates += TimedReplay(reader, adapter, packet, actual);
                Check(Application.Current != null && w.IsLoaded, "test window closed during timed replay");
            }
            else
                while ((bytes = reader.Read(packet, 0, packet.Length)) > 0)
                {
                    adapter.Push(packet.AsSpan(0, bytes));
                    var position = live.Position;
                    if (position.State == TrackingState.Finished)
                        break;
                    w.RefreshLive();
                    if (position.Matched == 0)
                        continue;
                    var guide = w.guide!;
                    if (guide.Position != position.Step || Math.Abs(guide.Lead + position.Fraction) > 1e-7)
                        throw new InvalidOperationException(
                            $"Fret cue diverged from live input on {song.Title} at {position.Step}"
                        );
                    var cues = guide.Cues;
                    if (
                        !cues.IsEmpty
                        && cues[0].Depth == 0
                        && cues[0].Bar * song.BarSize + cues[0].Hit.Step != position.Step
                    )
                        throw new InvalidOperationException(
                            $"Fret cue advanced before an attack on {song.Title} at {position.Step}"
                        );
                    if (
                        view.Active * song.BarSize + view.Step != position.Step
                        || view.Active < view.First
                        || view.Active > view.Last
                    )
                        throw new InvalidOperationException(
                            $"Misplaced live cursor on {song.Title} at {position.Step}"
                        );
                    updates++;
                    actual.TryAdd(view.Page, reader.Position / (double)format.AverageBytesPerSecond);
                }
            Check(!w.Engine!.State.Running, "demonstration must stay silent");
            w.EndPerformance();
            int good = 0,
                early = 0,
                late = 0,
                missing = 0;
            var deltas = new List<string>();
            foreach (var (page, stamp) in expected)
            {
                if (!actual.TryGetValue(page, out double when))
                {
                    missing++;
                    deltas.Add("NA");
                    continue;
                }
                double dt = when - stamp;
                if (dt < -.50)
                    early++;
                else if (dt > .50)
                    late++;
                else
                    good++;
                deltas.Add(Math.Round(dt * 1000).ToString(CultureInfo.InvariantCulture));
            }
            report.WriteLine(
                string.Join(
                    ',',
                    song.Title,
                    format.SampleRate,
                    format.Channels,
                    view.Capacity,
                    expected.Count,
                    good,
                    early,
                    late,
                    missing,
                    string.Join(' ', deltas),
                    live.Position.Relocations
                )
            );
            report.Flush();
            turns += expected.Count;
            hits += good;
            w.OpenSong(original);
            File.Delete(w.Store.Archive(w.Store.Data.Items.Single(s => s.Id == song.Id)));
        }
        w.RefreshSide();
        Check(updates > 0 && turns > 0, "expected at least one page turn");
        Console.WriteLine(
            $"{mode} practice: {files.Length} clips, {updates} checks, {hits}/{turns} turns within 500 ms."
        );
    }

    // Drive a separate input thread at wall-clock speed and observe the
    // normal 30 ms WPF timer. Only the microphone hardware is substituted.
    static int TimedReplay(WaveFileReader reader, InputPcm adapter, byte[] packet, Dictionary<int, double> actual)
    {
        var view = w.scoreView!;
        var dispatcher = w.Dispatcher;
        var frame = new DispatcherFrame();
        var time = new Stopwatch();
        int checks = 0;
        void PageChanged()
        {
            if (w.Performance == null || !view.OverlapPages)
                return;
            actual.TryAdd(view.Page, time.Elapsed.TotalSeconds);
            Check(view.Active >= view.First && view.Active <= view.Last, "cursor outside current page");
            checks++;
        }
        view.LayoutUpdatedForPage += PageChanged;
        var input = Task.Factory.StartNew(
            () =>
            {
                time.Start();
                try
                {
                    int bytes;
                    while ((bytes = reader.Read(packet, 0, packet.Length)) > 0)
                    {
                        double due = 1000.0 * reader.Position / reader.WaveFormat.AverageBytesPerSecond;
                        int wait = (int)Math.Ceiling(due - time.Elapsed.TotalMilliseconds);
                        if (wait > 0)
                            Thread.Sleep(wait);
                        adapter.Push(packet.AsSpan(0, bytes));
                    }
                    Thread.Sleep(150);
                }
                finally
                {
                    dispatcher.BeginInvoke(new Action(() => frame.Continue = false));
                }
            },
            TaskCreationOptions.LongRunning
        );
        try
        {
            Dispatcher.PushFrame(frame);
            input.GetAwaiter().GetResult();
            return checks;
        }
        finally
        {
            view.LayoutUpdatedForPage -= PageChanged;
        }
    }
}
