using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FretStudio;
using FretStudio.Analysis;
using FretStudio.Audio;
using FretStudio.Controls;
using FretStudio.Data;
using FretStudio.Formats;
using FretStudio.Music;
using FretStudio.Rendering;
using FretStudio.Services;

internal static partial class Program
{
    static void WaitUntil(Func<bool> condition, string failure, double seconds = 12)
    {
        var time = Stopwatch.StartNew();
        while (!condition() && time.Elapsed.TotalSeconds < seconds)
        {
            Pump();
            Thread.Sleep(12);
        }
        Pump();
        Check(condition(), failure + "  " + w.ModalTitle);
    }

    static TextBox Field(string name) => Tree(Sheet()).OfType<TextBox>().First(t => t.Name == name);

    static void Flow(string sandbox)
    {
        SetSize(1280, 840);
        w.Navigate(MainWindow.View.Practice);
        w.Jump(0);
        Check(w.Song != null, "no song");
        var original = w.Song!;
        var ids = w.Store.Data.Items.Select(i => i.Id).ToArray();
        w.TurnPage(1);
        Check(w.scoreView!.Page == 1 && w.scoreView.Active == w.scoreView.Capacity, "manual forward");
        w.TurnPage(-1);
        Check(w.scoreView.Active == 0, "manual rewind");
        Click("收藏曲谱");
        Check(w.Item!.Starred, "favorite");
        Click("标记本小节  B");
        Check(w.Item.Marks.Contains(0), "bookmark");
        w.LessonDialog();
        Pump();
        Tree(Sheet()).OfType<TextBox>().First().Text = "测试笔记 🎸";
        Click("保存");
        Check(w.Store.Read(original.Id).Bars[0].Note == "测试笔记 🎸", "persist note");
        w.SpeedDialog();
        Click("75%");
        Click("应用");
        Check(w.Options.Speed == .75, "speed change");
        w.LoopDialog();
        Pump();
        Field("LoopFrom").Text = "2";
        Field("LoopTo").Text = "4";
        Click("+5%");
        Click("开始循环");
        Check(w.Engine!.State.Running && w.Options.LoopFrom == 1 && w.Options.LoopTo == 3, "loop start");
        w.Engine.Render(new float[(int)(Player.Rate * 16)]);
        w.RefreshPractice(true);
        Check(w.Engine.State.Repeats == 1 && w.Options.Speed > .79 && w.Options.Speed < .81, "ramp");
        w.Pause();
        w.SetSpeed(1);
        w.LoopDialog();
        Click("每节 3 遍");
        Click("保持速度");
        Click("开始循环");
        Check(w.Options.PlaysPerBar == 3 && w.Engine.State.Running, "repeat drill start");
        w.Engine.Render(new float[Player.Rate * 3]);
        w.RefreshPractice(true);
        Check(w.Engine.State.BarPass == 2 && w.scoreView.Active == 1, "second pass of bar 2");
        Check(Tree(w.Surface).OfType<TextBlock>().Any(t => t.Text == "逐节 2/3 遍"), "display current pass");
        Capture("drill", 1190, 810);
        w.Engine.Render(new float[Player.Rate * 6]);
        w.RefreshPractice(true);
        Check(w.Engine.State.BarPass == 1 && w.scoreView.Active == 2, "next bar in drill");
        w.Pause();
        w.SetLoop(-1, -1);
        Check(w.Options.PlaysPerBar == 1, "leave bar-by-bar practice");
        w.SetSpeed(1);
        w.Jump(0);
        w.SettingsDialog();
        Click("深色");
        Check(Theme.Dark, "theme switch");
        Click("取消");
        Check(!Theme.Dark && !w.Prefs.Dark, "cancel theme preview");
        w.BoardDialog();
        Click("品位");
        Click("应用");
        Check(w.Prefs.BoardLabels == 1, "board display change");
        w.BoardDialog();
        Click("左手指序");
        var flag = Tree(Sheet()).OfType<CheckBox>().First(c => AutomationProperties.GetName(c) == "预告下一音");
        flag.IsChecked = true;
        Click("应用");
        Check(w.Prefs.BoardLabels == 3 && w.Prefs.PreviewNext, "learning hints");
        w.Prefs.BoardLabels = 0;
        w.Prefs.PreviewNext = false;
        w.OpenSong(ids[4]);
        w.TurnPage(1);
        w.OpenSong(ids[0]);
        Click("编辑");
        Click("6 弦 8 品");
        Click("保存曲谱");
        Check(w.Song!.Bars[0].Hits[0].Notes.Contains(new Tone(6, 8)), "same-pitch change");
        w.NewDialog();
        Pump();
        Field("SongTitle").Text = "手写谱 01";
        Field("Tempo").Text = "300";
        Click("创建并编辑");
        Check(w.ModalTitle == "新建曲谱", "tempo validation");
        Field("Tempo").Text = "112";
        Click("3/4");
        Click("创建并编辑");
        Check(w.ModalTitle == "编辑曲谱", "new -> edit");
        Click("5");
        Click("在后面插入空白小节");
        Click("7");
        Click("复制本小节到下一节");
        Click("删除本小节（可撤销）");
        Click("撤销  Ctrl+Z");
        Click("重做  Ctrl+Y");
        Click("取消");
        Check(w.ModalTitle == "放弃编辑", "discard confirmation");
        Click("取消");
        Check(w.ModalTitle == "编辑曲谱", "draft survives cancel");
        Click("保存曲谱");
        var handmade = w.Song!;
        Check(
            handmade.Title == "手写谱 01"
                && handmade.Count == 2
                && handmade.Bars.Count == 9
                && handmade.Meter == "3/4",
            "manual save"
        );
        Check(w.Store.Read(handmade.Id).Bars[1].Hits[0].Notes.Single() == new Tone(1, 7), "reread edit");
        w.Navigate(MainWindow.View.Library);
        var search = Tree(w.Surface).OfType<TextBox>().First(t => t.Name == "SearchInput");
        search.Text = "手写谱";
        Pump();
        Check(Button("打开 手写谱 01") != null, "search");
        Click("打开 手写谱 01");
        w.TrackActions(w.Item!);
        Click("创建副本");
        Check(w.Store.Data.Items.Count == 7, "duplicate");
        w.RemoveDialog(w.Item!);
        Click("移出");
        Check(
            w.Store.Data.Items.Count == 6
                && Directory.GetFiles(Path.Combine(w.Store.Root, "archive"), "*.fret").Length == 1,
            "archive"
        );
        w.OpenSong(handmade.Id);
        string root = w.Store.Root;
        string other = Path.Combine(sandbox, "练习数据 2026");
        w.FolderDialog(other);
        Click("复制并切换");
        Check(w.Store.Root == other && w.Song!.Id == handmade.Id, "directory migration");
        using (var verify = new Library(root))
        {
            Check(verify.Read(handmade.Id).Count == 2, "source retained");
            Check(verify.Read(original.Id).Bars[0].Note == "测试笔记 🎸", "preserve notes");
        }
        w.FolderDialog(root);
        Click("打开");
        Check(w.Store.Root == root && w.Store.Data.Items.Count == 6, "attach previous");
        w.OpenSong(original.Id);
        Check(w.Item!.Starred && w.Item.Marks.Contains(0), "marks retained");
        foreach (string ext in new[] { ".musicxml", ".mid", ".fret" })
        {
            var file = Path.Combine(sandbox, "演示" + ext);
            Files.Write(file, st => ScoreFiles.Write(original, st, ext));
            w.ImportFile(file);
            WaitUntil(() => w.ModalTitle == "导入曲谱", "read failed " + ext);
            Click("保存到曲谱库");
            Check(w.Song!.Id != original.Id && w.Song.Count == original.Count, "import count " + ext);
        }
        w.OpenSong(original.Id);
        var fake = Path.Combine(sandbox, "坏文件.mid");
        File.WriteAllBytes(fake, [0, 0, 0]);
        w.ImportFile(fake);
        WaitUntil(() => w.ModalTitle == "操作未完成", "import error");
        Click("知道了");
        Check(w.Song!.Id == original.Id, "invalid file changed selection");
        EditHeldNote();
        w.OpenSong(original.Id);
        Console.WriteLine(
            "PASS editor · playback · filters · loop · notes · cancel · switch · MIDI/XML/native imports"
        );
    }

    static void EditHeldNote()
    {
        var held = new Score
        {
            Title = "跨小节延音练习",
            Bars =
            [
                new()
                {
                    Hits =
                    [
                        new(10, 4, [new(5, 0), new(2, 3)])
                        {
                            Performance = [new(5, .1, 5.5, 87, [0, 22, -15, 0], [127, 100, 78]), new(2, 0, 7, 78)],
                        },
                    ],
                },
                new()
                {
                    Hits =
                    [
                        new(0, 4, [new(5, 0), new(1, 4)]) { Performance = [new(5, -.1, 4, 80), new(1, .1, 3, 92)] },
                    ],
                },
            ],
        };
        w.Store!.Store(held);
        w.OpenSong(held.Id);
        w.EditBar(0, 10);
        Capture("correct-hold", 1240, 840, true);
        Score Draft() => Tree(Sheet()).OfType<TabGrid>().Single().Score;
        Click("合并同音");
        Check(
            Draft().Count == 3 && Draft().Bars[1].Hits.Single().Notes.Single().String == 1,
            "remove a single repeated voice"
        );
        Click("撤销  Ctrl+Z");
        Check(Draft().Count == 4, "undo restores both sides of the bar line");
        Click("重做  Ctrl+Y");
        Check(Draft().Count == 3, "redo joined sustain");
        Click("6 弦 5 品");
        Click("四分");
        Click("保存曲谱");
        var copy = w.Store.Read(held.Id);
        var details = copy.Bars[0].Hits[0].Performance!;
        var bass = details.Single(n => n.String == 6);
        Check(
            bass.Length == 4 && bass.Cents != null && bass.Expression != null && bass.Offset == .1,
            "retain technique on same-pitch change"
        );
        Check(details.Single(n => n.String == 2).Length == 7, "duration change only affects selected line");
        Check(copy.Bars[1].Hits.Single().Notes.Single().String == 1, "persist corrected next bar");
        Console.WriteLine("PASS merge two attacks, undo across bar, move pitch and edit per-string duration");
    }

    sealed class StereoSample : NAudio.Wave.ISampleProvider
    {
        public NAudio.Wave.WaveFormat WaveFormat => NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(22050, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            float[] signal = [.5f, .5f, .75f, .25f];
            Array.Copy(signal, 0, buffer, offset, 4);
            return 4;
        }
    }

    static void CheckComparison()
    {
        const int rate = Transcriber.SampleRate;
        int shift = 4962,
            attack = shift + 765;
        var pcm = new short[rate];
        pcm[attack] = 12000;
        var g = new GuitarPreview();
        g.Append(pcm, pcm);
        var song = new Score
        {
            Bpm = 120,
            Bars = [new() { Hits = [new(0, 4, [new(1, 5)]) { Performance = [new PlayedTone(1, .12, 4, 91)] }] }],
        };
        var left = new List<float>();
        var right = new List<float>();
        var track = new ComparisonSource(song, 0, g, shift / (double)rate);
        Check(
            track.WaveFormat.Channels == 2 && track.WaveFormat.SampleRate == Player.Rate,
            "comparison stereo rate"
        );
        float[] packet = new float[4681];
        while (true)
        {
            int n = track.Read(packet, 6, 4662);
            if (n == 0)
                break;
            for (int i = 6; i < n + 6; i += 2)
            {
                left.Add(packet[i]);
                right.Add(packet[i + 1]);
            }
        }
        Check(left.Count == 2 * (rate - shift) && right.Count == left.Count, "comparison stops at shorter source");
        Check(left.IndexOf(left.Max()) == 2 * (attack - shift), "stem seek and phase including odd frame blocks");
        Check(left.Count(v => v != 0) == 3, "stem interpolation");
        var player = new Player(song) { Volume = .86 };
        player.Play();
        float[] expected = new float[right.Count];
        player.Render(expected);
        Check(
            expected.SequenceEqual(right) && expected.Any(v => v != 0),
            "right ear equals the score at the same time"
        );
    }

    static void TaggedAudio()
    {
        // Mono MPEG-1, frame count followed by the LAME extension.
        var header = new byte[57];
        header[0] = 0xff;
        header[1] = 0xfb;
        header[3] = 0xc0;
        "Info"u8.CopyTo(header.AsSpan(21));
        header[28] = 1;
        "Lavc"u8.CopyTo(header.AsSpan(33));
        header[54] = 0x24;
        header[55] = 0x03;
        header[56] = 0x60;
        Check(TaggedMp3.Trim(header) == (576, 864), "CBR encoder delay and padding");
        "Xing"u8.CopyTo(header.AsSpan(21));
        Check(TaggedMp3.Trim(header) == (576, 864), "VBR header");
        for (int n = 0; n < header.Length; n++)
            Check(TaggedMp3.Trim(header.AsSpan(0, n)) == null, "truncated mp3 tag");
        header[55] = 0;
        Check(TaggedMp3.Trim(header) == null, "short gapless tail");
        header[28] = 15;
        Check(TaggedMp3.Trim(header) == null, "truncated TOC");
    }

    static void AudioFixtures(string sandbox)
    {
        CheckComparison();
        TaggedAudio();
        foreach (
            var (mode, expected) in new[]
            {
                (SourceChannel.Mix, .5f),
                (SourceChannel.Left, .75f),
                (SourceChannel.Right, .25f),
                (SourceChannel.Side, .25f),
            }
        )
        {
            var channel = AudioFiles.SelectChannel(new StereoSample(), mode);
            float[] buffer = new float[2];
            Check(channel.Read(buffer, 0, 2) == 2, "stereo decode");
            Check(
                buffer[1] == expected && buffer[0] == (mode == SourceChannel.Side ? 0 : .5f),
                "channel algebra " + mode
            );
        }
        var path = Path.Combine(sandbox, "离线样本.wav");
        var song = Studies.Create()[0];
        Files.Write(path, st => ScoreFiles.Write(song, st, ".wav"));
        var formats = Path.Combine(Path.GetDirectoryName(destination)!, "samples");
        var samples = new List<string> { path };
        if (Directory.Exists(formats))
            samples.AddRange(Directory.GetFiles(formats).Where(ScoreFiles.IsAudio));
        // A Windows build runner can expose only the software adapter.
        // A failure on actual hardware must still fail the test.
        bool hasDevice = InferenceDevice.Available().Count > 0;
        foreach (string file in samples)
        {
            var timer = Stopwatch.StartNew();
            try
            {
                if (Path.GetExtension(file).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
                {
                    using var input = AudioFiles.Open(file);
                    if (input is TaggedMp3 && input.Length > 256 * 1024)
                    {
                        byte[] expected = new byte[256 * 1024],
                            actual = new byte[8192];
                        input.ReadExactly(expected);
                        foreach (int offset in new[] { 164224, 0, 8692, 201252 })
                        {
                            input.Position = offset;
                            input.ReadExactly(actual);
                            Check(
                                actual.AsSpan().SequenceEqual(expected.AsSpan(offset, actual.Length)),
                                "MP3 cue position"
                            );
                        }
                    }
                }
                var analysis = Task.Run(() => AudioFiles.Listen(file, null, default)).GetAwaiter().GetResult();
                Check(hasDevice && !string.IsNullOrWhiteSpace(analysis.GpuName), "quick import requires hardware");
                var versions = analysis.Arrange("test", analysis.Tempo, 4, 4);
                Check(versions.Length >= 2 && versions[0].Score.Count > 0, "audio candidates");
                Console.WriteLine(
                    $"{Path.GetExtension(file)} detected BPM {analysis.Tempo}, {versions.Length} versions, notes {versions[0].Score.Count}, {timer.Elapsed.TotalMilliseconds:F0}ms"
                );
            }
            catch (InferenceUnavailable ex) when (!hasDevice)
            {
                Check(ex.Message.Contains("没有切换到 CPU"), "missing GPU must not run a reference model");
            }
            catch (Exception ex)
            {
                errors.Add($"Decoder {Path.GetExtension(file)}: {ex}");
            }
        }
        var mp3 = samples.FirstOrDefault(p => p.EndsWith(".mp3")) ?? path;
        int items = w.Store.Data.Items.Count;
        w.ImportFile(mp3);
        w.CancelModal();
        Check(!w.ModalOpen, "cancel analysis");
        if (hasDevice)
            w.ImportFile(mp3);
        else
        {
            foreach (var channel in new[] { SourceChannel.Mix, SourceChannel.Guitar, SourceChannel.Professional })
            {
                w.ImportFile(mp3, channel);
                WaitUntil(() => w.ModalTitle == "操作未完成", $"missing GPU on {channel}");
                var text = Tree(Sheet()).OfType<TextBlock>().Select(t => t.Text).ToArray();
                Check(text.Any(t => t.Contains("没有切换到 CPU")), "hardware requirement visible");
                Check(!text.Contains("改用快速识谱"), "quick mode also requires a GPU");
                Check(w.Store.Data.Items.Count == items, "failed import must not write to the library");
                Capture($"no-adapter-{channel}", 840, 580, true);
                w.CancelModal();
            }
            // Still exercise regridding, saving, opening and playing a
            // known score independently of the missing inference device.
            var fixture = FixtureAnalysis();
            w.CandidatesDialog("", fixture, fixture.Arrange("练习", fixture.Tempo, 4, 4));
        }
        WaitUntil(() => w.ModalTitle == "选择识谱结果", "transcription UI", 40);
        Capture("transcribed", 1260, 845, true);
        var summary = new Score { Bars = [new()] };
        Check(MainWindow.CandidateSummary(summary) == (0, "暂无音符"), "empty candidate summary");
        summary.Bars[0].Hits.Add(new(0, 1, [new(6, 0)]));
        Check(MainWindow.CandidateSummary(summary) == (1, "1 音 · 空弦"), "open string summary");
        summary.Bars[0].Hits.Add(new(1, 1, [new(1, 17), new(2, 17)]));
        Check(MainWindow.CandidateSummary(summary) == (3, "3 音 · 17 品"), "two strings, same fret");
        summary.Bars[0].Hits.Add(new(2, 1, [new(4, 4)]));
        Check(MainWindow.CandidateSummary(summary) == (4, "4 音 · 4–17 品"), "range omits open strings");
        var labels = Tree(Sheet()).OfType<TextBlock>().Select(t => t.Text).ToList();
        Check(
            labels.Any(t => t.Contains(" 音 · ")) && !labels.Any(t => t.StartsWith("匹配分")),
            "candidate cards show playable information"
        );
        if (Tree(Sheet()).OfType<TextBlock>().Any(b => b.Text == "左右混合"))
        {
            Click("左右混合");
            Click("右声道");
            Click("取消");
            Check(w.ModalTitle == "选择识谱结果", "channel selection cancel");
            Click("左右混合");
            Click("左声道");
            Click("重新识谱");
            WaitUntil(() => w.ModalTitle == "选择识谱结果", "single-channel analysis", 40);
            Check(Button("左声道") != null, "channel change");
        }
        var preview = Tree(Sheet()).OfType<ScoreView>().Single();
        Click("预览下一页");
        int anchor = preview.Active;
        Check(anchor > 0 && preview.Page == 1, "preview next page");
        string lead = Tree(Sheet()).OfType<TextBlock>().Any(t => t.Text == "主音吉他") ? "主音吉他" : "主旋律";
        Click(lead);
        Check(anchor == preview.Active, "aligned alternatives");
        Click("试听曲谱");
        Click("停止试听");
        Click("预览上一页");
        Check(preview.Active == 0, "preview rewind");
        var title = Tree(Sheet()).OfType<TextBox>().First();
        title.Text = "识谱保存 · 练习";
        Click("3/4");
        Click("重新排谱");
        WaitUntil(() => w.ModalTitle == "选择识谱结果", "requantization");
        Click(lead);
        Click("保存所选曲谱");
        Check(w.Store.Data.Items.Count == items + 1, "cancelled job leaked");
        var imported = w.Song!;
        Check(
            imported.Meter == "3/4" && imported.Category == lead && imported.Title == "识谱保存 · 练习",
            "save chosen alternative"
        );
        w.OpenSong(imported.Id);
        w.TogglePlay();
        float[] data = new float[Player.Rate * 2];
        w.Engine!.Render(data);
        Check(data.Max() > .015f && w.Engine.State.Step > 0, "saved demo is silent");
        w.Pause();
        Console.WriteLine(hasDevice ? "PASS GPU audio import" : "PASS missing adapter in all import modes");
        Console.WriteLine("PASS regrid / save / reopen / demonstration");
    }

    // Deliberately opt-in. Send silent samples through the Windows default
    // output, never change the device's volume or request microphone access.
    static void OutputDevice(string sandbox)
    {
        CheckPlaybackClock();
        var song = Studies.Create()[0];
        var bufferPlayer = new Player(song) { Volume = 0 };
        bufferPlayer.Play();
        var provider = new PlayerOutput(bufferPlayer);
        byte[] chunk = new byte[4410];
        provider.Read(chunk, 0, chunk.Length);
        var queued = bufferPlayer.State;
        Check(
            Math.Abs(provider.At(1102, queued).Step / queued.Step - .5) < .001,
            "audible cursor inside output buffer"
        );
        Check(provider.At(0, queued).Step == 0 && provider.At(2205, queued) == queued, "buffer boundaries");
        var player = new Player(song) { Volume = 0 };
        using (var output = new Sound())
        {
            player.Play();
            output.Start(player);
            WaitUntil(() => player.State.Step > 1, "waveOut did not consume samples");
            Check(output.IsOpen && output.Error == null, "output error");
            var first = output.Presented(player.State);
            WaitUntil(() => output.Presented(player.State).Step > first.Step + .3, "audible cursor stopped");
            var audible = output.Presented(player.State);
            Check(audible.Step > 0 && audible.Step <= player.State.Step, "screen leads audio");
            Console.WriteLine($"Mixer lookahead {(player.State.Step - audible.Step) * 15000 / song.Bpm:0.0} ms");
            player.Pause();
            var paused = player.State.Step;
            Thread.Sleep(75);
            Check(player.State.Step == paused, "paused output advanced");
        }
        var files = Path.Combine(Path.GetDirectoryName(destination)!, "samples");
        var mp3 = Directory.GetFiles(files, "*.mp3").First();
        var analysis = AudioFiles.Listen(mp3, null, default);
        var versions = analysis.Arrange("无声测验", analysis.Tempo, 4, 4);
        var volume = w.Prefs.Volume;
        w.Prefs.Volume = 0;
        try
        {
            w.CandidatesDialog(mp3, analysis, versions);
            Pump();
            var preview = Tree(Sheet()).OfType<ScoreView>().Single();
            Click("预览下一页");
            int start = preview.Active * preview.Song!.BarSize;
            Click("听原音");
            WaitUntil(
                () => preview.Active * preview.Song!.BarSize + preview.Step > start + 1,
                "original playback seek failed"
            );
            Click("停止原音");
            w.CloseModal();
        }
        finally
        {
            w.Prefs.Volume = volume;
            if (w.ModalOpen)
                w.CloseModal();
        }
        Console.WriteLine("PASS silent WaveOutEvent, pause, original MP3 cue seeking");
    }
}
