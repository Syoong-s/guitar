using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FretStudio;

internal sealed partial class MainWindow : Window
{
    internal enum View
    {
        Practice,
        Library,
        History,
    }

    readonly Grid root = new(),
        frame = Cols(220, -1),
        main = Rows(48, -1),
        rail = Rows(56, 0, -1, 0);
    readonly Grid host = new(),
        header = Cols(0, -1, 0, 0),
        recentHost = new(),
        footHost = new();
    readonly Grid overlay = new() { Visibility = Visibility.Collapsed };
    readonly TextBlock importShortcut = Txt("Ctrl O", 12, "Muted");
    readonly TextBlock pageHeading = Txt("练习室", 14, "Body", true);
    readonly Border toast = Box(null, "Text", 10);
    readonly DispatcherTimer toastClock = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly DispatcherTimer clock = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(30),
    };
    readonly Dictionary<View, Button> nav = [];
    readonly Sound sound = new();
    readonly string configFile;
    internal readonly bool Testing;
    bool shuttingDown;
    internal Library Store { get; private set; } = null!;
    internal Score? Song { get; private set; }
    internal Player? Engine { get; private set; }
    internal PlayOptions Options { get; private set; } = new();
    internal Preferences Prefs => Store.Settings;
    internal Entry? Item => Store.Current;
    internal View Page { get; private set; }
    bool focusMode;
    double lastWidth,
        lastHeight;
    internal Grid Surface => root;
    internal bool ModalOpen => overlay.Visibility == Visibility.Visible;
    internal string ModalTitle { get; private set; } = "";

    public MainWindow(string? dataHome = null, bool test = false)
    {
        Testing = test;
        configFile = Path.Combine(dataHome ?? Library.DefaultBase, "location.json");
        Style = (Style)Application.Current.FindResource("AppWindow");
        Title = "弦页 · Fret Studio";
        Icon = new BitmapImage(new Uri("pack://application:,,,/FretStudio;component/Assets/FretStudio.ico"));
        var screen = SystemParameters.WorkArea;
        Width = Math.Min(screen.Width, Math.Clamp(screen.Width * .87, 840, 1340));
        Height = Math.Min(screen.Height, Math.Clamp(screen.Height * .91, 580, 940));
        MinWidth = 640;
        MinHeight = 430;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowChrome.SetWindowChrome(
            this,
            new WindowChrome
            {
                CaptionHeight = 45,
                ResizeBorderThickness = new Thickness(6),
                CornerRadius = new CornerRadius(0),
                GlassFrameThickness = new Thickness(0),
                UseAeroCaptionButtons = false,
            }
        );
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        if (test)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -28000;
            Top = 0;
            ShowInTaskbar = false;
            ShowActivated = false;
        }
        StateChanged += (_, _) =>
            root.Margin =
                WindowState == WindowState.Maximized
                    ? SystemParameters.WindowResizeBorderThickness
                    : new Thickness(0);
        SourceInitialized += (_, _) => WindowTheme();
        StateChanged += (_, _) =>
        {
            UpdateRendering();
            if (WindowState == WindowState.Minimized)
                endMic?.Invoke();
            else
                RefreshPractice(true);
        };
        Content = root;
        root.Bg("Paper");
        root.Put(frame);
        frame.Put(rail.Bg("Rail"));
        frame.Put(main, 1);
        main.Put(header);
        main.Put(host, 0, 1);
        BuildHeader();
        BuildSide();
        root.Put(overlay.Bg("Shade"));
        KeyboardNavigation.SetTabNavigation(overlay, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetControlTabNavigation(overlay, KeyboardNavigationMode.Cycle);
        toast.HorizontalAlignment = HorizontalAlignment.Center;
        toast.VerticalAlignment = VerticalAlignment.Bottom;
        toast.Padding = new Thickness(16, 11, 16, 11);
        toast.Space(b: 96);
        toast.Visibility = Visibility.Collapsed;
        root.Put(toast);
        toast.IsHitTestVisible = false;
        toastClock.Tick += (_, _) => DismissNotice();
        clock.Tick += (_, _) => OnClock();
        PreviewKeyDown += HandleKey;
        AllowDrop = true;
        DragOver += (_, e) =>
        {
            e.Effects =
                e.Data.GetDataPresent(DataFormats.FileDrop) && (!ModalOpen || ModalTitle == "导入")
                    ? DragDropEffects.Copy
                    : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (Store == null || ModalOpen && ModalTitle != "导入")
                return;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                ImportFile(files[0], SourceChannel.Professional);
        };
        SizeChanged += (_, _) => Responsive();
        Closing += (_, e) =>
        {
            if (shuttingDown)
                return;
            if (ModalOpen && !test && Store != null)
            {
                e.Cancel = true;
                if (dialogCanExit)
                    CancelModal();
                return;
            }
            shuttingDown = true;
            clock.Stop();
            toastClock.Stop();
            try
            {
                CloseModal();
                Pause();
                if (Store != null)
                    Store.Flush();
            }
            catch (Exception ex)
            {
                if (!test)
                {
                    e.Cancel = true;
                    shuttingDown = false;
                    Confirm(
                        "无法保存设置",
                        "请检查曲谱目录的连接和写入权限。已保存的曲谱仍会保留。\n" + Friendly(ex),
                        "仍然退出",
                        () =>
                        {
                            shuttingDown = true;
                            Close();
                        },
                        true
                    );
                }
            }
        };
        Closed += (_, _) =>
        {
            StopRendering();
            sound.Dispose();
            Store?.Dispose();
        };
        try
        {
            bool has = File.Exists(configFile);
            string dir = Library.Locate(configFile);
            StartLibrary(new Library(dir, requireExisting: has));
        }
        catch (Exception ex) when (!test)
        {
            Recover(ex);
        }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int key, ref int value, int size);

    void WindowTheme()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0)
            return;
        int dark = Theme.Dark ? 1 : 0,
            round = 2;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
    }

    internal void ChangeTheme(bool dark)
    {
        Theme.Apply(dark);
        WindowTheme();
        scoreView?.InvalidateVisual();
        board?.InvalidateVisual();
        if (Store != null)
            Prefs.Dark = dark;
    }

    void StartLibrary(Library value)
    {
        Store = value;
        ChangeTheme(Prefs.Dark);
        if (Item == null)
            Store.Data.Current = Store.Data.Items.FirstOrDefault()?.Id ?? Guid.Empty;
        if (Item != null)
        {
            try
            {
                OpenSong(Item.Id, false);
            }
            catch (Exception e) when (!Testing)
            {
                Song = null;
                Engine = null;
                Navigate(View.Library);
                Error(e);
            }
        }
        else
            Navigate(View.Library);
        if (Store.RecoveryMessage != null)
            Notify(Store.RecoveryMessage);
    }

    void BuildHeader()
    {
        var fold = IBtn("panel-left", "切换侧栏  Ctrl+B", ToggleRail, 18).Space(16);
        WindowChrome.SetIsHitTestVisibleInChrome(fold, true);
        header.Put(fold);
        header.Put(pageHeading.Space(10), 1);
        var guide = Btn("调音器", "audio-lines", TunerDialog, size: 13).Fg("Body");
        var tools = H(guide, IBtn("keyboard", "快捷键  ?", ShortcutsDialog, 18), Line(true).Space(12, 0, 7))
            .Space(r: 1);
        WindowChrome.SetIsHitTestVisibleInChrome(tools, true);
        header.Put(tools, 2);
        Button SystemButton(string name, string glyph, Action action)
        {
            var b = IBtn(glyph, name, action, 14).Sized(43, 38);
            b.VerticalAlignment = VerticalAlignment.Top;
            return b;
        }
        var maximize = SystemButton("最大化或还原", "square", () =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized
        );
        StateChanged += (_, _) => maximize.WithIcon(WindowState == WindowState.Maximized ? "copy" : "square");
        var close = SystemButton("关闭", "x", Close);
        close.MouseEnter += (_, _) => close.Bg("Error").Fg("Paper");
        close.MouseLeave += (_, _) =>
        {
            close.Background = Brushes.Transparent;
            close.Fg("Body");
        };
        var buttons = H(
            SystemButton("最小化", "minus", () => WindowState = WindowState.Minimized),
            maximize,
            close
        );
        WindowChrome.SetIsHitTestVisibleInChrome(buttons, true);
        header.Put(buttons.Space(r: 3), 3);
    }

    void BuildSide()
    {
        var brand = H(
                Cover(-1, 29),
                Txt("弦页", 17, "Text", true).Space(8),
                Txt("Fret Studio", 13, "Muted", true).Space(8, 2)
            )
            .Space(18);
        rail.Put(brand);
        var top = V().Space(12, 9, 12, 7);
        var label = Between(
            H(new Controls.Icon("plus", 18).Space(r: 9), Txt("导入音乐或曲谱", 13, null, true)),
            importShortcut
        );
        var add = ActionButton(label, ImportDialog).Bg("Paper").Hint("导入音乐、曲谱或新建  Ctrl+O");
        add.Height = 38;
        add.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        add.BorderThickness = new Thickness(1);
        add.SetResourceReference(Control.BorderBrushProperty, "Border");
        top.Children.Add(add.Space(b: 16));
        foreach (
            var (page, title, icon) in new[]
            {
                (View.Practice, "练习室", "guitar"),
                (View.Library, "曲谱库", "library-big"),
                (View.History, "练习记录", "chart-no-axes-column"),
            }
        )
        {
            var b = Btn(title, icon, () => Navigate(page)).Space(b: 2);
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Height = 38;
            ((StackPanel)b.Content).Children[0].SetValue(MarginProperty, new Thickness(0, 0, 11, 0));
            top.Children.Add(b);
            nav[page] = b;
        }
        rail.Put(top, 0, 1);
        rail.Put(recentHost, 0, 2);
        rail.Put(footHost, 0, 3);
    }

    internal void RefreshSide()
    {
        foreach (var (page, b) in nav)
        {
            if (Page == page)
                b.Bg("Selected").Fg("Text");
            else
            {
                b.Background = Brushes.Transparent;
                b.Fg("Body");
            }
        }
        recentHost.Children.Clear();
        footHost.Children.Clear();
        var recent = V().Space(12, 9, 12);
        recent.Children.Add(Txt("最近打开", 12, "Muted", true).Space(11, 5, 0, 7));
        foreach (var e in Store.Data.Items.OrderByDescending(i => i.LastOpen).Take(8))
        {
            bool selected = Song?.Id == e.Id;
            var row = Cols(0, -1, 0);
            row.Put(Cover(e.Artwork, 26).Space(r: 10));
            row.Put(Txt(e.Title, 13, selected ? "Text" : "Body", selected), 1);
            if (selected)
                row.Put(new Controls.Icon("audio-lines", 15, "Accent").Space(6), 2);
            var b = ActionButton(row, () => OpenSong(e.Id)).Hint(e.Title + " · " + e.Category);
            b.Height = 42;
            b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            recent.Children.Add(b);
        }
        recentHost.Put(Scroll(recent));
        var bottom = V().Space(12, 8, 12, 12);
        var today = Store.Data.Today;
        string amount = today < 60 && today >= 1 ? $"{(int)today} 秒" : $"{(int)(today / 60)} 分钟";
        todayText = Txt(amount, 13, "Text", true);
        todayProgress = new Border
        {
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Height = 4,
        }.Bg("Accent");
        var strip = Box(todayProgress, "Line", 2);
        strip.SizeChanged += (_, _) => UpdateGoal();
        var goal = V(Between(Txt("今日练习", 13, "Body"), todayText), strip.Space(t: 10));
        var goalButton = ActionButton(goal, () => Navigate(View.History))
            .Hint($"每日练习目标  {Prefs.DailyGoal} 分钟");
        goalButton.Height = 55;
        goalButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        bottom.Children.Add(goalButton);
        bottom.Children.Add(Line().Space(10, 8, 10, 6));
        var settings = Btn("设置", "settings", SettingsDialog);
        settings.HorizontalContentAlignment = HorizontalAlignment.Left;
        bottom.Children.Add(Between(settings, IBtn("circle-help", "使用帮助", HelpDialog, 17).Space(r: 2)));
        footHost.Put(bottom);
        Responsive(true);
    }

    TextBlock? todayText;
    Border? todayProgress;

    void UpdateGoal()
    {
        if (todayText == null || todayProgress?.Parent is not Border strip)
            return;
        double seconds = Store.Data.Today;
        todayText.Text = seconds is >= 1 and < 60 ? $"{(int)seconds} 秒" : $"{(int)(seconds / 60)} 分钟";
        todayProgress.Width = strip.ActualWidth * Math.Clamp(seconds / (Prefs.DailyGoal * 60), 0, 1);
    }

    double contentScale = 1;
    double LayoutWidth => ActualWidth / contentScale;
    double LayoutHeight => ActualHeight / contentScale;

    void Responsive(bool force = false)
    {
        if (ActualWidth > 0 && ActualHeight > 0)
        {
            double scale = Math.Min(1, Math.Min(ActualWidth / 820, ActualHeight / 570));
            if (Math.Abs(scale - contentScale) > .0001)
            {
                contentScale = scale;
                root.LayoutTransform = scale == 1 ? Transform.Identity : new ScaleTransform(scale, scale);
                WindowChrome.GetWindowChrome(this).CaptionHeight = 45 * scale;
            }
        }
        if (Store == null)
            return;
        if (!force && Math.Abs(lastHeight - ActualHeight) < 1 && Math.Abs(lastWidth - ActualWidth) < 1)
            return;
        lastHeight = ActualHeight;
        lastWidth = ActualWidth;
        bool hide = Prefs.Collapsed || stageExpanded || focusMode || LayoutWidth is > 0 and < 1040;
        int width =
            hide ? 0
            : LayoutWidth < 1190 ? 192
            : 222;
        frame.ColumnDefinitions[0].Width = new GridLength(width);
        rail.VisibleIf(!hide);
        importShortcut.VisibleIf(width > 200);
        if (Page == View.Practice && Song != null)
            ResizePractice();
        UpdateGoal();
    }

    void ToggleRail()
    {
        if (stageExpanded)
        {
            ToggleStage();
            return;
        }
        if (focusMode)
        {
            focusMode = false;
            Responsive(true);
            return;
        }
        if (LayoutWidth < 1040)
        {
            NavigationDialog();
            return;
        }
        Prefs.Collapsed = !Prefs.Collapsed;
        Responsive(true);
    }

    internal void Navigate(View target)
    {
        if (target == View.Practice && Song == null)
            target = View.Library;
        Page = target;
        if (target != View.Practice)
        {
            Pause();
            stageExpanded = false;
            focusMode = false;
            Responsive(true);
        }
        if (target == View.Practice && micMode)
            endMic?.Invoke();
        pageHeading.Text = target switch
        {
            View.Library => "曲谱库",
            View.History => "练习记录",
            _ => "练习室",
        };
        host.Children.Clear();
        switch (Page)
        {
            case View.Practice:
                BuildPractice();
                break;
            case View.Library:
                BuildLibrary();
                break;
            case View.History:
                BuildHistory();
                break;
        }
        RefreshSide();
    }

    internal void OpenSong(Guid id, bool touch = true, Score? partner = null)
    {
        var s = Store.Read(id);
        Pause();
        Store.Data.Current = id;
        if (touch)
            Item!.LastOpen = DateTime.Now;
        lastReview = null;
        Song = s;
        Options = new(Item!.Speed, Prefs.Click, Prefs.CountIn);
        if (partner == null && Item.PlayTogether)
            partner = Store.Partner(Song);
        Engine = new Player(Song, Options, partner) { Volume = Prefs.Volume };
        Engine.Seek(Item.ResumeBar * Song.BarSize);
        Title = $"{s.Title} · 弦页";
        Navigate(View.Practice);
        if (Item.PlayTogether && partner == null)
            Notify("另一声部不可用或节拍已改变，已打开单谱");
        if (touch)
            Store.Flush();
    }
}
