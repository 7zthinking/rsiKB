using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using KBEA.App.Controls;
using KBEA.App.Services;
using KBEA.Core.Plugins;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「关于我们」卡片渲染器：把护栏收敛后的 <see cref="AboutCardInfo"/> 画成卡片。
/// <para>
/// 两条路径：<see cref="AboutCardInfo.Content"/> 非空走 L2 元素树，否则走 L1 默认模板
/// （图标 + 标题/版本/徽标 + 描述 + 链接 + 动作与 ★ 按钮）。
/// 卡片外壳（背景 / 圆角 / 内边距）永远由宿主提供——插件内容跳不出外壳。
/// </para>
/// 颜色一律走主题资源（<c>TryFindResource</c>），主题切换由 AboutPanel 整体重建来跟随。
/// </summary>
public static class AboutCardRenderer
{
    /// <summary>
    /// 渲染一张卡片（含外壳）。
    /// </summary>
    /// <param name="planned">布局后的卡片。</param>
    /// <param name="hostFooter">
    /// 宿主自己追加的页脚（仅宿主可信内容用，例如主卡片的「检查更新」）。
    /// 插件内容永远走护栏收敛后的字段/元素树。
    /// </param>
    public static FrameworkElement Render(AboutPlannedCard planned, FrameworkElement? hostFooter = null)
    {
        var card = planned.Card;
        var content = card.Content is { Count: > 0 }
            ? BuildElementList(card.Content, planned.PluginDirectory)
            : BuildTemplate(card, planned.PluginDirectory);

        if (hostFooter is not null) content.Children.Add(hostFooter);

        return new Border
        {
            Background = Brush("CardBackground"),
            BorderBrush = Brush("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 10),
            Child = content,
        };
    }

    // ==================== L1 默认模板 ====================

    private static StackPanel BuildTemplate(AboutCardInfo card, string? pluginDirectory)
    {
        var content = new StackPanel();
        content.Children.Add(BuildTitleRow(card, pluginDirectory));

        if (!string.IsNullOrWhiteSpace(card.Description))
            content.Children.Add(new TextBlock
            {
                Text = card.Description,
                Foreground = Brush("SecondaryTextBrush"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
            });

        if (card.Links is { Count: > 0 })
        {
            var links = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var link in card.Links)
            {
                var element = BuildHyperlink(link.Label, link.Url, link.Icon);
                element.Margin = new Thickness(0, 0, 12, 4);
                links.Children.Add(element);
            }
            content.Children.Add(links);
        }

        var footer = BuildFooter(card);
        if (footer is not null) content.Children.Add(footer);

        return content;
    }

    private static FrameworkElement BuildTitleRow(AboutCardInfo card, string? pluginDirectory)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 0 图标
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 1 标题 + 徽标
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 2 ★ 药丸
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 3 弹性留白
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 4 版本

        var icon = BuildCardIcon(card, pluginDirectory);
        if (icon is not null)
        {
            icon.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(icon, 0);
            row.Children.Add(icon);
        }

        var titleCell = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(card.LinkUrl))
            titleCell.Children.Add(BuildHyperlink(card.Title, card.LinkUrl, ToolbarIcon.None, bold: true));
        else
            titleCell.Children.Add(new TextBlock
            {
                Text = card.Title,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });

        foreach (var badge in card.Badges)
        {
            var element = BuildBadge(badge.Text, badge.Tone);
            element.Margin = new Thickness(8, 0, 0, 0);
            titleCell.Children.Add(element);
        }

        Grid.SetColumn(titleCell, 1);
        row.Children.Add(titleCell);

        // ★ 紧跟标题（留一点空隙），版本号推到行尾；主按钮视觉权重留给「检查更新」等动作
        var star = BuildStarButton(card.StarRepo);
        if (star is not null)
        {
            star.Margin = new Thickness(14, 0, 0, 0);
            Grid.SetColumn(star, 2);
            row.Children.Add(star);
        }

        var versionText = string.IsNullOrWhiteSpace(card.Version)
            ? null
            : card.Version.StartsWith('v') ? card.Version : $"版本 {card.Version}";
        if (!string.IsNullOrEmpty(versionText))
        {
            var version = new TextBlock
            {
                Text = versionText,
                Foreground = Brush("SecondaryTextBrush"),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            Grid.SetColumn(version, 4);
            row.Children.Add(version);
        }

        return row;
    }

    private static FrameworkElement? BuildFooter(AboutCardInfo card)
    {
        var actions = new List<AboutAction>(card.Actions);
        // 旧版单动作字段：Actions 为空时退化成它（既有插件零改动）
        if (actions.Count == 0 && !string.IsNullOrWhiteSpace(card.ActionLabel) && card.Action is not null)
            actions.Add(new AboutAction(card.ActionLabel!, card.Action, AboutButtonStyle.Primary));

        if (actions.Count == 0) return null;

        var footer = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var action in actions)
        {
            var button = BuildButton(action.Label, action.Invoke, action.Style, action.Icon);
            button.Margin = new Thickness(0, 0, 8, 0);
            footer.Children.Add(button);
        }
        return footer;
    }

    // ==================== L2 元素树 ====================

    private static StackPanel BuildElementList(IReadOnlyList<AboutElement> elements, string? pluginDirectory)
    {
        var panel = new StackPanel();
        foreach (var element in elements)
        {
            var rendered = BuildElement(element, pluginDirectory);
            if (rendered is null) continue;
            panel.Children.Add(rendered);
        }
        return panel;
    }

    private static FrameworkElement? BuildElement(AboutElement element, string? pluginDirectory) => element switch
    {
        AboutText text => BuildText(text),
        AboutLinkElement link => BuildHyperlink(link.Label, link.Url, link.Icon),
        AboutButtonElement button => BuildButton(button.Label, button.Invoke, button.Style, button.Icon),
        AboutImage image => BuildImage(image.RelativePath, pluginDirectory, image.Width, image.Height),
        AboutBadgeElement badge => BuildBadge(badge.Text, badge.Tone),
        AboutRow row => BuildRow(row, pluginDirectory),
        AboutColumn column => BuildColumn(column, pluginDirectory),
        AboutSpacer spacer => new Border { Height = Math.Max(0, spacer.Height) },
        AboutDivider => new Border
        {
            Height = 1,
            Background = Brush("BorderBrush"),
            Margin = new Thickness(0, 8, 0, 8),
        },
        _ => null,
    };

    private static FrameworkElement BuildRow(AboutRow row, string? pluginDirectory)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        for (var i = 0; i < row.Children.Count; i++)
        {
            var child = BuildElement(row.Children[i], pluginDirectory);
            if (child is null) continue;
            if (panel.Children.Count > 0) child.Margin = new Thickness(row.Spacing, 0, 0, 0);
            child.VerticalAlignment = VerticalAlignment.Center;
            panel.Children.Add(child);
        }
        return panel;
    }

    private static FrameworkElement BuildColumn(AboutColumn column, string? pluginDirectory)
    {
        var panel = new StackPanel();
        for (var i = 0; i < column.Children.Count; i++)
        {
            var child = BuildElement(column.Children[i], pluginDirectory);
            if (child is null) continue;
            if (panel.Children.Count > 0) child.Margin = new Thickness(0, column.Spacing, 0, 0);
            panel.Children.Add(child);
        }
        return panel;
    }

    private static FrameworkElement BuildText(AboutText text)
    {
        var (size, weight) = text.Size switch
        {
            AboutTextSize.Caption => (11.0, FontWeights.Normal),
            AboutTextSize.Subtitle => (13.5, FontWeights.SemiBold),
            AboutTextSize.Title => (15.0, FontWeights.SemiBold),
            _ => (12.0, FontWeights.Normal),
        };
        return new TextBlock
        {
            Text = text.Value,
            FontSize = size,
            FontWeight = weight,
            Foreground = text.IsSecondary ? Brush("SecondaryTextBrush") : Brush("TextBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
    }

    // ==================== 原子控件 ====================

    private static FrameworkElement BuildHyperlink(string label, string url, ToolbarIcon icon, bool bold = false)
    {
        var block = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var hyperlink = new Hyperlink { NavigateUri = new Uri(url) };
        var iconImage = BuildIcon(icon);
        if (iconImage is not null)
            hyperlink.Inlines.Add(new InlineUIContainer(iconImage) { BaselineAlignment = BaselineAlignment.Center });
        hyperlink.Inlines.Add(new Run(label) { FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal });
        hyperlink.RequestNavigate += (_, e) =>
        {
            OpenUrl(e.Uri.AbsoluteUri);
            e.Handled = true;
        };
        block.Inlines.Add(hyperlink);
        return block;
    }

    private static Button BuildButton(string label, Action invoke, AboutButtonStyle style, ToolbarIcon icon)
    {
        var button = new Button
        {
            MinWidth = 96,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ApplyButtonStyle(button, style);

        var iconImage = BuildIcon(icon);
        if (iconImage is null)
        {
            button.Content = label;
        }
        else
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(iconImage);
            content.Children.Add(new TextBlock { Text = label, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            button.Content = content;
        }

        button.Click += (_, _) =>
        {
            try { invoke(); }
            catch (Exception ex) { DiagLog.Exception($"关于卡片动作「{label}」执行失败", ex); }
        };
        return button;
    }

    private static void ApplyButtonStyle(Button button, AboutButtonStyle style)
    {
        switch (style)
        {
            case AboutButtonStyle.Primary:
                if (Application.Current.TryFindResource("PrimaryButton") is Style primary) button.Style = primary;
                break;
            case AboutButtonStyle.Ghost:
                button.Background = Brushes.Transparent;
                button.BorderThickness = new Thickness(0);
                button.Foreground = Brush("AccentBrush");
                break;
            default:
                if (Application.Current.TryFindResource("ToolbarButton") is Style secondary) button.Style = secondary;
                break;
        }
    }

    /// <summary>
    /// ★ 药丸按钮：★ 图标常驻，star 数到达后以徽标形式补在右侧（未取到数就退化成纯 ★）。
    /// 点击用系统浏览器打开仓库页——应用不代用户 star。
    /// </summary>
    private static Button? BuildStarButton(string? repoSlug)
    {
        var url = GitHubStarService.RepoUrl(repoSlug);
        if (url is null || repoSlug is null) return null;

        var glyph = new TextBlock
        {
            Text = "★",
            FontSize = 12.5,
            Foreground = Brush("WarningBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var countText = new TextBlock
        {
            Text = "Star",
            FontSize = 11.5,
            Foreground = Brush("SecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var countChip = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = Brush("HoverBrush"),
            Padding = new Thickness(5, 0, 5, 0),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = countText,
        };

        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(glyph);
        content.Children.Add(countChip);

        var button = new Button
        {
            Content = content,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = $"在 GitHub 上查看 {repoSlug}",
        };
        if (Application.Current.TryFindResource("StarPillButton") is Style style) button.Style = style;
        button.Click += (_, _) => OpenUrl(url);

        var dispatcher = Application.Current?.Dispatcher;
        _ = GitHubStarService.GetStarsAsync(repoSlug).ContinueWith(task =>
        {
            // 只在正常完成时读 Result：任务异常时读 Result 会在续体里再抛一次
            if (task.Status != TaskStatus.RanToCompletion || task.Result is not int count || dispatcher is null) return;
            try
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    countText.Text = GitHubStarService.FormatCount(count);
                    countText.Foreground = Brush("TextBrush");
                    countChip.Visibility = Visibility.Visible;
                    button.ToolTip = $"在 GitHub 上查看 {repoSlug}（{count} stars）";
                }));
            }
            catch (Exception ex) when (ex is InvalidOperationException or TaskCanceledException)
            {
                // 面板已关闭 / 应用正在退出：忽略
            }
        }, TaskScheduler.Default);

        return button;
    }

    private static FrameworkElement BuildBadge(string text, AboutTone tone)
    {
        var toneBrush = Brush(ToneKey(tone));
        return new Border
        {
            CornerRadius = new CornerRadius(3),
            BorderBrush = toneBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                Foreground = toneBrush,
            },
        };
    }

    private static FrameworkElement? BuildCardIcon(AboutCardInfo card, string? pluginDirectory)
    {
        if (card.Icon != ToolbarIcon.None) return BuildIcon(card.Icon);
        if (string.IsNullOrWhiteSpace(card.IconImagePath)) return null;
        return BuildImage(card.IconImagePath!, pluginDirectory, 20, 20);
    }

    private static Image? BuildIcon(ToolbarIcon icon)
    {
        var source = ToolbarIconLibrary.Create(icon, TextColor());
        return source is null
            ? null
            : new Image
            {
                Source = source,
                Width = ToolbarIconLibrary.Size,
                Height = ToolbarIconLibrary.Size,
                VerticalAlignment = VerticalAlignment.Center,
            };
    }

    private static FrameworkElement? BuildImage(string relativePath, string? pluginDirectory, double width, double height)
    {
        if (!AboutContentGuard.TryResolvePluginAsset(pluginDirectory, relativePath, out var fullPath, out _)) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = (int)Math.Max(1, Math.Min(width, AboutContentGuard.MaxImageSize));
            bitmap.UriSource = new Uri(fullPath);
            bitmap.EndInit();
            bitmap.Freeze();
            return new Image
            {
                Source = bitmap,
                Width = width,
                Height = height,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or System.IO.IOException)
        {
            DiagLog.Exception($"关于卡片图片「{relativePath}」加载失败", ex);
            return null;
        }
    }

    // ==================== 资源与工具 ====================

    private static string ToneKey(AboutTone tone) => tone switch
    {
        AboutTone.Info => "AccentBrush",
        AboutTone.Success => "SuccessBrush",
        AboutTone.Warning => "WarningBrush",
        _ => "SecondaryTextBrush",
    };

    private static Brush Brush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;

    private static Color TextColor() =>
        Application.Current?.TryFindResource("TextBrush") is SolidColorBrush brush ? brush.Color : Colors.Black;

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { DiagLog.Exception($"打开链接失败：{url}", ex); }
    }
}
