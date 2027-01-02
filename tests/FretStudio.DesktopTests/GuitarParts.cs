using System.Windows.Controls;
using FretStudio.Audio;
using FretStudio.Music;
using FretStudio.Rendering;
using FretStudio.Services;

internal static partial class Program
{
    static void HarmonicTips()
    {
        const int stride = PlayedTone.Controls;
        var samples = new byte[41 * stride];
        for (int i = 0; i < 41; i++)
            samples[i * stride + (i < 12 ? 0 : 1)] = 255;
        var timbre = new PlayedTone(3, .25, 10, 88) { Harmonics = samples };
        var hit = new Hit(14, 10, [new(3, 5)]) { Performance = [timbre] };
        var score = new Score { Bpm = 120, Bars = [new Bar { Hits = [hit] }, new Bar { TempoRatio = .5 }] };
        var clock = PerformanceMap.Build(score)!;
        var tone = clock.Notes.Single();
        var indicator = HarmonicCue.Find(tone, clock);
        Check(
            indicator is { Partial: 2 }
                && indicator.Hint(3).Contains("无需重拨")
                && indicator.Offset > 2
                && Math.Abs(clock.Elapsed(tone.Start, tone.Written + indicator.Offset) - indicator.Delay) < .0005,
            "ringing string across a tempo change"
        );
        Check(HarmonicCue.Find(tone with { Slide = true }, clock) == null, "keep slide gesture");
        score.Bars[1].Hits.Add(new Hit(1, 2, [new(3, 8)]));
        var cut = PerformanceMap.Build(score)!;
        Check(HarmonicCue.Find(cut.Notes[0], cut) == null, "stop at next fret");
        Check(
            HarmonicCue.Detect(samples, [127, 0, 0, 0, 0], 2, 1) == null
                && HarmonicCue.Detect(samples, null, .32, 1) == null
                && HarmonicCue.Detect(samples, null, 1.0, .38) == null,
            "ignore short, muted and truncated accents"
        );
        for (int i = 12; i < 41; i++)
        {
            samples[i * stride + 1] = 0;
            samples[i * stride + 2] = 255;
        }
        Check(HarmonicCue.Detect(samples, null, 2, 1) is { Partial: 3 }, "third partial change");
        for (int i = 0; i < 12; i++)
        {
            samples[i * stride] = 0;
            samples[i * stride + 2] = 255;
        }
        Check(HarmonicCue.Detect(samples, null, 2, 1) == null, "bright from the attack");
    }

    static void ImportedPair(string path)
    {
        SetSize(840, 580);
        w.Prefs.Volume = 0;
        int before = w.Store.Data.Items.Count;
        w.ImportFile(path);
        WaitUntil(() => w.ModalTitle == "导入曲谱", "load paired scores");
        Capture("pair-open", 840, 580, true);
        Click("节奏吉他");
        Click("双谱合奏");
        Button("停止合奏");
        Click("停止合奏");
        Click("主音吉他");
        Click("保存双谱并合奏");
        Check(
            w.Store.Data.Items.Count == before + 2 && w.Engine!.Paired && w.Song!.CompanionId != null,
            "import creates exactly two linked scores"
        );
        var s = w.Song!;
        var other = w.Store.Read(s.CompanionId!.Value);
        w.OpenSong(other.Id);
        Check(w.Engine!.Paired, "the other part also opens with accompaniment");
        w.OpenSong(s.Id);
        Check(w.Engine!.Paired, "reopen a saved pair with accompaniment");
        if (w.Engine!.Stereo)
        {
            var demo = new Player(s, partner: other) { Volume = 0 };
            var provider = new PlayerOutput(demo);
            demo.Play();
            var bytes = new byte[8824];
            Check(
                provider.WaveFormat.Channels == 2 && provider.Read(bytes, 1, 8821) == 8820,
                "complete silent stereo frames"
            );
            var after = demo.State;
            Check(
                after.Step > 0 && Math.Abs(provider.At(1102, after).Step / after.Step - .5) < .001,
                "audible cursor in a stereo buffer"
            );
            Check(provider.At(2205, after) == after, "stereo buffer boundary");
            var single = new PlayerOutput(demo, true);
            Check(single.WaveFormat.Channels == 1 && single.Read(bytes, 0, 4410) == 4410, "mono output fallback");
        }
        Check(other.CompanionId == s.Id && s.SharesClock(other), "paired ZIP drops any external library links");
        var line = s
            .Bars.SelectMany((b, i) => b.Hits.Select(h => (i, h)))
            .OrderByDescending(x => x.h.Performance?.Count(n => n.Slide != null) ?? 0)
            .First();
        w.Prefs.SmartFretboard = true;
        w.Prefs.BoardLabels = 1;
        w.Prefs.BoardEffect = 1;
        w.ChangeBoardMode(0);
        double where = line.i * s.BarSize + line.h.Step;
        if (line.h.Performance?.FirstOrDefault(x => x.Slide != null) is { } glide)
        {
            var curve = glide.Slide!;
            int target = Array.FindIndex(curve, c => Math.Abs((int)c) >= 85);
            where += glide.Offset + glide.Length * Math.Max(0, target) / (curve.Length - 1);
        }
        w.Jump(line.i, line.h.Step);
        w.Engine!.Seek(where);
        w.RefreshPractice(true);
        Pump();
        WaitUntil(
            () => !Tree(w.Surface).OfType<TextBlock>().Any(t => t.IsVisible && t.Text.StartsWith("已保存双谱")),
            "save notice"
        );
        Capture("pair-tab", 1320, 900);
        Check(w.scoreView!.First <= line.i && w.scoreView.Last >= line.i, "jump to score page with slide");
        if (s.MatchTone && PerformanceMap.Build(s) is { } time)
        {
            var markers = time
                .Notes.Select(n => (Note: n, Cue: HarmonicCue.Find(n, time)))
                .Where(x => x.Cue != null)
                .OrderByDescending(x => x.Note.Seconds)
                .ToArray();
            Console.WriteLine($"Sustained harmonic changes {markers.Length}");
            if (markers.Length > 0)
            {
                var (note, cue) = markers[0];
                double at = note.Written + cue!.Offset;
                int bar = (int)at / s.BarSize;
                w.Jump(bar, (int)at % s.BarSize);
                w.Engine!.Seek(Math.Min(note.End - .01, at + .6));
                w.RefreshPractice(true);
                Pump();
                Capture("pair-harmonic", 1320, 900);
                var held = new Tone(note.String, note.Pitch - Guitar.Open[note.String] - s.Capo);
                Check(w.scoreView!.Performance!.Grip.Contains(held), "held string in practice legend");
                Check(
                    w.guide!.Performed.ToArray().Any(f => f.Due <= 0 && f.Tone == held),
                    "sustain on the moving neck"
                );
                w.ChangeBoardMode(3);
                Pump();
                Capture("pair-held", 1320, 900);
                Check(w.board!.Held.Contains(held), "held string on static fretboard");
                var lane = w.waterfall!;
                Check(
                    Enumerable
                        .Range(0, lane.Shown)
                        .Select(lane.Marker)
                        .Any(p => p.Bar == note.Written / s.BarSize && p.Step == note.Written % s.BarSize),
                    "falling marker preserves original bar after a seek"
                );
                w.ChangeBoardMode(0);
                Pump();
                Check(w.scoreView!.First <= bar && w.scoreView.Last >= bar, "show sustain with harmonic change");
                Console.WriteLine(
                    $"PASS sustained harmonic at bar {bar + 1}, string {note.String}, delay {cue.Delay:F3}"
                );
                w.Jump(line.i, line.h.Step);
                w.Engine!.Seek(where);
                w.RefreshPractice(true);
            }
        }
        w.ChangeTheme(true);
        if (!w.stageExpanded)
            w.ToggleStage();
        w.RefreshPractice(true);
        Capture("pair-fret", 1240, 820);
        Check(w.scoreView!.First <= line.i && w.scoreView.Last >= line.i, "slide page after changing the theme");
        w.ImportFile(path);
        WaitUntil(() => w.ModalTitle == "导入曲谱", "load pair in dark theme");
        Capture("pair-open-night", 840, 580, true);
        Click("取消");
        Check(w.Store.Data.Items.Count == before + 2, "cancel pair import before saving");
        Console.WriteLine($"PASS ZIP paired playback and slide on bar {line.i + 1}");
    }

    // Opt-in. Use a local recording of two guitars or a generated
    // test-parts fixture. No microphone or native file dialogs.
    static void GuitarParts(string path, bool device)
    {
        HarmonicTips();
        Span<(double Left, double Right)> route = [(200, 355), (0, 45), (158, 176), (106, 120)];
        Check(
            GestureDrawing.Labels.Fit(148, 54, 520, route) == 52,
            "the label clears both the slide and the next two dots"
        );
        Span<(double Left, double Right)> reverse = [(344, 362), (400, 414), (475, 520), (165, 320)];
        Check(GestureDrawing.Labels.Fit(318, 54, 520, reverse) == 414, "mirrored label stays on its neck");
        Check(double.IsNaN(GestureDrawing.Labels.Fit(0, 40, 180, [(0, 90), (110, 169)])), "no badge over a note");
        Check(
            ScoreView.BendHint(3, [0, 0, 0, 0, 190, 200, 0, 0, 200, 200]) is { } turn
                && turn.Contains("延迟推弦")
                && turn.Contains("0 → +2 → 0 → +2"),
            "delayed double bend hint"
        );
        Check(
            ScoreView.BendHint(1, [0, 32, -30, 37, -39, 30, 0])?.Contains("揉弦") == true
                && ScoreView.BendHint(4, [0, 0, 1, 0]) == null,
            "vibrato hint and plain holds"
        );
        Check(
            ScoreView.BendHint(2, [0, -100, -190, -200, 0])?.Contains("音高下行") == true,
            "release is relative to the attack"
        );
        SetSize(1240, 840);
        w.Prefs.Volume = 0;
        var existing = w.Store.Data.Items.Select(i => i.Id).ToHashSet();
        w.ImportFile(path, SourceChannel.Professional);
        WaitUntil(() => w.ModalTitle != "正在深度识谱", "part separation", 1500);
        Check(w.ModalTitle == "选择识谱结果", "missing results");
        ScoreView Preview() => Tree(Sheet()).OfType<ScoreView>().Single();
        int Cursor() => Preview().Active * Preview().Song!.BarSize + Preview().Step;
        var mix = Preview().Song!;
        Check(mix.HasTone && mix.MatchTone, "professional preview should synthesize fitted harmonics");
        CheckRecordingSeek(mix.Seconds > 355 ? 306 : null);
        if (device)
        {
            int selected = Cursor();
            // A quick change of source can race a late compressed-file seek.
            Click("听原音");
            Click("试听曲谱");
            WaitUntil(() => Cursor() >= selected + 2, "score playback after cancelling source open");
            Click("停止试听");
            Check(Cursor() == selected, "cancelled decoder moved the cue");
            for (int i = 0; i < 2; i++)
            {
                Click("听原音");
                WaitUntil(() => Cursor() >= selected + 2, "original playback after switching back");
                Click("停止原音");
                Check(Cursor() == selected, "repeated source playback moved the comparison cue");
            }
            Console.WriteLine("PASS recording cue, quick source switch and two replays");
        }
        Capture("parts-mix", 1240, 840, true);
        if (mix.Bars.Any(bar => bar.Note.StartsWith("待核对")))
        {
            Click("下一处待核对");
            int target = Preview().Active;
            Check(
                mix.Bars[target].Note.StartsWith("待核对") && Cursor() == target * mix.BarSize,
                "seek to the start of an uncertain bar"
            );
            Check(
                Tree(Sheet())
                    .OfType<TextBlock>()
                    .Any(t => t.IsVisible && t.Text.StartsWith($"第 {target + 1} 小节 · ")),
                "show the reason for review at the cue"
            );
            Capture("parts-review", 1240, 840, true);
        }
        var cue = Cursor();
        Click("主音吉他");
        Check(Cursor() == cue, "lead cue drift");
        var lead = Preview().Song!;
        Check(lead.Count > 0 && !ReferenceEquals(lead, mix), "lead missing");
        Button("听主音");
        Button("导出双轨");
        Capture("parts-lead", 1240, 840, true);
        if (device)
        {
            Click("双谱合奏");
            WaitUntil(() => Cursor() >= cue + 2, "both scores must advance the same cursor");
            Click("停止合奏");
            Check(Cursor() == cue, "duo moved the comparison cue");
            Click("听主音");
            WaitUntil(() => Cursor() >= cue + 2, "lead playback");
            Click("停止吉他");
        }
        Click("节奏吉他");
        Check(Cursor() == cue, "rhythm cue drift");
        var rhythm = Preview().Song!;
        Check(
            rhythm.Count > 0 && !ReferenceEquals(lead, rhythm) && !ReferenceEquals(rhythm, mix),
            "rhythm missing"
        );
        Check(
            rhythm.Bars.Count == lead.Bars.Count && Math.Abs(rhythm.Seconds - lead.Seconds) < 1e-5,
            "stem length"
        );
        Button("听节奏");
        if (device)
        {
            Click("听节奏");
            WaitUntil(() => Cursor() >= cue + 2, "rhythm playback");
            Click("对听");
            WaitUntil(() => Cursor() >= cue + 2, "rhythm comparison");
            Click("停止");
        }
        Click("清音");
        Check(!lead.MatchTone && !rhythm.MatchTone, "preview still using fitted tones");
        Click("拟合");
        Check(lead.HasTone && rhythm.HasTone && lead.MatchTone && rhythm.MatchTone, "missing part profile");
        Click("过载");
        Check(!lead.MatchTone && !rhythm.MatchTone, "overdrive should use the sample bank");
        Check(lead.Sound == GuitarSound.Overdrive && rhythm.Sound == lead.Sound, "shared tone");
        Capture("parts-rhythm", 1240, 840, true);
        w.ChangeTheme(true);
        Capture("parts-dark", 1240, 840, true);
        int resizedCue = Cursor();
        Capture("parts-compact", 840, 580, true);
        void CheckFit()
        {
            var body = (Grid)Sheet().Child;
            var scroll = body.Children.OfType<ScrollViewer>().Single();
            Check(
                scroll.ScrollableHeight <= 1,
                $"dual controls require scrolling ({scroll.ScrollableHeight:F1}px)"
            );
            var tone = Button("拟合");
            var reflow = Button("重新排谱");
            double right = tone.TranslatePoint(new System.Windows.Point(tone.ActualWidth, 0), reflow).X;
            Check(right <= -8, $"fitted tone is clipped at {right:F1}px");
            Check(Preview().Song == rhythm && Cursor() == resizedCue, "resize moved the selected part");
        }
        CheckFit();
        SetSize(1240, 840);
        CheckFit();
        SetSize(820, 570);
        CheckFit();
        var export = Button("导出双轨");
        var save = Button("保存双谱");
        Tree(Sheet()).OfType<TextBox>().Single(t => t.MaxLength == 3).Text = (mix.Bpm == 124 ? "125" : "124");
        Pump();
        Check(!save.IsEnabled && !export.IsEnabled, "stale pair allowed");
        Click("重新排谱");
        WaitUntil(() => w.ModalTitle == "选择识谱结果", "rearrange duet", 90);
        Button("听节奏");
        Check(Preview().Song!.Bpm != mix.Bpm, "tempo not updated");
        Capture("parts-reflow", 840, 580, true);
        Click("保存双谱");
        var created = w
            .Store.Data.Items.Where(i => !existing.Contains(i.Id))
            .Select(i => w.Store.Read(i.Id))
            .ToArray();
        Check(
            created.Length == 2
                && created.Any(i => i.Title.EndsWith(" · 主音吉他"))
                && created.Any(i => i.Title.EndsWith(" · 节奏吉他")),
            "not saved together"
        );
        Check(
            w.Song!.Title.EndsWith(" · 节奏吉他")
                && created.All(i =>
                    i.HasTone
                    && !i.MatchTone
                    && i.Sound == GuitarSound.Overdrive
                    && i.Bpm == w.Song.Bpm
                    && i.Bars.Count == w.Song.Bars.Count
                ),
            "wrong track or timing after save"
        );
        Check(w.Engine!.Paired, "two newly saved scores open as a duet");
        Capture("parts-library", 1240, 840);
        w.SpeedDialog();
        Click("拟合音色");
        Tree(Sheet()).OfType<CheckBox>().Single(x => x.Name == "PlayTogether").IsChecked = true;
        Capture("parts-tone", 840, 580, true);
        Click("应用");
        Check(w.Engine!.Paired, "saved scores must play together");
        Check(w.Store.Read(w.Song.Id).MatchTone, "fitted playback did not persist");
        w.SpeedDialog();
        Click("电吉他清音");
        Tree(Sheet()).OfType<CheckBox>().Single(x => x.Name == "PlayTogether").IsChecked = false;
        Click("应用");
        Check(!w.Engine!.Paired, "return to a single score");
        w.OpenSong(w.Song!.Id);
        Check(!w.Engine!.Paired && !w.Item!.PlayTogether, "reopen in single part mode");
        Check(!w.Store.Read(w.Song.Id).MatchTone && !w.Song.MatchTone, "could not leave fitted playback");
        Console.WriteLine(
            $"PASS independent guitar score playback and save ({lead.Count} lead, {rhythm.Count} rhythm)"
        );
    }
}
