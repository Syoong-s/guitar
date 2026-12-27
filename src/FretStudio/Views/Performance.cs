using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace FretStudio;

internal sealed partial class MainWindow
{
    internal Func<List<string>> InputDevices { get; set; } = Microphone.Devices;
    SessionReview? lastReview;
    Button? reviewButton;
    LiveInput? liveSession;
    int lastEvent,
        lastRound;
    double liveFraction,
        liveTime;
    TrackingState? lastStatus;
    int lastTempo;
    internal LiveInput? Performance => liveSession;

    internal void StartFollow()
    {
        if (micMode)
        {
            endMic?.Invoke();
            return;
        }
        if (Song == null || Engine == null)
            return;
        FollowOptions(new(Prefs.InputName, Prefs.InputSensitivity, Prefs.AutoLocate, Prefs.OverlapPages));
    }

    internal sealed record FollowSettings(
        string Device,
        int Sensitivity,
        bool Locate,
        bool Overlap,
        bool Single = false
    );

    internal void FollowOptions(FollowSettings initial)
    {
        if (Song == null || Engine == null)
            return;
        int first = Options.Loop ? Options.LoopFrom : activeBar;
        int last = Options.Loop ? Options.LoopTo : Song.Bars.Count - 1;
        int anchor = Options.Loop ? 0 : activeStep;
        if (!Song.Bars.Skip(first).Take(last - first + 1).Any(b => b.Hits.Count > 0))
        {
            Notify("这段没有可跟弹的音符");
            return;
        }
        var kind = new Segments(["跟随翻页", "逐音练习"], initial.Single ? 1 : 0, 14, true);
        var sensitivity = new Segments(["低", "标准", "高"], initial.Sensitivity, 13);
        var locate = Switch("跨段定位", initial.Locate);
        var overlap = Switch("翻页保留一小节", initial.Overlap);
        bool single = initial.Single;
        FollowSettings Choice() =>
            new(
                initial.Device,
                sensitivity.Index,
                locate.IsChecked == true,
                overlap.IsChecked == true,
                kind.Index == 1
            );
        kind.Changed += _ => FollowOptions(Choice());
        var description = single
            ? "每次拨一个音，弹准后再前进。和弦练最高音，同音连弹时先止音。"
            : "按自己的速度弹，停手时乐谱会等你。\n遇到重复乐句，可继续弹到有变化的地方，或点谱面校准。";
        var hint = Between(
            Txt(Options.Loop ? $"第 {first + 1}–{last + 1} 小节" : $"从第 {first + 1} 小节开始", 14, "Text", true),
            Badge(
                single ? "逐音等待"
                    : Options.Loop ? "区间循环"
                    : "自动翻页",
                "AccentText",
                "Pale"
            )
        );
        bool compact = LayoutHeight < 640;
        var privacy = Para("仅在本机测音，不保存录音。按 Esc、T 或最小化窗口可结束。", 12);
        var Body = V(
            kind,
            Box(
                    V(hint, Para(description, 13, "Body").Space(t: compact ? 3 : 7), privacy.Space(t: 4)),
                    "Input",
                    10,
                    compact ? 10 : 14
                )
                .Space(t: compact ? 8 : 13, b: compact ? 8 : 13)
        );
        var device = InputButton(initial.Device, () =>
        {
            var current = Choice();
            InputDialog(
                current.Device,
                selected => FollowOptions(current with { Device = selected }),
                () => FollowOptions(current)
            );
        });
        Body.Children.Add(Labeled("麦克风或声卡", device).Space(b: 4));
        if (!single)
        {
            Body.Children.Add(Option("输入灵敏度", "环境嘈杂时调低，轻弹时调高。", sensitivity));
            Body.Children.Add(Option("跨段定位", "从别处重弹时，程序会根据连续几个音定位。", locate));
            Body.Children.Add(
                Option("翻页保留一小节", "最后一小节移到下一页开头，让你提前看见后面的谱。", overlap)
            );
        }
        else
            Body.Children.Add(
                Para("适合初学单音和音阶。建议从《拾级而上》开始，保持环境安静。").Space(t: 9, b: 10)
            );
        if (compact)
            foreach (var option in Body.Children.OfType<Grid>())
                option.Space(t: 6, b: 6);
        void Begin()
        {
            var choice = Choice();
            Prefs.InputName = choice.Device;
            Prefs.InputSensitivity = choice.Sensitivity;
            Prefs.AutoLocate = choice.Locate;
            Prefs.OverlapPages = choice.Overlap;
            if (single)
            {
                var lesson = new Follow(Song, first, last, anchor, Options.PlaysPerBar);
                if (lesson.Finished)
                {
                    Warn("当前位置之后没有目标音，请重新选择起点。");
                    return;
                }
                BeginSingleNote(lesson);
            }
            else
                BeginPerformance(first * Song.BarSize + anchor, choice);
        }
        Modal("演奏跟随", Body, 488, Decisions("开启麦克风并开始", Begin));
    }

    Button InputButton(string selected, Action choose)
    {
        var device = ActionButton(
            Between(
                H(
                    new Controls.Icon("mic", 16, "Body").Space(r: 8),
                    Txt(selected == "" ? "Windows 默认输入" : selected, 13, "Body").Sized(288)
                ),
                new Controls.Icon("chevron-right", 16, "Muted")
            ),
            () => TryAction(choose)
        );
        device.BorderThickness = new Thickness(1);
        device.SetResourceReference(BorderBrushProperty, "Border");
        device.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        device.Height = 38;
        AutomationProperties.SetName(device, "选择输入设备");
        return device;
    }

    void InputDialog(string current, Action<string> choose, Action cancel)
    {
        var devices = InputDevices();
        devices.Insert(0, "");
        var choices = V();
        foreach (var device in devices)
        {
            bool selected = device == current;
            var title = device.Length == 0 ? "Windows 默认输入" : device;
            var item = ActionButton(
                Between(
                    H(new Controls.Icon("mic", 17, "Muted").Space(r: 10), Txt(title, 14, "Text").Sized(305)),
                    new Controls.Icon("check", 18, "Accent").VisibleIf(selected)
                ),
                () => choose(device)
            );
            item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            item.Height = 45;
            AutomationProperties.SetName(item, title);
            if (selected)
                item.Bg("Pale");
            choices.Children.Add(item.Space(b: 4));
        }
        var area = Scroll(choices);
        area.MaxHeight = 270;
        var info =
            devices.Count == 1 ? "暂未检测到麦克风。请连接设备后重新打开此列表。"
            : !devices.Contains(current) ? "上次的输入设备不可用，请重新选择或使用 Windows 默认输入。"
            : "可选择吉他声卡或麦克风。手动开启后才会使用输入设备。";
        Modal(
            "选择输入设备",
            V(area, Para(info, 12).Space(t: 8)),
            450,
            Buttons(Btn("返回", null, CancelModal, "outline")),
            cancel
        );
    }

    void ResetCoach()
    {
        if (coach == null)
            return;
        AutomationProperties.SetName(coach, "演奏跟随");
        coach.Content = H(new Controls.Icon("mic", 16).Space(r: 7), Txt("演奏跟随", 13, null));
        coach.Hint("演奏跟随与逐音练习  T").Fg("Body");
        coach.Background = Brushes.Transparent;
        reviewButton!.VisibleIf(lastReview != null);
        deviceStatus!.VisibleIf(false);
        positionText!.Fg("Muted");
        playButton?.Hint("播放或暂停  空格");
    }

    void SetCoach(string action)
    {
        reviewButton!.VisibleIf(false);
        AutomationProperties.SetName(coach!, action);
        coach!.Content = H(new Controls.Icon("mic-off", 16).Space(r: 7), Txt(action, 13, null, true));
        coach.Hint(action + "  T").Fg("AccentText").Bg("Pale");
        playButton?.Hint(action + "  空格");
    }

    void BeginPerformance(int start, FollowSettings config)
    {
        if (Song == null || Engine == null)
            return;
        var tracker = new ScoreFollower(Song, Options, start, config.Sensitivity, config.Locate);
        if (!tracker.HasNotes)
        {
            Warn("这段没有可跟随的音符。");
            return;
        }
        var session = new LiveInput(tracker);
        try
        {
            if (!Testing)
                session.Start(config.Device, e =>
                {
                    if (liveSession != session)
                        return;
                    EndPerformance();
                    Error(e);
                });
        }
        catch (Exception e)
        {
            session.Dispose();
            Warn(e is IOException ? Friendly(e) : "无法打开麦克风。请检查 Windows 麦克风权限，或换一个输入设备。");
            return;
        }
        CloseModal();
        lastReview = null;
        liveSession = session;
        micMode = true;
        endMic = EndPerformance;
        lastEvent = -1;
        lastStatus = null;
        liveTime = liveFraction = lastRound = 0;
        lastTempo = -1;
        scoreView!.Overlap(config.Overlap);
        SetCoach("结束跟随");
        deviceStatus!.VisibleIf(true);
        RefreshLive();
        clock.Start();
    }

    internal void RefreshLive()
    {
        if (liveSession == null || Song == null || Engine == null)
            return;
        var position = liveSession.Position;
        liveFraction = position.Fraction;
        liveTime = position.AudioTime;
        if (position.Events != lastEvent)
        {
            lastEvent = position.Events;
            followPass = position.Pass;
            Jump(position.Step / Song.BarSize, position.Step % Song.BarSize, followTarget: true);
        }
        else
            UpdateMotion(Engine.State, position.Pass);
        bool active = position.State == TrackingState.Tracking;
        if (position.Round > lastRound)
            Store.Data.Account(Song, 0, position.Round - lastRound);
        lastRound = position.Round;
        if (active && !practiceTime.IsRunning)
            practiceTime.Restart();
        if (practiceTime.IsRunning && (practiceTime.Elapsed.TotalSeconds >= 1 || !active))
        {
            Account();
            if (!active)
                practiceTime.Reset();
        }
        levelBar!.Width = Math.Max(1, Math.Round(36 * Math.Sqrt(position.Level)));
        int tempo = (int)Math.Round(position.Bpm);
        if (position.State == lastStatus && (!active || lastTempo == tempo))
            return;
        lastStatus = position.State;
        lastTempo = tempo;
        if (position.State == TrackingState.Finished)
        {
            EndPerformance();
            Notify("已跟随到曲末");
            return;
        }
        string label = position.State switch
        {
            TrackingState.Listening => "正在聆听 · 请开始弹奏",
            TrackingState.Searching => "正在定位 · 可点谱面校准",
            TrackingState.Paused => "已停住 · 继续弹奏即可",
            _ => $"跟随中  ·  {tempo} BPM",
        };
        positionText!.Text = label;
        positionText.Fg(active ? "Good" : "AccentText");
    }

    internal void EndPerformance()
    {
        var session = liveSession;
        if (session == null)
            return;
        liveSession = null;
        micMode = false;
        endMic = null;
        liveFraction = 0;
        clock.Stop();
        session.Dispose();
        lastReview = session.Review();
        ResetCoach();
        scoreView!.Overlap(false);
        Account();
        practiceTime.Reset();
        RefreshPractice(true);
        Store.Flush();
    }
}
