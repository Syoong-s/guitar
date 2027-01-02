using System.Diagnostics;
using System.Reflection;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;

namespace FretStudio;

internal sealed partial class MainWindow
{
    internal void SettingsDialog()
    {
        var old = Prefs.Dark;
        var theme = new Segments(["浅色", "深色"], old ? 1 : 0);
        theme.Changed += n =>
        {
            Theme.Apply(n == 1);
            WindowTheme();
            scoreView?.InvalidateVisual();
            board?.InvalidateVisual();
        };
        var goal = Field(Prefs.DailyGoal.ToString(), 3).Sized(73);
        var follow = Switch("自动翻页", Prefs.AutoPage);
        var lefty = Switch("左手模式", Prefs.LeftHanded);
        var count = Switch("播放前预备一小节", Prefs.CountIn);
        var folder = Field(Store.Root, 1024);
        folder.IsReadOnly = true;
        folder.TextWrapping = TextWrapping.Wrap;
        folder.MaxHeight = 86;
        folder.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        folder.Hint(Store.Root);
        folder.Name = "LibraryFolder";
        var reveal = IBtn(
            "folder-open",
            "打开当前数据文件夹",
            () =>
                TryAction(() =>
                    Process.Start(
                        new ProcessStartInfo("explorer.exe")
                        {
                            ArgumentList = { Store.Root },
                            UseShellExecute = false,
                        }
                    )
                ),
            17,
            35
        );
        var browse = Btn(
            "更改目录",
            null,
            () =>
            {
                var picker = new OpenFolderDialog
                {
                    Title = "选择曲谱保存目录",
                    InitialDirectory = Store.Root,
                    Multiselect = false,
                };
                if (picker.ShowDialog(this) == true)
                {
                    string dest = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picker.FolderName));
                    if (string.Equals(dest, Store.Root, StringComparison.OrdinalIgnoreCase))
                        return;
                    ChangeTheme(old);
                    FolderDialog(dest);
                }
            },
            "outline",
            13
        );
        var path = Cols(-1, 0, 0);
        path.Put(folder);
        path.Put(reveal.Space(5), 1);
        path.Put(browse.Space(7), 2);
        var body = V(
            Option("界面主题", "", theme).Space(b: 6),
            Option("每日目标", "按播放和跟弹时长统计。", H(goal, Txt("分钟", 13, "Muted").Space(8))),
            Line().Space(t: 7, b: 5),
            Option("播放时自动翻页", "", follow),
            Option("左手指板", "", lefty),
            Option("播放前预备一小节", "", count),
            Line().Space(t: 8, b: 14),
            Txt("数据保存目录", 14, "Text", true).Space(b: 9),
            path,
            Para("曲谱、笔记、偏好与练习记录都保存在此目录。更改目录时会先确认复制或打开已有曲谱库。", 12)
                .Space(t: 7)
        );
        void Save()
        {
            if (!int.TryParse(goal.Text, out int minutes) || minutes is < 1 or > 180)
            {
                Warn("每日目标应在 1–180 分钟之间。");
                return;
            }
            Prefs.DailyGoal = minutes;
            Prefs.LeftHanded = lefty.IsChecked == true;
            Prefs.AutoPage = follow.IsChecked == true;
            Prefs.CountIn = count.IsChecked == true;
            Options = Options with { CountIn = Prefs.CountIn };
            Engine?.Configure(Options);
            ChangeTheme(theme.Index == 1);
            Store.Flush();
            CloseModal();
            if (Page == View.History)
                Navigate(Page);
            else
            {
                RefreshPractice(true);
                UpdateGoal();
            }
            Notify("设置已保存");
        }
        var footer = Between(
            Btn(
                    "关于弦页",
                    "info",
                    () =>
                    {
                        ChangeTheme(old);
                        AboutDialog();
                    },
                    size: 13
                )
                .Left()
                .Fg("Muted"),
            Decisions("保存", Save)
        );
        Modal("设置", body, 542, footer, () => ChangeTheme(old));
    }

    internal void FolderDialog(string directory)
    {
        bool existing = Library.Exists(directory);
        string description = existing
            ? "此处已有弦页曲谱库。将打开其中的曲谱、练习记录和偏好。当前曲谱库会完整保留。"
            : $"将 {Store.Data.Items.Count} 首曲谱、笔记和练习记录复制到此处。成功后新数据保存在这里，原目录不删除。";
        void Change()
        {
            SwitchLibrary(directory);
            Notify(existing ? "已打开曲谱库" : "曲谱库已复制，保存位置已更新");
        }
        var destination = Box(Para(directory, 13, "Body"), "Soft", 8, 13).Space(t: 12);
        Modal(
            existing ? "打开已有曲谱库" : "更改数据保存目录",
            V(Para(description, 14, "Body"), destination),
            492,
            Decisions(existing ? "打开" : "复制并切换", Change),
            SettingsDialog
        );
    }

    internal void SwitchLibrary(string directory)
    {
        var next = Store.Switch(directory, configFile);
        if (next == Store)
        {
            CloseModal();
            return;
        }
        CloseModal();
        var old = Store;
        Pause();
        Engine = null;
        Song = null;
        searchText = "";
        libraryFilter = 0;
        old.Dispose();
        StartLibrary(next);
    }

    internal void ShortcutsDialog()
    {
        var body = V();
        foreach (
            var (name, keys) in new[]
            {
                ("播放 / 暂停", "Space"),
                ("上一小节 / 下一小节", "←  →"),
                ("向前 / 向后翻页", "PgUp  PgDn"),
                ("速度增减 5%", "↑  ↓"),
                ("循环当前小节 / 关闭循环", "L"),
                ("节拍器", "M"),
                ("小节编辑 / 笔记 / 标记", "E  N  B"),
                ("专注模式 / 显示指板", "F  G"),
                ("演奏跟随 / 停止收音", "T"),
                ("切换指板视图", "R"),
                ("放大或还原演奏区", "D"),
                ("导入 / 新建", "Ctrl+O  Ctrl+N"),
                ("曲谱库 / 侧栏", "Ctrl+L  Ctrl+B"),
                ("设置 / 快捷键", "Ctrl+,  ?"),
                ("关闭弹窗 / 退出跟弹", "Esc"),
            }
        )
        {
            var row = Between(Txt(name, 13, "Body"), Badge(keys, "Text")).Space(t: 4, b: 4);
            body.Children.Add(row);
        }
        Modal("快捷键", body, 460);
    }

    internal void HelpDialog()
    {
        var body = V();
        foreach (
            var (title, text) in new[]
            {
                (
                    "从音乐开始",
                    "拖入歌曲默认用专业识谱。常规混音可选标准，独奏可选快速。点谱面切换原音、吉他和曲谱试听，点「待核对」检查难辨的起音。在「速度与节拍」中可切换电吉他清音、过载和尼龙弦。"
                ),
                (
                    "读谱与定位",
                    "六线谱从上往下是 1–6 弦，0 代表空弦。点击音符试听，双击或右击编辑。指板品数相对变调夹计算，点任意弦品可听音。"
                ),
                (
                    "电吉他技巧",
                    "↑2 表示推高两个半音，↑2↓ 表示推高后回落。预2 先推再拨，≈ 是揉弦。↗9、↘5 表示同弦滑到目标品，H 为击弦，P 为勾弦，摇表示用摇把。悬停在六线谱的标记或延音线上可看说明。"
                ),
                (
                    "慢练难点",
                    "按 L 重复一小节，或拖选多节循环。打开「小节循环」可将每节练 2–4 遍再前进，整段练完后自动提速。"
                ),
                (
                    "节奏指板",
                    "按 R 切换一体、下落、指板、双栏，按 D 放大。一体指板上，实心表示当前音，圆环合拢时拨弦，小点预告后续位置。点按预告可定位。下落音轨中音符触线时拨弦，数字为品位，0 为空弦。"
                ),
                (
                    "演奏跟随",
                    "按 T 选输入设备并开始。扫弦时按自己的速度弹，停手后可接着弹。开启跨段定位后也可从前面重弹，遇到相同乐句可点谱面校准。逐音练习只等目标音，和弦练最高音。按 Esc 停止收音。"
                ),
                (
                    "跟随回顾",
                    "定位到至少四个起音后，结束跟随并点「回顾」。可从停顿较长的地方开始慢练。只在本次打开这份谱时保留回顾，不保存录音。"
                ),
                (
                    "备份与恢复",
                    "曲谱信息和导出在右上方「…」菜单内。可在设置中复制曲谱库。移出的曲谱保留在 archive 文件夹中，重新导入 .fret 即可。"
                ),
            }
        )
            body.Children.Add(V(Txt(title, 14, "Text", true), Para(text).Space(t: 4)).Space(b: 14));
        Modal(
            "使用帮助",
            body,
            542,
            Buttons(
                Btn("快捷键", "keyboard", ShortcutsDialog, "outline"),
                Btn("知道了", null, CloseDialog, "primary")
            )
        );
    }

    internal void AboutDialog()
    {
        var asm = typeof(App).Assembly;
        string version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0]
            ?? asm.GetName().Version!.ToString(3);
        var body = V(
            H(
                Cover(-1, 48),
                V(
                        Txt("弦页  Fret Studio", 18, "Text", true),
                        Txt($"版本 {version}  ·  Windows 11", 12, "Muted").Space(t: 2)
                    )
                    .Space(13)
            ),
            Para(
                    "音乐分析在本机完成。程序不上传音频，不保存麦克风录音。自动识谱生成的是可编辑的练习谱，无法确定每一个原始指法。"
                )
                .Space(t: 15, b: 12),
            Line(),
            Txt("软件许可与第三方组件", 14, "Text", true).Space(t: 14, b: 5)
        );
        foreach (
            var id in asm.GetManifestResourceNames()
                .Where(k => k.StartsWith("Licenses."))
                .OrderByDescending(k => k.StartsWith("Licenses.Fret Studio"))
                .ThenBy(k => k.Contains("Attribution") ? "" : k)
        )
        {
            string label = id[9..^4].Replace("-LICENSE", "").Replace("Attribution", "素材及组件来源");
            var row = Between(Txt(label, 13, "Body"), new Controls.Icon("chevron-right", 15, "Muted"));
            var b = ActionButton(row, () =>
            {
                using var reader = new StreamReader(asm.GetManifestResourceStream(id)!);
                var field = Field(reader.ReadToEnd(), 0);
                field.IsReadOnly = true;
                field.TextWrapping = TextWrapping.Wrap;
                field.VerticalContentAlignment = VerticalAlignment.Top;
                field.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                field.FontSize = 12;
                field.Height = Math.Clamp(LayoutHeight - 214, 240, 495);
                Modal(label, field, 645, Buttons(Btn("返回", null, AboutDialog, "outline")), AboutDialog);
            });
            b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            body.Children.Add(b);
        }
        Modal("关于", body, 506);
    }
}
