using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Effects;
using Microsoft.Win32;

namespace FretStudio;

internal sealed partial class MainWindow
{
    Action? dialogCanceled,
        dialogClosed;
    bool dialogCanExit = true;
    TextBlock? inlineError;
    IInputElement? restoreFocus;

    // All application-owned dialogs share one keyboard scope, title row, scroll
    // viewport, validation area and fixed footer. Native file selectors use the OS.
    void Modal(
        string title,
        UIElement content,
        double width = 496,
        UIElement? footer = null,
        Action? cancel = null,
        Action? onClose = null,
        bool closable = true,
        Control? focus = null,
        Action<bool>? onCompactChanged = null
    )
    {
        if (ModalOpen)
            CloseModal(false);
        Pause();
        restoreFocus = Keyboard.FocusedElement;
        dialogCanceled = cancel;
        dialogCanExit = closable;
        ModalTitle = title;
        frame.IsEnabled = false;
        DismissNotice();
        overlay.Children.Clear();
        var body = Rows(0, -1, 0, 0);
        var close = IBtn("x", "关闭弹窗  Esc", CancelModal, 19);
        close.VisibleIf(closable);
        var heading = Between(Txt(title, 19, "Text", true), close);
        body.Put(heading);
        var viewport = Scroll(content);
        viewport.Padding = new Thickness(23, 2, 23, 5);
        body.Put(viewport, 0, 1);
        inlineError = Para("", 13, "Error").Space(23, 5, 23, 4);
        inlineError.MaxHeight = 85;
        inlineError.TextTrimming = TextTrimming.CharacterEllipsis;
        body.Put(inlineError.VisibleIf(false), 0, 2);
        var bottom = footer != null ? new Border { Child = footer } : new Border { Height = 16 };
        body.Put(bottom, 0, 3);
        var container = Box(body, "Paper", 16, 0, "Border");
        container.Effect = new DropShadowEffect
        {
            BlurRadius = 36,
            ShadowDepth = 10,
            Opacity = .17,
            Color = Colors.Black,
            Direction = 270,
        };
        container.Name = "DialogSurface";
        container.MaxWidth = width;
        container.HorizontalAlignment = HorizontalAlignment.Stretch;
        container.VerticalAlignment = VerticalAlignment.Center;
        // Watch the available space, not the sheet's measured height. Its
        // content can change size without a resize (e.g. validation errors).
        bool? compact = null;
        void Fit(double height)
        {
            bool small = height is > 0 and < 650;
            if (small == compact)
                return;
            compact = small;
            heading.Space(23, small ? 9 : 17, 15, small ? 6 : 12);
            if (footer != null)
                bottom.Padding = new Thickness(23, small ? 8 : 14, 23, small ? 12 : 20);
            container.Margin = new Thickness(24, small ? 16 : 24, 24, small ? 16 : 24);
            onCompactChanged?.Invoke(small);
        }
        void Resize(object sender, SizeChangedEventArgs args) => Fit(args.NewSize.Height);
        Fit(LayoutHeight);
        overlay.SizeChanged += Resize;
        dialogClosed = () =>
        {
            overlay.SizeChanged -= Resize;
            onClose?.Invoke();
        };
        AutomationProperties.SetName(container, title);
        WindowChromeHit(overlay);
        overlay.Put(container);
        overlay.Visibility = Visibility.Visible;
        overlay.Focusable = true;
        overlay.Focus();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (!container.IsVisible)
                return;
            if (focus != null)
            {
                focus.Focus();
                if (focus is TextBox t)
                    t.SelectAll();
            }
            else
                overlay.Focus();
        });
    }

    static void WindowChromeHit(UIElement obj) =>
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(obj, true);

    internal void CancelModal()
    {
        if (!ModalOpen || !dialogCanExit)
            return;
        var action = dialogCanceled;
        CloseModal();
        action?.Invoke();
    }

    internal void CloseModal(bool restore = true)
    {
        if (!ModalOpen)
            return;
        var closed = dialogClosed;
        dialogCanceled = null;
        dialogClosed = null;
        dialogCanExit = true;
        overlay.Visibility = Visibility.Collapsed;
        ModalTitle = "";
        inlineError = null;
        overlay.Children.Clear();
        frame.IsEnabled = true;
        closed?.Invoke();
        if (restore && restoreFocus is UIElement obj && obj.IsVisible && obj.IsEnabled)
            obj.Focus();
        restoreFocus = null;
    }

    void Warn(string detail)
    {
        if (inlineError == null)
        {
            Notify(detail);
            return;
        }
        inlineError.Text = detail;
        inlineError.ToolTip = detail;
        inlineError.VisibleIf(true);
    }

    static string Friendly(Exception e)
    {
        if (e is System.Text.Json.JsonException)
            return "文件格式有误。请选择一份完整的弦页曲谱或有效的曲谱库。";
        if (e is UnauthorizedAccessException)
            return "无法读写此路径，请选择有写入权限的目录。";
        if (e is FileNotFoundException)
            return "文件不存在，请检查是否已移动或删除。";
        if (e is DirectoryNotFoundException)
            return "找不到目录，请检查移动硬盘或共享文件夹的连接。";
        return e.Message.Length > 240 ? e.Message[..240] + "…" : e.Message;
    }

    internal void Error(Exception e)
    {
        if (shuttingDown)
            return;
        if (ModalOpen && inlineError != null)
        {
            Warn(Friendly(e));
            return;
        }
        Modal(
            "操作未完成",
            Para(Friendly(e), 14, "Body"),
            440,
            Buttons(Btn("知道了", null, CloseDialog, "primary"))
        );
    }

    internal void ReportFailure(Exception e)
    {
        // Do not attempt another write while reporting an I/O failure.
        practiceTime.Reset();
        Error(e);
    }

    void CloseDialog() => CloseModal();

    void TryAction(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Error(e);
        }
    }

    static StackPanel Buttons(params Button[] buttons)
    {
        var row = H().Right();
        foreach (var b in buttons)
        {
            b.MinWidth = 74;
            b.Height = 36;
            row.Children.Add(b.Space(8));
        }
        return row;
    }

    StackPanel Decisions(string positive, Action ok, string back = "取消", bool danger = false) =>
        Buttons(
            Btn(back, null, CancelModal, "outline"),
            Btn(positive, null, () => TryAction(ok), danger ? "danger" : "primary")
        );

    internal void Confirm(
        string title,
        string text,
        string ok,
        Action accepted,
        bool danger = false,
        Action? canceled = null
    )
    {
        Modal(
            title,
            Para(text, 14, "Body"),
            440,
            Decisions(
                ok,
                () =>
                {
                    CloseModal();
                    accepted();
                },
                danger: danger
            ),
            canceled
        );
    }

    void DismissNotice()
    {
        toastClock.Stop();
        toast.Visibility = Visibility.Collapsed;
    }

    internal void Notify(string message)
    {
        toastClock.Stop();
        toast.Child = H(new Controls.Icon("circle-check", 16, "Paper").Space(r: 8), Txt(message, 13, "Paper"));
        toast.Visibility = Visibility.Visible;
        toastClock.Start();
    }

    internal void NavigationDialog()
    {
        var links = V();
        void Link(string label, string glyph, Action open)
        {
            var b = Btn(label, glyph, () =>
            {
                CloseModal();
                open();
            });
            b.Height = 44;
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            links.Children.Add(b);
        }
        Link("导入音乐或曲谱", "plus", ImportDialog);
        Link("练习室", "guitar", () => Navigate(View.Practice));
        Link("曲谱库", "library-big", () => Navigate(View.Library));
        Link("练习记录", "chart-no-axes-column", () => Navigate(View.History));
        links.Children.Add(Line().Space(t: 5, b: 5));
        Link("设置", "settings", SettingsDialog);
        Link("使用帮助", "circle-help", HelpDialog);
        Modal("弦页", links, 360);
    }

    internal void Recover(Exception error)
    {
        var explanation = Para(
            Friendly(error)
                + "\n\n请连接原磁盘后重试，或选择一个可用的文件夹。空目录会创建新曲谱库，原数据将保留。",
            14,
            "Body"
        );
        void Restart(string path)
        {
            try
            {
                var library = new Library(path);
                try
                {
                    Library.SetLocation(configFile, library.Root);
                }
                catch
                {
                    library.Dispose();
                    throw;
                }
                CloseModal();
                StartLibrary(library);
            }
            catch (Exception ex)
            {
                Warn(Friendly(ex));
            }
        }
        var choose = Btn(
            "选择目录",
            "folder-open",
            () =>
            {
                var picker = new OpenFolderDialog { Title = "选择曲谱库目录" };
                if (picker.ShowDialog(this) == true)
                    Restart(picker.FolderName);
            },
            "primary"
        );
        Modal(
            "无法打开曲谱库",
            explanation,
            495,
            Buttons(
                Btn("退出", null, () =>
                {
                    shuttingDown = true;
                    Close();
                }),
                Btn(
                    "重试",
                    null,
                    () =>
                        TryAction(() =>
                        {
                            string path = Library.Locate(configFile);
                            if (!Library.Exists(path))
                                throw new IOException("原目录仍不可用。");
                            Restart(path);
                        }),
                    "outline"
                ),
                choose
            ),
            closable: false
        );
    }

    internal void Loading(string title, string message, Action cancel)
    {
        progressBar = new Border
        {
            CornerRadius = new CornerRadius(3),
            Height = 6,
            Width = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
        }.Bg("Accent");
        progressText = Txt("准备中…", 13, "Muted");
        var row = Box(progressBar, "Line", 3).Space(t: 19, b: 12);
        Modal(
            title,
            V(Para(message, 14, "Body"), row, progressText),
            480,
            Buttons(Btn("取消", null, CancelModal, "outline")),
            cancel
        );
    }

    Border? progressBar;
    TextBlock? progressText;

    void Progress(int value)
    {
        if (progressBar?.Parent is not FrameworkElement track || progressText == null)
            return;
        progressBar.Width = track.ActualWidth * value / 100.0;
        string stage =
            ModalTitle == "正在深度识谱"
                ? value switch
                {
                    < 55 => "分离吉他和伴奏",
                    < 65 => "对照左右声道与原音",
                    < 80 => "检测各弦起音",
                    < 84 => "核对拨弦与延音",
                    < 92 => "分析演奏声部",
                    < 94 => "跟踪推弦与揉弦",
                    < 95 => "核对持续发声的弦",
                    < 99 => "复核各弦拨弦和延音",
                    < 100 => "合并延音，校准节拍",
                    _ => "正在编排指法",
                }
                : "已完成";
        progressText.Text = value == 100 ? "正在编排指法…" : $"{stage}   {value}%";
    }
}
