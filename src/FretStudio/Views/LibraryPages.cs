using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;

namespace FretStudio;

internal sealed partial class MainWindow
{
    int libraryFilter;
    string searchText = "";
    bool sortName;

    void BuildLibrary()
    {
        var layout = Rows(0, 0, -1).Space(34, 17, 34, 22);
        host.Put(layout);
        var header = Between(
            V(
                Txt("我的曲谱", 25, "Text", true),
                Txt($"{Store.Data.Items.Count} 首  ·  保存在本机", 13, "Muted").Space(t: 5)
            ),
            H(Btn("新建", "plus", NewDialog, "outline"), Btn("导入", "file-up", ImportDialog, "primary").Space(9))
        );
        layout.Put(header.Space(b: 24));
        var scope = new Segments(["全部", "已收藏", "有标记"], libraryFilter);
        var field = Field(searchText);
        field.Padding = new Thickness(34, 5, 30, 5);
        field.Name = "SearchInput";
        AutomationProperties.SetName(field, "搜索曲名、作者或分类");
        var search = new Grid { Width = 240 };
        var placeholder = Txt("搜索曲名、作者或分类", 13, "Faint").Space(34);
        placeholder.IsHitTestVisible = false;
        search.Put(field);
        search.Put(placeholder);
        var magnifier = new Controls.Icon("search", 16, "Muted").Left().Space(11);
        magnifier.IsHitTestVisible = false;
        search.Put(magnifier);
        var clear = search.Put(IBtn("x", "清空搜索", () => field.Clear(), 14, 26).Right().Space(r: 4));
        var sortButton = Btn(
                sortName ? "按曲名" : "最近打开",
                "list-filter",
                () =>
                {
                    sortName = !sortName;
                    Navigate(View.Library);
                },
                size: 13
            )
            .Fg("Muted");
        layout.Put(Between(H(scope, sortButton.Space(9)), search).Space(b: 18), 0, 1);
        var items = V();
        var scroll = Scroll(items);
        layout.Put(scroll, 0, 2);
        int shown = 36;
        void Rebuild(bool reset = true)
        {
            if (reset)
            {
                shown = 36;
                scroll.ScrollToTop();
            }
            items.Children.Clear();
            placeholder.VisibleIf(searchText.Length == 0);
            clear.VisibleIf(searchText.Length > 0);
            var selection = Store.Data.Items.Where(s =>
                (libraryFilter == 0 || libraryFilter == 1 && s.Starred || libraryFilter == 2 && s.Marks.Count > 0)
                && (s.Title + " " + s.Artist + " " + s.Category).Contains(
                    searchText.Trim(),
                    StringComparison.CurrentCultureIgnoreCase
                )
            );
            var entries = sortName
                ? selection.OrderBy(s => s.Title).ToList()
                : selection.OrderByDescending(s => s.LastOpen).ToList();
            if (entries.Count == 0)
            {
                bool empty = Store.Data.Items.Count == 0;
                items.Children.Add(
                    Empty(
                        "library-big",
                        empty ? "还没有曲谱" : "没有符合条件的曲谱",
                        empty ? "从一首音乐开始，或者自己编写第一小节。" : "可以更换关键词，或看看全部曲谱。",
                        Btn(
                            empty ? "导入音乐或曲谱" : "显示全部",
                            empty ? "file-up" : "list-music",
                            () =>
                            {
                                if (empty)
                                    ImportDialog();
                                else
                                {
                                    searchText = "";
                                    libraryFilter = 0;
                                    BuildRefresh();
                                }
                            },
                            "outline"
                        )
                    )
                );
                return;
            }
            Grid Row() => Cols(-1, 88, 70, 75, 67, 40, 39);
            var labels = Row().Space(12, 3, 8, 12);
            labels.Put(Txt("曲目", 12, "Muted"));
            int col = 1;
            foreach (string h in new[] { "速度", "拍号", "小节", "时长" })
                labels.Put(Txt(h, 12, "Muted"), col++);
            items.Children.Add(labels);
            items.Children.Add(Line());
            foreach (var entry in entries.Take(shown))
            {
                var row = Row().Space(12, 0, 8);
                row.Height = 76;
                var name = Cols(0, -1, 0);
                name.Put(Cover(entry.Artwork, 44).Space(r: 13));
                var line = entry.Artist.Length == 0 ? entry.Category : entry.Artist + "  ·  " + entry.Category;
                var titles = V(Txt(entry.Title, 15, "Text", true), Txt(line, 12, "Muted").Space(t: 3)).Center();
                name.Put(titles.Space(r: 12), 1);
                if (entry.Marks.Count > 0)
                    name.Put(new Controls.Icon("bookmark", 15, "Accent").Space(r: 13), 2);
                row.Put(name);
                row.Put(Txt(entry.Bpm + " BPM", 13, "Body"), 1);
                row.Put(Txt(entry.Meter, 13, "Body"), 2);
                row.Put(Txt(entry.Bars.ToString(), 13, "Body"), 3);
                row.Put(Txt(Guitar.Clock(entry.Seconds), 13, "Body"), 4);
                var star = IBtn(
                        "heart",
                        entry.Starred ? "取消收藏" : "收藏曲谱",
                        () =>
                        {
                            entry.Starred = !entry.Starred;
                            Store.Flush();
                            Rebuild(false);
                        },
                        17
                    )
                    .WithIcon("heart", entry.Starred)
                    .Fg(entry.Starred ? "Accent" : "Muted");
                var more = IBtn("ellipsis", entry.Title + " 的操作", () => TrackActions(entry), 18);
                row.Put(star, 5);
                row.Put(more, 6);
                var open = ActionButton(new Grid(), () => OpenSong(entry.Id)).Hint("打开 " + entry.Title);
                open.Height = 76;
                open.Padding = new Thickness(0);
                open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                Grid.SetColumnSpan(open, 5);
                row.Children.Add(open);
                if (Song?.Id == entry.Id)
                    ((TextBlock)titles.Children[0]).Fg("AccentText");
                items.Children.Add(row);
                items.Children.Add(Line());
            }
            if (shown < entries.Count)
                items.Children.Add(
                    Btn(
                            $"显示更多 · 剩余 {entries.Count - shown} 首",
                            null,
                            () =>
                            {
                                shown += 36;
                                Rebuild(false);
                            },
                            "soft"
                        )
                        .Space(t: 12)
                );
        }
        void BuildRefresh() => Navigate(View.Library);
        field.TextChanged += (_, _) =>
        {
            searchText = field.Text;
            Rebuild();
        };
        scope.Changed += n =>
        {
            libraryFilter = n;
            Rebuild();
        };
        Rebuild();
    }

    static StackPanel Empty(string icon, string title, string help, FrameworkElement? c = null)
    {
        var v = V(
            new Controls.Icon(icon, 34, "Muted").Space(b: 14),
            Txt(title, 17, "Text", true),
            Txt(help, 13, "Muted").Space(t: 7)
        );
        foreach (FrameworkElement item in v.Children)
            item.HorizontalAlignment = HorizontalAlignment.Center;
        if (c != null)
        {
            c.HorizontalAlignment = HorizontalAlignment.Center;
            v.Children.Add(c.Space(t: 18));
        }
        v.HorizontalAlignment = HorizontalAlignment.Center;
        return v.Space(t: 70, b: 40);
    }

    internal void TrackActions(Entry item)
    {
        var menu = V();
        void ActionItem(string name, string icon, Action action, bool danger = false)
        {
            var b = Btn(name, icon, () =>
            {
                CloseModal();
                TryAction(action);
            });
            if (danger)
                b.Fg("Error");
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Height = 41;
            menu.Children.Add(b);
        }
        ActionItem("打开练习室", "guitar", () => OpenSong(item.Id));
        ActionItem("曲谱信息", "pencil", () => DetailsDialog(Store.Read(item.Id)));
        if (Page == View.Practice && Song is { } song && song.Id == item.Id && NeckFit.Needed(song))
            ActionItem("适配 22 品吉他", "guitar", () => AdaptNeck(song));
        ActionItem("创建副本", "copy", () => Duplicate(item));
        ActionItem("导出曲谱或音频", "download", () => ExportDialog(Store.Read(item.Id)));
        menu.Children.Add(Line().Space(t: 5, b: 5));
        ActionItem("移出曲谱库", "trash-2", () => RemoveDialog(item), true);
        Modal(item.Title, menu, 384);
    }

    internal void SongDialog()
    {
        if (Item != null)
            TrackActions(Item);
    }

    void Duplicate(Entry item)
    {
        var score = Store.Read(item.Id) with
        {
            Id = Guid.NewGuid(),
            Title = ScoreFiles.Trim(item.Title, 94) + " 副本",
        };
        Store.Store(score);
        OpenSong(score.Id);
        Notify("副本已保存");
    }

    internal void RemoveDialog(Entry item)
    {
        Confirm(
            "移出曲谱库",
            $"确定移出《{item.Title}》吗？练习记录会保留，谱文件将存放到当前曲谱库的 archive 文件夹，可随时重新导入。",
            "移出",
            () =>
            {
                Store.Archive(item);
                if (Song?.Id == item.Id)
                {
                    Song = null;
                    Engine = null;
                    Title = "弦页 · Fret Studio";
                    if (Store.Current is Entry next)
                        OpenSong(next.Id, false);
                }
                Navigate(View.Library);
                Notify("曲谱已移出并归档");
            },
            true
        );
    }

    void BuildHistory()
    {
        var body = V().Space(35, 16, 35, 30);
        host.Put(Scroll(body));
        var data = Store.Data;
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        var all = data.History.Where(h => h.Seconds > .05).OrderByDescending(h => h.Day).ToList();
        var days = Enumerable.Range(0, 7).Select(i => today.AddDays(i - 6)).ToArray();
        var daily = days.Select(d => all.Where(h => h.Day == d).Sum(h => h.Seconds)).ToArray();
        static string Format(double t) =>
            t >= 3600 ? $"{(int)t / 3600} 小时 {(int)t / 60 % 60} 分钟"
            : t >= 60 ? $"{(int)t / 60} 分钟"
            : $"{(int)t} 秒";
        body.Children.Add(
            Between(Txt("练习记录", 25, "Text", true), Btn("调整目标", "target", SettingsDialog, "outline", 13))
        );
        var group = Cols(-1, -1, -1, -1);
        var metrics = new[]
        {
            ("今日练习", Format(daily[^1])),
            ("近七天", Format(daily.Sum())),
            ("累计练习", Format(all.Sum(h => h.Seconds))),
            ("小节循环", all.Sum(h => h.Rounds) + " 次"),
        };
        for (int i = 0; i < metrics.Length; i++)
        {
            var (name, text) = metrics[i];
            var column = V(Txt(name, 13, "Muted"), Txt(text, 22, "Text", true).Space(t: 6));
            group.Put(column.Space(12), i);
        }
        body.Children.Add(Box(group, "Input", 12, 20).Space(t: 22, b: 24));
        body.Children.Add(
            Between(Txt("过去七天", 16, "Text", true), Txt($"每日目标 {Prefs.DailyGoal} 分钟", 13, "Muted"))
        );
        double max = Math.Max(60 * Prefs.DailyGoal, daily.Max());
        var chart = new UniformGrid { Columns = 7, Rows = 1 };
        for (int d = 0; d < days.Length; d++)
        {
            var stack = V();
            stack.HorizontalAlignment = HorizontalAlignment.Center;
            double value = daily[d],
                h = value > 0 ? Math.Max(4, 114 * value / max) : 2;
            var bar = Box(
                    null,
                    d == 6 ? "Accent"
                        : value > 0 ? "BeatLine"
                        : "Border",
                    4
                )
                .Sized(34, h);
            var name = Txt(d == 6 ? "今天" : days[d].ToString("M/d"), 13, d == 6 ? "AccentText" : "Muted", d == 6);
            name.HorizontalAlignment = HorizontalAlignment.Center;
            var minutes = Txt(value > 0 ? Format(value) : "—", 12, "Muted");
            minutes.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(minutes.Space(t: 114 - h, b: 7));
            stack.Children.Add(bar);
            stack.Children.Add(name.Space(t: 9));
            chart.Children.Add(stack);
        }
        body.Children.Add(chart.Space(t: 20, b: 27));
        body.Children.Add(Line());
        body.Children.Add(Txt("最近练习", 16, "Text", true).Space(t: 22, b: 7));
        if (all.Count == 0)
        {
            body.Children.Add(
                Empty(
                    "history",
                    "还没有练习记录",
                    "在练习室播放或跟弹后，时长会自动记在这里。",
                    Btn("开始练习", "play", () => Navigate(View.Practice), "outline")
                )
            );
            return;
        }
        foreach (var log in all.Take(80))
        {
            var entry = data.Items.Find(x => x.Id == log.ScoreId);
            var g = Cols(0, -1, 120, 120, 120);
            g.Put(Cover(entry?.Artwork ?? 6, 33).Space(r: 11));
            g.Put(Txt(entry?.Title ?? log.Title, 14, "Text", true), 1);
            g.Put(Txt(log.Day == today ? "今天" : log.Day.ToString("yyyy/MM/dd"), 13, "Muted"), 2);
            g.Put(Txt($"{log.Rounds} 次循环", 13, "Muted"), 3);
            g.Put(Txt(Format(log.Seconds), 13, "Body").Right(), 4);
            var line = ActionButton(g, () => OpenSong(log.ScoreId));
            line.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            line.Height = 56;
            line.IsEnabled = entry != null;
            body.Children.Add(line);
        }
    }
}
