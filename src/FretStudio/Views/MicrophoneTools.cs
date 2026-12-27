using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace FretStudio;

internal sealed partial class MainWindow
{
    internal void TunerDialog()
    {
        var microphone = new Microphone();
        var reference = new Player(new Score { Bars = [new()] }) { Volume = Prefs.Volume };
        bool started = false;
        TextBlock note = Txt("–", 45, "Text", true);
        TextBlock hz = Txt("等待输入", 13, "Muted");
        TextBlock hint = Txt("轻拨一根空弦，等待音高稳定", 13, "Muted");
        foreach (var label in new[] { note, hz, hint })
            label.HorizontalAlignment = HorizontalAlignment.Center;
        var meter = new Grid { Height = 36 };
        var axis = new UniformGrid { Rows = 1, Columns = 21 };
        for (int i = 0; i <= 20; i++)
            axis.Children.Add(
                Box(null, i is >= 9 and <= 11 ? "Good" : "Switch", 1)
                    .Sized(i == 10 ? 3 : 1.5, i % 5 == 0 ? 19 : 10)
                    .Center()
            );
        meter.Children.Add(axis);
        var needle = Box(null, "Accent", 2).Sized(4, 31).Center();
        needle.VisibleIf(false);
        meter.Children.Add(needle);
        var strings = new UniformGrid { Rows = 1, Columns = 6 };
        Button[] keys = new Button[6];
        var toggle = Btn("开启麦克风", "mic", null, "primary");
        void SetReference(int n)
        {
            for (int i = 0; i < 6; i++)
            {
                bool now = i == n;
                keys[i].Bg(now ? "Pale" : "Soft").Fg(now ? "AccentText" : "Body");
            }
        }
        void Show(PitchReading? reading)
        {
            if (reading is not PitchReading pitch)
            {
                note.Text = "–";
                hz.Text = started ? "正在聆听…" : "等待输入";
                hint.Fg("Muted");
                hint.Text = "轻拨一根空弦，等待音高稳定";
                needle.VisibleIf(false);
                SetReference(-1);
                return;
            }
            note.Text = pitch.Name;
            hz.Text = $"{pitch.Hertz:F1} Hz   ·   {pitch.Cents:+0;-0;0} 音分";
            hint.Text =
                Math.Abs(pitch.Cents) <= 5 ? "音高准确"
                : pitch.Cents < 0 ? "偏低，稍微拧紧琴弦"
                : "偏高，稍微放松琴弦";
            hint.Fg(Math.Abs(pitch.Cents) <= 5 ? "Good" : "AccentText");
            needle.VisibleIf(true);
            needle.Bg(Math.Abs(pitch.Cents) <= 5 ? "Good" : "Accent");
            needle.RenderTransform = new TranslateTransform(pitch.Cents / 105 * meter.ActualWidth, 0);
            SetReference(Enumerable.Range(0, 6).FirstOrDefault(i => Guitar.Open[6 - i] == pitch.Midi, -1));
        }
        void Stop()
        {
            started = false;
            endMic = null;
            microphone.Dispose();
            reference.Pause();
            sound.Dispose();
            clock.Stop();
            auxTick = null;
            AutomationProperties.SetName(toggle, "开启麦克风");
            toggle.Content = H(new Controls.Icon("mic", 16).Space(r: 7), Txt("开启麦克风", 14, null, true));
            Show(null);
        }
        for (int i = 0; i < 6; i++)
        {
            int index = i,
                str = 6 - index;
            var key = Btn(
                    Guitar.Name(Guitar.Open[str]),
                    null,
                    () =>
                    {
                        Stop();
                        SetReference(index);
                        note.Text = Guitar.Name(Guitar.Open[str]);
                        hz.Text = $"参考音  {Guitar.Hertz(Guitar.Open[str]):F1} Hz";
                        hint.Text = $"标准调弦  ·  第 {str} 弦";
                        TryAction(() =>
                        {
                            if (Testing)
                                return;
                            reference.Reference(Guitar.Open[str]);
                            sound.Start(reference);
                            auxTick = () =>
                            {
                                if (!reference.State.Audible)
                                {
                                    sound.Dispose();
                                    clock.Stop();
                                    auxTick = null;
                                }
                            };
                            clock.Start();
                        });
                    },
                    "soft",
                    15
                )
                .Space(3, 0, 3);
            key.Height = 39;
            key.Hint($"试听第 {str} 弦空弦音");
            keys[index] = key;
            strings.Children.Add(key);
        }
        toggle.Click += (_, _) =>
        {
            if (started)
            {
                Stop();
                return;
            }
            Stop();
            try
            {
                if (!Testing)
                    microphone.Start(
                        Show,
                        e =>
                        {
                            Stop();
                            Warn(Friendly(e));
                        },
                        Prefs.InputName
                    );
                started = true;
                endMic = Stop;
                Show(null);
                if (inlineError != null)
                    inlineError.VisibleIf(false);
                AutomationProperties.SetName(toggle, "关闭麦克风");
                toggle.Content = H(new Controls.Icon("mic-off", 16).Space(r: 7), Txt("关闭麦克风", 14, null, true));
            }
            catch (Exception e)
            {
                Stop();
                Warn(
                    e is IOException
                        ? Friendly(e)
                        : "无法开启麦克风。请在 Windows 的「隐私和安全性 › 麦克风」中允许桌面应用访问，也可选择其他输入设备。"
                );
            }
        };
        var scale = Cols(-1, -1, -1);
        scale.Put(Txt("−50", 11, "Muted"));
        var zero = scale.Put(Txt("0", 11, "Good"), 1);
        zero.HorizontalAlignment = HorizontalAlignment.Center;
        scale.Put(Txt("+50", 11, "Muted").Right(), 2);
        var body = V(
            Box(V(note, hz, meter.Space(t: 12), scale, hint.Space(t: 10)), "Input", 12, 14),
            Between(Txt("标准调弦", 14, "Text", true), Txt("点击琴弦试听  ·  A4 = 440 Hz", 12, "Muted"))
                .Space(t: 20, b: 10),
            strings,
            InputButton(Prefs.InputName, () =>
                    InputDialog(
                        Prefs.InputName,
                        selected =>
                        {
                            Prefs.InputName = selected;
                            TunerDialog();
                        },
                        TunerDialog
                    )
                )
                .Space(t: 14),
            Para("仅在本机测音，不保存录音。试听参考音或最小化窗口会停止收音。", 12).Space(t: 10)
        );
        Modal("调音器", body, 478, Buttons(Btn("完成", null, CloseDialog, "outline"), toggle), onClose: Stop);
    }

    void BeginSingleNote(Follow lesson)
    {
        var mic = new Microphone();
        void Position()
        {
            var goal = lesson.Target;
            followPass = goal.Pass;
            Jump(goal.Bar, goal.Step, followTarget: true);
            positionText!.Text = $"目标 {Guitar.Name(goal.Pitch)}  ·  {lesson.Passed + 1}/{lesson.Count}";
            positionText.Fg("AccentText");
        }
        void Finish()
        {
            mic.Dispose();
            micMode = false;
            endMic = null;
            ResetCoach();

            positionText!.Fg("Muted");
            Account();
            practiceTime.Reset();
            clock.Stop();
            RefreshPractice(true);
            Store.Flush();
        }
        void Feedback(PitchReading? p)
        {
            if (!micMode)
                return;
            if (lesson.Update(p))
            {
                if (lesson.Finished)
                {
                    Finish();
                    Notify($"完成 {lesson.Count} 个目标音");
                    return;
                }
                Position();
                return;
            }
            string target = Guitar.Name(lesson.Target.Pitch);
            string actual = p == null ? "" : $"  ·  听到 {p.Value.Name}";
            positionText!.Text = $"目标 {target}{actual}  ·  {lesson.Passed + 1}/{lesson.Count}";
        }
        try
        {
            if (!Testing)
                mic.Start(
                    Feedback,
                    e =>
                    {
                        Finish();
                        Error(e);
                    },
                    Prefs.InputName
                );
        }
        catch (Exception e)
        {
            mic.Dispose();
            Warn(
                e is IOException
                    ? Friendly(e)
                    : "无法打开麦克风，请确认设备已连接，并在 Windows 中允许桌面应用使用麦克风。"
            );
            return;
        }
        CloseModal();
        endMic = Finish;
        micMode = true;
        SetCoach("结束跟弹");

        practiceTime.Restart();
        clock.Start();
        Position();
    }
}
