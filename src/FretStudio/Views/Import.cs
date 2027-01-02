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
        bool compact = LayoutHeight < 640;
        body.Children.Add(Para("识谱使用本机 GPU。支持 MP3、FLAC、WAV、M4A 等格式。").Space(b: 12));
        void Choice(string name, string detail, string glyph, Action pick, bool recommended = false)
        {
            var row = Cols(0, -1, 0);
            row.Put(Box(new Controls.Icon(glyph, 21, "AccentText"), "Pale", 10).Sized(40, 40));
            var heading = H(Txt(name, 15, "Text", true).Center());
            if (recommended)
                heading.Children.Add(Badge("推荐", "AccentText", "Pale").Space(8));
            row.Put(V(heading, Para(detail, 12).Space(t: 2)).Center().Space(13, 0, 8), 1);
            row.Put(new Controls.Icon("chevron-right", 17, "Muted"), 2);
            var b = ActionButton(row, pick);
            b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            b.Height = compact ? 61 : 70;
            b.Padding = new Thickness(14, 0, 14, 0);
            b.SetResourceReference(BorderBrushProperty, "Line");
            b.BorderThickness = new Thickness(1);
            AutomationProperties.SetName(b, name);
            body.Children.Add(b.Space(b: compact ? 6 : 8));
        }
        Choice(
            "专业识谱",
            "复杂混音 · 分辨主音与节奏吉他，复核轻拨、延音和推弦",
            "guitar",
            () => PickFile(true, SourceChannel.Professional),
            true
        );
        Choice("标准识谱", "常规歌曲 · 分离吉他，识别各弦起音和时值", "layers", () =>
            PickFile(true, SourceChannel.Guitar)
        );
        Choice("快速识谱", "清晰独奏 · 直接识别拨弦、延音和音高变化", "audio-waveform", () => PickFile(true));
        body.Children.Add(Line().Space(t: compact ? 1 : 5, b: compact ? 7 : 13));
        Choice("打开已有曲谱", "Guitar Pro、MusicXML、MIDI、弦页谱和双轨 ZIP", "file-music", () => PickFile(false));
        Choice("新建空白曲谱", "按弦输入音符，自定速度和拍号", "square-pen", NewDialog);
        body.Children.Add(Para("拖入音乐默认使用专业识谱。单次最长 20 分钟，可随时取消。", 12).Space(t: 4));
        Modal("导入", body, 536);
    }

    void PickFile(bool audio, SourceChannel mode = SourceChannel.Mix)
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
            ImportFile(picker.FileName, mode);
    }

    // The token and the modal have the same lifetime. Late results from a
    // canceled task may never replace a subsequently opened dialog.
    async void Job<T>(
        string title,
        string description,
        Func<CancellationToken, IProgress<int>, T> work,
        Action<T> complete,
        Action? restore = null,
        Action<Exception>? failed = null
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
        T Run()
        {
            // Decoding, signal processing, fingering and export are serial
            // background work. Keep the UI, player and foreground apps at
            // normal priority. Restore the pool thread before returning it.
            var thread = Thread.CurrentThread;
            var priority = thread.Priority;
            try
            {
                thread.Priority = ThreadPriority.BelowNormal;
                return work(token, progress);
            }
            finally
            {
                thread.Priority = priority;
            }
        }
        try
        {
            T result = await Task.Run(Run, token).ConfigureAwait(false);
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
                if (failed != null)
                    failed(e);
                else
                    Error(e);
            });
        }
    }

    internal void ImportFile(string path, SourceChannel channel = SourceChannel.Mix)
    {
        if (!File.Exists(path))
        {
            Error(new FileNotFoundException());
            return;
        }
        if (ScoreFiles.IsAudio(path))
        {
            string label = ScoreFiles.Trim(Path.GetFileNameWithoutExtension(path), 100);
            AnalyzeAudio(path, label, channel);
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

    // One peer, only while the preview is open. Keep data, not a chain
    // of dialogs or callbacks. No model or playback device is retained.
    internal sealed record ImportPeer(
        AnalysisResult Analysis,
        Candidate[] Versions,
        SourceChannel Channel,
        int Selected
    );

    static int StepForRecordingTime(AnalysisResult analysis, Score score, double seconds) =>
        Math.Clamp((int)Math.Round(score.StepAt(seconds - analysis.Origin)), 0, score.TotalSteps - 1);

    void AnalyzeAudio(
        string path,
        string label,
        SourceChannel channel,
        Action? restore = null,
        ImportPeer? peer = null,
        double at = 0
    )
    {
        bool deep = IsDeep(channel);
        Job(
            deep ? "正在深度识谱" : "正在识谱",
            deep
                ? $"{ChannelNames[(int)channel]}  ·  {label}\n由显卡分离声部、核对拨弦与延音。"
                : $"「{label}」 · {ChannelNames[(int)channel]}\n正在用显卡分析音高与拨弦。",
            (token, progress) =>
            {
                var analysis = AudioFiles.Listen(path, progress, token, channel);
                var (beats, unit) = analysis.SuggestMeter();
                var choices = analysis.Arrange(label, analysis.Tempo, beats, unit, token);
                return (analysis, choices);
            },
            r =>
                CandidatesDialog(
                    path,
                    r.analysis,
                    r.choices,
                    channel,
                    startStep: StepForRecordingTime(r.analysis, r.choices[0].Score, at),
                    peer: peer,
                    alignedAt: peer == null ? null : at,
                    toneFrom: peer?.Versions[peer.Selected].Score
                ),
            restore,
            deep && restore == null
                ? error =>
                {
                    if (error is InferenceUnavailable)
                    {
                        Error(error);
                        return;
                    }
                    Modal(
                        "未能分离吉他",
                        Para(Friendly(error), 14, "Body"),
                        460,
                        Decisions("改用快速识谱", () => AnalyzeAudio(path, label, SourceChannel.Mix))
                    );
                }
                : null
        );
    }

    internal void TrackPicker(List<TrackChoice> tracks)
    {
        int selected = 0;
        bool pair = tracks is [{ Paired: true }, { Paired: true }];
        var name = tracks[0].Score.Title;
        const string suffix = " · 主音吉他";
        if (pair && name.EndsWith(suffix, StringComparison.Ordinal))
            name = name[..^suffix.Length];
        var title = Field(name);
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
            AutomationProperties.SetName(btn, record.Label);
            btn.Height = 59;
            btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            action.Add(btn);
            MarkChoice(btn, index == 0);
            choices.Children.Add(btn.Space(b: 3));
        }
        var scroller = Scroll(choices);
        scroller.MaxHeight = 248;
        body.Children.Add(scroller);
        string hint =
            pair ? "选择要跟练的声部。两份谱会一起保存，合奏时另一份谱同步伴奏。只读取压缩包内的曲谱。"
            : tracks[0].Native ? "保留曲谱中的指法、演奏时值、技法和示范音色。"
            : "转换为单声部练习谱，同拍可保留多弦和音。复杂节奏按十六分音符对齐，装饰音与特殊技法可能简化。";
        body.Children.Add(Para(hint, 12).Space(t: 10));
        FrameworkElement listen = preview.Left();
        if (pair)
        {
            var together = Btn("双谱合奏", "play", null, "outline", 13);
            player.Duo(together, tracks[0].Score, tracks[1].Score);
            listen = H(preview, together.Space(6));
        }
        void Save()
        {
            if (!pair)
            {
                SaveImport(tracks[selected].Score, title.Text);
                return;
            }
            var lead = tracks[0].Score with { Title = GuitarBundle.TitleFor(title.Text.Trim(), GuitarPart.Lead) };
            var rhythm = tracks[1].Score with
            {
                Title = GuitarBundle.TitleFor(title.Text.Trim(), GuitarPart.Rhythm),
            };
            Store.StorePair(lead, rhythm);
            CloseModal();
            OpenSong(selected == 0 ? lead.Id : rhythm.Id, partner: selected == 0 ? rhythm : lead);
            Notify("已保存双谱，可在「速度与节拍」中关闭合奏");
        }
        var footer = Between(listen, Decisions(pair ? "保存双谱并合奏" : "保存到曲谱库", Save));
        Modal("导入曲谱", body, pair ? 580 : 540, footer, onClose: player.Dispose);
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

    static readonly string[] ChannelNames = ["左右混合", "左声道", "右声道", "减少居中声", "标准识谱", "专业识谱"];

    static bool IsDeep(SourceChannel mode) => mode is SourceChannel.Guitar or SourceChannel.Professional;

    internal void ChannelDialog(
        SourceChannel source,
        Action<SourceChannel> confirm,
        Action cancel,
        bool stereo = true
    )
    {
        string[] explanations =
        [
            "快速识谱，直接分析原始录音。",
            "吉他在左边更清楚时使用。",
            "吉他在右边更清楚时使用。",
            "减弱居中的人声和乐器，也会减弱居中的吉他。",
            "分离吉他，识别拨弦和延音，适合大多数歌曲。",
            "多模型联合核对混音和分离声部，适合复杂电吉他。",
        ];
        var list = V();
        SourceChannel[] modes = stereo
            ?
            [
                SourceChannel.Professional,
                SourceChannel.Guitar,
                SourceChannel.Mix,
                SourceChannel.Left,
                SourceChannel.Right,
                SourceChannel.Side,
            ]
            : [SourceChannel.Professional, SourceChannel.Guitar, SourceChannel.Mix];
        int selected = Math.Max(0, Array.IndexOf(modes, source));
        var buttons = new List<Button>();
        for (int i = 0; i < modes.Length; i++)
        {
            int index = i;
            int mode = (int)modes[i];
            var row = Between(
                V(
                    Txt(
                        !stereo && mode == (int)SourceChannel.Mix ? "快速识谱" : ChannelNames[mode],
                        14,
                        "Text",
                        true
                    ),
                    Para(explanations[mode], 12).Space(t: 3)
                ),
                new Controls.Icon("check", 17, "Accent")
            );
            var button = ActionButton(row, () =>
            {
                selected = index;
                for (int j = 0; j < buttons.Count; j++)
                    MarkChoice(buttons[j], j == index);
            });
            button.Height = LayoutHeight < 640 ? 55 : 62;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            buttons.Add(button);
            MarkChoice(button, i == selected);
            list.Children.Add(button.Space(b: 4));
        }
        list.Children.Add(Para("切换方式后会重新估算速度和拍号。原音文件保持不变。", 12).Space(t: 7));
        Modal("识谱方式", list, 500, Decisions("重新识谱", () =>
            {
                CloseModal();
                confirm(modes[selected]);
            }), cancel);
    }

    // The rank is relative to this set of fingerings. A rank of 100
    // cannot tell the player whether a particular note is correct.
    internal static (int Count, string Summary) CandidateSummary(Score score)
    {
        int count = 0,
            low = int.MaxValue,
            high = 0;
        foreach (var bar in score.Bars)
        foreach (var hit in bar.Hits)
        foreach (var tone in hit.Notes)
        {
            count++;
            if (tone.Fret <= 0)
                continue;
            low = Math.Min(low, tone.Fret);
            high = Math.Max(high, tone.Fret);
        }
        if (count == 0)
            return (0, "暂无音符");
        string range =
            high == 0 ? "空弦"
            : low == high ? $"{high} 品"
            : $"{low}–{high} 品";
        return (count, $"{count} 音 · {range}");
    }

    internal void CandidatesDialog(
        string path,
        AnalysisResult result,
        Candidate[] versions,
        SourceChannel channel = SourceChannel.Mix,
        int initial = 0,
        int startStep = 0,
        string? name = null,
        ImportPeer? peer = null,
        double? alignedAt = null,
        Score? toneFrom = null
    )
    {
        int selected = initial;
        var s = versions[0].Score;
        void SetSound(int index)
        {
            foreach (var candidate in versions)
                ChooseSound(candidate.Score, index);
        }
        // A quick transcription has no recording profile. Switching back
        // from it must not discard a professional tab's fitted sound.
        if (toneFrom != null && (toneFrom.HasTone || toneFrom.Sound != GuitarSound.Clean || !s.HasTone))
            SetSound(SelectedSound(toneFrom));
        var title = Field(name ?? s.Title);
        var speed = Field(s.Bpm.ToString(), 3).Hint("每分钟的四分音符数，允许 30–260");
        var meters = new[] { "4/4", "3/4", "2/4", "6/8" };
        var meter = new Segments(meters, Math.Max(0, Array.IndexOf(meters, s.Meter)), 12);
        var inputs = Cols(-1, 92, 0, 0);
        inputs.Put(Labeled("曲名", title).Space(r: 15));
        inputs.Put(Labeled("速度 BPM", speed).Space(r: 12), 1);
        inputs.Put(Labeled("拍号", meter), 2);
        var deep = result.Separation;
        var body = V(inputs);
        var guitar = Btn("听吉他", "guitar", null, "outline", 13);
        var split = Btn("对听", "audio-lines", null, "outline", 13);
        var timing = new Segments(["跟随原速", "固定速度"], s.VariableTempo ? 0 : 1, 12);
        var original = Btn("听原音", "headphones", null, "outline", 13);
        var preview = Btn("试听曲谱", "play", null, "outline", 13);
        var mini = new ScoreView { Cursor = Cursors.Hand, Name = "PreviewScore" };
        var player = new PreviewPlayer(this, preview, () => versions[selected].Score, mini);
        var tone = SoundOptions(s, true);
        tone.Changed += i =>
        {
            player.Stop();
            SetSound(i);
        };
        player.Original(original, path, result.Origin);
        if (deep?.Audio != null)
        {
            GuitarPreview CurrentClip() => deep.Preview(versions[selected].Part) ?? deep.Audio;
            player.Isolated(guitar, CurrentClip, result.Origin);
            player.Compare(split, CurrentClip, result.Origin);
        }
        // Keep the source time across repeated A/B switches, including an
        // intro that only exists in the earlier of the two transcriptions.
        double CueTime() =>
            alignedAt is double t && player.Cue == startStep
                ? t
                : result.Origin + versions[selected].Score.TimeAt(player.Cue);
        void Restore() =>
            CandidatesDialog(path, result, versions, channel, selected, player.Cue, title.Text, peer, CueTime());
        void SwitchSource(SourceChannel mode)
        {
            if (mode == channel)
            {
                Restore();
                return;
            }
            string label = string.IsNullOrWhiteSpace(title.Text) ? s.Title : title.Text.Trim();
            double at = CueTime();
            var current = new ImportPeer(result, versions, channel, selected);
            if (peer?.Channel == mode)
            {
                var score = peer.Versions[peer.Selected].Score;
                CandidatesDialog(
                    path,
                    peer.Analysis,
                    peer.Versions,
                    mode,
                    peer.Selected,
                    StepForRecordingTime(peer.Analysis, score, at),
                    label,
                    current,
                    at,
                    s
                );
                return;
            }
            // Reuse the costly separation when switching a fast channel.
            var keep = !IsDeep(channel) && !IsDeep(mode) && peer != null && IsDeep(peer.Channel) ? peer : current;
            foreach (var candidate in keep.Versions)
                if (s.HasTone || s.Sound != GuitarSound.Clean || !candidate.Score.HasTone)
                    ChooseSound(candidate.Score, SelectedSound(s));
            AnalyzeAudio(path, label, mode, Restore, keep, at);
        }
        if (!string.IsNullOrEmpty(path) || result.Stereo)
        {
            var source = Btn(
                !result.Stereo && channel == SourceChannel.Mix ? "快速识谱" : ChannelNames[(int)channel],
                "chevron-down",
                () => ChannelDialog(channel, SwitchSource, Restore, result.Stereo),
                "outline",
                13
            );
            source.Height = 36;
            inputs.Put(Labeled("识谱方式", source).Space(12), 3);
        }
        var explanation = Txt("", 13, "Muted");
        explanation.TextTrimming = TextTrimming.CharacterEllipsis;
        var reviewButton = Btn("", null, null, "tint", 12);
        int[] checks = [];
        Grid? statusRow = null;
        if (deep != null)
        {
            var mode = Badge(
                !IsDeep(channel) ? "快速识谱"
                    : deep.UsedOriginal ? "原音回退"
                    : deep.Audio == null ? "原音优先"
                    : deep.Accelerated ? "GPU 识谱"
                    : "参考识谱",
                "AccentText",
                "Pale"
            );
            if (result.GpuName is { } device)
                mode.ToolTip = "DirectML · " + device + "\n神经网络在显卡上运行，CPU 负责解码、信号处理和排谱。";
            string period = deep.Track == null ? "固定速度" : $"{result.Tempo} BPM";
            string offset = RecordingClock(result.Origin);
            var hint = Txt($"起点 {offset}  ·  {period}", 12, "Muted");
            hint.ToolTip = "从第一个可信吉他起音开始排谱，可能跳过较弱的前奏。";
            var info = H(mode, hint.Center().Space(9));
            if (deep.Track != null)
                info.Children.Add(timing.Space(14));
            if (deep.Held > 0)
            {
                var sustained = Txt($"延音合并 {deep.Held} 次", 12, "Muted").Center().Space(12);
                sustained.ToolTip = "持续发声中被合并的候选起音数。请复听原音，检查连拨。";
                info.Children.Add(sustained);
            }
            reviewButton.Height = 31;
            reviewButton.Padding = new Thickness(10, 0, 10, 0);
            reviewButton.Click += (_, _) =>
            {
                if (checks.Length == 0)
                    return;
                int current = player.Cue / CurrentBarSize();
                int target = checks.FirstOrDefault(bar => bar > current, checks[0]);
                player.SetCue(target * CurrentBarSize());
            };
            statusRow = Between(info, reviewButton);
            body.Children.Add(statusRow);
        }
        var cards = new UniformGrid { Rows = 1 };
        var summaries = versions.Select(v => CandidateSummary(v.Score)).ToArray();
        var actions = new List<Button>();
        var playerInfo = Txt("", 12, "Muted");
        var previous = IBtn("chevron-left", "预览上一页", null, 16, 26);
        var next = IBtn("chevron-right", "预览下一页", null, 16, 26);
        void Pages()
        {
            if (mini.Song == null)
                return;
            playerInfo.Text = $"{mini.First + 1}–{mini.Last + 1} / {mini.Song.Bars.Count} 小节";
            previous.IsEnabled = mini.Page > 0;
            next.IsEnabled = mini.Page + 1 < mini.Pages;
        }
        previous.Click += (_, _) => player.SetCue((mini.First - mini.Capacity) * CurrentBarSize());
        next.Click += (_, _) => player.SetCue((mini.Last + 1) * CurrentBarSize());
        int CurrentBarSize() => versions[selected].Score.BarSize;
        mini.LayoutUpdatedForPage += Pages;
        int explained = -1;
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
            player.Part(version.Part);
            if (deep != null)
            {
                checks = version
                    .Score.Bars.Select((bar, j) => (bar, j))
                    .Where(p => p.bar.Note.StartsWith("待核对", StringComparison.Ordinal))
                    .Select(p => p.j)
                    .ToArray();
                reviewButton.VisibleIf(checks.Length > 0);
                reviewButton.Content = H(
                    new Controls.Icon("bookmark", 14).Space(r: 6),
                    Txt($"待核对 {checks.Length} 小节", 12),
                    new Controls.Icon("chevron-right", 13).Space(4)
                );
                AutomationProperties.SetName(reviewButton, "下一处待核对");
                reviewButton.ToolTip = "跳到下一处需复听的起音、延音或和声。保存后可在小节备注中查看。";
            }
            explained = -1;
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
                v.Part == GuitarPart.Mix
                    ? Txt(summaries[i].Summary, 12, "Muted").Space(t: 5)
                    : H(
                            new Controls.Icon("audio-lines", 13, "AccentText").Space(r: 4),
                            Txt("独立音轨", 12, "AccentText")
                        )
                        .Space(t: 5)
            );
            var b = ActionButton(row, () => Select(index))
                .Space(i == 0 ? 0 : 4, 0, i == versions.Length - 1 ? 0 : 4);
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Padding = new Thickness(versions.Length > 4 ? 7 : 10, 0, 3, 0);
            b.BorderThickness = new Thickness(1);
            AutomationProperties.SetName(b, v.Label);
            string detail = $"{summaries[i].Summary}。品位只统计起音时的按品，不计空弦和滑音终点。";
            b.ToolTip = detail;
            AutomationProperties.SetHelpText(b, detail);
            cards.Children.Add(b);
            actions.Add(b);
        }
        body.Children.Add(cards);
        var transport = Cols(-1, 266, 0);
        transport.Put(explanation.Space(r: 8));
        transport.Put(RecordingSeek(result, () => versions[selected].Score, player), 1);
        player.PositionChanged += _ =>
        {
            // Keep the review reason under the chosen bar while auditioning.
            // Return to the score summary on a manual seek or version change.
            var version = versions[selected];
            int bar = player.Cue / version.Score.BarSize;
            if (bar == explained)
                return;
            explained = bar;
            var note = version.Score.Bars[bar].Note;
            explanation.Text = note.StartsWith("待核对", StringComparison.Ordinal)
                ? $"第 {bar + 1} 小节 · {note.Replace("待核对 · ", "")}"
                : $"{summaries[selected].Count} 个音  ·  {version.Description}";
            explanation.ToolTip = explanation.Text;
        };
        transport.Put(H(previous, playerInfo.Space(4, 0, 4), next), 2);
        body.Children.Add(transport.Space(t: 8, b: 3));
        body.Children.Add(Box(mini, "Paper", 9, 6, "Line"));
        var tips = Para("", 12);
        bool uncertainSource =
            deep?.Audio != null
            && deep.Recovered.Count > 0
            && 2 * deep.Recovered.Count > result.Detections.Count(d => d.Strength >= result.Threshold);
        Button? compare = null;
        var options = H();
        Button? export = null,
            savePair = null;
        if (!string.IsNullOrEmpty(path) && (deep?.Audio != null || peer != null))
        {
            bool separated = IsDeep(channel);
            string compareLabel = peer?.Channel switch
            {
                null => "对照快速谱",
                SourceChannel.Guitar => "切回标准谱",
                SourceChannel.Professional => "切回专业谱",
                SourceChannel.Mix => "切回快速谱",
                _ => "切回声道谱",
            };
            compare = Btn(
                compareLabel,
                separated ? "audio-waveform" : "layers",
                () => SwitchSource(peer?.Channel ?? SourceChannel.Mix),
                "outline",
                12
            );
            compare.Height = 30;
            compare.Padding = new Thickness(10, 0, 10, 0);
            compare.ToolTip =
                peer == null
                    ? "直接识别原始混音。可随时切回当前谱，无需重新分离。"
                    : "按同一段录音对照。若两版起点不同，会定位到最接近的谱面位置。";
            options.Children.Add(compare);
        }
        if (deep?.Parts != null)
        {
            GuitarBundle Bundle() => GuitarBundle.Create(result, versions, title.Text);
            var duet = Btn("双谱合奏", "play", null, "outline", 12);
            duet.ToolTip = "从当前起点同步演奏主音谱和节奏谱。两把吉他分别发声。";
            player.Duo(
                duet,
                versions.Single(v => v.Part == GuitarPart.Lead).Score,
                versions.Single(v => v.Part == GuitarPart.Rhythm).Score
            );
            export = Btn(
                "导出双轨",
                "download",
                () =>
                    TryAction(() =>
                    {
                        player.Stop();
                        ExportParts(Bundle(), title.Text, Restore);
                    }),
                "outline",
                12
            );
            export.ToolTip = "默认按两份谱生成 WAV。保存时可改选分离原声。两种 ZIP 均含弦页谱、MusicXML 和 MIDI。";
            savePair = Btn(
                "保存双谱",
                "layers",
                () => TryAction(() => SaveParts(Bundle(), versions[selected].Part)),
                "tint",
                12
            );
            savePair.ToolTip = "保存主音和节奏两份谱并开启合奏。录音可另行导出。";
            foreach (var button in new[] { duet, export, savePair })
            {
                button.Height = 30;
                button.Padding = new Thickness(9, 0, 9, 0);
                options.Children.Add(button.Space(6));
            }
        }
        FrameworkElement hintRow = options.Children.Count > 0 ? Between(tips.Center().Space(r: 10), options) : tips;
        body.Children.Add(hintRow);
        Select(initial);
        if (startStep > 0)
            player.SetCue(startStep);
        var accept = Btn(
            "保存所选曲谱",
            null,
            () =>
                TryAction(() =>
                    SaveImport(versions[selected].Score, GuitarBundle.TitleFor(title.Text, versions[selected].Part))
                ),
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
                bool follow = timing.Index == 0;
                double recordingTime = CueTime();
                Job(
                    "重新排谱",
                    "正在更新节奏和指位…",
                    (token, _) => result.Arrange(label, bpm, int.Parse(pair[0]), int.Parse(pair[1]), token, follow),
                    updated =>
                    {
                        int currentPart = Array.FindIndex(updated, v => v.Part == versions[selected].Part);
                        int pick = Math.Max(currentPart, 0);
                        CandidatesDialog(
                            path,
                            result,
                            updated,
                            channel,
                            initial: pick,
                            startStep: StepForRecordingTime(result, updated[pick].Score, recordingTime),
                            peer: peer,
                            alignedAt: recordingTime,
                            toneFrom: s
                        );
                    },
                    Restore
                );
            },
            "outline",
            13
        );
        void Changed()
        {
            bool current =
                speed.Text.Trim() == s.Bpm.ToString()
                && meters[meter.Index] == s.Meter
                && (timing.Index == 0) == s.VariableTempo;
            accept.IsEnabled = current;
            if (export != null)
                export.IsEnabled = current;
            if (savePair != null)
                savePair.IsEnabled = current;
            if (compare != null)
                compare.IsEnabled = current;
            tips.Text =
                meters[meter.Index] == "6/8" && int.TryParse(speed.Text, out int bpm)
                    ? $"速度按四分音符计算。6/8 的节拍器每小节响两次，约 {bpm * 2.0 / 3:0.#} 拍/分。"
                    : "点谱面选定试听起点，切换版本可对照同一段原音。保存后仍可逐音修改。";
            if (deep?.Audio != null)
                tips.Text = current
                    ? "点谱面选起点。「对听」左耳听吉他，右耳听曲谱。"
                    : "速度或拍号已变化，请重新排谱。跟随原速会保留每小节的速度变化。";
            else if (result.PitchOnly && current)
                tips.Text = "未能确认拨弦，已按原音估算音高。请检查伴奏串音和长音中的重复拨弦。";
            else if (deep != null && !IsDeep(channel) && current)
                tips.Text = "快速识谱直接使用原音。若混入人声或伴奏，请改用标准或专业识谱。";
            else if (deep?.UsedOriginal == true && current)
                tips.Text = "分离时丢失了较多原声，已改用原始录音核对拨弦。请检查是否混入伴奏。";
            else if (deep != null && current)
                tips.Text = "伴奏很弱，已用原音保留独奏细节。点谱面选定起点，再切换原音和曲谱试听。";
            if (current && deep?.Parts != null)
                tips.Text = "对听时左耳听分轨，右耳听谱。分轨可能有串音。";
            else if (current && uncertainSource)
                tips.Text = "多数候选音来自其他声部，可能混入键盘等乐器。建议对照快速谱。";
            else if (current && deep == null && peer != null && !result.PitchOnly)
                tips.Text = "当前是直接识谱结果。可随时切回上一版，比较同一段录音。";
            else if (current && deep is { CheckedParts: true, Parts: null, UsedOriginal: false })
                tips.Text = "未确认两把吉他同时演奏，保留单轨。其他版本可用来练习不同指法。";
            if (current)
                reflow.Bg("Paper").Fg("Text");
            else
                reflow.Bg("Text").Fg("Paper");
        }
        speed.TextChanged += (_, _) =>
        {
            if (speed.Text.Trim() != result.Tempo.ToString())
                timing.Select(1);
            Changed();
        };
        timing.Changed += i =>
        {
            if (i == 0)
                speed.Text = result.Tempo.ToString();
            Changed();
        };
        meter.Changed += _ => Changed();
        Changed();
        var audio = H(original);
        if (deep?.Audio != null)
            audio.Children.Add(guitar.Space(8));
        audio.Children.Add(preview.Space(8));
        if (deep?.Audio != null)
        {
            audio.Children.Add(split.Space(8));
            foreach (var b in new[] { original, guitar, preview, split })
                b.Padding = new Thickness(8, 0, 8, 0);
        }
        audio.Children.Add(tone.Center().Space(12));
        var footer = Between(audio, Buttons(reflow, accept));
        void Fit(bool small)
        {
            bool compact = small && deep != null;
            inputs.Space(b: compact ? 7 : 13);
            statusRow?.Space(b: compact ? 6 : 11);
            mini.Height =
                compact ? 153
                : small ? 164
                : 184;
            foreach (var card in actions)
                card.Height = compact ? 60 : 67;
            hintRow.Space(
                t: options.Children.Count == 0 ? 8
                : compact ? 5
                : 7
            );
        }
        Modal("选择识谱结果", body, 780, footer, onClose: player.Dispose, onCompactChanged: Fit);
    }
}
