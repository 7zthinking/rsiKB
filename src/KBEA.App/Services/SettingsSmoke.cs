using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using KBEA.App.Views;
using KBEA.Core.Models;

namespace KBEA.App.Services;

/// <summary>
/// 设置窗口自检：打开设置窗口，逐个切换全部分类面板，捕获加载期异常与 XAML 解析错误。
///
/// 为什么在应用内做而不是 UIA：设置按钮位于 WindowChrome 自定义标题栏区域，
/// 外部自动化工具的鼠标点击落不到按钮上，InvokePattern 也触发不了 WPF 的 Command 绑定。
/// 在应用内直接构造 SettingsWindow 并驱动分类切换，无坐标与焦点问题。
///
/// 用法：KBEA.exe --settings-smoke [--config path]
/// 退出码 0 = 全部面板正常；1 = 有面板加载失败。输出逐面板结果。
///
/// 这是调试入口，不影响正常启动路径。
/// </summary>
internal static class SettingsSmoke
{
    /// <summary>自检要遍历的分类标签（与 SettingsWindow.xaml 的 ListBoxItem Tag 对应）。</summary>
    private static readonly string[] ExpectedTags =
    {
        "profile", "kbaccess", "model", "git", "appearance",
        "service", "organization", "plugins", "about"
    };

    public static int Run(AppConfiguration configuration, Action<string>? log = null)
    {
        var report = new List<string>();
        var failures = new List<string>();

        try
        {
            var window = new SettingsWindow(configuration, pluginPages: null, onPluginSave: null);
            // 模态 ShowDialog 会阻塞并泵消息；这里只需要构建与切换，不阻塞自检流程
            window.Show();

            var list = window.FindName("CategoryList") as ListBox;
            var host = window.FindName("ContentHost") as ContentControl;
            if (list is null || host is null)
            {
                failures.Add("未找到 CategoryList 或 ContentHost");
            }
            else
            {
                var tags = list.Items.OfType<ListBoxItem>()
                    .Select(i => i.Tag as string)
                    .Where(t => t is not null)
                    .ToList();

                foreach (var expected in ExpectedTags)
                {
                    if (!tags.Contains(expected))
                    {
                        failures.Add($"缺少分类「{expected}」");
                        continue;
                    }

                    var item = list.Items.OfType<ListBoxItem>().First(i => (i.Tag as string) == expected);
                    var title = item.Content as string ?? expected;

                    try
                    {
                        list.SelectedItem = item;
                        // 让出调度器，使面板完成布局与异步初始化
                        Pump();
                        window.UpdateLayout();
                        Pump();

                        var content = host.Content as FrameworkElement;
                        if (content is null)
                        {
                            failures.Add($"「{title}」面板未渲染出内容");
                            continue;
                        }

                        // UserControl 的 XAML 解析错误会在构造时抛，这里能走到说明已成功构造
                        var childCount = CountDescendants(content);
                        report.Add($"PASS 「{title}」 {content.GetType().Name}  子元素 {childCount} 个");
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"「{title}」加载失败：{ex.GetType().Name}: {ex.Message}");
                    }
                }
            }

            window.Close();
        }
        catch (Exception ex)
        {
            failures.Add($"设置窗口构造失败：{ex.GetType().Name}: {ex.Message}");
        }

        foreach (var line in report) log?.Invoke(line);
        foreach (var line in failures) log?.Invoke("FAIL " + line);

        return failures.Count == 0 ? 0 : 1;
    }

    /// <summary>泵空消息队列，让待处理的布局与异步回调跑完。</summary>
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static int CountDescendants(DependencyObject root)
    {
        var count = 0;
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            count++;
            var n = VisualTreeHelper.GetChildrenCount(current);
            for (var i = 0; i < n; i++) stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return count;
    }
}
