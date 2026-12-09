using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace KBEA.App.Helpers;

/// <summary>
/// 鼠标滚轮归一化：让「一格滚轮」在整窗范围内都有稳定、够用的步长。
/// <para>
/// 背景（实测）：WPF 默认一格只有 <c>WheelScrollLines × 16px ≈ 48px</c>，列表/表格按逻辑滚动时只有 3 行，
/// 手感就是「滚轮只动一点点」；拖滚动条却完全正常。
/// </para>
/// <para>
/// 做法：挂在任意 <see cref="UIElement"/>（宿主挂在整窗）上，从命中元素向上找<b>第一个在本次方向上还能滚</b>的
/// <see cref="ScrollViewer"/>，由本类接管：
/// <list type="bullet">
/// <item>内层滚到头时自动交给外层（链式滚动），不会像以前那样「内层有滚动余量就整格放行、外层只吃默认 48px」；</item>
/// <item>物理滚动（像素）每格 <see cref="PixelsPerNotch"/>，带缓动；逻辑滚动（按行）每格 <see cref="RowsPerNotch"/> 行；</item>
/// <item>找不到能滚的容器时<b>不拦截</b>事件，标签栏横向滚动等原有行为保持不变。</item>
/// </list>
/// </para>
/// </summary>
public static class SmoothScroll
{
    /// <summary>物理滚动每格滚轮的像素步长。WPF 默认约 48px，观感几乎不动。</summary>
    private const double PixelsPerNotch = 120;

    /// <summary>逻辑滚动（DataGrid / ListBox / TreeView 按行）每格滚轮的行数。</summary>
    private const int RowsPerNotch = 5;

    private static readonly Duration ScrollDuration = new(TimeSpan.FromMilliseconds(140));

    private static readonly DependencyProperty OffsetProperty = DependencyProperty.RegisterAttached(
        "Offset", typeof(double), typeof(SmoothScroll), new PropertyMetadata(OnOffsetChanged));

    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);

    /// <summary>挂在容器上即对该容器内所有滚动区域生效（宿主挂在整窗）。</summary>
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(SmoothScroll), new PropertyMetadata(false, OnEnabledChanged));

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        if ((bool)e.NewValue) element.PreviewMouseWheel += OnPreviewMouseWheel;
        else element.PreviewMouseWheel -= OnPreviewMouseWheel;
    }

    private static void OnOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer viewer && !double.IsNaN((double)e.NewValue)) viewer.ScrollToVerticalOffset((double)e.NewValue);
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        if (e.OriginalSource is not DependencyObject source) return;

        var viewer = FindScrollable(source, e.Delta);
        if (viewer is null) return; // 没有任何容器能往这个方向滚 → 不拦截，交回默认行为

        e.Handled = true;
        if (IsLogicalScroller(viewer)) ScrollByRows(viewer, e.Delta);
        else ScrollByPixels(viewer, e.Delta);
    }

    /// <summary>
    /// 该滚动区域是否按「行」逻辑滚动（列表 / 表格 / 树）。
    /// <para>
    /// 不能只看 <see cref="ScrollViewer.CanContentScroll"/>：TextBox 内部的 ScrollViewer 也把它设成了 true，
    /// 但内容没有 IScrollInfo，实际仍是像素滚动——按行步进会退化成每格 5×16=80px。
    /// 所以以「内容里是否真有 IScrollInfo」为准（ScrollContentPresenter 自身实现 IScrollInfo，要排除）。
    /// </para>
    /// </summary>
    private static bool IsLogicalScroller(ScrollViewer viewer) =>
        viewer.CanContentScroll && FindScrollInfo(viewer, 0) is not null;

    private static IScrollInfo? FindScrollInfo(DependencyObject node, int depth)
    {
        if (depth > 8) return null;
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is IScrollInfo info && child is not ScrollContentPresenter && !IsPixelBased(info)) return info;
            var deeper = FindScrollInfo(child, depth + 1);
            if (deeper is not null) return deeper;
        }
        return null;
    }

    /// <summary>
    /// 实现 IScrollInfo 但仍按像素滚动的实现：TextBoxView（预览文本框内部）一「行」只有 16px，
    /// 按行步进会退化成每格 80px，必须走像素分支。
    /// </summary>
    private static bool IsPixelBased(IScrollInfo info) => info.GetType().Name == "TextBoxView";

    /// <summary>从命中元素向上找第一个「本次方向上还能滚」的 ScrollViewer（内层优先，滚到头自动交给外层）。</summary>
    private static ScrollViewer? FindScrollable(DependencyObject source, int delta)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer viewer) continue;
            if (viewer.ScrollableHeight <= 0) continue;
            // 明确关掉纵向滚动条的容器（如标签栏的横向滚动器）不接管：那里滚轮另有用途
            if (viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) continue;
            var canScroll = delta < 0
                ? viewer.VerticalOffset < viewer.ScrollableHeight - 0.01
                : viewer.VerticalOffset > 0.01;
            if (canScroll) return viewer;
        }
        return null;
    }

    /// <summary>逻辑滚动：按行步进（虚拟化列表/表格用，不能套像素动画）。</summary>
    private static void ScrollByRows(ScrollViewer viewer, int delta)
    {
        var notches = Math.Abs(delta) / (double)Mouse.MouseWheelDeltaForOneLine;
        var rows = Math.Max(1, (int)Math.Round(notches * RowsPerNotch));
        for (var i = 0; i < rows; i++)
        {
            if (delta < 0) viewer.LineDown();
            else viewer.LineUp();
        }
    }

    /// <summary>物理滚动：像素步进 + 缓动动画。</summary>
    private static void ScrollByPixels(ScrollViewer viewer, int delta)
    {
        var notches = delta / (double)Mouse.MouseWheelDeltaForOneLine;
        var target = Math.Clamp(viewer.VerticalOffset - notches * PixelsPerNotch, 0, viewer.ScrollableHeight);
        if (Math.Abs(target - viewer.VerticalOffset) < 0.1) return;

        // 每次新建动画实例：复用同一个 DoubleAnimation 反复改 From/To 在高频滚轮下不可靠。
        var animation = new DoubleAnimation(viewer.VerticalOffset, target, ScrollDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        viewer.BeginAnimation(OffsetProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }
}
