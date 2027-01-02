using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FretStudio;
using FretStudio.Analysis;
using FretStudio.Controls;
using FretStudio.Data;
using FretStudio.Formats;
using FretStudio.Music;
using FretStudio.Rendering;
using FretStudio.Services;

internal static partial class Program
{
    static string destination = "";
    static MainWindow w = null!;
    static int captures;
    static readonly List<string> errors = [];

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Skip(1).Contains("native"))
            return PickerTest.Isolate();
        if (args.Skip(1).Contains("native-only"))
            PickerTest.CheckIsolation();
        var sandbox = Path.Combine(Path.GetTempPath(), "fret-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        try
        {
            destination = Path.GetFullPath(args.Length > 0 ? args[0] : "artifacts/screens");
            Directory.CreateDirectory(destination);
            if (args is [_, "gpu-check"])
            {
                GpuInferenceTest.Verify();
                return 0;
            }
            if (args is [_, "runtime"])
            {
                using var runtime = WindowsRuntime.Resolve(false);
                Console.WriteLine(runtime != null ? "VCLibs framework resolved" : "VCLibs framework not installed");
                return 0;
            }
            if (args is [_, "verify-source", var recordingPath, ..] && args.Length > 3)
            {
                VerifySource(Path.GetFullPath(recordingPath), args[3..]);
                return 0;
            }
            if (args is [_, "playback-clock"])
            {
                CheckPlaybackClock();
                return 0;
            }
            if (args is [_, "verify-collection", var collection, ..] && args.Length is 3 or 5)
            {
                VerifyCollection(
                    Path.GetFullPath(collection),
                    args.Length == 3 ? 0 : int.Parse(args[3]),
                    args.Length == 3 ? 1 : int.Parse(args[4])
                );
                return 0;
            }
            if (args is [_, "verify-playback", var scorePath, ..] && args.Length <= 4)
            {
                VerifyPlayback(Path.GetFullPath(scorePath), args.Length == 4 ? Path.GetFullPath(args[3]) : null);
                return 0;
            }
            if (args is [_, "compare", var path, ..])
            {
                CompareRecording(
                    Path.GetFullPath(path),
                    args.Skip(3).Contains("cpu"),
                    args.Skip(3).Contains("audio"),
                    args.Skip(3).Contains("scores"),
                    args.Skip(3).Contains("render"),
                    args.Skip(3).FirstOrDefault(x => x is "quick" or "standard" or "professional" or "channels")
                );
                return 0;
            }
            var app = new App();
            app.InitializeComponent();
            Theme.Apply(false);
            // Explicit output-only runs need the Windows playback clock.
            // Stay offscreen and muted, and never enable microphone tests.
            bool presentation = args is [_, "present"];
            bool output = presentation || args is [_, "parts-ui" or "bundle-ui", _, "device"];
            w = new MainWindow(Path.Combine(sandbox, "library"), !output);
            if (output)
            {
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.Left = -28000;
                w.Top = 0;
                w.ShowInTaskbar = false;
                w.ShowActivated = false;
                w.Prefs.Volume = 0;
                w.Engine!.Volume = 0;
            }
            w.InputDevices = () => ["内置麦克风", "USB Audio · 吉他拾音器"];
            app.MainWindow = w;
            w.Show();
            Pump();
            var flags = args.Skip(1).ToHashSet();
            bool all = flags.Count == 0;
            if (args is [_, "guitar-fallback" or "guitar-runtime-fallback", var backing])
                GuitarFallback(Path.GetFullPath(backing), flags.Contains("guitar-runtime-fallback"));
            if (args is [_, "guitar-ui", var music, ..])
                GuitarImport(Path.GetFullPath(music), flags.Contains("device"));
            if (args is [_, "parts-ui", var duet, ..])
                GuitarParts(Path.GetFullPath(duet), flags.Contains("device"));
            if (args is [_, "fit-ui", var highScore])
                ShortNeck(Path.GetFullPath(highScore));
            if (args is [_, "bundle-ui", var bundle, ..])
                ImportedPair(Path.GetFullPath(bundle));
            if (all || flags.Contains("home"))
            {
                Capture("practice", 1320, 900);
                Capture("short", 1130, 700);
                Capture("small", 840, 580);
                Capture("wide", 1550, 1000);
                w.ChangeTheme(true);
                Capture("dark", 1320, 900);
                w.ChangeTheme(false);
            }
            if (all || flags.Contains("dialogs") || flags.Contains("both"))
            {
                Dialogs(sandbox, false);
                if (all || flags.Contains("both"))
                    Dialogs(sandbox, true);
            }
            if (all || flags.Contains("pages"))
                Pages();
            if (all || flags.Contains("surfaces"))
                Surfaces();
            if (all || flags.Contains("keys"))
                Keys();
            if (all || flags.Contains("integrated"))
                Integrated();
            if (all || flags.Contains("board-movie") || flags.Contains("board-poster"))
                GuidedFilm(flags.Contains("board-movie"));
            if (all || flags.Contains("stage"))
                Stage();
            if (all || flags.Contains("listen"))
                LiveFollow();
            if (args.Length >= 2 && args[1] is "recorded" or "paced")
            {
                if (args.Length is < 3 or > 4)
                    throw new ArgumentException("Expected a reference directory and optional speed percentage.");
                int speed =
                    args.Length == 4 ? int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 100;
                RecordedPractice(args[2], args[1] == "paced", speed);
            }
            if (all || flags.Contains("flow"))
                Flow(sandbox);
            if (all || flags.Contains("audio"))
                AudioFixtures(sandbox);
            if (flags.Contains("movie"))
                Film();
            if (flags.Contains("shifts") || flags.Contains("shift-movie"))
                ShiftDemo(flags.Contains("shift-movie"));
            if (flags.Contains("shift-profile") || flags.Contains("fixed-profile"))
                MotionProfile(false, flags.Contains("shift-profile"));
            if (flags.Contains("primer") || flags.Contains("primer-movie") || flags.Contains("primer-trials"))
                Primer(flags.Contains("primer-movie"), flags.Contains("primer-trials"));
            if (flags.Contains("motion") || flags.Contains("split-motion"))
                MotionProfile(flags.Contains("split-motion"));
            if (presentation)
                RealPresentation();
            if (flags.Contains("sink"))
                OutputDevice(sandbox);
            if (flags.Contains("profile"))
                Profile();
            if (flags.Contains("native-only"))
                PickerTest.Run();
            w.Close();
            Console.WriteLine($"Complete. Screens {captures}, {errors.Count} issues.");
            foreach (var e in errors)
                Console.Error.WriteLine(e);
            return errors.Count == 0 ? 0 : 1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.ToString());
            return 1;
        }
        finally
        {
            try
            {
                if (w?.IsLoaded == true)
                    w.Close();
                Directory.Delete(sandbox, true);
            }
            catch (IOException) { }
        }
    }

    static void Check(bool ok, string name)
    {
        if (!ok)
            throw new InvalidOperationException(name);
    }

    static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false)
        );
        Dispatcher.PushFrame(frame);
    }

    static void SetSize(int width, int height)
    {
        w.Width = width;
        w.Height = height;
        w.UpdateLayout();
        Pump();
        w.UpdateLayout();
    }

    static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Tree(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    static Border Sheet() => Tree(w.Surface).OfType<Border>().First(t => t.Name == "DialogSurface" && t.IsVisible);

    static Button Button(string label)
    {
        var tree = Tree(w.ModalOpen ? (DependencyObject)Sheet() : w.Surface);
        return tree.OfType<Button>()
            .FirstOrDefault(b =>
                b.IsVisible
                && b.IsEnabled
                && (
                    AutomationProperties.GetName(b) == label
                    || Tree(b).OfType<TextBlock>().Any(t => t.Text == label)
                )
            )
            ?? throw new InvalidOperationException("Button not found: " + label + " in " + w.ModalTitle);
    }

    static void Click(string label)
    {
        Pump();
        var button = Button(label);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        w.UpdateLayout();
        Pump();
    }

    static void Capture(string name, int width = 1280, int height = 820, bool onlyModal = false)
    {
        SetSize(width, height);
        var root = w.Surface;
        var bmp = new RenderTargetBitmap(
            (int)Math.Ceiling(root.ActualWidth),
            (int)Math.Ceiling(root.ActualHeight),
            96,
            96,
            PixelFormats.Pbgra32
        );
        bmp.Render(root);
        BitmapSource output = bmp;
        if (w.ModalOpen)
        {
            var surface = Sheet();
            var bounds = surface.TransformToAncestor(root).TransformBounds(new Rect(surface.RenderSize));
            if (
                bounds.X < 14
                || bounds.Y < 14
                || bounds.Right > root.ActualWidth - 14
                || bounds.Bottom > root.ActualHeight - 14
            )
                errors.Add(name + " dialog outside viewport: " + bounds);
            if (
                surface.Background is not SolidColorBrush paper
                || paper.Color != Theme.Brush("Paper").Color
                || surface.BorderBrush is not SolidColorBrush line
                || line.Color != Theme.Brush("Border").Color
                || surface.CornerRadius != new CornerRadius(16)
                || surface.BorderThickness != new Thickness(1)
                || surface.Effect is not System.Windows.Media.Effects.DropShadowEffect
                || AutomationProperties.GetName(surface) != w.ModalTitle
            )
                errors.Add(name + " dialog surface or accessible title differs from theme");
            if (surface.ActualHeight < 100 || surface.ActualWidth < 270)
                errors.Add(name + " dialog too small");
            if (surface.Child is Grid body)
            {
                double bottom = 0;
                foreach (FrameworkElement row in body.Children)
                {
                    if (!row.IsVisible)
                        continue;
                    var rect = row.TransformToAncestor(surface).TransformBounds(new Rect(row.RenderSize));
                    if (rect.Y < bottom - 1 || rect.Bottom > surface.ActualHeight + 1)
                        errors.Add(name + " header/content/footer overlap: " + rect);
                    bottom = rect.Bottom;
                }
            }
            if (onlyModal)
            {
                var crop = new Int32Rect(
                    (int)bounds.X - 12,
                    (int)bounds.Y - 12,
                    (int)bounds.Width + 24,
                    (int)bounds.Height + 24
                );
                output = new CroppedBitmap(bmp, crop);
            }
            foreach (var button in Tree(surface).OfType<Button>().Where(b => b.IsVisible && b.ActualHeight > 0))
            {
                var pos = button.TransformToAncestor(surface).TransformBounds(new Rect(button.RenderSize));
                if (pos.X < -1 || pos.Right > surface.ActualWidth + 1 || button.ActualWidth < 18)
                    errors.Add($"{name}: button {AutomationProperties.GetName(button)} outside content, {pos}");
            }
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(output));
        using var stream = File.Create(Path.Combine(destination, name + ".png"));
        encoder.Save(stream);
        captures++;
        Console.WriteLine($"{name}  {output.PixelWidth}x{output.PixelHeight}");
    }

    static AnalysisResult FixtureAnalysis()
    {
        var song = Studies.Create()[0];
        var raw = new List<Detection>();
        for (int i = 0; i < song.Bars.Count; i++)
        {
            foreach (var h in song.Bars[i].Hits)
            foreach (var t in h.Notes)
                raw.Add(new((i * 16 + h.Step) * 15.0 / song.Bpm, h.Length * 15.0 / song.Bpm, t.Pitch(), .8));
        }
        raw.Insert(0, new(0, .28, 55, .36));
        return new(raw, song.Bpm, song.Seconds);
    }

    static void Dialogs(string sandbox, bool compact)
    {
        w.ChangeTheme(compact);
        int width = compact ? 820 : 1320,
            height = compact ? 570 : 900;
        SetSize(width, height);
        string prefix = compact ? "d-" : "m-";
        int scrolled = 0;
        void Shot(string name, Action show, bool full = false)
        {
            if (w.ModalOpen)
                w.CloseModal();
            show();
            Pump();
            Check(w.ModalOpen, name + " is closed");
            // Keep test-machine and user names out of the local screenshot gallery.
            string example = @"D:\Music\Fret Studio\吉他练习\指弹曲谱与练习记录\便携曲谱备份 2026";
            foreach (var text in Tree(Sheet()).OfType<TextBlock>().Where(b => b.Text.Contains(sandbox)))
                text.Text = text.Text.Replace(sandbox, example);
            foreach (var field in Tree(Sheet()).OfType<TextBox>().Where(b => b.Text.Contains(sandbox)))
                field.Text = field.Text.Replace(sandbox, example);
            Capture(prefix + name, width, height, !full);
            if (Sheet().Child is Grid body)
            {
                var scroll = body.Children.OfType<ScrollViewer>().Single();
                if (name == "separated" && scroll.ScrollableHeight > 1)
                    errors.Add(
                        $"Comparison buttons need scrolling at {width}x{height} ({scroll.ScrollableHeight:F1}px)"
                    );
                if (scroll.ScrollableHeight > 1)
                {
                    // Bring the last content row into view while the title and
                    // action row stay put, including in minimum-height dialogs.
                    var first = body.Children[0].TranslatePoint(new(), body);
                    var last = body.Children[body.Children.Count - 1].TranslatePoint(new(), body);
                    scroll.ScrollToBottom();
                    Pump();
                    if (
                        scroll.VerticalOffset < scroll.ScrollableHeight - 1
                        || first != body.Children[0].TranslatePoint(new(), body)
                        || last != body.Children[body.Children.Count - 1].TranslatePoint(new(), body)
                    )
                        errors.Add(prefix + name + " failed to scroll with pinned controls");
                    scrolled++;
                }
            }
            w.CloseModal();
        }
        var fixture = FixtureAnalysis() with { Stereo = true };
        var versions = fixture.Arrange("晴天的吉他", 88, 4, 4);
        var tracks = versions.Select(c => new TrackChoice(c.Label, c.Score, c.Description)).ToList();
        Shot("import", w.ImportDialog, true);
        Shot("audio", () => w.CandidatesDialog("", fixture, versions));
        Shot("separated", () =>
        {
            double[] times = Enumerable.Range(0, 70).Select(i => i * 60.0 / 88 + .04 * Math.Sin(i * .5)).ToArray();
            var analysis = fixture with
            {
                Separation = new GuitarReview(new(), true, [], new BeatTrack(times), true, 374, 68),
            };
            var options = analysis.Arrange("晴天的吉他", 88, 4, 4);
            foreach (var option in options)
                option.Score.Bars[2].Note = "待核对";
            w.CandidatesDialog("demo.wav", analysis, options, SourceChannel.Professional);
            CheckRecordingSeek();
            Click("下一处待核对");
            Click("固定速度");
        });
        Shot("original-fallback", () =>
        {
            var direct = fixture with { Separation = new GuitarReview(null, false, [], null, true, 5, 2, true) };
            w.CandidatesDialog("demo.wav", direct, direct.Arrange("独奏录音", 88, 4, 4), SourceChannel.Guitar);
            Click("过载");
        });
        Shot("channels", () =>
        {
            w.CandidatesDialog("", fixture, versions);
            Click("左右混合");
            Click("减少居中声");
        });
        Shot("compound", () =>
            w.CandidatesDialog("", fixture, fixture.Arrange("月下的吉他", 96, 6, 8), SourceChannel.Side)
        );
        Shot("score", () => w.TrackPicker(tracks));
        Shot("new", w.NewDialog);
        Shot("edit", () => w.EditBar(0, 0));
        Shot("details", () => w.DetailsDialog(w.Song!));
        Shot("export", () => w.ExportDialog(w.Song!));
        Shot("more", w.SongDialog);
        Shot("remove", () => w.RemoveDialog(w.Item!));
        Shot("jump", w.JumpDialog);
        Shot("lesson", w.LessonDialog);
        Shot("board", w.BoardDialog);
        Shot("speed", w.SpeedDialog);
        Shot("loop", w.LoopDialog);
        Shot("tuner", w.TunerDialog);
        Shot("follow", w.StartFollow);
        Shot("input", () =>
        {
            w.StartFollow();
            Click("选择输入设备");
        });
        var listInputs = w.InputDevices;
        w.InputDevices = () => [];
        Shot("noinput", () =>
        {
            w.StartFollow();
            Click("选择输入设备");
        });
        w.InputDevices = listInputs;
        Shot("mic-error", () =>
        {
            w.StartFollow();
            w.Error(new IOException("无法打开麦克风。请检查 Windows 麦克风权限，或换一个输入设备。"));
        });
        Shot("single", () =>
        {
            w.StartFollow();
            Click("逐音练习");
        });
        Shot("review", () => w.ReviewDialog(new(12, 85, 74, 11, [new(3, 3, 2.7), new(7, 2, 2.1), new(9, 1, 1.8)])));
        Shot("smooth", () => w.ReviewDialog(new(8, 61, 86, 7, [])));
        Shot("settings", w.SettingsDialog);
        Shot("folder", () => w.FolderDialog(Path.Combine(sandbox, "音符 目录")));
        Shot("existing", () => w.FolderDialog(w.Store.Root));
        Shot("navigation", w.NavigationDialog);
        Shot("help", w.HelpDialog);
        Shot("keys", w.ShortcutsDialog);
        Shot("about", w.AboutDialog);
        Shot("license", () =>
        {
            w.AboutDialog();
            Click("素材及组件来源");
        });
        foreach (
            string resource in typeof(MainWindow)
                .Assembly.GetManifestResourceNames()
                .Where(n => n.StartsWith("Licenses.") && !n.Contains("Attribution"))
        )
        {
            string name = resource[9..^4].Replace("-LICENSE", "");
            Shot("license-" + name, () =>
            {
                w.AboutDialog();
                Click(name);
            });
        }
        Shot("exit", () =>
            w.Confirm(
                "无法保存设置",
                "请检查曲谱目录的连接和写入权限。已保存的曲谱仍会保留。",
                "仍然退出",
                () => { },
                true
            )
        );
        Shot("recover", () => w.Recover(new IOException("原曲谱库暂时不可用。")));
        Shot("progress", () => w.Loading("正在识谱", "正在分析音高、节拍与和声，请稍候。", () => { }));
        Shot("error", () => w.Error(new InvalidDataException("没有识别到吉他音域内的音符。请尝试更清晰的录音。")));
        Shot("validation", () =>
        {
            w.LoopDialog();
            Pump();
            Tree(Sheet()).OfType<TextBox>().First().Text = "0";
            Click("开始循环");
        });
        Shot("discard", () =>
        {
            w.EditBar(0, 0);
            Click("3");
            w.CancelModal();
        });
        Console.WriteLine($"Dialogs at {width}x{height}, scrolled {scrolled} content areas to the last row.");
        w.ChangeTheme(false);
    }

    static void Pages()
    {
        w.Navigate(MainWindow.View.Library);
        Capture("library", 1270, 820);
        w.Navigate(MainWindow.View.History);
        Capture("emptyhistory");
        for (int i = 0; i < 6; i++)
            w.Store.Data.History.Add(
                new DayLog
                {
                    Day = DateOnly.FromDateTime(DateTime.Today.AddDays(-i)),
                    ScoreId = w.Song!.Id,
                    Title = w.Song.Title,
                    Seconds = 321 + i % 3 * 335,
                    Rounds = i + 3,
                }
            );
        w.Navigate(MainWindow.View.History);
        Capture("history");
        w.Navigate(MainWindow.View.Practice);
        w.SetLoop(1, 3, 5);
        w.SetSpeed(.6);
        w.Jump(2, 4);
        Capture("playing", 1320, 900);
        w.SetLoop(-1, -1);
        w.SetSpeed(1);
        w.Jump(0);
        w.scoreView!.Format(1, 100);
        Capture("staff");
        w.scoreView.Format(2, 100);
        Capture("tab");
        w.scoreView.Format(0, 100);
    }
}
