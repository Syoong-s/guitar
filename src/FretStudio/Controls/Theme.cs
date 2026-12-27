using System.Windows;
using System.Windows.Media;

namespace FretStudio.Controls;

internal static class Theme
{
    static readonly Dictionary<string, (string Light, string Dark)> Colors = new()
    {
        ["Paper"] = ("#FFFFFF", "#202123"),
        ["Rail"] = ("#F6F6F7", "#191A1C"),
        ["Text"] = ("#202124", "#F0F1F2"),
        ["Body"] = ("#43454A", "#D4D5D8"),
        ["Muted"] = ("#707278", "#A7A9AF"),
        ["Faint"] = ("#85878D", "#92959D"),
        ["Line"] = ("#E9E9EB", "#36383D"),
        ["Border"] = ("#DEDFE2", "#45474D"),
        ["Input"] = ("#F9F9FA", "#2A2B2E"),
        ["Selected"] = ("#E9E9EB", "#303237"),
        ["Soft"] = ("#F4F4F5", "#2C2D31"),
        ["Switch"] = ("#C6C7CB", "#595D65"),
        ["Hover"] = ("#0E1B1B1F", "#15FFFFFF"),
        ["Press"] = ("#1B161619", "#26FFFFFF"),
        ["Accent"] = ("#E56037", "#FF916B"),
        ["AccentText"] = ("#CA4821", "#FF9978"),
        ["Pale"] = ("#FFF0E9", "#4B332C"),
        ["BarTint"] = ("#FFF6F0", "#392C27"),
        ["Good"] = ("#188260", "#54CCA1"),
        ["Error"] = ("#CC3E38", "#FF8984"),
        ["GoodSoft"] = ("#E8F6F1", "#233D36"),
        ["Notes"] = ("#25262B", "#E3E4E6"),
        ["Staff"] = ("#717379", "#A0A2A8"),
        ["Shade"] = ("#550E1014", "#84000000"),
        ["BeatLine"] = ("#F18663", "#FA8F62"),
    };
    public static bool Dark { get; private set; }

    public static void Apply(bool dark)
    {
        Dark = dark;
        Application.Current.Resources["BrandMark"] = Ui.ImageFill(dark ? "logo-dark" : "logo");
        foreach (var (name, colors) in Colors)
            Application.Current.Resources[name] = Make(dark ? colors.Dark : colors.Light);
    }

    public static SolidColorBrush Make(string code)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(code));
        brush.Freeze();
        return brush;
    }

    public static SolidColorBrush Brush(string name) => (SolidColorBrush)Application.Current.Resources[name];
}
