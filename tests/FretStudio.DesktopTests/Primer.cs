using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FretStudio.Audio;
using FretStudio.Music;

internal static partial class Program
{
    // Check the optional beginner exercise through the shipping import
    // dialog and player. No external synth or sound device is involved.
    static void Primer(bool movie, bool trials)
    {
        const int width = 1280,
            height = 810,
            fps = 30;
        SetSize(width, height);
        var root = Path.GetDirectoryName(destination)!;
        var path = Path.Combine(root, "samples", "微光练习曲.fret");
        var output = Path.Combine(root, "primer-movie");
        var old = w.Song!.Id;
        w.ImportFile(path);
        WaitUntil(() => w.ModalTitle == "导入曲谱", "open guided exercise");
        Click("保存到曲谱库");
        var id = w.Song!.Id;
        w.OpenSong(old);
        w.OpenSong(id);
        var song = w.Song!;
        Check(
            song.Title == "微光练习曲"
                && song.Bpm == 72
                && song.Seconds == 40
                && song.Bars.Count == 12
                && song.Count == 142,
            "lesson survives reimport"
        );
        if (trials)
            RenderPracticeSpeeds(song, Path.Combine(root, "primer-trials"));
        w.Prefs.PreviewNext = true;
        w.Prefs.BoardEffect = 1;
        w.Prefs.BoardLabels = 1;
        w.ChangeBoardMode(0);
        w.SetSpeed(1);
        w.SetLoop(-1, -1);
        for (int i = 0; i < song.Bars.Count; i++)
        {
            w.Jump(i);
            w.LessonDialog();
            Pump();
            var note = Tree(Sheet()).OfType<TextBox>().Single().Text;
            Check(note == song.Bars[i].Note && note.Length > 10, "exercise note " + (i + 1));
            w.CancelModal();
        }
        w.Jump(0);
        if (!w.stageExpanded)
            w.ToggleStage();
        w.TogglePlay();
        if (movie)
            Directory.CreateDirectory(output);
        using var audio = movie ? File.Create(Path.Combine(output, "exercise.f32")) : null;
        var pixels = movie ? new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32) : null;
        float[] samples = new float[Player.Rate / fps];
        var attacks = new HashSet<(int Bar, int Step)>();
        double energy = 0;
        int rests = 0;
        for (int frame = 0; frame < 40 * fps; frame++)
        {
            w.RefreshPractice();
            Pump();
            w.UpdateLayout();
            var player = w.Engine!;
            int position = (int)player.State.Step;
            int bar = position / song.BarSize;
            Hit? written = song.Bars[bar].At(position % song.BarSize);
            var board = w.guide!;
            var cues = board.Cues;
            if (written == null)
            {
                Check(cues.IsEmpty || cues[0].Depth > 0, "rest has no sounding marker");
                rests++;
            }
            else
            {
                Check(
                    cues.Length > 0 && cues[0].Depth == 0 && cues[0].Hit == written && cues[0].Bar == bar,
                    "wrong onset at " + frame
                );
                foreach (var tone in written.Notes)
                    Check(board.Hit(board.Center(tone)) == tone, "lesson position lost on resize or page turn");
                attacks.Add((bar, written.Step));
            }
            Check(
                w.scoreView!.Active == bar && w.scoreView.First <= bar && w.scoreView.Last >= bar,
                "follow playback page"
            );
            if (movie)
                SaveFrame(pixels!, w.Surface, Path.Combine(output, $"frame{frame:0000}.png"));
            player.Render(samples);
            foreach (var sample in samples)
                energy += sample * sample;
            if (audio != null)
                audio.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
            if (movie && frame % 200 == 0)
                Console.WriteLine($"Primer frame {frame}");
        }
        w.Engine!.Render(samples);
        Check(
            energy > 1 && w.Engine.State.Finished && attacks.Count == 50 && rests is >= 24 and <= 26,
            "complete score with a one-beat rest"
        );
        w.Pause();
        Console.WriteLine(
            $"PASS beginner exercise, 12 tips, {attacks.Count} onsets, {rests} rest frames, 1,200 visual checks"
        );
    }

    // A comparison against time-stretched, decoded video. Synthesize each
    // tempo separately so the player's timing never passes through a codec.
    static void RenderPracticeSpeeds(Score song, string dir)
    {
        Directory.CreateDirectory(dir);
        var buffer = new float[Player.Rate / 10];
        foreach (int speed in new[] { 60, 75, 100, 125 })
        {
            var player = new Player(song, new PlayOptions(Speed: speed / 100.0)) { Volume = .72 };
            player.Play();
            using var file = File.Create(Path.Combine(dir, $"{speed}.f32"));
            int count = (int)Math.Round(song.Seconds * Player.Rate * 100 / speed);
            while (count > 0)
            {
                var block = buffer.AsSpan(0, Math.Min(count, buffer.Length));
                player.Render(block);
                file.Write(MemoryMarshal.AsBytes(block));
                count -= block.Length;
            }
        }
    }
}
