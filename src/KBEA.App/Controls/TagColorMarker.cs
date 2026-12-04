using System.ComponentModel;
using System.Windows.Media;

namespace KBEA.App.Controls;

/// <summary>
/// 颜色标记工具按钮的面部状态（单例 + INPC）：
/// 工具栏按钮在构建时把 Ellipse 的 Fill 绑定到 <see cref="Instance"/>，
/// 宿主在选中文件变化或标签回填后调用 <see cref="Update"/> 即可全局刷新按钮面色。
/// 无颜色时 Fill 为透明（按钮显示空圆点描边）。
/// </summary>
public sealed class TagColorMarker : INotifyPropertyChanged
{
    public static TagColorMarker Instance { get; } = new();

    private Brush _fill = Brushes.Transparent;

    /// <summary>按钮面圆点的填充色（无颜色标记时透明）。</summary>
    public Brush Fill
    {
        get => _fill;
        private set
        {
            if (Equals(_fill, value)) return;
            _fill = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Fill)));
        }
    }

    /// <summary>按选中文件的 TagColor（#RRGGBB）刷新；空/无效色视为未标记。</summary>
    public void Update(string? colorHex)
    {
        Brush brush = Brushes.Transparent;
        if (!string.IsNullOrWhiteSpace(colorHex))
        {
            try
            {
                brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex));
                brush.Freeze();
            }
            catch (FormatException)
            {
                brush = Brushes.Transparent;
            }
        }
        Fill = brush;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
