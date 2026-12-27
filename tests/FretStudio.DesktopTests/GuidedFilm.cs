using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FretStudio.Audio;
using FretStudio.Controls;
using FretStudio.Music;
using FretStudio.Rendering;
using static FretStudio.Controls.Ui;

internal static partial class Program
{
    // Comparison only. All three controls render the same passage with a
    // single sample clock. The desktop client renders only the chosen view.
    static void GuidedFilm(bool movie)
    {
        var song = Studies.Create().Single(s => s.Title == "橘色列车");
        var options = new PlayOptions(Speed: .75, LoopFrom: 0, LoopTo: 3);
        var player = new Player(song, options);
        var output = Path.Combine(Path.GetDirectoryName(destination)!, "board-movie");
        if (movie)
            Directory.CreateDirectory(output);
        const int width = 1440,
            height = 960,
            fps = 60;
        var root = Rows(86, -1, 18, -1, 18, -1, 28);
        root.Background = Theme.Brush("Paper");
        TextElement.SetFontFamily(root, w.FontFamily);
        root.Put(
            Between(
                    H(
                        Cover(-1, 34),
                        Txt("弦页", 21, "Text", true).Space(10),
                        Line(true).Sized(1, 21).Center().Space(18, 0, 18),
                        Txt("一体指板", 21, "Text", true),
                        Txt("动效对照", 16, "Muted").Space(12, 3)
                    ),
                    H(
                        Cover(song.Artwork, 32),
                        Txt(song.Title, 16, "Text", true).Space(11),
                        Txt("78 BPM   ·   4/4 拍", 15, "Muted").Space(16)
                    )
                )
                .Space(32, 0, 32)
        );

        GuidedFretboard Row(int index, string name, string detail)
        {
            var row = Cols(207, -1);
            var title = H(
                Txt(name, 26, "Text", true),
                Badge("默认", "AccentText", "Pale").Space(12, 3).VisibleIf(index == 0)
            );
            row.Put(V(title, Para(detail, 15, "Body").Space(t: 10)).Center().Space(r: 22));
            var board = row.Put(new GuidedFretboard(), 1);
            root.Put(row.Space(36, 0, 32), 0, 1 + index * 2);
            return board;
        }
        var flow = Row(0, "流光", "沿弦靠拢的两束光，\n提示下一次拨弦。");
        var fade = Row(1, "渐显", "圆环在原位逐渐变亮，\n走满一圈时拨弦。");
        var perspective = Row(2, "透视", "琴颈向远处收窄，\n指位始终贴在弦上。");

        var size = new Size(width, height);
        var pixels = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var samples = new float[Player.Rate / fps];
        int frames = (int)(fps * song.BarSize * 4 * 15 / (song.Bpm * options.Speed));
        using var sound = movie ? File.Create(Path.Combine(output, "exercise.f32")) : null;
        if (movie)
            player.Play();
        else
            player.Seek(3.02);
        for (int frame = 0; frame < (movie ? frames : 1); frame++)
        {
            var at = player.State;
            void Show(GuidedFretboard board, int style) =>
                board.Update(song, options, at.Step, at.BarPass, 0, false, 1, true, 1, style, null);
            Show(flow, 1);
            Show(fade, 0);
            Show(perspective, 2);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            Check(
                flow.ActualWidth > 1000
                    && flow.Cues.Length > 0
                    && flow.Cues.SequenceEqual(perspective.Cues)
                    && flow.Cues.SequenceEqual(fade.Cues),
                "board film position"
            );
            SaveFrame(
                pixels,
                root,
                movie
                    ? Path.Combine(output, $"frame{frame:0000}.png")
                    : Path.Combine(destination, "board-comparison.png")
            );
            if (!movie)
                break;
            player.Render(samples);
            if (frame >= frames - 10)
                for (int j = 0; j < samples.Length; j++)
                    samples[j] *= (float)(
                        .5 - .5 * Math.Cos(Math.PI * ((frames - frame) - (double)j / samples.Length) / 10)
                    );
            sound!.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
            if (frame % 120 == 0)
                Console.WriteLine($"Frame {frame} of {frames}");
        }
        if (!movie)
            captures++;
        Console.WriteLine(
            movie ? $"PASS {frames} frames of synchronized boards at {fps} fps" : "PASS board comparison"
        );
    }
}
