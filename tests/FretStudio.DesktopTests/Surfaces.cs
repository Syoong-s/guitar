using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FretStudio;
using FretStudio.Controls;
using FretStudio.Music;

internal static partial class Program
{
    static void Snapshot(Visual target, string name, double width, double height, double factor = 1)
    {
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * factor),
            (int)Math.Ceiling(height * factor),
            96 * factor,
            96 * factor,
            PixelFormats.Pbgra32
        );
        bitmap.Render(target);
        var output = new PngBitmapEncoder();
        output.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(destination, name + ".png"));
        output.Save(file);
        captures++;
        Console.WriteLine($"{name}  {bitmap.PixelWidth}x{bitmap.PixelHeight}");
    }

    static void CheckTextCommands(TextBox field, ContextMenu menu)
    {
        // Intercept paste so this test never inspects or changes the user's clipboard.
        int queries = 0;
        bool available = false;
        bool pasted = false;
        CommandManager.AddPreviewCanExecuteHandler(field, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Paste)
                return;
            queries++;
            e.CanExecute = available;
            e.Handled = true;
        });
        CommandManager.AddPreviewExecutedHandler(field, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Paste)
                return;
            pasted = true;
            e.Handled = true;
        });
        CommandManager.InvalidateRequerySuggested();
        Pump();
        Check(queries == 0, "closed text menu queried clipboard");
        var paste = menu.Items.OfType<MenuItem>().Single(item => item.InputGestureText == "Ctrl+V");
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Check(!paste.IsEnabled && queries > 0, "empty clipboard on open");
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.ClosedEvent));
        available = true;
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Check(paste.IsEnabled, "clipboard state changed between opens");
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.ClosedEvent));
        paste.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(pasted, "text command lost after menu closed");
        int count = queries;
        CommandManager.InvalidateRequerySuggested();
        Pump();
        Check(queries == count, "closed text menu kept listening to commands");
    }

    static void Surfaces()
    {
        w.Navigate(MainWindow.View.Practice);
        var original = w.Song!;
        var id = original.Id;
        w.Jump(0);
        w.SetSpeed(1);
        w.SetLoop(-1, -1);
        w.Prefs.BoardLabels = 3;
        w.Prefs.PreviewNext = true;
        w.RefreshPractice(true);
        Capture("hints", 1340, 925);
        w.Prefs.LeftHanded = true;
        w.Jump(3);
        Capture("left", 1160, 720);
        w.Prefs.LeftHanded = w.Prefs.PreviewNext = false;
        w.Prefs.BoardLabels = 0;
        w.Jump(0);
        SetSize(640, 430);
        var bounds = w.Surface.TransformToAncestor(w).TransformBounds(new Rect(w.Surface.RenderSize));
        Check(
            bounds.Width <= w.ActualWidth + 2 && bounds.Height <= w.ActualHeight + 2,
            "small-screen scale " + bounds
        );
        Snapshot(w, "compact-200", 640, 430, 2);
        w.EditBar(0, 0);
        Pump();
        Snapshot(w, "compact-edit-200", 640, 430, 2);
        w.CloseModal();
        SetSize(1000, 665);
        Snapshot(w, "practice-150", 1000, 665, 1.5);
        SetSize(1320, 860);
        foreach (bool dark in new[] { false, true })
        {
            w.ChangeTheme(dark);
            w.NewDialog();
            Pump();
            var field = Field("SongTitle");
            field.Text = "示范曲";
            field.SelectAll();
            var menu = field.ContextMenu!;
            menu.PlacementTarget = field;
            menu.Style = (Style)Application.Current.FindResource(typeof(ContextMenu));
            CheckTextCommands(field, menu);
            menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            menu.Arrange(new Rect(menu.DesiredSize));
            menu.UpdateLayout();
            Check(menu.Items.Count == 4 && menu.ActualHeight >= 80, "text menu");
            Snapshot(menu, (dark ? "d-" : "m-") + "text", menu.ActualWidth, menu.ActualHeight);
            w.CloseModal();
        }
        w.ChangeTheme(false);
        var dense = new Score
        {
            Title = "高把位练习 · 半音与延音",
            Numerator = 12,
            Denominator = 8,
            Bars =
            [
                new Bar
                {
                    Chord = "Em7",
                    Hits =
                    [
                        new(0, 2, [new(6, 0)]),
                        new(2, 2, [new(1, 20)]),
                        new(4, 8, [new(1, 22)]),
                        new(12, 12, [new(3, 5)]),
                    ],
                },
                new Bar
                {
                    Chord = "Am",
                    Hits = Enumerable.Range(0, 24).Select(n => new Hit(n, 1, [new(1, 12 + n % 12)])).ToList(),
                },
                new Bar
                {
                    Hits =
                    [
                        new(2, 5, [new(4, 3), new(3, 1)]),
                        new(11, 1, [new(3, 15)]),
                        new(12, 1, [new(3, 14)]),
                        new(13, 1, [new(4, 14)]),
                    ],
                },
                new Bar
                {
                    Hits =
                    [
                        new(0, 2, [new(6, 0), new(1, 24)]),
                        new(3, 6, [new(4, 11), new(3, 10), new(2, 9)]),
                        new(9, 12, [new(1, 5)]),
                    ],
                },
            ],
        };
        w.Store.Store(dense);
        w.OpenSong(dense.Id);
        Capture("dense", 1320, 955);
        w.Jump(1);
        w.Prefs.PreviewNext = true;
        w.ChangeBoardMode(3);
        Capture("dense-roll", 960, 670);
        var lanes = w.waterfall!;
        for (int k = 0; k < 11; k++)
        {
            w.Engine!.Seek(dense.BarSize + k * .1);
            w.RefreshPractice();
            Pump();
            Check(lanes.Shown >= 4, "enough sixteenths visible");
            for (int i = 1; i < lanes.Shown; i++)
                Check(
                    lanes.Marker(i).Bounds.Top > lanes.Marker(i - 1).Bounds.Bottom,
                    "digits must not overlap in dense runs"
                );
        }

        w.ChangeBoardMode(0);
        w.Jump(3);
        Capture("dense-end", 970, 630);
        w.OpenSong(id);
        File.Delete(w.Store.Archive(w.Store.Data.Items.Single(s => s.Id == dense.Id)));
        w.RefreshSide();
        SetSize(1280, 840);
        Console.WriteLine("PASS small windows, left-handed board, finger hints, high positions, text commands");
    }
}
