using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace KBEA.App.Views.Preview;

/// <summary>
/// 预览面板段落容器：把子元素按 <see cref="OrderProperty"/>（小者在前）纵向堆叠。
/// <para>
/// 内置段落（基本信息 / WIKI 信息 / 插件字段 / 预览）与插件段落是同一批子元素，
/// 顺序完全由 <see cref="PreviewLayout"/> 的布局结果决定——宿主在选中文件变化时
/// 写入各段的 <see cref="SectionIdProperty"/> / <see cref="OrderProperty"/> 并增删插件段。
/// 基本信息由布局引擎固定为最小 Order，因此永远排第一。
/// </para>
/// </summary>
public sealed class PreviewSectionPanel : Panel
{
    /// <summary>段落稳定 id（宿主调试与增删插件段时用）。</summary>
    public static readonly DependencyProperty SectionIdProperty = DependencyProperty.RegisterAttached(
        "SectionId", typeof(string), typeof(PreviewSectionPanel), new PropertyMetadata(string.Empty));

    /// <summary>排序权重（小者在前）；相同权重按加入顺序稳定排序。</summary>
    public static readonly DependencyProperty OrderProperty = DependencyProperty.RegisterAttached(
        "Order", typeof(int), typeof(PreviewSectionPanel), new PropertyMetadata(0));

    /// <summary>标记该子元素是宿主插入的插件段落（重建时整体清除）。</summary>
    public static readonly DependencyProperty IsPluginSectionProperty = DependencyProperty.RegisterAttached(
        "IsPluginSection", typeof(bool), typeof(PreviewSectionPanel), new PropertyMetadata(false));

    public static string GetSectionId(DependencyObject element) => (string)element.GetValue(SectionIdProperty);
    public static void SetSectionId(DependencyObject element, string value) => element.SetValue(SectionIdProperty, value);

    public static int GetOrder(DependencyObject element) => (int)element.GetValue(OrderProperty);
    public static void SetOrder(DependencyObject element, int value) => element.SetValue(OrderProperty, value);

    public static bool GetIsPluginSection(DependencyObject element) => (bool)element.GetValue(IsPluginSectionProperty);
    public static void SetIsPluginSection(DependencyObject element, bool value) => element.SetValue(IsPluginSectionProperty, value);

    /// <summary>按 Order 稳定排序后的可见子元素。</summary>
    private UIElement[] Ordered()
    {
        return Children.OfType<UIElement>()
            .Select((element, index) => (element, index))
            .Where(pair => pair.element.Visibility != Visibility.Collapsed)
            .OrderBy(pair => GetOrder(pair.element))
            .ThenBy(pair => pair.index)
            .Select(pair => pair.element)
            .ToArray();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        var total = 0.0;
        var widest = width;

        foreach (var child in Ordered())
        {
            child.Measure(new Size(width, double.PositiveInfinity));
            total += child.DesiredSize.Height;
            if (child.DesiredSize.Width > widest) widest = child.DesiredSize.Width;
        }

        return new Size(widest, total);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var top = 0.0;
        foreach (var child in Ordered())
        {
            var height = child.DesiredSize.Height;
            child.Arrange(new Rect(0, top, finalSize.Width, height));
            top += height;
        }
        return finalSize;
    }
}
