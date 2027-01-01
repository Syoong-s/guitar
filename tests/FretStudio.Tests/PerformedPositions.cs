using FretStudio.Audio;
using FretStudio.Music;

static partial class Program
{
    static void PerformedPositions()
    {
        var score = new Score
        {
            Bpm = 120,
            Bars =
            [
                new Bar
                {
                    Hits =
                    [
                        new Hit(14, 2, [new(3, 12), new(2, 9)])
                        {
                            Performance = [new(3, -.17, 7.62, 98), new(2, .24, 1.72, 86)],
                        },
                    ],
                },
                new Bar
                {
                    Hits =
                    [
                        new Hit(0, 2, [new(1, 9)]) { Performance = [new(1, -.30, .7, 90)] },
                        new Hit(4, 2, [new(3, 10)]) { Performance = [new(3, .35, 1.2, 92)] },
                        new Hit(13, 3, [new(5, 4)]) { Performance = [new(5, 0, 6, 94)] },
                    ],
                },
                new Bar { Hits = [new Hit(8, 4, [new(2, 3)])] },
            ],
        };
        score.Validate();
        var window = PerformanceWindow.Create(score)!;
        var list = new PlayedFret[48];
        var loop = new PlayOptions(LoopFrom: 0, LoopTo: 1);
        var single = new PlayOptions(LoopFrom: 1, LoopTo: 1);
        var repeated = new PlayOptions(LoopFrom: 0, LoopTo: 2, PlaysPerBar: 2);
        var straight = new PlayOptions();
        int Visible(
            double position,
            double ahead = 0,
            double lead = 0,
            PlayOptions? options = null,
            int pass = 1
        ) => window.Fill(list, options ?? straight, position, pass, lead, ahead);
        Check(
            Visible(13.80) == 0 && Visible(13.84) == 1 && list[0].Tone == new Tone(3, 12),
            "negative string offset"
        );
        Check(Visible(14.1) == 1 && Visible(14.25) == 2, "two independent strum arrivals");
        Check(Visible(15.80) == 3 && list[2].Bar == 1 && list[2].Step == 0, "anticipation before downbeat");
        Check(
            Visible(15.8, options: loop) == 3 && Visible(15.8, options: repeated) == 2,
            "do not anticipate skipped bar"
        );
        Check(Visible(15.8, options: repeated, pass: 2) == 3, "anticipate on last pass");
        Check(
            Visible(16) == 2 && Visible(16.45) == 1 && list[0].Bar == 0 && list[0].Step == 14,
            "tail across a bar, early string release"
        );
        Near(list[0].End, 20.35 - 16.45, 1e-8, "stop at new string attack");
        Near(list[0].Progress, (16.45 - 13.83) / (20.35 - 13.83), 1e-8, "same tail progress after a new bar");
        Check(Visible(16.45, options: single) == 0, "loop starts without an outside sustain");
        Check(Visible(16.45, options: repeated, pass: 2) == 0, "one-bar restart stops previous chord");
        Check(Visible(16.45, options: repeated, pass: 1) == 1, "first pass retains the last arrival");
        Check(
            Visible(16.45, 8, 4) == 2 && list[0].Due == 4 && list[1].Due > 7.8,
            "count-in resumes active strings"
        );
        Check(Visible(16.45, 2, 0, single) == 0 && Visible(16.45, 4, 0, single) == 1, "preview horizon");
        Check(Visible(15, 0, -.8) == 3, "microphone substep");
        Check(
            Visible(20.349) == 1 && list[0].Tone.Fret == 12 && Visible(20.35) == 1 && list[0].Tone.Fret == 10,
            "no two frets at a string cutoff"
        );
        Check(Visible(21.56) == 0, "release before end of written hit");
        Check(
            Visible(31, 8, 0, single) == 3
                && list[0].End == 1
                && list[1].Bar == 1
                && list[1].Due == 1
                && list[2].Step == 4,
            "clip at seam, preview next pass"
        );
        Check(
            Visible(31, 8) == 1 && list[0].End == 4 && Visible(32.5) == 1,
            "no double pick across a continuous bar"
        );
        Check(Visible(41) == 1 && list[0].Tone == new Tone(2, 3), "mixed performance and manual notes");
        Check(Visible(48) == 0 && Visible(-1) == 0 && window.Fill([], loop, 12, 1, 0, 1) == 0, "window boundaries");
        Check(
            window.UpdateGrip(straight, 15.85, 1) && window.Grip.Length == 3 && window.Single == null,
            "static strum grip"
        );
        Check(
            window.UpdateGrip(straight, 16.45, 1) && window.Single == score.Bars[0].Hits[0],
            "single ringing string keeps original gesture"
        );
        var saved = window.Grip;
        Check(
            !window.UpdateGrip(straight, 16.98, 1) && ReferenceEquals(saved, window.Grip),
            "no allocation between attacks"
        );
        Check(
            window.UpdateGrip(straight, 20.36, 1) && window.Grip.Single().Fret == 10,
            "same grid step can change pitch"
        );
        Check(window.UpdateGrip(straight, 21.9, 1) && window.Grip.Length == 0, "empty grip after last stop");

        // Compare a rolling projection with independent intervals at playback
        // resolution. Includes negative offsets and holes in the written grid.
        bool exact = true;
        var timeline = window.Timeline;
        for (int i = 0; i < score.TotalSteps * 80; i++)
        {
            double step = i / 80d;
            int n = Visible(step, 8);
            int j = 0;
            foreach (var note in timeline.Notes)
            {
                if (note.Start > step + 8 || note.End <= step)
                    continue;
                exact &=
                    j < n
                    && list[j].Tone.String == note.String
                    && Math.Abs(list[j].Due + step - note.Start) < 1e-8
                    && Math.Abs(list[j].End + step - note.End) < 1e-8;
                j++;
            }
            exact &= n == j;
        }
        Check(exact, "drop targets match playback across substeps");
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1200; i++)
            window.Fill(list, loop, (i * 7) % 32 + .05, 1, 0, 24);
        Check(
            GC.GetAllocatedBytesForCurrentThread() == before,
            "projecting 1200 frames allocates no managed memory"
        );

        var shift = new Score
        {
            Bpm = 90,
            Bars =
            [
                new Bar { Hits = [new Hit(2, 1, [new(1, 21)]) { Performance = [new(1, 0, 46, 108)] }] },
                new Bar(),
                new Bar { Hits = [new Hit(1, 2, [new(6, 0)])] },
                new Bar { Hits = [new Hit(2, 8, [new(3, 4)])] },
            ],
        };
        shift.Validate();
        var motion = new FretMotion(shift, new());
        var held = motion.At(42);
        Check(held.Left <= 20.000001 && held.Right >= 20.999999, "camera retains sustained high fret across rests");
        var normal = new Score { Bars = [new Bar()] };
        Check(PerformanceWindow.Create(normal) == null, "plain tab keeps the written clock");
    }
}
