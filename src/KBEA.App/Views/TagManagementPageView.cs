using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KBEA.Core.Tags;

namespace KBEA.App.Views;

/// <summary>
/// 「标签管理」设置页的宿主侧视图构建器。
///
/// 词表按知识库存放，因此这一页必须由宿主按「当前打开的知识库」解析后交给插件挂载。
/// 视图构造留在 Views——ViewModel 只决定「有没有可用的词表/当前是哪个知识库」。
/// </summary>
public static class TagManagementPageView
{
    /// <summary>构建正常的标签管理页：顶部显示当前知识库名，下方是词表面板。</summary>
    public static object Create(ITagOperations ops, string spacePath, string spaceName)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = $"当前知识库：{spaceName}",
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 10),
            Foreground = SecondaryText()
        });
        panel.Children.Add(new TagManagerPanel(ops, spacePath));
        return panel;
    }

    /// <summary>构建提示页（插件未加载 / 未打开知识库）。</summary>
    public static object CreateMessage(string message, bool wrap = false)
    {
        var block = new TextBlock
        {
            Text = message,
            Foreground = SecondaryText()
        };
        if (wrap) block.TextWrapping = TextWrapping.Wrap;
        return block;
    }

    private static Brush SecondaryText() =>
        (Brush)Application.Current.TryFindResource("SecondaryTextBrush");
}
