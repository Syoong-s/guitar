namespace FretStudio;

internal sealed partial class MainWindow
{
    internal void ReviewDialog(SessionReview summary)
    {
        if (Song == null || Engine == null || micMode)
            return;
        double speed = summary.PracticeSpeed(Song.Bpm);
        var metrics = Cols(-1, -1, -1);
        void Metric(int index, string title, string value)
        {
            metrics.Put(V(Txt(title, 12, "Muted"), Txt(value, 20, "Text", true).Space(t: 4)), index);
        }
        Metric(0, "覆盖小节数", summary.Measures.ToString());
        Metric(1, "定位起音数", summary.Matched.ToString());
        Metric(2, "估算速度", $"{summary.Tempo:0} BPM");
        bool smooth = summary.Pauses.Length == 0;
        var body = V(
            Box(metrics, "Input", 12, 16),
            Between(
                    Txt(smooth ? "回到刚练过的小节" : "停顿较长的小节", 14, "Text", true),
                    Badge($"慢练 {speed * 100:0}%", "AccentText", "Pale")
                )
                .Space(t: 19, b: 7)
        );
        void Practice(int bar)
        {
            CloseModal();
            SetSpeed(speed);
            SetLoop(bar, bar);
            Notify($"第 {bar + 1} 小节  ·  {speed * 100:0}% 循环，按空格开始");
        }
        void Section(int bar, string note)
        {
            var item = Between(
                V(Txt($"第 {bar + 1} 小节", 14, "Text", true), Txt(note, 12, "Muted").Space(t: 3)),
                Btn("慢练本节", "repeat", () => Practice(bar), "outline", 13)
            );
            body.Children.Add(item.Space(t: 6, b: 8));
        }
        if (smooth)
            Section(summary.LastBar, "本次没有明显的额外停顿");
        else
            foreach (var item in summary.Pauses)
                Section(item.Bar, $"{item.Count} 次  ·  最长额外停顿 {item.Longest:0.0} 秒");
        body.Children.Add(Line().Space(t: 9, b: 10));
        body.Children.Add(
            Para("已按演奏速度扣除谱面时值。漏听也可能计为停顿。点「慢练本节」设置循环，再按空格播放。", 12)
        );
        Modal("本次跟随回顾", body, 470, Buttons(Btn("完成", null, CloseDialog, "primary")));
    }
}
