using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using KBEA.App.Services;

namespace KBEA.App.Helpers;

/// <summary>
/// 鼠标滚轮归一化：让「一格滚轮」在整窗范围内都有稳定、够用的步长。
/// <para>
/// 背景（实测）：WPF 默认一格只有 <c>WheelScrollLines × 16px ≈ 48px</c>，列表/表格按逻辑滚动时只有 3 行，
/// 手感就是「滚轮只动一点点」；拖滚动条却完全正常。
/// </para>
/// <para>
/// 做法：挂在任意 <see cref="UIElement"/>（宿主挂在整窗）上：
/// <list type="bullet">
/// <item>通过线程级 <see cref="InputManager.PreNotifyInput"/> 全局接管滚轮——窗口级 <c>PreviewMouseWheel</c>
/// 收不到独立弹层（ToolTip/Popup）里的滚轮：滚动后指针停在带 Tooltip 的条目上，约半秒后 Tooltip 以
/// 独立 HWND 弹出，一旦盖住光标，后续滚轮会被它整个吞掉（表现是「滚一下之后就卡住，快滚才响应」）。
/// 全局钩子在路由之前捕获事件，发现光标位于弹层内就关闭弹层、重定向到弹层的 <c>PlacementTarget</c> 继续滚；</item>
/// <item>从命中元素向上找<b>第一个在本次方向上还能滚</b>的 <see cref="ScrollViewer"/>，内层滚到头自动交给外层（链式滚动）；</item>
/// <item>物理滚动（像素）每格 <see cref="PixelsPerNotch"/>，带缓动，且以记录的目标值为基准累积，连续快滚不丢格；</item>
/// <item>逻辑滚动（按行）每格 <see cref="RowsPerNotch"/> 行；</item>
/// <item>判别逻辑/物理看内容里是否真有 IScrollInfo（排除 ScrollContentPresenter 与 TextBoxView）；</item>
/// <item>纵向滚动条被禁用的容器（标签栏横向滚动器）不接管；找不到能滚的容器时不拦截事件。</item>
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

    /// <summary>每个滚动器最近一次滚动的目标值。动画/布局滞后时以它为基准累积，连续快滚不丢格。</summary>
    private static readonly ConditionalWeakTable<ScrollViewer, StrongBox<double>> Targets = new();

    private static int _enabledCount;

    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);

    /// <summary>挂在容器上即对该容器内所有滚动区域生效（宿主挂在整窗）。</summary>
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(SmoothScroll), new PropertyMetadata(false, OnEnabledChanged));

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        if ((bool)e.NewValue)
        {
            element.PreviewMouseWheel += OnPreviewMouseWheel; // 兜底：全局钩子没接管时按路由事件再试一次
            if (_enabledCount++ == 0) InputManager.Current.PreNotifyInput += OnPreNotifyInput; // 全局只订阅一次
        }
        else
        {
            element.PreviewMouseWheel -= OnPreviewMouseWheel;
            if (--_enabledCount <= 0)
            {
                _enabledCount = 0;
                InputManager.Current.PreNotifyInput -= OnPreNotifyInput;
            }
        }
    }

    private static void OnOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer viewer && !double.IsNaN((double)e.NewValue)) viewer.ScrollToVerticalOffset((double)e.NewValue);
    }

    private static void OnPreNotifyInput(object sender, NotifyInputEventArgs e)
    {
        try
        {
            if (e.StagingItem?.Input is not MouseWheelEventArgs { Delta: var delta } args || delta == 0 || args.Handled) return;
            if (Mouse.DirectlyOver is not DependencyObject direct) return;

            // Shift/Ctrl + 滚轮 → 横向滚动（侧栏横向滚动条已隐藏，这是唯一的横向滚动入口）
            var horizontalModifiers = Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control);
            if (horizontalModifiers != ModifierKeys.None)
            {
                if (TryScrollHorizontal(direct, delta))
                {
                    args.Handled = true;
                    CloseOpenToolTip();
                    DiagLog.Write($"[wheel-h] d={delta} t={args.Timestamp} src={direct.GetType().Name} mod={horizontalModifiers}");
                }
                return;
            }

            var viewer = FindScrollable(direct, delta);
            var redirected = false;
            if (viewer is null)
            {
                // 命中点可能位于独立弹层（ToolTip/Popup，视觉树不在宿主之下）：重定向到弹层归属元素再找一次
                var owner = RedirectOutOfPopup(direct);
                if (owner is not null)
                {
                    redirected = true;
                    viewer = FindScrollable(owner, delta);
                    if (viewer is null)
                    {
                        DiagLog.Write($"[wheel] d={delta} t={args.Timestamp} src={direct.GetType().Name} redirect->{owner.GetType().Name} no-viewer");
                        return;
                    }
                }
            }
            if (viewer is null)
            {
                DiagLog.Write($"[wheel] d={delta} t={args.Timestamp} src={direct.GetType().Name} no-viewer");
                return;
            }

            args.Handled = true;
            CloseOpenToolTip();
            if (IsLogicalScroller(viewer)) ScrollByRows(viewer, delta);
            else ScrollByPixels(viewer, delta);
            DiagLog.Write($"[wheel] d={delta} t={args.Timestamp} src={direct.GetType().Name}{(redirected ? "+redirect" : "")} -> {Describe(viewer)}");
        }
        catch (Exception ex)
        {
            // 全局钩子绝不能抛异常；但吞异常前必须留证据，否则「整格丢失」无从排查
            DiagLog.Exception("[wheel-err]", ex);
        }
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled) return;
        // Shift/Ctrl + 滚轮 → 横向滚动（兜底路径，与全局钩子行为一致）
        var horizontalModifiers = Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control);
        if (horizontalModifiers != ModifierKeys.None)
        {
            if (TryScrollHorizontal(e.OriginalSource as DependencyObject, e.Delta)) e.Handled = true;
            return;
        }
        DiagLog.Write($"[wheelW] d={e.Delta} t={e.Timestamp} src={e.OriginalSource?.GetType().Name} route");
        if (TryScroll(e.OriginalSource as DependencyObject, e.Delta, out _) is not null) e.Handled = true;
    }

    /// <summary>横向滚动一格（wheel 下滚=向右）；弹层内也重定向。返回是否实际滚动了。</summary>
    private static bool TryScrollHorizontal(DependencyObject? source, int delta)
    {
        if (source is null || delta == 0) return false;
        var viewer = FindHorizontallyScrollable(source);
        if (viewer is null)
        {
            var owner = RedirectOutOfPopup(source);
            if (owner is null) return false;
            viewer = FindHorizontallyScrollable(owner);
            if (viewer is null) return false;
        }
        var target = Math.Clamp(viewer.HorizontalOffset - delta, 0, viewer.ScrollableWidth);
        if (Math.Abs(target - viewer.HorizontalOffset) < 0.1) return false;
        viewer.ScrollToHorizontalOffset(target);
        return true;
    }

    /// <summary>从命中元素向上找第一个横向还能滚的 ScrollViewer（横向滚动条被 Disabled 的容器不接管，Hidden 可以）。</summary>
    private static ScrollViewer? FindHorizontallyScrollable(DependencyObject source)
    {
        for (var node = source; node is not null; node = GetParentSafe(node))
        {
            if (node is not ScrollViewer viewer) continue;
            if (viewer.ScrollableWidth <= 0) continue;
            if (viewer.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled) continue;
            return viewer;
        }
        return null;
    }

    /// <summary>
    /// 从 source 起找滚动器并滚动。找不到时若 source 位于独立弹层树（ToolTip/Popup 的视觉树不在宿主之下，
    /// 宿主的 PreviewMouseWheel 收不到里面的滚轮），关闭弹层并重定向到 <c>PlacementTarget</c> 再找一次。
    /// </summary>
    /// <returns>实际滚动的 ScrollViewer；null 表示未接管。</returns>
    private static ScrollViewer? TryScroll(DependencyObject? source, int delta, out bool redirected)
    {
        redirected = false;
        if (source is null || delta == 0) return null;

        var viewer = FindScrollable(source, delta);
        if (viewer is null)
        {
            var owner = RedirectOutOfPopup(source);
            if (owner is null) return null;
            redirected = true;
            viewer = FindScrollable(owner, delta);
            if (viewer is null) return null;
        }

        CloseOpenToolTip();
        if (IsLogicalScroller(viewer)) ScrollByRows(viewer, delta);
        else ScrollByPixels(viewer, delta);
        return viewer;
    }

    private static string Describe(ScrollViewer v) =>
        $"sv off={v.VerticalOffset:F1}/{v.ScrollableHeight:F1} {(IsLogicalScroller(v) ? "rows" : "px")}";

    /// <summary>
    /// 若 direct 位于独立弹层树中，返回弹层的归属元素（PlacementTarget）：
    /// 向上走到 <see cref="ToolTip"/> 即 Tooltip 弹层，关闭它并取其目标；
    /// 走到树顶仍是 PopupRoot 则是通用 Popup，反射取其 <c>Popup</c> 归属。
    /// </summary>
    private static DependencyObject? RedirectOutOfPopup(DependencyObject direct)
    {
        var node = direct;
        for (var i = 0; i < 64 && node is not null; i++)
        {
            if (node is ToolTip { IsOpen: true } tip)
            {
                tip.IsOpen = false;
                return tip.PlacementTarget;
            }

            var parent = GetParentSafe(node);
            if (parent is not null)
            {
                node = parent;
                continue;
            }

            // 到达视觉树顶：PopupRoot 表示独立弹层（ToolTip 已在上面拦截，其余为通用 Popup）
            if (node.GetType().Name != "PopupRoot") return null;
            var popup = node.GetType().GetProperty("Popup", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?.GetValue(node) as Popup;
            return popup?.PlacementTarget;
        }
        return null;
    }

    /// <summary>
    /// 关闭已打开的 Tooltip：滚动后指针往往停到带 Tooltip 的子元素上，约半秒后 Tooltip 以独立 Popup 弹出，
    /// 其视觉树不在主窗口之下，后续滚轮事件会被它整个吞掉——表现就是「滚一下之后滚轮没响应」。
    /// 关闭后 Tooltip 要等下次鼠标移动才会重新评估，纯滚轮不会再触发。
    /// </summary>
    private static void CloseOpenToolTip()
    {
        try
        {
            if (typeof(ToolTipService).GetField("CurrentToolTip", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                    ?.GetValue(null) is ToolTip { IsOpen: true } tip)
                tip.IsOpen = false;
        }
        catch
        {
            // 反射失败仅退化为「Tooltip 仍可能吞滚轮」的原状，不影响滚动本身
        }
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

    /// <summary>安全取父：Mouse.DirectlyOver 可能是 ContentElement（非 Visual），直接走视觉树会抛异常。</summary>
    private static DependencyObject? GetParentSafe(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node);

    /// <summary>从命中元素向上找第一个「本次方向上还能滚」的 ScrollViewer（内层优先，滚到头自动交给外层）。</summary>
    private static ScrollViewer? FindScrollable(DependencyObject source, int delta)
    {
        for (var node = source; node is not null; node = GetParentSafe(node))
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

    /// <summary>物理滚动：像素步进 + 缓动动画。以记录的目标值为基准累积，连续快滚不丢格。</summary>
    private static void ScrollByPixels(ScrollViewer viewer, int delta)
    {
        var notches = delta / (double)Mouse.MouseWheelDeltaForOneLine;
        var baseOffset = viewer.VerticalOffset;
        if (Targets.TryGetValue(viewer, out var box) && Math.Abs(box.Value - baseOffset) < 200)
            baseOffset = box.Value; // 上一段动画还没滚到位 → 以记录的目标为基准继续累积
        var target = Math.Clamp(baseOffset - notches * PixelsPerNotch, 0, viewer.ScrollableHeight);
        if (Math.Abs(target - baseOffset) < 0.1) return;

        // 每次新建动画实例：复用同一个 DoubleAnimation 反复改 From/To 在高频滚轮下不可靠。
        var animation = new DoubleAnimation(viewer.VerticalOffset, target, ScrollDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Targets.GetOrCreateValue(viewer).Value = target;
        animation.Completed += (_, _) => Targets.Remove(viewer);
        viewer.BeginAnimation(OffsetProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }
}
