using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;

namespace FretStudio;

internal sealed partial class MainWindow
{
    internal void NewDialog() => Metadata(null);

    internal void DetailsDialog(Score song) => Metadata(song);

    void Metadata(Score? existing)
    {
        bool creating = existing == null;
        var song = existing ?? new Score { Title = "", Artwork = 4 };
        var name = Field(song.Title);
        name.Name = "SongTitle";
        var author = Field(song.Artist);
        var tempo = Field(song.Bpm.ToString(), 3);
        tempo.Name = "Tempo";
        string[] meters = ["4/4", "3/4", "2/4", "6/8"];
        var meter = new Segments(meters, Array.IndexOf(meters, song.Meter), 12, true);
        var length = Field((creating ? 8 : song.Bars.Count).ToString(), 4);
        var capo = Field(song.Capo.ToString(), 2);
        int art = song.Artwork;
        var body = V();
        var covers = H();
        void Art(int index)
        {
            art = index;
            for (int i = 0; i < covers.Children.Count; i++)
            {
                var b = (Button)covers.Children[i];
                if (index == i)
                    b.SetResourceReference(BorderBrushProperty, "Accent");
                else
                    b.BorderBrush = Brushes.Transparent;
            }
        }
        for (int i = 0; i < 8; i++)
        {
            int n = i;
            var button = ActionButton(Cover(n, 38), () => Art(n)).Sized(48, 48).Space(r: 6);
            button.Padding = new Thickness(3);
            button.BorderThickness = new Thickness(1.5);
            AutomationProperties.SetName(button, $"封面 {n + 1}");
            covers.Children.Add(button);
        }
        Art(art);
        body.Children.Add(Labeled("封面", covers).Space(b: 14));
        var fields = Cols(-1.55, 14, -1);
        fields.Put(Labeled("曲名", name));
        fields.Put(Labeled("作者（选填）", author), 2);
        body.Children.Add(fields.Space(b: 14));
        var row = Cols(-1, 14, -1, 14, -1);
        row.Put(Labeled("速度 BPM", tempo));
        row.Put(Labeled("小节数", length), 2);
        row.Put(Labeled("变调夹品位", capo), 4);
        body.Children.Add(row.Space(b: 15));
        if (creating)
            body.Children.Add(Labeled("拍号", meter));
        else
            body.Children.Add(
                Option("拍号", "更改小节数只能在末尾追加。删除小节请使用编辑器。", Badge(song.Meter))
            );
        body.Children.Add(
            Para("速度 30–260 BPM，变调夹 0–12 品。改变变调夹会保留相对指法，并改变实际音高。", 12).Space(t: 12)
        );
        void Save()
        {
            if (name.Text.Trim().Length == 0)
            {
                Warn("请填写曲名。");
                name.Focus();
                return;
            }
            if (!int.TryParse(tempo.Text, out int bpm) || bpm is < 30 or > 260)
            {
                Warn("速度应在 30–260 BPM 之间。");
                return;
            }
            if (!int.TryParse(length.Text, out int count) || count < 1 || count > Score.MaxBars)
            {
                Warn($"小节数应在 1–{Score.MaxBars} 之间。");
                return;
            }
            if (count < song.Bars.Count)
            {
                Warn("要删除小节，请打开小节编辑器。");
                return;
            }
            if (!int.TryParse(capo.Text, out int capoFret) || capoFret is < 0 or > 12)
            {
                Warn("变调夹应在 0–12 品之间。");
                return;
            }
            var version = song.Copy();
            version.Title = name.Text.Trim();
            version.Artist = author.Text.Trim();
            version.Artwork = art;
            version.Bpm = bpm;
            version.Capo = capoFret;
            if (creating)
            {
                var parts = meters[meter.Index].Split('/');
                version.Numerator = int.Parse(parts[0]);
                version.Denominator = int.Parse(parts[1]);
            }
            while (version.Bars.Count < count)
                version.Bars.Add(new Bar());
            if (version.Bars.Any(b => b.Hits.Any(h => h.Notes.Any(t => t.Fret + capoFret > 24))))
            {
                Warn("此变调夹位置会使部分音符超过第 24 品。请选择更低的品位。");
                return;
            }
            Store.Store(version);
            CloseModal();
            if (creating)
            {
                OpenSong(version.Id);
                EditBar(0, 0);
            }
            else
            {
                bool library = Page == View.Library;
                if (Song?.Id == version.Id)
                    OpenSong(version.Id);
                if (library)
                    Navigate(View.Library);
                Notify("曲谱信息已保存");
            }
        }
        Modal(
            creating ? "新建曲谱" : "曲谱信息",
            body,
            535,
            Decisions(creating ? "创建并编辑" : "保存", Save),
            focus: name
        );
    }

    void AdaptNeck(Score source)
    {
        Job(
            "检查 22 品指法",
            "正在核对换弦、延音和推弦…",
            (cancel, _) => NeckFit.Arrange(source, cancel),
            fit =>
            {
                if (fit.Copy is not { } copy)
                {
                    if (fit.Bar < 0)
                        return;
                    Confirm(
                        "保留原谱",
                        $"第 {fit.Bar + 1} 小节没有找到能保留全部音高和时值的 22 品指法。\n\n换弦时要让其他弦继续发声，预推方案最多推高 3 个半音。可以打开原谱检查这一小节。",
                        "查看小节",
                        () => Jump(fit.Bar)
                    );
                    return;
                }
                var (before, after) = source
                    .Bars[fit.Bar]
                    .Hits.Zip(copy.Bars[fit.Bar].Hits)
                    .First(pair => !pair.First.Notes.SequenceEqual(pair.Second.Notes));
                var (from, to) = before.Notes.Zip(after.Notes).First(pair => pair.First != pair.Second);
                string example =
                    $"第 {fit.Bar + 1} 小节，{from.String} 弦 {from.Fret} 品改为 {to.String} 弦 {to.Fret} 品。";
                if (from.String == to.String)
                {
                    int cents = after.Performance!.First(v => v.String == to.String).Cents![0];
                    example += $"先预推 {cents / 100d:0.##} 个半音再拨弦。";
                }
                if (fit.Moved + fit.PreBends > 1)
                    example += $"全曲共调整 {fit.Moved + fit.PreBends} 个音。";
                if (fit.PreBends > 0)
                    example += $"预推的音最高需推到 {fit.PeakCents / 100d:0.##} 个半音。";
                Confirm(
                    "保存 22 品指法",
                    $"{example}\n\n副本保留全部 {copy.Count:N0} 个音的音高、起止时间和力度，供单独练习。原谱和合奏设置不变。",
                    "保存并练习",
                    () =>
                    {
                        Store.Store(copy);
                        OpenSong(copy.Id);
                        Jump(fit.Bar, after.Step);
                    }
                );
            }
        );
    }

    internal void ExportDialog(Score song)
    {
        var formats = new[]
        {
            ("弦页曲谱", ".fret", "保留指法、和弦与小节笔记，适合备份。"),
            ("MusicXML", ".musicxml", "带有弦号与品位，适合在制谱软件中继续编辑。"),
            ("MIDI", ".mid", "包含音高、节奏和速度，适合音乐工作站。"),
            ("音频演示", ".wav", "按原速导出吉他声，采样率 44.1 kHz。"),
        };
        int selected = 0;
        var list = V();
        var choices = new List<Button>();
        for (int i = 0; i < formats.Length; i++)
        {
            int index = i;
            var f = formats[i];
            var row = Between(
                V(
                    H(Txt(f.Item1, 14, "Text", true), Txt(f.Item2, 12, "Muted").Space(9)),
                    Para(f.Item3, 12).Space(t: 2)
                ),
                new Controls.Icon("check", 18, "Accent")
            );
            var btn = ActionButton(row, () =>
            {
                selected = index;
                for (int j = 0; j < choices.Count; j++)
                    MarkChoice(choices[j], j == index);
            });
            btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            btn.Height = 64;
            MarkChoice(btn, i == 0);
            choices.Add(btn);
            list.Children.Add(btn.Space(b: 4));
        }
        void Save()
        {
            var (label, ext, _) = formats[selected];
            var name = new string(
                song.Title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()
            );
            var dialog = new SaveFileDialog
            {
                Title = "导出" + label,
                FileName = name + ext,
                Filter = $"{label}|*{ext}",
                DefaultExt = ext,
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (dialog.ShowDialog(this) != true)
                return;
            string file = dialog.FileName;
            if (!file.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                Warn($"文件名需以 {ext} 结尾。请重新选择位置。");
                return;
            }
            if (
                Store.Data.Items.Any(e =>
                    string.Equals(file, Store.ScoreFile(e.Id), StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                Warn("请在曲谱库之外导出副本，避免覆盖正在使用的曲谱。");
                return;
            }
            Job(
                "正在导出",
                "生成本地文件…",
                (token, _) =>
                {
                    Files.Write(file, stream => ScoreFiles.Write(song, stream, ext, token));
                    return file;
                },
                _ => Notify("已导出 " + Path.GetFileName(file))
            );
        }
        Modal("导出曲谱", V(Txt(song.Title, 14, "Muted").Space(b: 11), list), 505, Decisions("选择位置", Save));
    }

    internal void JumpDialog()
    {
        if (Song == null || Item == null)
            return;
        var number = Field((activeBar + 1).ToString(), 4);
        var body = V(Labeled($"小节号  ·  1–{Song.Bars.Count}", number));
        if (Item.Marks.Count > 0)
        {
            body.Children.Add(Txt("已标记", 13, "Muted", true).Space(t: 16, b: 6));
            var list = new WrapPanel();
            foreach (int i in Item.Marks.Order().Where(i => i >= 0 && i < Song.Bars.Count))
                list.Children.Add(
                    Btn(
                            $"第 {i + 1} 小节",
                            "bookmark",
                            () =>
                            {
                                CloseModal();
                                Jump(i);
                            },
                            "soft",
                            13
                        )
                        .Space(r: 8, b: 8)
                );
            body.Children.Add(list);
        }
        void Go()
        {
            if (!int.TryParse(number.Text, out int index) || index < 1 || index > Song.Bars.Count)
            {
                Warn("请填写范围内的小节号。");
                return;
            }
            CloseModal();
            Jump(index - 1);
        }
        number.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Return)
            {
                e.Handled = true;
                Go();
            }
        };
        Modal("跳转到小节", body, 415, Decisions("跳转", Go), focus: number);
    }

    internal void LessonDialog()
    {
        if (Song == null || activeBar < 0)
            return;
        int i = activeBar;
        var b = Song.Bars[i];
        var note = Field(b.Note, 300);
        note.AcceptsReturn = true;
        note.TextWrapping = TextWrapping.Wrap;
        note.Height = 122;
        note.VerticalContentAlignment = VerticalAlignment.Top;
        var info = Txt($"第 {i + 1} 小节" + (b.Chord == "" ? "" : "  ·  " + b.Chord), 15, "Body", true);
        var mark = Switch("标记难点", Item!.Marks.Contains(i));
        var body = V(
            info.Space(b: 12),
            note,
            Option("标记为难点", "点击页码，可从标记列表跳到这里。", mark).Space(t: 15)
        );
        void Save()
        {
            var song = Song.Copy();
            song.Bars[i].Note = note.Text.Trim();
            var entry = Store.Store(song);
            entry.Marks.Remove(i);
            if (mark.IsChecked == true)
                entry.Marks.Add(i);
            Store.Flush();
            b.Note = song.Bars[i].Note;
            scoreView!.Marks = entry.Marks;
            scoreView.InvalidateVisual();
            CloseModal();
            RefreshPractice(true);
            Notify("已更新小节笔记");
        }
        Modal("练习提示与笔记", body, 470, Decisions("保存", Save));
    }
}
