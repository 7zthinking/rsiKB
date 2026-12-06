using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using KBEA.Core.Tags;

namespace KBEA.App.Views;

/// <summary>
/// 颜色标记选择器：在锚定按钮下方弹出横向色板（词表色 + 空色）。
///
/// 视图职责——VM 只负责决定「选了哪个 key」，不再在 ViewModel 里构造 Popup/Button/Ellipse。
/// 色板用宿主主题资源取色（CardBackground / BorderBrush），不在代码里写死色值。
/// </summary>
public sealed class TagColorPickerPopup
{
    private readonly Popup _popup;

    /// <param name="colors">词表中的固定颜色标记。</param>
    /// <param name="placementTarget">锚定按钮；为 null 时改用鼠标位置弹出。</param>
    /// <param name="onPicked">选中回调：参数为颜色键，空串表示清除颜色标记。</param>
    public TagColorPickerPopup(IEnumerable<ColorTag> colors, UIElement? placementTarget, Action<string> onPicked)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        _popup = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = false,
            Placement = PlacementMode.Bottom,
            PlacementTarget = placementTarget,
            Child = new Border
            {
                Background = Application.Current.TryFindResource("CardBackground") as Brush,
                BorderBrush = Application.Current.TryFindResource("BorderBrush") as Brush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6),
                Child = panel
            }
        };
        // 锚定按钮拿不到（命令参数不是 UIElement）时退到鼠标位置
        if (_popup.PlacementTarget is null) _popup.Placement = PlacementMode.MousePoint;

        foreach (var color in colors)
            panel.Children.Add(CreateSwatch(color.Key, color.Color, $"颜色标记：{color.Name}", isEmpty: false, onPicked));
        panel.Children.Add(CreateSwatch(string.Empty, string.Empty, "清除颜色标记", isEmpty: true, onPicked));
    }

    private Button CreateSwatch(string key, string colorHex, string label, bool isEmpty, Action<string> onPicked)
    {
        var swatch = new Ellipse
        {
            Width = 14,
            Height = 14,
            // 只有「空色」需要描边（否则看不见）；有颜色的圆圈不加描边
            StrokeThickness = isEmpty ? 1.5 : 0,
            Stroke = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A)),
            Fill = isEmpty
                ? Brushes.Transparent
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex))
        };
        if (!isEmpty) swatch.Fill.Freeze();

        var pick = new Button
        {
            Content = swatch,
            Style = Application.Current.TryFindResource("ToolbarButton") as Style,
            Padding = new Thickness(6, 4, 6, 4),
            ToolTip = label
        };
        System.Windows.Automation.AutomationProperties.SetName(pick, label);
        pick.Click += (_, _) =>
        {
            _popup.IsOpen = false;
            onPicked(key);
        };
        return pick;
    }

    /// <summary>打开色板。</summary>
    public void Open() => _popup.IsOpen = true;
}
