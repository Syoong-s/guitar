using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace FretStudio;

internal sealed partial class MainWindow
{
    Func<Key, bool, bool>? editKey;

    internal void EditBar(int bar, int step)
    {
        if (Song == null || Item == null)
            return;
        Pause();
        int at = Math.Clamp(bar, 0, Song.Bars.Count - 1),
            cursor = Math.Clamp(step, 0, Song.BarSize - 1);
        var draft = Song.Copy();
        int line = draft.Bars[at].Hits.Find(h => h.Step == cursor)?.Notes.FirstOrDefault().String ?? 1;
        var editor = new BarSession(draft, [.. Item.Marks], at, cursor, Math.Max(1, line));
        EditSession(editor);
    }

    sealed record EditSnapshot(Score Draft, List<int> Marks, int Index, int Column, int String);

    sealed class BarSession(Score song, List<int> marks, int index, int col, int line)
    {
        public Score Draft = song;
        public List<int> Marks = marks;
        public int Index = index,
            Col = col,
            Line = line,
            Duration = 2;
        public readonly List<EditSnapshot> Undo = [],
            Redo = [];
        public Bar Bar => Draft.Bars[Index];
        public Hit? Hit => Bar.Hits.Find(x => x.Step == Col);
        public Tone Tone => Hit?.Notes.FirstOrDefault(t => t.String == Line) ?? default;

        EditSnapshot Snapshot() => new(Draft, Marks, Index, Col, Line);

        public void Change()
        {
            Undo.Add(Snapshot());
            if (Undo.Count > 60)
                Undo.RemoveAt(0);
            Redo.Clear();
            Draft = Draft with { Bars = [.. Draft.Bars] };
            Draft.Bars[Index] = Bar.Copy();
            Marks = [.. Marks];
        }

        public void History(bool redo)
        {
            var from = redo ? Redo : Undo;
            var to = redo ? Undo : Redo;
            if (from.Count == 0)
                return;
            to.Add(Snapshot());
            (Draft, Marks, Index, Col, Line) = from[^1];
            from.RemoveAt(from.Count - 1);
        }
    }

    void EditSession(BarSession s)
    {
        int size = s.Draft.BarSize;
        var grid = new TabGrid(LayoutHeight < 640) { Score = s.Draft, Name = "TabEditor" };
        var page = Txt("", 14, "Text", true);
        var chord = Field(s.Bar.Chord, 16).Sized(92);
        chord.Name = "BarChord";
        var details = Txt("", 13, "Body", true);
        var swaps = H();
        var preview = Btn("试听", "play", null, "outline", 13);
        var player = new PreviewPlayer(this, preview, () => s.Draft with { Bars = [s.Bar] });
        var types = new Segments(["十六分", "八分", "四分", "二分", "全音"], 1, 12);
        int[] lengths = [1, 2, 4, 8, 16];
        for (int i = 0; i < lengths.Length; i++)
            types.Enable(i, lengths[i] <= size);
        var count = Txt("", 13, "Body", true);
        var fretButtons = new UniformGrid { Columns = 13, Rows = 2 };
        Score? auditioned = null;
        Player? sample = null;
        bool refreshing = false;
        bool chordGroup = false;
        int typed = -1;
        long typedAt = 0;
        void Stop()
        {
            player.Stop();
            sample?.Pause();
        }
        void Audition(Tone? single = null)
        {
            Stop();
            if (Testing || s.Hit is not { } hit)
                return;
            try
            {
                // A changed or undone draft can have a new fret, a new
                // envelope or a different string stealing this sustain.
                if (sample == null || !ReferenceEquals(auditioned, s.Draft))
                {
                    sample = new Player(s.Draft) { Volume = Prefs.Volume };
                    auditioned = s.Draft;
                }
                var playing = sample;
                playing.AuditionHit(s.Index, hit, single);
                sound.Start(playing);
                auxTick = () =>
                {
                    if (!playing.State.Audible)
                        Stop();
                };
                clock.Start();
            }
            catch (Exception ex)
            {
                Warn(Friendly(ex));
            }
        }
        void PutTone(Tone t, bool clear = false)
        {
            if (t.Fret < 0 || t.Fret + s.Draft.Capo > 24)
                return;
            if (clear && s.Tone.String == 0)
                return;
            s.Change();
            var existing = s.Hit;
            var positions = existing?.Notes.Where(n => n.String != s.Line && n.String != t.String).ToList() ?? [];
            if (!clear)
                positions.Add(t);
            var hit = new Hit(
                s.Col,
                existing?.Length ?? s.Duration,
                positions.OrderByDescending(n => n.String).ToArray(),
                existing?.Velocity ?? 88
            );
            if (existing?.Performance is { } performed)
                hit = hit with
                {
                    Performance = hit
                        .Notes.Select(n =>
                            existing.Notes.Contains(n) ? performed.First(p => p.String == n.String)
                            : performed.FirstOrDefault(p => p.String == s.Line) is { } original
                                ? original with
                                {
                                    String = n.String,
                                }
                            : new PlayedTone(n.String, 0, hit.Length, hit.Velocity)
                        )
                        .ToArray(),
                };
            s.Bar.Set(hit, size);
            s.Line = t.String;
            Refresh();
            if (!clear)
                Audition(t);
        }
        void Erase()
        {
            PutTone(new Tone(s.Line, 0), true);
        }
        void Choose(int x, int y, bool hear = false)
        {
            typed = -1;
            s.Col = Math.Clamp(x, 0, size - 1);
            s.Line = Math.Clamp(y, 1, 6);
            Refresh();
            grid.Focus();
            if (hear && s.Tone.String > 0)
                Audition(s.Tone);
        }
        var back = IBtn("chevron-left", "上一小节", null);
        var next = IBtn("chevron-right", "下一小节", null);
        var undo = IBtn("undo-2", "撤销  Ctrl+Z", null, 17);
        var redo = IBtn("redo-2", "重做  Ctrl+Y", null, 17);
        var remove = IBtn("trash-2", "删除本小节（可撤销）", null, 17);
        var duplicate = IBtn("copy", "复制本小节到下一节", null, 17);
        var add = IBtn("plus", "在后面插入空白小节", null, 18);
        var delete = Btn("清除音符", "x", null, "soft", 12);
        var join = Btn("合并同音", null, null, "tint", 12);
        SustainEdit? merge = null;
        join.Click += (_, _) =>
        {
            if (merge is not { } edit)
                return;
            Stop();
            s.Change();
            if (edit.OtherBar != s.Index)
                s.Draft.Bars[edit.OtherBar] = s.Draft.Bars[edit.OtherBar].Copy();
            s.Draft.Bars[edit.OtherBar].Set(edit.Second, size);
            s.Bar.Set(edit.First, size);
            Refresh();
            grid.Focus();
        };
        grid.Select += (x, y) => Choose(x, y, true);
        grid.Erase += (x, y) =>
        {
            Choose(x, y);
            Erase();
        };
        back.Click += (_, _) => Move(-1);
        next.Click += (_, _) => Move(1);
        undo.Click += (_, _) => History(false);
        redo.Click += (_, _) => History(true);
        remove.Click += (_, _) => Adjust(-1);
        duplicate.Click += (_, _) => Adjust(2);
        add.Click += (_, _) => Adjust(1);
        delete.Click += (_, _) => Erase();
        void Refresh()
        {
            refreshing = true;
            chordGroup = false;
            grid.Score = s.Draft;
            grid.BarIndex = s.Index;
            grid.Step = s.Col;
            grid.String = s.Line;
            grid.InvalidateVisual();
            page.Text = $"第 {s.Index + 1} / {s.Draft.Bars.Count} 小节";
            chord.Text = s.Bar.Chord;
            back.IsEnabled = s.Index > 0;
            next.IsEnabled = s.Index + 1 < s.Draft.Bars.Count;
            remove.IsEnabled = s.Draft.Bars.Count > 1;
            duplicate.IsEnabled = add.IsEnabled = s.Draft.Bars.Count < Score.MaxBars;
            undo.IsEnabled = s.Undo.Count > 0;
            redo.IsEnabled = s.Redo.Count > 0;
            var performed = s.Hit?.Performance?.FirstOrDefault(p => p.String == s.Line);
            double actual = s.Hit?.Length ?? s.Duration;
            if (performed != null)
                actual = Math.Min(performed.Length, SustainEdit.Limit(s.Draft, s.Index, s.Hit!, s.Line));
            s.Duration = Math.Clamp((int)Math.Round(actual), 1, performed != null ? 128 : size);
            int index = Array.IndexOf(lengths, s.Duration);
            types.Select(Math.Abs(s.Duration - actual) < .05 ? index : -1);
            count.Text = $"{actual:0.#} 格";
            var selected = s.Tone;
            merge = performed != null ? SustainEdit.Plan(s.Draft, s.Index, s.Hit!, selected) : null;
            join.VisibleIf(merge != null);
            if (merge != null)
                join.ToolTip =
                    $"延长至第 {merge.OtherBar + 1} 小节第 {merge.Second.Step + 1} 格的同音结束，去掉第二次拨弦。可撤销。";
            delete.IsEnabled = selected.String > 0;
            for (int i = 0; i < fretButtons.Children.Count; i++)
            {
                var btn = (Button)fretButtons.Children[i];
                if (i == 25)
                    continue;
                bool live = selected.String > 0 && selected.Fret == i;
                btn.Bg(live ? "Text" : "Soft").Fg(live ? "Paper" : "Body");
                btn.IsEnabled = i + s.Draft.Capo <= 24;
            }
            details.Text =
                selected.String > 0
                    ? $"{selected}   {Guitar.Name(selected.Pitch(s.Draft.Capo))}"
                    : $"{s.Line} 弦 · 第 {s.Col + 1} 格";
            swaps.Children.Clear();
            if (selected.String > 0)
            {
                foreach (
                    var p in Guitar
                        .Positions(selected.Pitch(s.Draft.Capo), s.Draft.Capo)
                        .Where(t => s.Hit!.Notes.All(n => n.String != t.String))
                )
                {
                    var btn = Btn($"{p.String} 弦 {p.Fret} 品", null, () => PutTone(p), "soft", 12);
                    btn.Padding = new Thickness(7, 0, 7, 0);
                    btn.Height = 27;
                    swaps.Children.Add(btn.Space(4));
                }
                if (swaps.Children.Count > 0)
                    swaps.Children.Insert(0, Txt("同音换弦", 12, "Muted").Space(r: 5));
            }
            if (swaps.Children.Count == 0)
                swaps.Children.Add(
                    Txt(selected.String == 0 ? "选择下方品位添加音符" : "没有其他可用的同音弦位", 12, "Muted")
                );
            refreshing = false;
        }
        void Adjust(int kind)
        {
            Stop();
            s.Change();
            if (kind < 0)
            {
                s.Draft.Bars.RemoveAt(s.Index);
                s.Marks = s.Marks.Where(i => i != s.Index).Select(i => i > s.Index ? i - 1 : i).ToList();
                s.Index = Math.Min(s.Index, s.Draft.Bars.Count - 1);
            }
            else
            {
                s.Draft.Bars.Insert(s.Index + 1, kind == 2 ? s.Bar.Copy() : new());
                s.Marks = s.Marks.Select(i => i > s.Index ? i + 1 : i).ToList();
                s.Index++;
            }
            Choose(0, s.Line);
        }
        void History(bool forward)
        {
            Stop();
            s.History(forward);
            Refresh();
            grid.Focus();
        }
        void Move(int direction)
        {
            Stop();
            s.Index = Math.Clamp(s.Index + direction, 0, s.Draft.Bars.Count - 1);
            Choose(0, s.Line);
        }
        void Duration(int length)
        {
            if (s.Hit?.Performance?.Any(p => p.String == s.Line) == true)
            {
                Stop();
                double hold = Math.Min(
                    Math.Clamp(length, 1, 128),
                    SustainEdit.Limit(s.Draft, s.Index, s.Hit, s.Line)
                );
                s.Change();
                var picked = s.Hit!;
                s.Bar.Set(
                    picked with
                    {
                        Performance = picked
                            .Performance!.Select(p => p.String == s.Line ? p with { Length = hold } : p)
                            .ToArray(),
                    },
                    size
                );
                Refresh();
                return;
            }
            s.Duration = Math.Clamp(length, 1, size);
            if (s.Hit is Hit hit)
            {
                s.Change();
                int end = s.Bar.Hits.FirstOrDefault(h => h.Step > s.Col)?.Step ?? size;
                int span = Math.Min(end - s.Col, s.Duration);
                s.Bar.Set(hit with { Length = span }, size);
            }
            Refresh();
        }
        types.Changed += n => Duration(lengths[n]);
        for (int i = 0; i <= 24; i++)
        {
            int n = i;
            var b = Btn(
                i == 0 ? "0 空弦" : i.ToString(),
                null,
                () =>
                {
                    typed = -1;
                    PutTone(new Tone(s.Line, n));
                    grid.Focus();
                },
                "soft",
                13
            );
            b.Padding = new Thickness(2);
            b.Height = 31;
            fretButtons.Children.Add(b.Space(2, 2, 2, 2));
        }
        var erase = IBtn("x", "清除当前音符", Erase, 15);
        erase.Width = double.NaN;
        fretButtons.Children.Add(erase.Space(2, 2, 2, 2));
        chord.TextChanged += (_, _) =>
        {
            if (refreshing)
                return;
            if (!chordGroup)
            {
                s.Change();
                chordGroup = true;
            }
            s.Bar.Chord = chord.Text;
            undo.IsEnabled = true;
            redo.IsEnabled = false;
        };
        chord.LostFocus += (_, _) => chordGroup = false;
        void Save()
        {
            var entry = Store.Store(s.Draft);
            entry.ResumeBar = s.Index;
            entry.Marks = s.Marks;
            Store.Flush();
            CloseModal();
            OpenSong(entry.Id);
            Jump(s.Index, s.Col);
            Notify("曲谱已保存");
        }
        var controls = Between(
            H(
                back,
                page.Space(5, 0, 5),
                next,
                Line(true).Space(8, 0, 8),
                Txt("和弦", 13, "Muted").Space(r: 7),
                chord
            ),
            H(undo, redo, Line(true).Space(7, 0, 7), add, duplicate, remove)
        );
        var time = H(
            Txt("时值", 13, "Body", true).Space(r: 10),
            types,
            IBtn("minus", "缩短一格", () => Duration(s.Duration - 1), 15, 28).Space(5),
            count.Space(3, 0, 3),
            IBtn("plus", "延长一格", () => Duration(s.Duration + 1), 15, 28)
        );
        var body = V(
            controls,
            Box(grid, "Input", 10, 2, "Line").Space(t: 11, b: 9),
            Between(time, H(join.Space(r: 8), delete)),
            Line().Space(t: 11, b: 12),
            Between(details, swaps),
            fretButtons.Space(t: 9),
            Para(
                    "每格为十六分音符。识谱长音可逐弦调节，遇到同弦下一音时止音。选中误拨前的音可合并相邻同音。Ctrl+Z 撤销。",
                    12
                )
                .Space(t: 9)
        );
        void Canceled()
        {
            if (s.Undo.Count > 0)
                Confirm("放弃编辑", "本次未保存的修改会丢失。", "放弃", () => { }, true, () => EditSession(s));
        }
        void EndEdit()
        {
            Stop();
            editKey = null;
        }
        Modal("编辑曲谱", body, 790, Between(preview.Left(), Decisions("保存曲谱", Save)), Canceled, EndEdit);
        editKey = (key, ctrl) =>
        {
            if (Keyboard.FocusedElement == chord && !(ctrl && key == Key.S))
                return false;
            if (ctrl)
            {
                if (key == Key.S)
                    TryAction(Save);
                else if (key == Key.Z)
                    History(false);
                else if (key == Key.Y)
                    History(true);
                else
                    return false;
            }
            else if (key is >= Key.D0 and <= Key.D9 || key is >= Key.NumPad0 and <= Key.NumPad9)
            {
                int value = key >= Key.NumPad0 ? key - Key.NumPad0 : key - Key.D0;
                if (typed > 0 && Environment.TickCount64 - typedAt < 850 && typed * 10 + value <= 24 - s.Draft.Capo)
                {
                    value += typed * 10;
                    typed = -1;
                }
                else
                    typed = value;
                typedAt = Environment.TickCount64;
                PutTone(new Tone(s.Line, value));
            }
            else
                switch (key)
                {
                    case Key.Left:
                        Choose(s.Col - 1, s.Line);
                        break;
                    case Key.Right:
                        Choose(s.Col + 1, s.Line);
                        break;
                    case Key.Up:
                        Choose(s.Col, s.Line - 1);
                        break;
                    case Key.Down:
                        Choose(s.Col, s.Line + 1);
                        break;
                    case Key.Delete:
                    case Key.Back:
                        Erase();
                        break;
                    case Key.PageDown:
                        Move(1);
                        break;
                    case Key.PageUp:
                        Move(-1);
                        break;
                    case Key.Space:
                        if (s.Hit != null)
                            Audition();
                        break;
                    default:
                        return false;
                }
            return true;
        };
        Refresh();
    }
}
