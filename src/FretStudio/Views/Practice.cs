using System.Diagnostics;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace FretStudio;

internal sealed partial class MainWindow
{
    internal ScoreView? scoreView;
    internal Fretboard? board;
    Grid? practice,
        hero,
        controlStrip,
        boardBox,
        transport;
    Button? playButton,
        loopButton,
        starButton,
        pagePrev,
        pageNext,
        markButton,
        clickButton,
        foldBoard,
        volumeButton,
        focusButton,
        coach;
    TextBlock? pageText,
        measureText,
        positionText,
        speedText,
        repeatText,
        timeText,
        durationText,
        hintText,
        subTitle,
        loopText;
    Segments? notation;
    Slider? timeline,
        volume;
    bool updatingUI;
    double previousLevel = .7;
    Tone? previewTone;
    long previewUntil;
    int activeBar,
        activeStep;
    readonly Stopwatch practiceTime = new();
    double sinceFlush;
    int accountedRepeats;
    bool micMode = false;
    Action? auxTick = null;
    Action? endMic = null;

    void BuildPractice()
    {
        var song = Song!;
        activeBar = activeStep = -1;
        var grid = practice = Rows(84, -1, 46, 1, 190, 100);
        host.Put(grid);
        hero = grid.Put(Cols(0, -1, 0));
        hero.Put(Cover(song.Artwork, 56).Space(r: 15));
        var titleBar = Cols(0, 0);
        var title = Txt(song.Title, 24, "Text", true);
        title.Name = "TrackTitle";
        titleBar.Put(title);
        starButton = titleBar.Put(IBtn("heart", "收藏曲谱", ToggleStar, 18).Space(7, 2), 1);
        RefreshStar();
        subTitle = Txt("", 13, "Muted");
        hero.Put(V(titleBar.Left(), subTitle.Space(t: 4)).Center().Space(r: 8), 1);
        var mode = notation = new Segments(["双谱", "五线谱", "六线谱"], Prefs.Notation);
        mode.Changed += index =>
        {
            Prefs.Notation = index;
            scoreView?.Format(index, Prefs.Zoom);
        };
        var edit = Btn("编辑", "pencil", () => EditBar(activeBar, activeStep), "outline", 13)
            .Hint("编辑当前小节  E");
        var more = IBtn("ellipsis", "更多曲谱操作", SongDialog, 19);
        hero.Put(H(mode.Space(r: 17), edit, more.Space(7)), 2);

        var view = scoreView = grid.Put(new ScoreView(), 0, 1);
        view.Marks = Item!.Marks;
        view.Selected += (i, step) => Jump(i, step, true);
        view.Edit += EditBar;
        view.LoopRequested += (from, to) => SetLoop(from, to, Options.Increase, Options.PlaysPerBar);
        view.LayoutUpdatedForPage += PageInfo;
        BuildStrip();
        grid.Put(Line().Space(0, 0, 0, 0), 0, 3);
        BuildBoard();
        BuildTransport();
        int start = Math.Min(song.Bars.Count - 1, (int)(Engine!.State.Step / song.BarSize));
        view.Load(song, Prefs.Notation, Prefs.Zoom, start);
        view.Loop(Options.LoopFrom, Options.LoopTo);
        ResizePractice();
        RefreshPractice(true);
    }

    void BuildStrip()
    {
        var strip = controlStrip = practice!.Put(Cols(-1, 0, -1), 0, 2);
        measureText = Txt("", 13, "Muted");
        markButton = IBtn("bookmark", "标记本小节  B", ToggleMark, 16, 29);
        hintText = Txt("练习提示", 13, null);
        var hint = ActionButton(H(new Controls.Icon("notebook-pen", 15).Space(r: 6), hintText), LessonDialog)
            .Fg("Muted");
        hint.Padding = new Thickness(7, 0, 7, 0);
        hint.Hint("查看或填写这个小节的练习笔记  N");
        strip.Put(H(measureText, markButton.Space(5), Line(true).Space(5, 0, 4), hint));
        pagePrev = IBtn("chevron-left", "上一页  Page Up", () => TurnPage(-1), 17, 30);
        pageNext = IBtn("chevron-right", "下一页  Page Down", () => TurnPage(1), 17, 30);
        pageText = Txt("", 13, "Body", true);
        var page = ActionButton(pageText, JumpDialog).Hint("跳转到小节或书签");
        page.Padding = new Thickness(6, 0, 6, 0);
        strip.Put(H(pagePrev, page, pageNext), 1);
        var minus = IBtn("zoom-out", "缩小曲谱  Ctrl+−", () => Zoom(-10), 16, 29);
        var plus = IBtn("zoom-in", "放大曲谱  Ctrl++", () => Zoom(10), 16, 29);
        focusButton = IBtn("maximize-2", "专注模式  F", FocusPractice, 17, 30);
        var zoom = Btn(Prefs.Zoom + "%", null, () => Zoom(0), size: 12).Fg("Muted").Hint("恢复 100% 缩放");
        zoom.Padding = new Thickness(2, 0, 2, 0);
        zoom.Width = 46;
        zoom.Name = "ZoomLabel";
        strip.Put(H(minus, zoom, plus, Line(true).Space(7, 0, 8), focusButton).Right(), 2);
    }

    void Zoom(int delta)
    {
        Prefs.Zoom = delta == 0 ? 100 : Math.Clamp(Prefs.Zoom + delta, 80, 140);
        if (
            controlStrip?.Children[2] is StackPanel right
            && right.Children[1] is Button { Content: TextBlock label }
        )
            label.Text = Prefs.Zoom + "%";
        scoreView?.Format(Prefs.Notation, Prefs.Zoom);
    }

    void FocusPractice()
    {
        if (stageExpanded)
            ToggleStage();
        focusMode = !focusMode;
        Responsive(true);
    }

    internal FallingNotes? waterfall;
    internal GuidedFretboard? guide;
    internal bool stageExpanded;
    Grid? instrument,
        rightPane;
    Segments? boardModes;
    Button? expandStage;
    TextBlock? tuning;
    StackPanel? deviceStatus;
    Border? levelBar;

    void BuildBoard()
    {
        boardBox = Rows(51, -1);
        practice!.Put(boardBox, 0, 4);
        tuning = Txt(Song!.Capo > 0 ? $"变调夹 {Song.Capo} 品" : "标准调弦", 12, "Muted");
        positionText = Txt("", 13, "Muted");
        coach = Btn("演奏跟随", "mic", StartFollow, size: 13).Fg("Body").Hint("演奏跟随与逐音练习  T");
        reviewButton = Btn(
                "回顾",
                "chart-no-axes-column",
                () =>
                {
                    if (lastReview != null)
                        ReviewDialog(lastReview);
                },
                "tint",
                13
            )
            .Hint("回顾上一次跟随，放慢练习有停顿的小节")
            .VisibleIf(lastReview != null);
        var settings = IBtn("sliders-horizontal", "指板显示设置", BoardDialog, 16, 30);
        foldBoard = IBtn("chevron-down", "收起或展开指板  G", ToggleBoard, 16, 30);
        expandStage = IBtn("expand", "放大演奏区  D", ToggleStage, 16, 30);
        boardModes = new Segments(["一体", "下落", "指板", "双栏"], Prefs.BoardView, 12);
        boardModes.VerticalAlignment = VerticalAlignment.Center;
        boardModes.Changed += ChangeBoardMode;
        boardModes.Hint("切换一体指板、下落音轨、静态指板与双栏  R");
        var group = Cols(0, 0, 0, -1, 0);
        group.Put(
            H(new Controls.Icon("layers", 17, "Body").Space(r: 8), Txt("节奏指板", 14, "Text", true)).Space(r: 12)
        );
        group.Put(boardModes, 1);
        group.Put(tuning.Space(13), 2);
        levelBar = Box(null, "Good", 2).Sized(1, 4).Left();
        deviceStatus = H(Box(levelBar, "Border", 2).Sized(36, 4)).VisibleIf(false);
        var tracking = Cols(0, -1);
        tracking.Put(deviceStatus.Space(12));
        tracking.Put(positionText.Space(10, 0, 8), 1);
        group.Put(tracking, 3);
        group.Put(
            H(
                reviewButton.Space(r: 4),
                coach,
                Line(true).Space(6, 0, 6),
                settings,
                expandStage.Space(1),
                foldBoard.Space(1)
            ),
            4
        );
        boardBox.Put(group);
        instrument = boardBox.Put(Cols(-1, 12, -1), 0, 1);
        waterfall = instrument.Put(new FallingNotes(), 0);
        waterfall.Pick += (bar, step) => Jump(bar, step, true);
        System.Windows.Automation.AutomationProperties.SetName(
            waterfall,
            "下落音轨 · 每条轨道代表一根弦，数字代表品位"
        );
        rightPane = instrument.Put(Rows(0, -1), 2);
        board = rightPane.Put(new Fretboard(), 0, 1);
        System.Windows.Automation.AutomationProperties.SetName(board, "实时吉他指板");
        guide = rightPane.Put(new GuidedFretboard(), 0, 1);
        System.Windows.Automation.AutomationProperties.SetName(
            guide,
            "一体指板 · 实心为当前音，圆环提示下一音，点按预告可定位"
        );
        guide.Seek += (bar, step) => Jump(bar, step, true);
        guide.Pick += Preview;
        board.Pick += Preview;

        void Preview(Tone tone)
        {
            if (micMode)
                return;
            Pause();
            previewTone = tone;
            previewUntil = Environment.TickCount64 + 1400;
            UpdateMotion(Engine!.State, displayedPass);
            board.Expression(null, 0);
            ShowTones([tone]);
            Hear([tone]);
        }
    }

    internal void ChangeBoardMode(int mode)
    {
        Prefs.BoardView = mode;
        Prefs.ShowBoard = true;
        boardModes?.Select(mode);
        ResizePractice();
        RefreshPractice(true);
    }

    internal void ToggleStage()
    {
        if (Page != View.Practice || Song == null)
            return;
        stageExpanded = !stageExpanded;
        if (stageExpanded)
            Prefs.ShowBoard = true;
        Responsive(true);
        RefreshPractice(true);
    }

    bool rendering;
    TimeSpan lastFrame;
    internal TimeSpan? LastPresentation => rendering ? lastFrame : null;

    // Subscribe only while the moving cues are actually in use. This event
    // is static, so always detach when paused, minimized or closed.
    void UpdateRendering()
    {
        bool wants =
            !Testing
            && !shuttingDown
            && WindowState != WindowState.Minimized
            && Page == View.Practice
            && (waterfall?.Visibility == Visibility.Visible || guide?.Visibility == Visibility.Visible)
            && Engine?.State.Running == true;
        if (!wants)
        {
            StopRendering();
            return;
        }
        if (rendering)
            return;
        lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += RenderMotion;
        rendering = true;
    }

    void StopRendering()
    {
        if (!rendering)
            return;
        CompositionTarget.Rendering -= RenderMotion;
        rendering = false;
    }

    void RenderMotion(object? sender, EventArgs arg)
    {
        var when = ((RenderingEventArgs)arg).RenderingTime;
        if ((when - lastFrame).TotalMilliseconds < 14)
            return;
        lastFrame = when;
        var presented = Engine == null ? default : sound.Presented(Engine.State);
        if (!presented.Running)
        {
            StopRendering();
            return;
        }
        UpdateMotion(presented, presented.BarPass);
    }

    void UpdateMotion(PlayState state, int pass)
    {
        if (WindowState == WindowState.Minimized || !Prefs.ShowBoard || Song == null)
            return;
        double lead = liveSession == null ? state.LeadSteps : -liveFraction;
        if (guide?.Visibility == Visibility.Visible)
            guide.Update(
                Song,
                Options,
                state.Step,
                pass,
                lead,
                Prefs.LeftHanded,
                Prefs.LookAhead,
                Prefs.PreviewNext,
                Prefs.BoardLabels,
                Prefs.BoardEffect,
                previewTone,
                Prefs.SmartFretboard,
                liveSession == null ? null : liveTime,
                state.Running,
                scoreView?.Performance
            );
        if (waterfall?.Visibility != Visibility.Visible)
            return;
        waterfall.Update(
            Song,
            Options,
            state.Step,
            pass,
            lead,
            Prefs.LeftHanded,
            Prefs.LookAhead,
            stageExpanded && Prefs.BoardView == 1,
            scoreView?.Performance
        );
    }

    void ToggleBoard()
    {
        if (micMode)
            endMic?.Invoke();
        if (stageExpanded)
            ToggleStage();
        Prefs.ShowBoard = !Prefs.ShowBoard;
        ResizePractice();
        RefreshPractice(true);
    }

    void BuildTransport()
    {
        transport = Rows(28, -1);
        practice!.Put(transport, 0, 5);
        timeText = Txt("00:00", 12, "Muted");
        durationText = Txt(Guitar.Clock(Song!.Seconds), 12, "Muted");
        var line = Cols(0, -1, 0);
        line.Put(timeText.Space(r: 12));
        timeline = line.Put(
            new Slider
            {
                Minimum = 0,
                Maximum = Song.TotalSteps,
                SmallChange = 1,
                LargeChange = Song.BarSize,
            }.Hint("播放进度"),
            1
        );
        timeline.ValueChanged += (_, _) =>
        {
            if (updatingUI)
                return;
            var at = Math.Min(Song.TotalSteps - 1, (int)Math.Round(timeline.Value));
            Jump(at / Song.BarSize, at % Song.BarSize, false);
        };
        line.Put(durationText.Space(12), 2);
        transport.Put(line);
        var buttons = Cols(-1, 0, -1);
        transport.Put(buttons, 0, 1);
        speedText = Txt("", 14, null, true);
        var speed = ActionButton(
                H(
                    new Controls.Icon("gauge", 18).Space(r: 8),
                    speedText,
                    new Controls.Icon("chevron-up", 14).Space(6)
                ),
                SpeedDialog
            )
            .Hint("播放速度、预备拍与节拍器");
        speed.Padding = new Thickness(3, 0, 8, 0);
        loopText = Txt("", 13, null);
        loopButton = ActionButton(H(new Controls.Icon("repeat", 17).Space(r: 7), loopText), LoopDialog)
            .Hint("小节循环与逐节练习  L");
        repeatText = Txt("", 12, "Muted");
        buttons.Put(H(speed, Line(true).Space(6, 0, 6), loopButton, repeatText.Space(5)));
        var prev = IBtn("prev-fill", "上一小节  ←", () => MoveBar(-1), 22, 39);
        var next = IBtn("next-fill", "下一小节  →", () => MoveBar(1), 22, 39);
        playButton = IBtn("play-fill", "播放或暂停  空格", TogglePlay, 24, 48)
            .Bg("Text")
            .Fg("Paper")
            .Space(17, 0, 17);
        playButton.Style = (Style)Application.Current.FindResource("Round");
        buttons.Put(H(prev, playButton, next), 1);
        clickButton = IBtn("metronome", "节拍器  M", ToggleClick, 20, 34);
        volumeButton = IBtn("volume-2", "静音或取消静音", ToggleMute, 18, 29);
        volume = new Slider
        {
            Minimum = 0,
            Maximum = 1,
            Value = Prefs.Volume,
            Width = 88,
            SmallChange = .02,
            LargeChange = .1,
        };
        volume.Fg("Body").Hint("音量");
        volume.ValueChanged += (_, _) =>
        {
            Prefs.Volume = volume.Value;
            if (Engine != null)
                Engine.Volume = Prefs.Volume;
            volumeButton.WithIcon(
                Prefs.Volume <= .001 ? "volume-x"
                : Prefs.Volume < .45 ? "volume-1"
                : "volume-2"
            );
        };
        volumeButton.WithIcon(
            Prefs.Volume <= .001 ? "volume-x"
            : Prefs.Volume < .45 ? "volume-1"
            : "volume-2"
        );
        buttons.Put(H(clickButton, Line(true).Space(14, 0, 12), volumeButton, volume.Space(6)).Right(), 2);
    }

    void ResizePractice()
    {
        if (
            practice == null
            || Song == null
            || hero == null
            || boardBox == null
            || instrument == null
            || scoreView == null
        )
            return;
        double room = LayoutWidth - frame.ColumnDefinitions[0].Width.Value;
        bool shortScreen = LayoutHeight < 760,
            small = room < 930;
        double side =
            small ? 22
            : room < 1200 ? 34
            : Math.Min(76, room * .046);
        double bottom =
            LayoutHeight < 655 ? 75
            : shortScreen ? 83
            : 98;
        double h =
            focusMode || stageExpanded ? 0
            : shortScreen ? 68
            : 84;
        double stripHeight = shortScreen ? 38 : 46;
        double controlHeight = shortScreen ? 43 : 51;
        double space = Math.Max(320, LayoutHeight - 48 - h - stripHeight - bottom - (shortScreen ? 2 : 8));
        double boardHeight = Math.Clamp(space * .48, 162, 338);
        if (space >= 573 && !focusMode && Prefs.Notation == 0)
            boardHeight = Math.Min(boardHeight, space - 345);
        if (focusMode)
            boardHeight = Math.Max(boardHeight, space * .53);
        if (!Prefs.ShowBoard)
            boardHeight = controlHeight;
        if (stageExpanded)
            boardHeight = Math.Max(160, LayoutHeight - 48 - bottom - 1);
        practice.RowDefinitions[1].Height = stageExpanded
            ? new GridLength(0)
            : new GridLength(1, GridUnitType.Star);
        practice.RowDefinitions[0].Height = new GridLength(h);
        practice.RowDefinitions[2].Height = new GridLength(stageExpanded ? 0 : stripHeight);
        practice.RowDefinitions[4].Height = stageExpanded
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(boardHeight);
        practice.RowDefinitions[5].Height = new GridLength(bottom);
        scoreView.VisibleIf(!stageExpanded || Prefs.BoardView != 1);
        controlStrip!.VisibleIf(!stageExpanded);
        hero.VisibleIf(!focusMode && !stageExpanded).Space(side, 0, side, shortScreen ? 0 : 5);
        if (hero.Children[1] is StackPanel { Children.Count: > 0 } col && col.Children[0] is Grid title)
            ((TextBlock)title.Children[0]).MaxWidth = Math.Max(130, room - 2 * side - 480);
        subTitle!.Text = $"{Song.Category}   ·   {Song.Bpm} BPM   ·   {Song.Meter} 拍   ·   {Song.Bars.Count} 小节";
        if (Song.Pulse != 4)
            subTitle.ToolTip = $"每分钟 {Song.Bpm} 个四分音符，原速节拍器每分钟 {Song.ClickBpm:0.#} 拍";
        scoreView.Space(side - 3, shortScreen ? 1 : 7, side - 3);
        controlStrip!.Space(side, 0, side, shortScreen ? 0 : 3);
        boardBox.Space(side, 0, side);
        pageHeading.Text = stageExpanded ? Song.Title + "  ·  演奏视图" : "练习室";
        boardBox.RowDefinitions[0].Height = new GridLength(controlHeight);
        bool falling = Prefs.BoardView is 1 or 3,
            neck = Prefs.BoardView != 1;
        instrument.VisibleIf(Prefs.ShowBoard);
        instrument.ColumnDefinitions[0].Width = falling ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        instrument.ColumnDefinitions[1].Width = new GridLength(neck && falling ? 12 : 0);
        instrument.ColumnDefinitions[2].Width = neck ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        // Use the existing score and its layout cache. In the expanded duet
        // view the upcoming measures sit directly above the playable neck.
        var pane = rightPane!;
        if (stageExpanded && scoreView.Parent == practice)
        {
            practice.Children.Remove(scoreView);
            pane.Put(scoreView, 0, 0);
        }
        else if (!stageExpanded && scoreView.Parent == pane)
        {
            pane.Children.Remove(scoreView);
            practice.Put(scoreView, 0, 1);
        }
        if (stageExpanded)
        {
            scoreView.Space(0, 0, 0, 9);
            double height = LayoutHeight - 48 - bottom - controlHeight - 1;
            double neckHeight =
                Prefs.BoardView == 0 ? Math.Clamp(height * .54, 145, 355) : Math.Clamp(height * .42, 136, 245);
            pane.RowDefinitions[0].Height = new GridLength(Math.Max(100, height - neckHeight));
        }
        else
            pane.RowDefinitions[0].Height = new GridLength(0);
        pane.VisibleIf(neck);
        board!.VisibleIf(Prefs.ShowBoard && Prefs.BoardView is 2 or 3);
        guide!.VisibleIf(Prefs.ShowBoard && Prefs.BoardView == 0);
        waterfall!.VisibleIf(Prefs.ShowBoard && falling);
        expandStage!
            .WithIcon(stageExpanded ? "shrink" : "expand")
            .Hint(stageExpanded ? "还原演奏区  D" : "放大演奏区  D");
        UpdateRendering();
        tuning!.VisibleIf(!small || Song.Capo > 0);
        foldBoard!.WithIcon(Prefs.ShowBoard ? "chevron-down" : "chevron-up");
        transport!.Space(side, shortScreen ? 1 : 7, side, shortScreen ? 3 : 8);
        focusButton!.WithIcon(focusMode ? "minimize-2" : "maximize-2");
        repeatText!.VisibleIf(!small);
        volume!.Width = small ? 66 : 88;
        playButton!.Width = playButton.Height = shortScreen ? 41 : 48;
    }
}
