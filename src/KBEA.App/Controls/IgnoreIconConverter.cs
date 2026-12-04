using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using KBEA.Core.Plugins;

namespace KBEA.App.Controls;

/// <summary>
/// 忽略按钮图标转换：已忽略 → 强调色图标；未忽略 → 普通前景色图标。
/// 值来自 <see cref="IgnoreStateMarker.IsHighlighted"/>（bool）。
/// </summary>
public sealed class IgnoreIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var highlighted = value is bool b && b;
        var color = highlighted
            ? (Application.Current?.TryFindResource("AccentBrush") as Color? ?? Color.FromRgb(0xE0, 0x8C, 0x3C))
            : (Application.Current?.TryFindResource("TextBrush") as Color? ?? Colors.Black);
        return ToolbarIconLibrary.Create(ToolbarIcon.Ignore, color);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
