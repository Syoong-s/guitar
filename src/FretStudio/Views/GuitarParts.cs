using Microsoft.Win32;

namespace FretStudio;

internal sealed partial class MainWindow
{
    void SaveParts(GuitarBundle pair, GuitarPart selected)
    {
        Store.StorePair(pair.Lead, pair.Rhythm);
        CloseModal();
        bool rhythm = selected == GuitarPart.Rhythm;
        OpenSong(rhythm ? pair.Rhythm.Id : pair.Lead.Id, partner: rhythm ? pair.Lead : pair.Rhythm);
        Notify("已保存双谱，可在「速度与节拍」中关闭合奏");
    }

    internal static SaveFileDialog CreatePartsDialog(string title)
    {
        string name = new(
            ScoreFiles.Trim(title, 90).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()
        );
        return new SaveFileDialog
        {
            Title = "导出双轨",
            FileName = name + " · 双吉他.zip",
            Filter = "按谱生成 · 双轨 WAV 和曲谱 (*.zip)|*.zip|分离原声 · 双轨 WAV 和曲谱 (*.zip)|*.zip",
            FilterIndex = 1,
            DefaultExt = ".zip",
            AddExtension = true,
            OverwritePrompt = true,
        };
    }

    void ExportParts(GuitarBundle pair, string title, Action restore)
    {
        var dialog = CreatePartsDialog(title);
        if (dialog.ShowDialog(this) != true)
            return;
        string path = dialog.FileName;
        var source = dialog.FilterIndex == 2 ? BundleAudio.Recording : BundleAudio.Score;
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            Warn("请使用 .zip 文件名。");
            return;
        }
        Job(
            "导出双轨",
            source == BundleAudio.Score ? "正在按主音谱和节奏谱生成两条音轨…" : "正在写入两条分离录音和同步曲谱…",
            (token, progress) =>
            {
                pair.Save(path, token, progress, source);
                return Path.GetFileName(path);
            },
            file =>
            {
                restore();
                Notify("已导出 " + file);
            },
            restore
        );
    }
}
