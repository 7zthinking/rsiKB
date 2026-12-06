using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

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
        row.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold });
        input.Height = 32;
        input.Margin = new Thickness(0, 6, 0, 10);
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
}
