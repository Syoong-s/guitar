using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace FretStudio.Controls;

internal sealed class Icon : FrameworkElement
{
    static readonly Dictionary<string, Geometry> Shapes = Load();

    static Dictionary<string, Geometry> Load()
    {
        using var stream = typeof(Icon).Assembly.GetManifestResourceStream("Icons")!;
        var paths = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        paths["play-fill"] = "M6 4 Q6 2 8 3 L21 11 Q22.5 12 21 13 L8 21 Q6 22 6 20Z";
        paths["pause-fill"] = "M6 4H10V20H6Z M14 4H18V20H14Z";
        paths["prev-fill"] = "M5 5H7V19H5Z M18 5 L8 12 18 19 Q19 20 19 18 V6 Q19 4 18 5Z";
        paths["next-fill"] = "M17 5H19V19H17Z M6 5 L16 12 6 19 Q5 20 5 18 V6 Q5 4 6 5Z";
        return paths.ToDictionary(
            k => k.Key,
            k =>
            {
                var g = Geometry.Parse(k.Value);
                g.Freeze();
                return g;
            }
        );
    }

    string key;
    public string Key
    {
        get => key;
        set
        {
            key = value;
            InvalidateVisual();
        }
    }
    public bool Filled { get; set; }

    public Icon(string name, double size = 18, string? color = null)
    {
        key = name;
        Width = size;
        Height = size;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
        if (color != null)
            SetResourceReference(TextElement.ForegroundProperty, color);
        SnapsToDevicePixels = false;
        UseLayoutRounding = false;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == TextElement.ForegroundProperty)
            InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!Shapes.TryGetValue(key, out var g))
            throw new InvalidOperationException($"Missing icon {key}");
        var brush = TextElement.GetForeground(this);
        var pen = new Pen(brush, Width < 16 ? 2 : 1.85)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        bool solid = key.EndsWith("-fill", StringComparison.Ordinal);
        dc.PushTransform(new ScaleTransform(Width / 24, Height / 24));
        dc.DrawGeometry(solid || Filled ? brush : null, solid ? null : pen, g);
        dc.Pop();
    }
}

internal static class Ui
{
    public static T Space<T>(this T obj, double l = 0, double t = 0, double r = 0, double b = 0)
        where T : FrameworkElement
    {
        obj.Margin = new Thickness(l, t, r, b);
        return obj;
    }

    public static T Center<T>(this T obj)
        where T : FrameworkElement
    {
        obj.VerticalAlignment = VerticalAlignment.Center;
        return obj;
    }

    public static T Right<T>(this T obj)
        where T : FrameworkElement
    {
        obj.HorizontalAlignment = HorizontalAlignment.Right;
        return obj;
    }

    public static T Left<T>(this T obj)
        where T : FrameworkElement
    {
        obj.HorizontalAlignment = HorizontalAlignment.Left;
        return obj;
    }

    public static T Hint<T>(this T obj, string info)
        where T : FrameworkElement
    {
        obj.ToolTip = info;
        ToolTipService.SetInitialShowDelay(obj, 520);
        AutomationProperties.SetName(obj, info);
        return obj;
    }

    public static T Bg<T>(this T obj, string key)
        where T : FrameworkElement
    {
        obj.SetResourceReference(
            obj is Panel ? Panel.BackgroundProperty
                : obj is Border ? Border.BackgroundProperty
                : Control.BackgroundProperty,
            key
        );
        return obj;
    }

    public static T Fg<T>(this T obj, string key)
        where T : FrameworkElement
    {
        obj.SetResourceReference(TextElement.ForegroundProperty, key);
        return obj;
    }

    public static T VisibleIf<T>(this T obj, bool visible)
        where T : UIElement
    {
        obj.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        return obj;
    }

    public static TextBlock Txt(string text, double size = 14, string? color = "Text", bool bold = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (color != null)
            tb.Fg(color);
        return tb;
    }

    public static TextBlock Para(string text, double size = 13, string color = "Muted")
    {
        var p = Txt(text, size, color);
        p.TextTrimming = TextTrimming.None;
        p.TextWrapping = TextWrapping.Wrap;
        p.LineHeight = Math.Round(size * 1.58);
        return p;
    }

    public static StackPanel H(params UIElement[] kids)
    {
        var p = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var child in kids)
            p.Children.Add(child);
        return p;
    }

    public static StackPanel V(params UIElement[] kids)
    {
        var p = new StackPanel();
        foreach (var child in kids)
            p.Children.Add(child);
        return p;
    }

    static GridLength Len(double n) =>
        n == 0 ? GridLength.Auto
        : n < 0 ? new GridLength(-n, GridUnitType.Star)
        : new GridLength(n);

    public static Grid Cols(params double[] widths)
    {
        var g = new Grid();
        foreach (double n in widths)
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = Len(n) });
        return g;
    }

    public static Grid Rows(params double[] heights)
    {
        var g = new Grid();
        foreach (double n in heights)
            g.RowDefinitions.Add(new RowDefinition { Height = Len(n) });
        return g;
    }

    public static T Put<T>(this Grid grid, T element, int column = 0, int row = 0, int span = 1)
        where T : UIElement
    {
        Grid.SetColumn(element, column);
        Grid.SetRow(element, row);
        Grid.SetColumnSpan(element, span);
        grid.Children.Add(element);
        return element;
    }

    public static Grid Between(UIElement left, UIElement right)
    {
        var g = Cols(-1, 0);
        g.Put(left);
        g.Put(right, 1);
        return g;
    }

    public static Border Box(
        UIElement? content,
        string background = "Soft",
        double radius = 10,
        double padding = 0,
        string? stroke = null
    )
    {
        var b = new Border
        {
            Child = content,
            CornerRadius = new CornerRadius(radius),
            Padding = new Thickness(padding),
        }.Bg(background);
        if (stroke != null)
        {
            b.BorderThickness = new Thickness(1);
            b.SetResourceReference(Border.BorderBrushProperty, stroke);
        }
        return b;
    }

    public static Border Line(bool vertical = false)
    {
        var b = new Border().Bg("Line");
        if (vertical)
        {
            b.Width = 1;
            b.Height = 17;
            b.VerticalAlignment = VerticalAlignment.Center;
        }
        else
            b.Height = 1;
        return b;
    }

    public static Button Btn(string title, string? glyph, Action? click, string kind = "plain", double size = 14)
    {
        UIElement label = Txt(title, size, null, kind is "primary" or "accent" or "danger");
        if (glyph != null)
            label = title == "" ? new Icon(glyph, 18) : H(new Icon(glyph, 17).Space(r: 7), label);
        var button = ActionButton(label, click);
        if (title.Length > 0)
            AutomationProperties.SetName(button, title);
        switch (kind)
        {
            case "primary":
                button.Bg("Text").Fg("Paper");
                break;
            case "accent":
                button.Bg("AccentText").Fg("Paper");
                break;
            case "danger":
                button.Bg("Error").Fg("Paper");
                break;
            case "tint":
                button.Bg("Pale").Fg("AccentText");
                break;
            case "outline":
                button.Bg("Paper");
                button.SetResourceReference(Control.BorderBrushProperty, "Border");
                button.BorderThickness = new Thickness(1);
                break;
            case "soft":
                button.Bg("Soft");
                break;
        }
        return button;
    }

    public static Button ActionButton(UIElement content, Action? click)
    {
        var b = new Button { Content = content };
        if (click != null)
            b.Click += (_, _) => click();
        return b;
    }

    public static Button IBtn(string key, string hint, Action? click, double size = 18, double box = 32)
    {
        var b = ActionButton(new Icon(key, size), click).Hint(hint);
        b.Padding = new Thickness(0);
        b.Height = b.Width = box;
        return b.Fg("Body");
    }

    public static Button WithIcon(this Button b, string key, bool fill = false)
    {
        if (b.Content is Icon ic)
        {
            ic.Filled = fill;
            ic.Key = key;
        }
        return b;
    }

    public static T Sized<T>(this T obj, double width, double height = double.NaN)
        where T : FrameworkElement
    {
        obj.Width = width;
        if (!double.IsNaN(height))
            obj.Height = height;
        return obj;
    }

    static readonly Dictionary<string, BitmapImage> Artwork = [];

    public static ImageBrush ImageFill(string file)
    {
        if (!Artwork.TryGetValue(file, out var source))
        {
            source = new BitmapImage(new Uri($"pack://application:,,,/FretStudio;component/Assets/{file}.png"));
            source.Freeze();
            Artwork[file] = source;
        }
        var brush = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
        brush.Freeze();
        return brush;
    }

    public static Border Cover(int art, double size)
    {
        var b = new Border
        {
            Height = size,
            Width = size,
            CornerRadius = new CornerRadius(Math.Max(4, size * .17)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (art == -1)
            b.Bg("BrandMark");
        else
            b.Background = ImageFill($"cover{art}");
        RenderOptions.SetBitmapScalingMode(b, BitmapScalingMode.HighQuality);
        return b;
    }

    public static ScrollViewer Scroll(UIElement content) =>
        new()
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            PanningMode = PanningMode.VerticalOnly,
            Focusable = false,
        };

    public static TextBox Field(string value, int length = 100)
    {
        var field = new TextBox { Text = value, MaxLength = length };
        var menu = new ContextMenu();
        // A bound Paste command asks OLE about the clipboard on every WPF
        // command requery, even while the menu is closed. A busy clipboard
        // would then block the UI thread during playback and score changes.
        void Command(string label, string gesture, RoutedUICommand command)
        {
            var item = new MenuItem { Header = label, InputGestureText = gesture };
            menu.Opened += (_, _) => item.IsEnabled = command.CanExecute(null, field);
            item.Click += (_, _) =>
            {
                if (command.CanExecute(null, field))
                    command.Execute(null, field);
            };
            menu.Items.Add(item);
        }

        Command("剪切", "Ctrl+X", ApplicationCommands.Cut);
        Command("复制", "Ctrl+C", ApplicationCommands.Copy);
        Command("粘贴", "Ctrl+V", ApplicationCommands.Paste);
        Command("全选", "Ctrl+A", ApplicationCommands.SelectAll);
        field.ContextMenu = menu;
        return field;
    }

    public static StackPanel Labeled(string label, FrameworkElement control) =>
        V(Txt(label, 13, "Body", true).Space(b: 7), control);

    public static CheckBox Switch(string label, bool value)
    {
        var b = new CheckBox { IsChecked = value, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(b, label);
        return b;
    }

    public static Grid Option(string name, string detail, FrameworkElement ctrl)
    {
        var title = V(Txt(name, 14, "Text", true));
        if (detail != "")
            title.Children.Add(Para(detail, 12).Space(t: 3));
        return Between(title.Center().Space(r: 16), ctrl.Center()).Space(t: 10, b: 10);
    }

    public static Border Badge(string text, string fg = "Muted", string bg = "Soft")
    {
        var b = Box(Txt(text, 12, fg, true), bg, 6);
        b.Padding = new Thickness(8, 3, 8, 3);
        b.VerticalAlignment = VerticalAlignment.Center;
        return b;
    }
}

internal sealed class Segments : Border
{
    readonly Button[] buttons;
    public int Index { get; private set; }
    public event Action<int>? Changed;

    public Segments(string[] options, int selected = 0, double size = 13, bool stretch = false, double padding = 10)
    {
        CornerRadius = new CornerRadius(9);
        Padding = new Thickness(3);
        this.Bg("Soft");
        Panel row = stretch ? new UniformGrid { Rows = 1 } : Ui.H();
        buttons = new Button[options.Length];
        for (int i = 0; i < options.Length; i++)
        {
            int idx = i;
            var b = Ui.Btn(options[i], null, () => Select(idx, true), size: size);
            b.Height = 29;
            b.Padding = new Thickness(padding, 0, padding, 0);
            buttons[i] = b;
            row.Children.Add(b);
        }
        Child = row;
        Select(selected, false);
    }

    public void Enable(int index, bool enabled) => buttons[index].IsEnabled = enabled;

    public void Select(int index, bool notify = false)
    {
        Index = Math.Clamp(index, -1, buttons.Length - 1);
        for (int i = 0; i < buttons.Length; i++)
        {
            var b = buttons[i];
            b.Fg(i == Index ? "Text" : "Muted");
            if (i == Index)
                b.Bg("Paper");
            else
                b.Background = Brushes.Transparent;
        }
        if (notify)
            Changed?.Invoke(Index);
    }
}
