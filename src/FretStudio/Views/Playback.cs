using System.Diagnostics;
using System.Windows.Controls.Primitives;

namespace FretStudio;

internal sealed partial class MainWindow
{
    int followPass = 1;
    int displayedPass;

    internal void RefreshPractice(bool force = false)
    {
        if (Page != View.Practice || Engine == null || Song == null || scoreView == null || Item == null)
            return;
        var state = Engine.State;
        if (!force && state.Running && WindowState == WindowState.Minimized)
            return;
        if (!force)
            state = sound.Presented(state);
        int pass = micMode ? followPass : state.BarPass;
        if (state.Speed != Options.Speed)
        {
            Options = Options with { Speed = state.Speed };
            Item.Speed = state.Speed;
        }
        UpdateMotion(state, pass);
        int step = Math.Clamp((int)state.Step, 0, Song.TotalSteps - 1);
        int bar = step / Song.BarSize,
            local = step % Song.BarSize;
        updatingUI = true;
        try
        {
            timeline!.Value = state.Step;
        }
        finally
        {
            updatingUI = false;
        }
        double elapsed = Song.TimeAt(state.Step);
        timeText!.Text = Guitar.Clock(elapsed);
        var performance = scoreView.Performance;
        double cursor = state.Step + (liveSession == null ? 0 : liveFraction);
        bool gripChanged = performance?.UpdateGrip(Options, cursor, pass) == true;
        if (board?.Visibility == Visibility.Visible && previewTone == null)
            board.Expression(performance, cursor);
        if (
            activeStep == local
            && activeBar == bar
            && displayedPass == pass
            && !force
            && state.CountDown == 0
            && playButton!.Content is Controls.Icon
        )
        {
            // A strum or a release can occur between written grid steps.
            if (gripChanged)
                ShowTones(performance!.Grip, performance.Single, performance.Bends);
            return;
        }
        displayedPass = pass;
        activeStep = local;
        activeBar = bar;
        var b = Song.Bars[bar];
        Item.ResumeBar = state.Finished ? 0 : bar;
        scoreView.Move(bar, local, Prefs.AutoPage && state.Running);
        if (performance != null)
            ShowTones(performance.Grip, performance.Single, performance.Bends);
        else
        {
            var hit = b.At(local);
            ShowTones(hit?.Notes ?? [], hit);
        }
        measureText!.Text = $"第 {bar + 1} / {Song.Bars.Count} 小节";
        bool mark = Item.Marks.Contains(bar);
        markButton!.WithIcon("bookmark", mark).Fg(mark ? "Accent" : "Muted");
        hintText!.Text = b.Note.Length == 0 ? "小节笔记" : "练习提示";
        var play = playButton!;
        if (state.CountDown > 0)
            play.Content = Txt(state.CountDown.ToString(), 19, null, true);
        else
        {
            if (play.Content is not Controls.Icon)
                play.Content = new Controls.Icon("play-fill", 24);
            play.WithIcon(
                micMode ? "square"
                : state.Running ? "pause-fill"
                : "play-fill"
            );
        }
        speedText!.Text = state.Speed.ToString("0.0#") + "×";
        bool loop = Options.Loop;
        loopText!.Text =
            Options.PlaysPerBar > 1 ? $"逐节 {pass}/{Options.PlaysPerBar} 遍"
            : loop
                ? Options.LoopFrom == Options.LoopTo ? $"循环第 {Options.LoopFrom + 1} 节"
                    : $"循环 {Options.LoopFrom + 1}–{Options.LoopTo + 1}"
            : "小节循环";
        if (loop)
            loopButton!.Fg("AccentText").Bg("Pale");
        else
        {
            loopButton!.Fg("Body");
            loopButton!.Background = Brushes.Transparent;
        }
        repeatText!.Text = loop && state.Repeats > 0 ? $"×{state.Repeats + 1}" : "";
        clickButton!.Fg(Options.Click ? "AccentText" : "Body");
        if (Options.Click)
            clickButton!.Bg("Pale");
        else
            clickButton!.Background = Brushes.Transparent;
        PageInfo();
    }

    void ShowTones(Tone[] tones, Hit? hit = null, PreBends bends = default)
    {
        if (board == null || Song == null)
            return;
        if (board.Visibility == Visibility.Visible)
        {
            bool inScore = previewTone == null && activeBar >= 0 && activeBar < Song.Bars.Count;
            var fingers =
                Prefs.BoardLabels == 3
                    ? PracticeGuide.Fingers(tones, inScore ? Song.Bars[activeBar] : null)
                    : Array.Empty<int>();
            var next =
                Prefs.PreviewNext && inScore
                    ? PracticeGuide.Next(
                        Song,
                        activeBar,
                        activeStep,
                        Options.LoopFrom,
                        Options.LoopTo,
                        displayedPass < Options.PlaysPerBar
                    )
                    : [];
            board.Set(tones, Song.Capo, Prefs.BoardLabels, Prefs.LeftHanded, next, fingers, bends);
        }
        if (micMode)
            return;
        var expression = previewTone == null ? scoreView?.Performance : null;
        string Single(Tone tone)
        {
            int pitch = tone.Pitch(Song.Capo);
            int attack = hit?.AttackPitch(tone, Song.Capo) ?? pitch;
            string motion =
                expression?.Guide(tone.String) is { } action ? " · " + action.Instruction
                : attack > pitch ? $" · 预推 {attack - pitch} 个半音"
                : hit?.SlideOn(tone.String) is { } guide
                    ? $" → {PlayedTone.Destination(guide.Slide!, tone.Fret)} 品"
                : "";
            return $"{Guitar.Name(attack)}    {tone}{motion}";
        }
        string ChordPosition(Tone tone)
        {
            string fret = tone.Fret == 0 ? "空弦" : tone.Fret + " 品";
            string push =
                expression?.Guide(tone.String) is { } action ? " " + action.Mark
                : bends[tone.String] > 0 ? $" 预推 {bends[tone.String]} 半音"
                : "";
            return $"{tone.String} 弦 {fret}{push}";
        }
        positionText!.Text = tones.Length switch
        {
            0 => "休止",
            1 => Single(tones[0]),
            _ => string.Join(
                "  ·  ",
                tones.OrderByDescending(t => bends[t.String] * 7 + t.String).Select(ChordPosition)
            ),
        };
    }

    void RefreshStar()
    {
        bool favorite = Item!.Starred;
        starButton!.WithIcon("heart", favorite).Fg(favorite ? "Accent" : "Muted");
        starButton!.Hint(favorite ? "取消收藏" : "收藏曲谱");
    }

    void ToggleStar()
    {
        Item!.Starred = !Item.Starred;
        RefreshStar();
        Store.Flush();
    }

    void ToggleMark()
    {
        if (!Item!.Marks.Remove(activeBar))
        {
            Item.Marks.Add(activeBar);
            Notify("已标记，点页码可快速跳回");
        }
        else
            Notify("已取消小节标记");
        Store.Flush();
        scoreView!.InvalidateVisual();
        RefreshPractice(true);
    }

    void PageInfo()
    {
        if (pageText == null || scoreView == null || Song == null)
            return;
        pageText.Text = $"{scoreView.Page + 1}  /  {scoreView.Pages}";
        pagePrev!.IsEnabled = scoreView.Page > 0;
        pageNext!.IsEnabled = scoreView.Page + 1 < scoreView.Pages;
    }

    internal void TurnPage(int direction)
    {
        if (scoreView == null || Song == null)
            return;
        int to = scoreView.Page + direction;
        if (to < 0 || to >= scoreView.Pages)
            return;
        if (Engine!.State.Running && !Prefs.AutoPage)
        {
            scoreView.Go(to);
            return;
        }
        Jump(to * scoreView.PageStride);
    }

    internal void Jump(int index, int local = 0, bool preview = false, bool followTarget = false)
    {
        if (micMode && !followTarget && liveSession == null)
            endMic?.Invoke();
        if (Song == null || Engine == null || scoreView == null)
            return;
        int target = Math.Clamp(index, 0, Song.Bars.Count - 1);
        local = Math.Clamp(local, 0, Song.BarSize - 1);
        if (Options.Loop && (target < Options.LoopFrom || target > Options.LoopTo))
            SetLoop(-1, -1);
        if (liveSession != null && !followTarget)
        {
            liveSession.Locate(target * Song.BarSize + local);
            RefreshLive();
            return;
        }
        Engine.Seek(target * Song.BarSize + local);
        scoreView.Move(target, local, true);
        previewTone = null;
        RefreshPractice(true);
        if (preview && !Engine.State.Running && !micMode && Song.Bars[target].At(local) is Hit h)
        {
            Engine.AuditionHit(target, h);
            StartAudition();
        }
    }

    void MoveBar(int by)
    {
        if (micMode && liveSession == null)
            endMic?.Invoke();
        int shift = activeBar + by;
        if (Options.Loop && Options.LoopFrom == Options.LoopTo && shift >= 0 && shift < Song!.Bars.Count)
            SetLoop(shift, shift, Options.Increase, Options.PlaysPerBar);
        else
            Jump(shift);
    }

    internal void SetLoop(int a, int b, int increase = 0, int playsPerBar = 1)
    {
        if (Song == null || Engine == null)
            return;
        if (micMode)
            endMic?.Invoke();
        Options = (Options with { LoopFrom = a, LoopTo = b, Increase = increase, PlaysPerBar = playsPerBar }).For(
            Song
        );
        Engine.Configure(Options);
        accountedRepeats = Engine.State.Repeats;
        scoreView?.Loop(Options.LoopFrom, Options.LoopTo);
        if (Options.Loop)
            Jump(Options.LoopFrom);
        RefreshPractice(true);
    }

    internal void SetSpeed(double speed)
    {
        if (Engine == null || Song == null || Item == null)
            return;
        Options = Options with { Speed = Math.Clamp(Math.Round(speed, 2), .25, 2) };
        Item.Speed = Options.Speed;
        Engine.Configure(Options);
        RefreshPractice(true);
    }

    void ToggleClick()
    {
        Prefs.Click = !Prefs.Click;
        Options = Options with { Click = Prefs.Click };
        Engine?.Configure(Options);
        RefreshPractice(true);
        Notify(Prefs.Click ? "节拍器已开启" : "节拍器已关闭");
    }

    void ToggleMute()
    {
        if (Prefs.Volume > .001)
        {
            previousLevel = Prefs.Volume;
            volume!.Value = 0;
        }
        else
            volume!.Value = previousLevel;
    }

    void Hear(Tone[] tones)
    {
        if (Engine == null)
            return;
        Engine.Audition(tones);
        StartAudition();
    }

    void StartAudition()
    {
        if (Engine == null)
            return;
        if (!Testing)
            sound.Start(Engine);
        clock.Start();
    }

    internal void TogglePlay()
    {
        if (Engine == null || ModalOpen || Page != View.Practice)
            return;
        if (micMode)
        {
            endMic?.Invoke();
            return;
        }
        if (Engine.State.Running)
        {
            Pause();
            return;
        }
        if (Song!.Count == 0)
        {
            Notify("这份曲谱还没有音符，点「编辑」添加");
            return;
        }
        previewTone = null;
        DismissNotice();
        Engine.Play();
        if (!Testing)
            sound.Start(Engine);
        practiceTime.Restart();
        accountedRepeats = Engine.State.Repeats;
        scoreView!.Go(Math.Min(Song.Bars.Count - 1, (int)Engine.State.Step / Song.BarSize) / scoreView.Capacity);
        RefreshPractice(true);
        clock.Start();
        UpdateRendering();
    }

    internal void Pause()
    {
        if (micMode)
            endMic?.Invoke();
        if (Engine == null)
            return;
        bool played = practiceTime.IsRunning;
        Account();
        practiceTime.Reset();
        Engine.Pause();
        UpdateRendering();
        sound.Dispose();
        if (auxTick == null)
            clock.Stop();
        previewTone = null;
        RefreshPractice(true);
        if (played && !shuttingDown)
            Store.Flush();
    }

    void Account()
    {
        if (Song == null || !practiceTime.IsRunning || Engine == null)
            return;
        double seconds = practiceTime.Elapsed.TotalSeconds;
        practiceTime.Restart();
        var s = Engine.State;
        if (s.CountDown > 0)
            return;
        int loops = Math.Max(0, s.Repeats - accountedRepeats);
        accountedRepeats = s.Repeats;
        Store.Data.Account(Song, seconds, loops);
        sinceFlush += seconds;
        if (sinceFlush > 15)
        {
            sinceFlush = 0;
            Store.Flush();
        }
        UpdateGoal();
    }

    void OnClock()
    {
        if (shuttingDown)
            return;
        if (liveSession != null)
        {
            RefreshLive();
            return;
        }
        if (auxTick != null)
        {
            auxTick();
            return;
        }
        if (Engine == null)
        {
            clock.Stop();
            return;
        }
        if (sound.Error != null && sound.IsOpen)
        {
            Pause();
            Error(new IOException("音频输出中断。请重新连接播放设备。"));
            return;
        }
        var state = Engine.State;
        if (state.Finished && practiceTime.IsRunning)
            state = sound.Presented(state);
        if (state.Running || practiceTime.IsRunning && !micMode)
        {
            if (practiceTime.Elapsed.TotalSeconds >= 1 || !state.Running)
                Account();
            RefreshPractice(!state.Running);
            if (!state.Running)
            {
                practiceTime.Reset();
                UpdateRendering();
                Store.Flush();
                if (state.Finished)
                    Notify("本曲练习完毕");
            }
        }
        if (micMode && practiceTime.Elapsed.TotalSeconds >= 1)
            Account();
        if (previewTone != null && Environment.TickCount64 >= previewUntil)
        {
            previewTone = null;
            RefreshPractice(true);
        }
        if (!micMode && !state.Audible && previewTone == null)
        {
            sound.Dispose();
            clock.Stop();
        }
    }

    void HandleKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (ModalOpen)
        {
            if (key == Key.Escape)
            {
                e.Handled = true;
                CancelModal();
            }
            else if (editKey?.Invoke(key, ctrl) == true)
                e.Handled = true;
            return;
        }
        if (Store == null || Keyboard.FocusedElement is TextBox && !ctrl)
            return;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0)
            return;
        if (ctrl)
        {
            switch (key)
            {
                case Key.O:
                    ImportDialog();
                    break;
                case Key.N:
                    NewDialog();
                    break;
                case Key.L:
                    Navigate(View.Library);
                    break;
                case Key.B:
                    ToggleRail();
                    break;
                case Key.OemComma:
                    SettingsDialog();
                    break;
                case Key.Add:
                case Key.OemPlus:
                    if (Page == View.Practice)
                        Zoom(10);
                    break;
                case Key.Subtract:
                case Key.OemMinus:
                    if (Page == View.Practice)
                        Zoom(-10);
                    break;
                case Key.D0:
                    if (Page == View.Practice)
                        Zoom(0);
                    break;
                default:
                    return;
            }
        }
        else if (key is Key.OemQuestion or Key.F1)
            ShortcutsDialog();
        else if (key == Key.Escape && Page != View.Practice)
            Navigate(View.Practice);
        else if (Page == View.Practice && Song != null)
        {
            switch (key)
            {
                case Key.Space:
                    if (!e.IsRepeat)
                        TogglePlay();
                    break;
                case Key.Left:
                    MoveBar(-1);
                    break;
                case Key.Right:
                    MoveBar(1);
                    break;
                case Key.PageDown:
                    TurnPage(1);
                    break;
                case Key.PageUp:
                    TurnPage(-1);
                    break;
                case Key.Home:
                    Jump(0);
                    break;
                case Key.End:
                    Jump(Song.Bars.Count - 1);
                    break;
                case Key.T:
                    if (!e.IsRepeat)
                        StartFollow();
                    break;
                case Key.R:
                    if (!e.IsRepeat)
                        ChangeBoardMode((Prefs.BoardView + 1) % 4);
                    break;
                case Key.D:
                    if (!e.IsRepeat)
                        ToggleStage();
                    break;
                case Key.F:
                    FocusPractice();
                    break;
                case Key.L:
                    if (Options.Loop)
                        SetLoop(-1, -1);
                    else
                        SetLoop(activeBar, activeBar);
                    break;
                case Key.M:
                    ToggleClick();
                    break;
                case Key.B:
                    ToggleMark();
                    break;
                case Key.G:
                    ToggleBoard();
                    break;
                case Key.E:
                    EditBar(activeBar, activeStep);
                    break;
                case Key.N:
                    LessonDialog();
                    break;
                case Key.Up:
                    SetSpeed(Options.Speed + .05);
                    break;
                case Key.Down:
                    SetSpeed(Options.Speed - .05);
                    break;
                case Key.Escape:
                    if (micMode)
                        endMic?.Invoke();
                    else if (stageExpanded)
                        ToggleStage();
                    else if (focusMode)
                        FocusPractice();
                    else
                        Pause();
                    break;
                default:
                    return;
            }
        }
        else
            return;
        e.Handled = true;
    }
}
