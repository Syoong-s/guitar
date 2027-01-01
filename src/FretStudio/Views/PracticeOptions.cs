using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace FretStudio;

internal sealed partial class MainWindow
{
    const int MatchedSound = 3;

    static int SelectedSound(Score score) => score.MatchTone && score.HasTone ? MatchedSound : (int)score.Sound;

    static void ChooseSound(Score score, int index)
    {
        score.MatchTone = index == MatchedSound && score.HasTone;
        score.Sound = index == MatchedSound ? GuitarSound.Clean : (GuitarSound)index;
    }

    static Segments SoundOptions(Score score, bool compact = false)
    {
        string[] labels = compact ? ["清音", "过载", "尼龙"] : ["电吉他清音", "电吉他过载", "尼龙弦"];
        bool matched = score.HasTone;
        if (matched)
            labels = [.. labels, compact ? "拟合" : "拟合音色"];
        var segments = new Segments(
            labels,
            SelectedSound(score),
            compact ? 12 : 13,
            padding: compact && matched ? 6 : 10
        );
        segments.ToolTip = matched
            ? "拟合音色用录音中每个音的泛音和力度演奏曲谱。切到清音可单独检查音高和节奏。音色随曲谱保存。"
            : "示范音色随这份曲谱保存。清音和过载使用电吉他单音采样。";
        AutomationProperties.SetName(segments, "示范音色");
        return segments;
    }

    internal void SpeedDialog()
    {
        if (Song == null)
            return;
        var display = Txt("", 23, "Text", true);
        var info = Txt("", 13, "Muted");
        var presets = H().Space(t: 5, b: 16);
        var slider = new Slider
        {
            Minimum = 25,
            Maximum = 200,
            Value = Options.Speed * 100,
            IsSnapToTickEnabled = true,
            TickFrequency = 5,
            SmallChange = 5,
            LargeChange = 10,
        };
        AutomationProperties.SetName(slider, "练习速度百分比");
        var buttons = new List<(Button, int)>();
        foreach (int speed in new[] { 50, 65, 75, 85, 100, 125, 150 })
        {
            var b = Btn(speed + "%", null, () => slider.Value = speed, "soft", 12).Space(r: 6);
            b.Width = 56;
            b.Height = 30;
            b.Padding = new Thickness(3, 0, 3, 0);
            buttons.Add((b, speed));
            presets.Children.Add(b);
        }
        void Update()
        {
            display.Text = $"{(slider.Value / 100):0.0#}×";
            info.Text =
                Song.Pulse == 4
                    ? $"{Math.Round(Song.Bpm * slider.Value / 100)} BPM  ·  原速 {Song.Bpm}"
                    : $"{Song.Bpm * slider.Value / 100:0.#} BPM  ·  节拍器 {Song.ClickBpm * slider.Value / 100:0.#} 拍/分";
            foreach (var (b, speed) in buttons)
            {
                bool chosen = Math.Abs(slider.Value - speed) < .1;
                b.Bg(chosen ? "Pale" : "Soft").Fg(chosen ? "AccentText" : "Body");
            }
        }
        slider.ValueChanged += (_, _) => Update();
        Update();
        var count = Switch("预备拍", Prefs.CountIn);
        var click = Switch("节拍器", Prefs.Click);
        var mute = Switch("仅节拍", Options.MuteGuitar);
        var sound = SoundOptions(Song);
        var body = V(
            Between(display, info),
            slider.Space(t: 10, b: 7),
            presets,
            Line(),
            Option("示范音色", "随曲谱保存。", sound),
            Option("节拍器", "第一拍使用较高的提示音。", click),
            Option("预备一小节", "开始播放前先数拍。", count),
            Option("静音练习", "关闭示范琴声，保留指板和节拍提示。", mute)
        );
        CheckBox? together = null;
        if (Song.CompanionId is Guid other && Store.Data.Items.Any(i => i.Id == other))
        {
            together = Switch("双谱合奏", Engine?.Paired == true);
            together.Name = "PlayTogether";
            body.Children.Add(Option("双谱合奏", "另一声部同步伴奏。此选择随当前谱保存。", together));
        }
        Modal("速度与节拍", body, 506, Decisions("应用", () =>
            {
                Player? replacement = null;
                if (Engine != null && Engine.Paired != (together?.IsChecked == true))
                {
                    Score? partner = null;
                    if (together?.IsChecked == true)
                        partner = Store.Partner(Song)
                            ?? throw new System.IO.InvalidDataException(
                                "另一声部不可用或节拍已改变，请重新保存双谱。"
                            );
                    replacement = new Player(Song, Options, partner) { Volume = Engine.Volume };
                    replacement.Seek(Engine.State.Step);
                }
                if (sound.Index != SelectedSound(Song))
                {
                    var changed = Song with { };
                    ChooseSound(changed, sound.Index);
                    Instrument.Prepare(changed.Sound);
                    Store.Store(changed);
                    Song.Sound = changed.Sound;
                    Song.MatchTone = changed.MatchTone;
                }
                if (replacement != null)
                    Engine = replacement;
                if (together != null && Item != null)
                    Item.PlayTogether = together.IsChecked == true;
                Prefs.CountIn = count.IsChecked == true;
                Prefs.Click = click.IsChecked == true;
                Options = Options with
                {
                    Click = Prefs.Click,
                    CountIn = Prefs.CountIn,
                    MuteGuitar = mute.IsChecked == true,
                };
                CloseModal();
                SetSpeed(slider.Value / 100);
                Store.Flush();
            }));
    }

    internal void LoopDialog()
    {
        if (Song == null)
            return;
        var first = Field(((Options.Loop ? Options.LoopFrom : activeBar) + 1).ToString(), 4);
        var last = Field(((Options.Loop ? Options.LoopTo : activeBar) + 1).ToString(), 4);
        first.Name = "LoopFrom";
        last.Name = "LoopTo";
        var fields = Cols(-1, 34, -1);
        fields.Put(Labeled("从第几小节开始", first));
        fields.Put(Txt("—", 14, "Muted").Center().Space(10, 21), 1);
        fields.Put(Labeled("到第几小节结束", last), 2);
        var order = new Segments(
            ["整段连播", "每节 2 遍", "每节 3 遍", "每节 4 遍"],
            Options.PlaysPerBar - 1,
            13,
            true
        );
        int[] increments = [0, 2, 5, 10];
        var plus = new Segments(
            ["保持速度", "+2%", "+5%", "+10%"],
            Math.Max(0, Array.IndexOf(increments, Options.Increase)),
            13,
            true
        );
        var startSpeed = new Slider
        {
            Minimum = 25,
            Maximum = 200,
            TickFrequency = 5,
            IsSnapToTickEnabled = true,
            Value = Options.Speed * 100,
        };
        var amount = Txt("", 14, "Text", true);
        AutomationProperties.SetName(startSpeed, "循环起始速度");
        void Show()
        {
            amount.Text = $"{startSpeed.Value:0}%  ·  {Math.Round(Song.Bpm * startSpeed.Value / 100)} BPM";
        }
        startSpeed.ValueChanged += (_, _) => Show();
        Show();
        void Preset(int a, int b)
        {
            first.Text = (a + 1).ToString();
            last.Text = (b + 1).ToString();
        }
        var shortcuts = H(
            Btn("当前一节", null, () => Preset(activeBar, activeBar), "soft", 13),
            Btn("当前页", null, () => Preset(scoreView!.First, scoreView.Last), "soft", 13).Space(7),
            Btn("整首曲谱", null, () => Preset(0, Song.Bars.Count - 1), "soft", 13).Space(7)
        );
        var body = V(
            Para($"共 {Song.Bars.Count} 小节。也可以在曲谱上拖过多个小节，直接设置循环。").Space(b: 13),
            fields,
            shortcuts.Space(t: 9, b: 12),
            Labeled("回放方式", order),
            Between(Txt("起始速度", 14, "Body", true), amount).Space(t: 14, b: 7),
            startSpeed,
            Labeled("每轮提速", plus).Space(t: 12),
            Para("整段练完算一轮。开启提速后，每轮加速一次，直到 100%。", 12).Space(t: 8)
        );
        void Start()
        {
            if (
                !int.TryParse(first.Text, out int a)
                || !int.TryParse(last.Text, out int b)
                || a < 1
                || b < a
                || b > Song.Bars.Count
            )
            {
                Warn($"请检查循环起止小节，可用范围 1–{Song.Bars.Count}。");
                return;
            }
            if (plus.Index > 0 && startSpeed.Value >= 100)
            {
                Warn("自动提速需要从低于 100% 的速度开始。");
                return;
            }
            CloseModal();
            SetSpeed(startSpeed.Value / 100);
            SetLoop(a - 1, b - 1, increments[plus.Index], order.Index + 1);
            TogglePlay();
        }
        var footer = Between(
            Btn(
                    "关闭循环",
                    null,
                    () =>
                    {
                        CloseModal();
                        SetLoop(-1, -1);
                    },
                    "plain",
                    13
                )
                .Left()
                .Fg("Muted")
                .VisibleIf(Options.Loop),
            Decisions("开始循环", Start)
        );
        Modal("小节循环", body, 486, footer);
    }

    internal void BoardDialog()
    {
        var mode = new Segments(["音名", "品位", "圆点", "左手指序"], Prefs.BoardLabels, 13);
        var effect = new Segments(["渐显", "流光", "透视"], Prefs.BoardEffect, 13);
        var smart = Switch("智能跟随指板", Prefs.SmartFretboard);
        var next = Switch("预告下一音", Prefs.PreviewNext);
        var range = new Segments(["近", "标准", "远"], Prefs.LookAhead, 13);
        var mirror = Switch("左手模式", Prefs.LeftHanded);
        var follow = Switch("自动翻页", Prefs.AutoPage);
        var show = Switch("显示指板", Prefs.ShowBoard);
        var preview = new GuidedFretboard { Height = 136, IsHitTestVisible = false };
        AutomationProperties.SetName(preview, "一体指板动效示例");
        var example = new Score
        {
            Bpm = 90,
            Bars =
            [
                new Bar
                {
                    Hits =
                    [
                        new(0, 4, [new(5, 3), new(2, 1), new(1, 0)]),
                        new(4, 4, [new(2, 1), new(3, 0)]),
                        new(8, 4, [new(4, 2)]),
                        new(12, 4, [new(3, 0)]),
                    ],
                },
                new Bar
                {
                    Hits =
                    [
                        new(0, 4, [new(2, 13), new(1, 12)]),
                        new(4, 4, [new(1, 15)]),
                        new(8, 4, [new(1, 12)]),
                        new(12, 4, [new(2, 13)]),
                    ],
                },
            ],
        };
        var settings = new PlayOptions();
        void DrawPreview(double progress) =>
            preview.Update(
                example,
                settings,
                progress,
                1,
                0,
                mirror.IsChecked == true,
                range.Index,
                next.IsChecked == true,
                mode.Index,
                effect.Index,
                null,
                smart.IsChecked == true
            );
        const double sample = 2.5;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        var time = new System.Diagnostics.Stopwatch();
        void Rest()
        {
            timer.Stop();
            time.Reset();
            DrawPreview(sample);
        }
        timer.Tick += (_, _) =>
        {
            // A one-shot illustration. It has no connection to the audio
            // engine, to the open score, or to the microphone.
            double step = time.Elapsed.TotalSeconds * example.Bpm / 15;
            if (!preview.IsVisible || WindowState == WindowState.Minimized)
                Rest();
            else if (step >= example.TotalSteps)
            {
                timer.Stop();
                DrawPreview(example.TotalSteps - .01);
            }
            else
                DrawPreview(step);
        };
        void Replay()
        {
            DrawPreview(0);
            time.Restart();
            timer.Start();
        }
        var replay = IBtn("play-fill", "预览指板动效", Replay, 14, 28);
        void PreviewChange()
        {
            if (SystemParameters.ClientAreaAnimation)
                Replay();
            else
                Rest();
        }
        effect.Changed += _ => PreviewChange();
        range.Changed += _ => Rest();
        mode.Changed += _ => Rest();
        mirror.Click += (_, _) => Rest();
        next.Click += (_, _) => Rest();
        smart.Click += (_, _) => PreviewChange();
        Rest();
        var body = V(
            Between(H(Txt("一体指板动效", 14, "Text", true).Center(), replay.Space(5)), effect).Space(b: 10),
            preview,
            Para("实心是当前音，圆环合拢时拨弦。实心外再出现一圈，表示原位再拨。", 12).Space(t: 8, b: 13),
            Line(),
            Option("智能跟随指板", "一体视图提前换把，关闭后固定显示整段。", smart),
            Option("指板标记", "", mode),
            Para("指序为建议指法。1–4 依次为食指、中指、无名指和小指，0 表示空弦。", 12).Space(b: 12),
            Line(),
            Option("预览距离", "同时调整一体指板和下落音轨。", range),
            Option("预告下一音", "", next),
            Option("显示指板", "", show),
            Option("左手模式", "琴枕移到右侧，并镜像下落轨道。", mirror),
            Option("播放时自动翻页", "", follow)
        );
        Modal("指板与翻页", body, 482, Decisions("应用", () =>
            {
                Prefs.BoardLabels = mode.Index;
                Prefs.BoardEffect = effect.Index;
                Prefs.SmartFretboard = smart.IsChecked == true;
                Prefs.LookAhead = range.Index;
                Prefs.LeftHanded = mirror.IsChecked == true;
                Prefs.PreviewNext = next.IsChecked == true;
                if (stageExpanded && show.IsChecked != true)
                    ToggleStage();
                Prefs.ShowBoard = show.IsChecked == true;
                Prefs.AutoPage = follow.IsChecked == true;
                Store.Flush();
                CloseModal();
                ResizePractice();
                RefreshPractice(true);
            }), onClose: timer.Stop);
    }
}
