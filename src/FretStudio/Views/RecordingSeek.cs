using System.Globalization;
using System.Windows.Automation;

namespace FretStudio;

internal sealed partial class MainWindow
{
    // The recording clock includes any intro before the first transcribed
    // attack. Keep the selected cue stable while the playhead advances.
    internal static string RecordingClock(double seconds)
    {
        int tenth = (int)Math.Round(seconds * 10);
        return $"{tenth / 600:00}:{tenth / 10 % 60:00}.{tenth % 10}";
    }

    internal static bool ParseClock(string text, out double seconds)
    {
        seconds = 0;
        string[] parts = text.Trim().Replace('：', ':').Replace(',', '.').Split(':');
        int minutes = 0;
        if (
            parts.Length > 2
            || parts.Length == 2
                && !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out minutes)
        )
            return false;
        if (
            !double.TryParse(
                parts[^1],
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out double tail
            )
            || !double.IsFinite(tail)
            || parts.Length == 2 && tail >= 60
        )
            return false;
        seconds = minutes * 60.0 + tail;
        return seconds <= Transcriber.MaxSeconds;
    }

    Grid RecordingSeek(AnalysisResult result, Func<Score> current, PreviewPlayer player)
    {
        double first = result.Origin;
        var line = Cols(0, -1);
        var input = Field(RecordingClock(first), 9);
        input.Name = "RecordingTime";
        input.MinHeight = input.Height = 26;
        input.Width = 70;
        input.FontSize = 12;
        input.Padding = new Thickness(3, 0, 3, 0);
        input.TextAlignment = TextAlignment.Center;
        input.ToolTip = "原曲时间。输入分:秒或秒数，按回车跳转到最近的谱面位置。";
        AutomationProperties.SetName(input, "跳到原曲时间");
        line.Put(input);
        var slider = line.Put(
            new Slider
            {
                Name = "RecordingSeek",
                Minimum = first,
                SmallChange = .25,
                LargeChange = 10,
                ToolTip = "拖动选择试听起点。左右键微调，Page Up 和 Page Down 跳转 10 秒。",
            }.Space(9, 0, 9),
            1
        );
        AutomationProperties.SetName(slider, "原曲试听进度");
        bool updating = false,
            dirty = false;
        double shown = first;
        player.PositionChanged = seconds =>
        {
            updating = true;
            var song = current();
            slider.Maximum = Math.Max(first, Math.Min(result.Duration, first + song.TimeAt(song.TotalSteps - 1)));
            shown = Math.Clamp(first + seconds, first, slider.Maximum);
            slider.Value = shown;
            if (!dirty && !input.IsKeyboardFocused)
            {
                string label = RecordingClock(shown);
                if (input.Text != label)
                    input.Text = label;
            }
            updating = false;
        };
        slider.ValueChanged += (_, _) =>
        {
            if (!updating)
                player.SetCue(StepForRecordingTime(result, current(), slider.Value));
        };
        input.GotKeyboardFocus += (_, _) => input.SelectAll();
        input.TextChanged += (_, _) => dirty |= !updating;
        void Commit()
        {
            if (dirty)
            {
                if (ParseClock(input.Text, out double seconds))
                    player.SetCue(StepForRecordingTime(result, current(), seconds));
                else
                    Notify("请输入分:秒或秒数，例如 05:06 或 306。");
            }
            input.Text = RecordingClock(shown);
            dirty = false;
        }
        input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            Commit();
            slider.Focus();
        };
        input.LostKeyboardFocus += (_, _) => Commit();
        return line;
    }
}
