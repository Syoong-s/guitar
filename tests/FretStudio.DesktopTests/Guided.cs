using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FretStudio;
using FretStudio.Music;
using FretStudio.Rendering;

internal static partial class Program
{
    static void Integrated()
    {
        SetSize(1280, 835);
        w.Navigate(MainWindow.View.Practice);
        var original = w.Song!.Id;
        w.Prefs.PreviewNext = true;
        w.Prefs.LookAhead = 1;
        w.Prefs.BoardLabels = 0;
        w.Prefs.BoardEffect = 1;
        w.Prefs.LeftHanded = false;
        w.ChangeBoardMode(0);
        w.SetLoop(-1, -1);
        w.Jump(0);
        Pump();
        var board = w.guide!;
        Check(
            board.IsVisible && !w.waterfall!.IsVisible && !w.board!.IsVisible && board.ActualWidth > 940,
            "one full-width animated instrument"
        );
        Check(board.TargetCount == 1 && board.Cues[0].Hit.Notes.Length == 3, "deduplicate future fret markers");
        var next = board.Cues[1];
        var at = board.Center(next.Hit.Notes[0]);
        Check(board.Activate(at) && w.Engine!.State.Step == next.Hit.Step, "click next target to seek");
        Pump();
        Check(
            board.Center(next.Hit.Notes[0]) == at && board.Position == next.Hit.Step,
            "target is fixed on arrival"
        );
        var empty = new Tone(6, 5);
        Check(
            board.Activate(board.Center(empty)) && w.Engine!.State is { Step: 2, Audible: true },
            "audition without seeking"
        );
        Pump();
        Check(board.TargetCount == 0, "audition hides cues");
        w.Jump(0);
        Pump();
        Check(board.TargetCount > 0, "manual seek restores cues");
        w.SetLoop(0, 1, 0, 2);
        w.Jump(0, 14);
        Pump();
        Check(board.NextBar == 0 && board.Cues[1].Pass == 2, "preview follows per-bar loop");
        w.SetLoop(-1, -1);
        w.BoardDialog();
        Pump();
        var example = Tree(Sheet()).OfType<GuidedFretboard>().Single();
        Check(example.FirstFret == 1 && example.LastFret <= 9, "preview starts close up");
        Click("渐显");
        Click("预览指板动效");
        WaitUntil(() => example.FirstFret > 6 && example.LastFret >= 15, "preview missed high position");
        w.CancelModal();
        var stopped = example.Position;
        Check(
            w.Prefs.BoardEffect == 1 && !example.IsVisible && w.Engine!.State.Step == 14 && !w.Engine.State.Running,
            "cancel preview is isolated"
        );
        w.BoardDialog();
        Click("透视");
        Click("品位");
        Click("远");
        Click("应用");
        Check(w.Prefs is { BoardEffect: 2, BoardLabels: 1, LookAhead: 2 }, "board style and labels applied");
        w.Engine!.Seek(15.1);
        w.RefreshPractice(true);
        w.ToggleStage();
        w.ChangeTheme(true);
        Capture("perspective", 1280, 810);
        w.ToggleStage();
        w.ChangeTheme(false);
        w.Prefs.PreviewNext = false;
        w.RefreshPractice(true);
        Pump();
        Check(board.TargetCount == 0 && board.Cues.Length == 1, "no ghost markers when preview disabled");
        w.Prefs.PreviewNext = true;
        w.Prefs.LookAhead = 1;
        w.Prefs.BoardEffect = 1;
        Tone[] em = [new(6, 0), new(5, 2), new(4, 2), new(3, 0), new(2, 0), new(1, 0)];
        Tone[] g = [new(6, 3), new(5, 2), new(4, 0), new(3, 0), new(2, 0), new(1, 3)];
        Bar Strum(string chord, Tone[] grip) =>
            new Bar { Chord = chord, Hits = Enumerable.Range(0, 16).Select(i => new Hit(i, 1, grip)).ToList() };
        var study = new Score
        {
            Title = "节奏练习 · 连续扫弦",
            Category = "换和弦",
            Bpm = 96,
            Artwork = 3,
            Bars =
            [
                Strum("Em", em),
                Strum("G", g),
                new Bar { Hits = [new(0, 2, [new(6, 0), new(1, 24)]), new(2, 2, [new(3, 21)])] },
                new Bar { Hits = [new(0, 4, [new(6, 1), new(1, 24)])] },
            ],
        };
        w.Store.Store(study);
        w.OpenSong(study.Id);
        w.ChangeBoardMode(0);
        w.ToggleStage();
        board = w.guide!;
        SetSize(1320, 865);
        byte[] Strings(double step)
        {
            w.Engine!.Seek(step);
            w.RefreshPractice(true);
            Pump();
            Check(board.TargetCount == 0 && board.Cues.Length == 4, "repeated strum occupies six cells once");
            var size = w.Surface.RenderSize;
            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(w.Surface);
            var p = board.TranslatePoint(board.Center(em[0]), w.Surface);
            var pixels = new byte[80 * 30 * 4];
            bitmap.CopyPixels(new Int32Rect((int)p.X - 40, (int)p.Y - 15, 80, 30), pixels, 80 * 4, 0);
            return pixels;
        }
        foreach (int style in new[] { 0, 2, 1 })
        {
            w.Prefs.BoardEffect = style;
            var before = Strings(5.05);
            var near = Strings(5.78);
            Check(
                before.Zip(near).Count(pair => Math.Abs(pair.First - pair.Second) > 16) > 75,
                "visible reattack on the same fret"
            );
        }
        Capture("restrike", 1320, 865);
        w.Engine!.Seek(15.62);
        w.RefreshPractice(true);
        Capture("strum-change", 1280, 810);
        Check(board.TargetCount == 3, "three changed positions in a partially repeated chord");
        Check(example.Position == stopped, "sample clock left running after closing settings");
        w.ToggleStage();

        int tested = 0;
        void CheckCells()
        {
            Pump();
            Check(board.Hit(new Point(0, 0)) == null && !board.Activate(new Point(-5, 3)), "outside board");
            for (int s = 1; s <= 6; s++)
            {
                var open = board.Center(new(s, 0));
                for (int f = 0; f <= board.LastFret; f++)
                {
                    if (f > 0 && f < board.FirstFret)
                        continue;
                    var tone = new Tone(s, f);
                    var pt = board.Center(tone);
                    Check(
                        pt.X > 0
                            && pt.X < board.ActualWidth
                            && pt.Y > 0
                            && pt.Y < board.ActualHeight
                            && board.Hit(pt) == tone
                            && (f == 0 || w.Prefs.LeftHanded == (open.X > pt.X)),
                        "cell hit or mirror: " + tone
                    );
                    tested++;
                }
            }
        }
        foreach (var (width, height) in new[] { (840, 580), (1360, 940) })
        foreach (bool left in new[] { false, true })
        foreach (int effect in new[] { 0, 1, 2 })
        {
            w.Prefs.BoardEffect = effect;
            w.Prefs.LeftHanded = left;
            SetSize(width, height);
            w.Prefs.PreviewNext = false;
            w.SetLoop(2, 2);
            CheckCells();
            Check(board.FirstFret > 1 && board.LastFret == 24, "keep high position and open strings visible");
            w.SetLoop(-1, -1);
            w.Prefs.PreviewNext = true;
            w.Jump(2);
            Pump();
            var high = board.Center(new(1, 24));
            w.Jump(3);
            CheckCells();
            Check(high == board.Center(new(1, 24)), "fret cannot slide at a bar boundary");
            Check(board.FirstFret == 1 && board.LastFret == 24, "whole neck when necessary");
        }
        // Resize in the middle of the 1.4-second audition. The far
        // edge of a high position must not disappear under the marker.
        SetSize(1360, 940);
        w.SetLoop(2, 2);
        Pump();
        var edge = new Tone(6, board.FirstFret);
        Check(edge.Fret == 18 && board.Activate(board.Center(edge)), "pick lowest visible fret before resize");
        SetSize(840, 580);
        Check(
            board.FirstFret <= edge.Fret && board.Hit(board.Center(edge)) == edge,
            "keep audition in visible range"
        );
        w.Jump(2);
        Pump();
        Check(board.FirstFret == 19, "return to fitted hand after audition");

        // A note auditioned in the wider static view can lie outside the
        // normal window of an already initialized guided board.
        var outside = new Tone(1, 4);
        board.Update(w.Song!, w.Options, 2 * study.BarSize, 1, 0, true, 1, true, 1, 2, outside);
        Pump();
        Check(
            board.FirstFret <= 4 && board.LastFret == 24 && board.Hit(board.Center(outside)) == outside,
            "adopt the audition from the static view"
        );
        w.RefreshPractice(true);
        Pump();
        Check(board.FirstFret == 19, "drop extra cells on return from static view");

        w.Prefs.LeftHanded = false;
        w.Prefs.BoardEffect = 1;
        w.SetLoop(0, 0);
        SetSize(1360, 940);
        var upper = new Tone(2, board.LastFret);
        Check(upper.Fret == 7 && board.Activate(board.Center(upper)), "audition the last fret");
        w.ChangeBoardMode(3);
        SetSize(840, 580);
        w.ChangeBoardMode(0);
        Pump();
        Check(
            board.LastFret == 7 && board.Hit(board.Center(upper)) == upper,
            "upper audition edge after changing view"
        );
        w.Jump(0);
        Pump();
        Check(board.LastFret == 6, "restore normal width after edge preview");
        w.SetLoop(-1, -1);
        w.Prefs.LeftHanded = true;
        w.Prefs.BoardEffect = 2;
        SetSize(1360, 940);
        w.Prefs.PreviewNext = true;
        w.Prefs.BoardLabels = 3;
        var capo = new Score
        {
            Title = "移调指法练习",
            Capo = 4,
            Bars =
            [
                new Bar
                {
                    Hits = [new(0, 4, [new(6, 0), new(4, 18)]), new(4, 4, [new(2, 20)]), new(8, 4, [new(2, 17)])],
                },
            ],
        };
        w.Store.Store(capo);
        w.OpenSong(capo.Id);
        w.ChangeBoardMode(0);
        board = w.guide!;
        w.Engine!.Seek(1.75);
        w.RefreshPractice(true);
        CheckCells();
        Check(board.LastFret == 20 && board.FirstFret > 1, "capo reduces the highest available fret");
        Capture("mirror-capo", 1120, 795);

        w.Prefs.LeftHanded = false;
        w.Prefs.BoardLabels = 0;
        w.Prefs.BoardEffect = 1;
        w.OpenSong(original);
        foreach (var remove in new[] { study, capo })
            File.Delete(w.Store.Archive(w.Store.Data.Items.Single(x => x.Id == remove.Id)));
        w.RefreshSide();
        w.SetLoop(-1, -1);
        w.Jump(0);
        Console.WriteLine(
            $"PASS integrated cues, repeated stroke pixels, loops, preview and audition, {tested} cell centers"
        );
    }
}
