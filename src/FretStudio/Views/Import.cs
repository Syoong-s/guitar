using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FretStudio;

internal sealed partial class MainWindow
{
    internal void ImportDialog()
    {
        var body = V();
        body.Children.Add(Para("将文件拖进窗口，或选择一种导入方式。音乐识别在本机完成。").Space(b: 12));
        void Choice(string name, string detail, string glyph, Action pick)
        {
            var row = Cols(0, -1, 0);
            row.Put(Box(new Controls.Icon(glyph, 21, "AccentText"), "Pale", 10).Sized(40, 40));
            row.Put(V(Txt(name, 15, "Text", true), Para(detail, 12).Space(t: 3)).Center().Space(13, 0, 8), 1);
            row.Put(new Controls.Icon("chevron-right", 17, "Muted"), 2);
            var b = ActionButton(row, pick);
            b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            b.Height = 78;
            b.Padding = new Thickness(14, 0, 14, 0);
            b.SetResourceReference(BorderBrushProperty, "Line");
            b.BorderThickness = new Thickness(1);
            AutomationProperties.SetName(b, name);
            body.Children.Add(b.Space(b: 9));
        }
        Choice("从音乐识谱", "MP3、WAV、FLAC、M4A 等，支持试听和比较指法", "audio-waveform", () => PickFile(true));
        Choice("打开已有曲谱", "Guitar Pro、MusicXML、MIDI、弦页曲谱", "file-music", () => PickFile(false));
        Choice("新建空白曲谱", "按弦输入音符，自定速度和拍号", "square-pen", NewDialog);
        body.Children.Add(
            Para("吉他独奏通常最清楚。多人合奏中，其他乐器或人声也可能被识别为吉他音。单次音频最长 20 分钟。", 12)
                .Space(t: 6)
        );
        Modal("导入", body, 520);
    }

    void PickFile(bool audio)
    {
        var picker = new OpenFileDialog
        {
            Title = audio ? "选择音乐" : "选择曲谱",
            Filter = audio
                ? $"音乐文件|{ScoreFiles.AudioTypes}|所有文件|*.*"
                : $"曲谱文件|{ScoreFiles.ScoreTypes}|所有文件|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (picker.ShowDialog(this) == true)
            ImportFile(picker.FileName);
    }

    // The token and the modal have the same lifetime. Late results from a
    // canceled task may never replace a subsequently opened dialog.
    async void Job<T>(
        string title,
        string description,
        Func<CancellationToken, IProgress<int>, T> work,
        Action<T> complete,
        Action? restore = null
    )
    {
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        Loading(title, description, () =>
        {
            cts.Cancel();
            restore?.Invoke();
        });
        var progress = new Progress<int>(p =>
            Dispatcher.BeginInvoke(() =>
            {
                if (!token.IsCancellationRequested && ModalTitle == title)
                    Progress(p);
            })
        );
        try
        {
            T result = await Task.Run(() => work(token, progress), token).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || shuttingDown)
                    return;
                CloseModal();
                complete(result);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (Dispatcher.HasShutdownStarted)
                return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || shuttingDown)
                    return;
                CloseModal();
                restore?.Invoke();
                Error(e);
            });
        }
    }

    internal void ImportFile(string path)
    {
        if (!File.Exists(path))
        {
            Error(new FileNotFoundException());
            return;
        }
        if (ScoreFiles.IsAudio(path))
        {
            string label = ScoreFiles.Trim(Path.GetFileNameWithoutExtension(path), 100);
            Job(
                "正在识谱",
                $"「{label}」\n正在分析音高、节拍与和声，请稍候。",
                (token, progress) =>
                {
                    var analysis = AudioFiles.Listen(path, progress, token);
                    var (beats, unit) = analysis.SuggestMeter();
                    var choices = analysis.Arrange(label, analysis.Tempo, beats, unit, token);
                    return (analysis, choices);
                },
                r => CandidatesDialog(path, r.analysis, r.choices)
            );
        }
        else
        {
            Job(
                "正在读谱",
                "读取乐谱，整理音轨和指法…",
                (token, progress) =>
                {
                    var tracks = ScoreFiles.Read(path, token);
                    progress.Report(100);
                    return tracks;
                },
                TrackPicker
            );
        }
    }

    internal void TrackPicker(List<TrackChoice> tracks)
    {
        int selected = 0;
        var title = Field(tracks[0].Score.Title);
        var body = V(Labeled("曲名", title).Space(b: 14), Txt("选择练习音轨", 13, "Body", true).Space(b: 6));
        var choices = V();
        var action = new List<Button>();
        var preview = Btn("试听", "play", null, "outline", 13);
        var player = new PreviewPlayer(this, preview, () => tracks[selected].Score);
        for (int i = 0; i < tracks.Count; i++)
        {
            int index = i;
            var record = tracks[i];
            var s = record.Score;
            var row = Between(
                V(
                    Txt(record.Label, 14, "Text", true),
                    Txt($"{s.Bpm} BPM  ·  {s.Meter}  ·  {s.Bars.Count} 小节  ·  {record.Detail}", 12, "Muted")
                        .Space(t: 3)
                ),
                new Controls.Icon("check", 17, "Accent")
            );
            var btn = ActionButton(row, () =>
            {
                player.Stop();
                selected = index;
                for (int k = 0; k < action.Count; k++)
                    MarkChoice(action[k], k == index);
            });
            btn.Height = 59;
            btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            action.Add(btn);
            MarkChoice(btn, index == 0);
            choices.Children.Add(btn.Space(b: 3));
        }
        var scroller = Scroll(choices);
        scroller.MaxHeight = 248;
        body.Children.Add(scroller);
        body.Children.Add(
            Para("转换为单声部练习谱，同拍可保留多弦和音。复杂节奏按十六分音符对齐，装饰音与特殊技法可能简化。", 12)
                .Space(t: 10)
        );
        var footer = Between(
            preview.Left(),
            Decisions("保存到曲谱库", () => SaveImport(tracks[selected].Score, title.Text))
        );
        Modal("导入曲谱", body, 540, footer, onClose: player.Dispose);
    }

    static void MarkChoice(Button b, bool on)
    {
        if (on)
            b.Bg("Pale");
        else
            b.Background = Brushes.Transparent;
        ((Grid)b.Content).Children[1].VisibleIf(on);
    }

    void SaveImport(Score song, string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            Warn("请先输入曲名。");
            return;
        }
        var saved = song with { Title = title.Trim(), Id = Guid.NewGuid() };
        Store.Store(saved);
        CloseModal();
        OpenSong(saved.Id);
        Notify("已保存到曲谱库");
    }

    static readonly string[] ChannelNames = ["左右混合", "左声道", "右声道", "减少居中声"];

    internal void ChannelDialog(SourceChannel source, Action<SourceChannel> confirm, Action cancel)
    {
        string[] explanations =
        [
            "通常从这里开始。左右声道等量混合。",
            "吉他在左边更清楚时使用。",
            "吉他在右边更清楚时使用。",
            "尝试减弱左右声道中相同的人声和乐器。居中的吉他也会减弱。",
        ];
        var list = V();
        int selected = (int)source;
        var buttons = new List<Button>();
        for (int i = 0; i < ChannelNames.Length; i++)
        {
            int index = i;
            var row = Between(
                V(Txt(ChannelNames[i], 14, "Text", true), Para(explanations[i], 12).Space(t: 3)),
                new Controls.Icon("check", 17, "Accent")
            );
            var button = ActionButton(row, () =>
            {
                selected = index;
                for (int j = 0; j < buttons.Count; j++)
                    MarkChoice(buttons[j], j == index);
            });
            button.Height = i == 3 ? 79 : 63;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            buttons.Add(button);
            MarkChoice(button, i == selected);
            list.Children.Add(button.Space(b: 4));
        }
        list.Children.Add(
            Para("仅改变识谱输入。重新分析会重新估算速度和拍号，原音文件保持不变。", 12).Space(t: 10)
        );
        Modal("识谱声道", list, 470, Decisions("重新识谱", () =>
            {
                CloseModal();
                confirm((SourceChannel)selected);
            }), cancel);
    }

    internal void CandidatesDialog(
        string path,
        AnalysisResult result,
        Candidate[] versions,
        SourceChannel channel = SourceChannel.Mix,
        int initial = 0,
        int startStep = 0,
        string? name = null
    )
    {
        int selected = initial;
        var s = versions[0].Score;
        var title = Field(name ?? s.Title);
        var speed = Field(s.Bpm.ToString(), 3).Hint("每分钟的四分音符数，允许 30–260");
        var meters = new[] { "4/4", "3/4", "2/4", "6/8" };
        var meter = new Segments(meters, Math.Max(0, Array.IndexOf(meters, s.Meter)), 12);
        var inputs = Cols(-1, 92, 0, 0);
        inputs.Put(Labeled("曲名", title).Space(r: 15));
        inputs.Put(Labeled("速度 BPM", speed).Space(r: 12), 1);
        inputs.Put(Labeled("拍号", meter), 2);
        var body = V(inputs.Space(b: 13));
        var original = Btn("听原音", "headphones", null, "outline", 13);
        var preview = Btn("试听曲谱", "play", null, "outline", 13);
        var mini = new ScoreView
        {
            Height = LayoutHeight < 640 ? 164 : 184,
            Cursor = Cursors.Hand,
            Name = "PreviewScore",
        };
        var player = new PreviewPlayer(this, preview, () => versions[selected].Score, mini);
        player.Original(original, path, result.Origin);
        void Restore() => CandidatesDialog(path, result, versions, channel, selected, player.Cue, title.Text);
        if (result.Stereo)
        {
            var source = Btn(
                ChannelNames[(int)channel],
                "chevron-down",
                () =>
                    ChannelDialog(
                        channel,
                        mode =>
                        {
                            if (mode == channel)
                            {
                                Restore();
                                return;
                            }
                            string label = string.IsNullOrWhiteSpace(title.Text) ? s.Title : title.Text.Trim();
                            Job(
                                "正在识谱",
                                $"「{label}」 · {ChannelNames[(int)mode]}\n正在分析这个声道的音高和节奏…",
                                (token, progress) =>
                                {
                                    var analysis = AudioFiles.Listen(path, progress, token, mode);
                                    var (beats, unit) = analysis.SuggestMeter();
                                    var choices = analysis.Arrange(label, analysis.Tempo, beats, unit, token);
                                    return (analysis, choices);
                                },
                                r => CandidatesDialog(path, r.analysis, r.choices, mode),
                                Restore
                            );
                        },
                        Restore
                    ),
                "outline",
                13
            );
            source.Height = 36;
            inputs.Put(Labeled("识谱声道", source).Space(12), 3);
        }
        var cards = new UniformGrid { Rows = 1 };
        var actions = new List<Button>();
        var explanation = Txt("", 13, "Muted");
        var playerInfo = Txt("", 12, "Muted");
        var previous = IBtn("chevron-left", "预览上一页", null, 16, 26);
        var next = IBtn("chevron-right", "预览下一页", null, 16, 26);
        void Pages()
        {
            if (mini.Song == null)
                return;
            playerInfo.Text =
                $"{mini.First + 1}–{mini.Last + 1} / {mini.Song.Bars.Count} 小节  ·  {Guitar.Clock(mini.Song.Seconds)}";
            previous.IsEnabled = mini.Page > 0;
            next.IsEnabled = mini.Page + 1 < mini.Pages;
        }
        previous.Click += (_, _) => player.SetCue((mini.First - mini.Capacity) * CurrentBarSize());
        next.Click += (_, _) => player.SetCue((mini.Last + 1) * CurrentBarSize());
        int CurrentBarSize() => versions[selected].Score.BarSize;
        mini.LayoutUpdatedForPage += Pages;
        void Select(int i)
        {
            player.Stop();
            selected = i;
            for (int n = 0; n < actions.Count; n++)
            {
                var card = actions[n];
                card.Bg(n == i ? "Pale" : "Paper");
                card.SetResourceReference(BorderBrushProperty, n == i ? "BeatLine" : "Border");
            }
            var version = versions[i];
            explanation.Text = version.Description + "  ·  " + version.Score.Count + " 个音";
            mini.Load(version.Score, 0, 94);
            player.SetCue(player.Cue);
            Pages();
        }
        for (int i = 0; i < versions.Length; i++)
        {
            int index = i;
            var v = versions[i];
            var row = V(
                H(
                    Txt(v.Label, 14, "Text", true),
                    i == 0 ? Badge("推荐", "AccentText", "Pale").Space(5) : new Border()
                ),
                Txt($"匹配分  {v.Fit}", 12, "Muted").Space(t: 5)
            );
            var b = ActionButton(row, () => Select(index))
                .Space(i == 0 ? 0 : 4, 0, i == versions.Length - 1 ? 0 : 4);
            b.Height = 67;
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Padding = new Thickness(versions.Length > 4 ? 7 : 10, 0, 3, 0);
            b.BorderThickness = new Thickness(1);
            AutomationProperties.SetName(b, v.Label);
            cards.Children.Add(b);
            actions.Add(b);
        }
        body.Children.Add(cards);
        body.Children.Add(Between(explanation, H(previous, playerInfo.Space(4, 0, 4), next)).Space(t: 8, b: 3));
        body.Children.Add(Box(mini, "Paper", 9, 6, "Line"));
        var tips = Para("", 12);
        body.Children.Add(tips.Space(t: 8));
        Select(initial);
        if (startStep > 0)
            player.SetCue(startStep);
        var accept = Btn(
            "保存所选曲谱",
            null,
            () => TryAction(() => SaveImport(versions[selected].Score, title.Text)),
            "primary"
        );
        var reflow = Btn(
            "重新排谱",
            "refresh-cw",
            () =>
            {
                if (string.IsNullOrWhiteSpace(title.Text))
                {
                    Warn("请先输入曲名。");
                    return;
                }
                if (!int.TryParse(speed.Text, out int bpm) || bpm is < 30 or > 260)
                {
                    Warn("速度应在 30–260 BPM 之间。");
                    return;
                }
                var pair = meters[meter.Index].Split('/');
                string label = title.Text.Trim();
                Job(
                    "重新排谱",
                    "正在更新节奏和指位…",
                    (token, _) => result.Arrange(label, bpm, int.Parse(pair[0]), int.Parse(pair[1]), token),
                    updated => CandidatesDialog(path, result, updated, channel),
                    Restore
                );
            },
            "outline",
            13
        );
        void Changed()
        {
            bool current = speed.Text.Trim() == s.Bpm.ToString() && meters[meter.Index] == s.Meter;
            accept.IsEnabled = current;
            tips.Text =
                meters[meter.Index] == "6/8" && int.TryParse(speed.Text, out int bpm)
                    ? $"速度按四分音符计算。6/8 的节拍器每小节响两次，约 {bpm * 2.0 / 3:0.#} 拍/分。匹配分仅供相对比较。"
                    : "点谱面选定试听起点，切换版本可对照同一段原音。匹配分仅供相对比较，保存后仍可逐音修改。";
            if (current)
                reflow.Bg("Paper").Fg("Text");
            else
                reflow.Bg("Text").Fg("Paper");
        }
        speed.TextChanged += (_, _) => Changed();
        meter.Changed += _ => Changed();
        Changed();
        var footer = Between(H(original, preview.Space(8)), Buttons(reflow, accept));
        Modal("选择识谱结果", body, 740, footer, onClose: player.Dispose);
    }
}
