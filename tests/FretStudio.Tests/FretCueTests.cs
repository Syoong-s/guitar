using FretStudio.Audio;
using FretStudio.Data;
using FretStudio.Music;

static partial class Program
{
    static void FretCueTiming()
    {
        var song = Studies.Create()[0];
        var options = new PlayOptions();
        var q = new FretCues();
        void At(double at, double lead = 0, int distance = 1, bool future = true, int pass = 1) =>
            q.Update(song, options, at, pass, lead, distance, future);
        At(.5);
        Check(q.Visible.Length == 4 && q.Visible[0].Hit.Notes.Length == 3, "one cue per chord");
        Near(q.Visible[0].Progress, .25, 1e-9, "duration of sounding chord");
        Near(q.Visible[1].Progress, .25, 1e-9, "time to pluck");
        At(1.99);
        Check(q.Visible[1].Progress > .99 && q.Visible[1].Depth == 1, "just before the next note");
        var arrival = q.Visible[1].Hit;
        At(2);
        Check(
            q.Visible[0].Hit == arrival && q.Visible[0] is { Depth: 0, Due: 0, Progress: 0 },
            "same spot on arrival"
        );
        At(1, distance: 0);
        Check(q.Visible.Length == 2, "short lookahead");
        At(1, distance: 2);
        Check(q.Visible.Length == FretCues.Capacity, "fixed maximum event count");
        At(1, future: false);
        Check(q.Visible.Length == 1 && q.Visible[0].Depth == 0, "quiet practice");
        At(0, lead: 16, distance: 0);
        Check(
            q.Visible.Length == 1 && q.Visible[0] is { Depth: 1, Due: 16, Progress: 0 },
            "first target before count-in"
        );
        At(6, lead: 1);
        Check(
            q.Visible[0].Hit.Step == 6 && q.Visible[0].Due == 1 && q.LocalStep < 0,
            "no pre-roll of previous notes"
        );
        At(5.5, lead: .75);
        Check(
            q.Visible[0].Hit.Step == 4 && q.Visible[0].Due == .75 && q.Visible[1].Due == 1.25,
            "resume during a hold"
        );
        At(14, lead: -1.25);
        Check(
            q.Bar == 0 && q.NextBar == 1 && q.Visible[1].Bar == 1 && q.Visible[1].Due == .75,
            "fractional tracking across bars"
        );
        Near(q.Visible[1].Progress, .625, 1e-9, "tracker can approach without anticipating the attack");
        At(song.TotalSteps - .5);
        Check(q.Visible.Length == 1 && q.NextBar == -1, "no invented attack at the end");
        At(song.TotalSteps);
        Check(q.Visible.IsEmpty && q.NextBar == -1, "stop clears all targets");
        options = new(LoopFrom: 1, LoopTo: 2, PlaysPerBar: 3);
        At(31.25, pass: 2);
        Check(q.NextBar == 1 && q.Visible[1] is { Bar: 1, Pass: 3, Due: .75 }, "practice same bar again");
        At(31.25, pass: 3);
        Check(q.NextBar == 2 && q.Visible[1] is { Bar: 2, Pass: 1 }, "advance after last pass");
        At(47.25, pass: 3);
        Check(q.NextBar == 1 && q.Visible[1] is { Bar: 1, Pass: 1 }, "loop back after last pass");

        Tone[] grip = [new(6, 0), new(5, 2), new(4, 2), new(3, 0), new(2, 0), new(1, 0)];
        song = new Score
        {
            Numerator = 12,
            Denominator = 8,
            Bars =
            [
                new Bar { Hits = Enumerable.Range(0, 24).Select(i => new Hit(i, 1, grip)).ToList() },
                new Bar { Hits = [new(12, 6, [new(1, 24)])] },
                new Bar(),
            ],
        };
        song.Validate();
        options = new();
        At(7.75, distance: 2);
        Check(
            q.Visible.Length == 6 && q.Visible[1].Hit.Step == 8 && q.Visible[1].Progress == .75,
            "identical six-string strokes still have independent onsets"
        );
        for (int i = 0; i < 24; i++)
        {
            At(i + .125);
            Check(q.Visible[0].Hit.Step == i && q.Visible[0].Depth == 0, "no lost or doubled stroke");
        }
        At(24, distance: 0);
        Check(q.Visible.IsEmpty, "short horizon suppresses distant cues");
        At(24);
        Check(q.Visible.Length == 1 && q.Visible[0] is { Depth: 1, Due: 12, Progress: 0 }, "rest before high fret");
        At(33);
        Near(q.Visible[0].Progress, .5, 1e-9, "compound meter fills in six steps");
        At(45);
        Check(q.Visible.IsEmpty, "end of sustain in silent measure");

        // Validate preview order against actual playback, including count-in,
        // a per-bar drill and the speed increase at the A/B boundary.
        song = Studies.Create()[0];
        options = new(CountIn: true, LoopFrom: 1, LoopTo: 2, Increase: 5, PlaysPerBar: 2);
        var player = new Player(song, options);
        player.Play();
        float[] samples = new float[1024];
        int reached = 0;
        FretCue? pending = null;
        for (int i = 0; i < 760; i++)
        {
            var state = player.State;
            At(state.Step, state.LeadSteps, pass: state.BarPass);
            var first = q.Visible[0];
            var next = q.Visible[first.Depth == 0 ? 1 : 0];
            if (pending is FretCue expected && (next.Hit != expected.Hit || next.Pass != expected.Pass))
            {
                Check(
                    first.Depth == 0
                        && first.Bar == expected.Bar
                        && first.Pass == expected.Pass
                        && first.Hit == expected.Hit,
                    "preview agrees with playback"
                );
                reached++;
            }
            pending = next;
            player.Render(samples);
        }
        Check(reached >= 34 && player.State.Repeats >= 1, "checked a complete A/B loop");
        player.Pause();

        // Warm the exact hot path, keeping tests and WPF out of the measurement.
        void FillWindow()
        {
            for (int i = 0; i < 4096; i++)
                q.Update(song, options, 16 + (i % 512) / 16.0, 2, 0, 2, true);
        }
        FillWindow();
        long initial = GC.GetAllocatedBytesForCurrentThread();
        FillWindow();
        Check(GC.GetAllocatedBytesForCurrentThread() == initial, "steady state cue generation allocates nothing");
    }

    static void BoardPreferences()
    {
        string path = Path.Combine(root, "指板外观");
        using (var library = new Library(path))
        {
            var prefs = library.Settings;
            Check(
                prefs.BoardView == 0 && prefs.BoardEffect == 1 && prefs.PreviewNext && prefs.SmartFretboard,
                "integrated board default"
            );
            prefs.SmartFretboard = false;
            prefs.BoardEffect = 2;
            prefs.BoardView = 3;
            prefs.LeftHanded = true;
            library.Flush();
        }
        using (var library = new Library(path))
        {
            var prefs = library.Settings;
            Check(
                prefs is { BoardView: 3, BoardEffect: 2, LeftHanded: true, SmartFretboard: false },
                "independent board preferences persist"
            );
            prefs.BoardEffect = -17;
            prefs.BoardView = 700;
            library.Flush();
        }
        using var reopened = new Library(path);
        Check(reopened.Settings is { BoardView: 3, BoardEffect: 0 }, "out-of-range preferences normalized");
    }
}
