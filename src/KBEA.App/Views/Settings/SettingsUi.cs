using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using KBEA.App.Services;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 设置面板的共享构件工厂。
///
/// 拆分 SettingsWindow 前，9 个面板各自用 `new TextBlock { FontSize = 18, ... }` 拼标题，
/// 字号/字重/间距散写在 1389 行里（18 出现 7 次、14 出现 5 次、11 出现 7 次）。
/// 收拢到这里后改一处即可全局生效，且新增面板不会再各写各的。
///
/// 只做「重复的、纯样式的」构件；面板特有的业务结构仍留在各自 UserControl 里。
/// </summary>
internal static class SettingsUi
{
    // 字号三档（与 wpf-ui-guidelines 的紧凑型视觉 token 对齐）
    private const double FontSizeTitle = 18;      // 面板标题
    private const double FontSizeSection = 14;    // 区块标题
    private const double FontSizeHint = 11;       // 辅助说明

    /// <summary>面板标题（每个面板首行）。</summary>
    public static TextBlock Title(string text) => new()
    {
        Text = text,
        FontSize = FontSizeTitle,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 0, 0, 12)
    };

    /// <summary>区块标题（面板内的分组）。</summary>
    public static TextBlock Section(string text) => new()
    {
        Text = text,
        FontSize = FontSizeSection,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 0, 0, 8)
    };

    /// <summary>辅助说明（次要色，自动换行）。</summary>
    public static TextBlock Hint(string text, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = FontSizeHint,
        TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)Application.Current.FindResource("SecondaryTextBrush"),
        Margin = margin ?? new Thickness(0, 0, 0, 12)
    };

    /// <summary>等宽代码块（凭证配置、端口等）。</summary>
    public static TextBlock Mono(string text) => new()
    {
        Text = text,
        FontFamily = new FontFamily("Consolas"),
        FontSize = FontSizeHint,
        TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)Application.Current.FindResource("SecondaryTextBrush")
    };

    /// <summary>面板根容器（纵向堆叠）。</summary>
    public static StackPanel Panel() => new() { Margin = new Thickness(0) };

    /// <summary>「标签 + 输入框」一行。统一高度 32 与外边距，避免各面板各写各的。</summary>
    public static StackPanel MakeRow(string label, Control input)
    {
        var row = new StackPanel();
        row.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 1) });
        input.Height = 32;
        input.Margin = new Thickness(0, 6, 0, 12);
        row.Children.Add(input);
        return row;
    }

    /// <summary>「标签 + 输入框 + 浏览按钮」一行（路径选择用）。</summary>
    public static StackPanel MakeBrowseRow(string label, TextBox textBox, RoutedEventHandler browseHandler)
    {
        var row = new StackPanel();
        row.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold });

        var inputRow = new Grid();
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        textBox.Height = 32;
        textBox.Margin = new Thickness(0, 6, 8, 10);
        Grid.SetColumn(textBox, 0);

        var btn = new Button
        {
            Content = "浏览",
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 6, 0, 10)
        };
        btn.Click += browseHandler;
        Grid.SetColumn(btn, 1);

        inputRow.Children.Add(textBox);
        inputRow.Children.Add(btn);
        row.Children.Add(inputRow);

        return row;
    }

    /// <summary>
    /// 数字输入行：TextBox 绑定数值配置项（WPF 默认转换器，非法输入保持原值）。
    /// 「组织与共享」与「知识访问」两个面板共用。
    /// </summary>
    public static FrameworkElement MakeNumberRow(string label, string propertyName, object source, string hint)
    {
        var box = new TextBox();
        box.SetBinding(TextBox.TextProperty,
            new System.Windows.Data.Binding(propertyName)
            {
                UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged,
                Source = source
            });
        box.Height = 32;
        box.HorizontalAlignment = HorizontalAlignment.Left;
        box.Width = 140;

        var row = new StackPanel();
        row.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold });
        box.Margin = new Thickness(0, 6, 0, 2);
        row.Children.Add(box);
        row.Children.Add(Hint(hint, new Thickness(0, 0, 0, 12)));
        return row;
    }

    /// <summary>
    /// 信息卡片（标题 + 可选版本/右侧标签 + 说明 + 可选底部控件）。
    /// 「Git 凭证」与「关于我们」共用同一视觉，故放在共享层。
    /// </summary>
    public static FrameworkElement MakeCard(
        string title,
        string? version,
        string description,
        string? linkUrl,
        FrameworkElement? footer = null,
        string? rightLabel = null)
    {
        var content = new StackPanel();

        // 标题行：标题（左）+ 版本（右）
        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (!string.IsNullOrEmpty(linkUrl))
        {
            var linkBlock = new TextBlock();
            var hyperlink = new Hyperlink { NavigateUri = new Uri(linkUrl) };
            hyperlink.Inlines.Add(new Run(title) { FontWeight = FontWeights.SemiBold });
            hyperlink.RequestNavigate += (s, e) =>
            {
                try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
                catch { /* 忽略：浏览器打不开不是设置窗口的错误 */ }
                e.Handled = true;
            };
            linkBlock.Inlines.Add(hyperlink);
            Grid.SetColumn(linkBlock, 0);
            titleRow.Children.Add(linkBlock);
        }
        else
        {
            var titleBlock = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold };
            Grid.SetColumn(titleBlock, 0);
            titleRow.Children.Add(titleBlock);
        }

        var rightLabelText = rightLabel
            ?? (version is null ? null : version.StartsWith('v') ? version : $"版本 {version}");
        if (!string.IsNullOrEmpty(rightLabelText))
        {
            var verBlock = new TextBlock
            {
                Text = rightLabelText,
                Foreground = (Brush)Application.Current.FindResource("SecondaryTextBrush"),
                FontSize = FontSizeHint,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(verBlock, 1);
            titleRow.Children.Add(verBlock);
        }
        content.Children.Add(titleRow);

        content.Children.Add(Hint(description, new Thickness(0)));

        if (footer is not null) content.Children.Add(footer);

        return new Border
        {
            Background = (Brush)Application.Current.FindResource("CardBackground"),
            BorderBrush = (Brush)Application.Current.FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 10),
            Child = content
        };
    }

    public static StackPanel AddCard(StackPanel parent, string title, string subtitle)
    {
        var inner = new StackPanel { Margin = new Thickness(16, 12, 16, 14) };
        inner.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold
        });
        inner.Children.Add(new TextBlock
        {
            Text = subtitle,
            Foreground = SecondaryText(),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 8)
        });
        parent.Children.Add(new Border
        {
            Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("PanelBackground")!,
            BorderBrush = (System.Windows.Media.Brush)Application.Current.TryFindResource("BorderBrush")!,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 12),
            Child = inner
        });
        return inner;
    }

    /// <summary>分层引导标题：编号徽章 + 层名 + 一句说明（视觉引导第二层）。</summary>
    public static StackPanel MakeStepTitle(string badge, string title, string hint)
    {
        var badgeBorder = new Border
        {
            Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("AccentSoftBrush")!,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = badge,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)Application.Current.TryFindResource("AccentBrush")!
            }
        };
        return new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0, 12, 0, 2),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { badgeBorder, new TextBlock { Text = "  " + title, FontWeight = FontWeights.SemiBold } }
                },
                new TextBlock
                {
                    Text = hint,
                    Foreground = SecondaryText(),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                }
            }
        };
    }

    /// <summary>二级说明文字颜色（卡片内的小字提示）。</summary>
    public static System.Windows.Media.Brush SecondaryText() =>
        (System.Windows.Media.Brush)Application.Current.TryFindResource("SecondaryTextBrush")!;

    public static Button MakeLinkButton(string text, Action? onClick = null)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        if (onClick is not null) button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>后台线程把内容写入剪贴板并反馈按钮文案。剪贴板操作必须离开 UI 线程（见 ClipboardHelper 注释）。</summary>
    public static async void StartCopy(Button button, Func<string> builder, string normalText, string doneText, string failText)
    {
        button.IsEnabled = false;
        button.Content = "复制中…";
        var payload = builder();
        var owner = Application.Current?.MainWindow;
        var error = await Task.Run(() => ClipboardHelper.TrySetText(payload, ClipboardHelper.GetWindowHandle(owner)));
        button.IsEnabled = true;
        button.Content = error is null ? doneText : $"{failText}（剪贴板被占用）";
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => { button.Content = normalText; timer.Stop(); };
        timer.Start();
    }

    /// <summary>复制按钮：点击把 builder 产物写入剪贴板并短暂显示「已复制 ✓」。</summary>
    public static Button MakeCopyButton(string text, Func<string> builder, string normalText)
    {
        var button = MakeLinkButton(text);
        button.Click += (_, _) => StartCopy(button, builder, normalText, "已复制 ✓", "复制失败");
        return button;
    }
}
