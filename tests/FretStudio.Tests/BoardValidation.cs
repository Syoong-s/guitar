using System.Text.Json;
using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Music;

static partial class Program
{
    // Compare the visible frets against a forward-only simulation of six
    // strings. Include silences and every frame of the tempo map. The older
    // written-step display is measured against exactly the same clock.
    static int VerifyBoard(string path)
    {
        var song = Files.ReadScore(path);
        var window = PerformanceWindow.Create(song)
            ?? throw new InvalidDataException("需要含分弦演奏时间的弦页谱。");
        var map = window.Timeline;
        var options = new PlayOptions();
        var motion = new FretMotion(song, options, map);
        Span<PlayedFret> positions = stackalloc PlayedFret[6 * FretCues.Capacity];
        Span<int> playing = stackalloc int[7];
        playing.Fill(-1);
        const int fps = 60;
        int steps = song.BarSize,
            frames = 0,
            sounded = 0,
            across = 0,
            pastRest = 0,
            currentRest = 0,
            pastWrong = 0,
            currentWrong = 0,
            hidden = 0,
            index = 0,
            previewWrong = 0;
        var previous = motion.At(0);
        double maxMove = 0;
        var secs = song.Seconds;
        for (int frame = 0; frame / (double)fps < secs; frame++)
        {
            double at = song.StepAt(frame / (double)fps);
            if (at >= song.TotalSteps)
                break;
            frames++;
            var view = motion.At(at);
            maxMove = Math.Max(
                maxMove,
                Math.Max(Math.Abs(previous.Left - view.Left), Math.Abs(previous.Right - view.Right))
            );
            previous = view;
            int bar = (int)at / steps,
                local = (int)at % steps;
            var old = song.Bars[bar].At(local);
            while (index < map.Notes.Length && map.Notes[index].Start <= at)
            {
                playing[map.Notes[index].String] = index;
                index++;
            }
            int count = window.Fill(positions, options, at, 1, 0, 24);
            int held = 0;
            while (held < count && positions[held].Due <= 0)
                held++;
            int expected = 0;
            bool before = true,
                now = true,
                carry = false,
                cropped = false;
            for (int s = 1; s <= 6; s++)
            {
                int noteIndex = playing[s];
                if (noteIndex < 0)
                    continue;
                ref readonly var n = ref map.Notes[noteIndex];
                if (n.End <= at)
                    continue;
                expected++;
                carry |= n.Written / steps < bar;
                var tone = new Tone(s, n.Pitch - Guitar.Open[s] - song.Capo);
                before &= old != null && old.Notes.AsSpan().Contains(tone);
                bool found = false;
                foreach (var shown in positions[..held])
                    found |=
                        shown.Index == noteIndex && shown.Tone == tone && Math.Abs(shown.End + at - n.End) < 1e-8;
                now &= found;
                cropped |= !Inside(view, tone.Fret);
                if (n.Slide && n.Cents != null)
                    cropped |= !Inside(view, PlayedTone.Destination(n.Cents, tone.Fret));
            }
            bool upcoming = true;
            for (int j = held; j < count; j++)
            {
                int k = index + (j - held);
                upcoming &=
                    k < map.Notes.Length
                    && positions[j].Index == k
                    && Math.Abs(positions[j].Due + at - map.Notes[k].Start) < 1e-8;
            }
            int following = index + (count - held);
            if (
                count < positions.Length
                && following < map.Notes.Length
                && map.Notes[following].Start < at + 24 - 1e-8
            )
                upcoming = false;
            if (!upcoming)
                previewWrong++;
            if (carry)
                across++;
            if (cropped)
                hidden++;
            if (!before || (old?.Notes.Length ?? 0) != expected)
                pastWrong++;
            if (!now || expected != held)
                currentWrong++;
            if (expected > 0)
            {
                sounded++;
                if (old == null)
                    pastRest++;
                if (held == 0)
                    currentRest++;
            }
        }
        Console.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    fps,
                    frames,
                    sounded,
                    across,
                    pastRest,
                    currentRest,
                    pastWrong,
                    currentWrong,
                    previewWrong,
                    hidden,
                    maxMove,
                }
            )
        );
        return currentWrong + previewWrong + hidden == 0 ? 0 : 1;

        static bool Inside(FretWindow range, int fret) =>
            fret == 0 || range.Left <= fret - 1 + 1e-6 && range.Right >= fret - 1e-6;
    }
}
