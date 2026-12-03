using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace KBEA.App.Controls;

/// <summary>
/// 同步中的旋转指示器（loading）。
/// 用代码构建动画而非 XAML Trigger：ControlTemplate 内的 Grid.Triggers 只接受 EventTrigger，
/// 放 DataTrigger 会在运行时抛 XamlParseException（Triggers 集合成员必须是类型 EventTrigger），
/// 导致启动即崩溃。
/// </summary>
public sealed class SyncSpinner : ContentControl
{
    private readonly Ellipse _ring;
    private readonly RotateTransform _rotate;
    private DoubleAnimation? _animation;

    public SyncSpinner()
    {
        _rotate = new RotateTransform { Angle = 0 };
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _rotate;

        _ring = new Ellipse
        {
            Stroke = SystemColors.HighlightBrush,
            StrokeThickness = 1.6,
            StrokeDashArray = new DoubleCollection { 2, 2.4 },
            StrokeDashCap = PenLineCap.Round
        };
        Content = _ring;
        Visibility = Visibility.Collapsed;
        Loaded += (_, _) => Start();
        Unloaded += (_, _) => Stop();
    }

    /// <summary>是否显示（false 时隐藏并停动画）。</summary>
    public static readonly DependencyProperty ActiveProperty = DependencyProperty.Register(
        nameof(Active), typeof(bool), typeof(SyncSpinner),
        new PropertyMetadata(false, (d, e) => ((SyncSpinner)d).SetActive((bool)e.NewValue)));

    public bool Active
    {
        get => (bool)GetValue(ActiveProperty);
        set => SetValue(ActiveProperty, value);
    }

    private void SetActive(bool active)
    {
        Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active) Start(); else Stop();
    }

    private void Start()
    {
        if (_animation is not null) return;
        _animation = new DoubleAnimation
        {
            From = 0,
            To = 360,
            Duration = new Duration(TimeSpan.FromSeconds(1.1)),
            RepeatBehavior = RepeatBehavior.Forever
        };
        _rotate.BeginAnimation(RotateTransform.AngleProperty, _animation);
    }

    private void Stop()
    {
        if (_animation is null) return;
        _rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        _animation = null;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (_ring is null) return;
        var side = Math.Min(info.NewSize.Width, info.NewSize.Height);
        if (side > 0)
        {
            _ring.Width = side;
            _ring.Height = side;
        }
    }
}
