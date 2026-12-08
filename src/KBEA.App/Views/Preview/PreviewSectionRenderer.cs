using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using KBEA.App.Controls;
using KBEA.App.Services;
using KBEA.App.Views.Settings;
using KBEA.Core.Plugins;

namespace KBEA.App.Views.Preview;

/// <summary>
/// 预览面板插件段落渲染器：把护栏收敛后的 <see cref="PreviewElement"/> 树画成与内置段落同一样式的卡片。
/// <para>
/// 外壳（背景 / 圆角 / 内边距 / 标题）永远由宿主提供——插件内容跳不出外壳；
/// 样式一律引用宿主主题资源（<c>PreviewCard</c> / <c>PreviewChip</c> 等），深浅主题自动跟随。
/// 回调异常被隔离：插件按钮抛异常只写诊断日志，不会让预览面板崩掉。
/// </para>
/// </summary>
public static class PreviewSectionRenderer
{
    /// <summary>渲染一个插件段落（含卡片外壳与标题）。</summary>
    public static FrameworkElement Render(PreviewPlannedSection planned)
    {
        var section = planned.Section;
        var content = new StackPanel();

        if (!string.IsNullOrWhiteSpace(section.Title))
            content.Children.Add(new TextBlock
            {
                Text = section.Title,
                Style = Resource("PreviewSectionTitle") as Style,
                Margin = new Thickness(0, 0, 0, 8),
            });

        var body = BuildElementList(section.Content, planned.PluginDirectory);
        if (body is not null) content.Children.Add(body);

        return new Border
        {
            Style = Resource("PreviewCard") as Style,
            Child = content,
        };
    }

    // ==================== 元素树 ====================

    private static StackPanel BuildElementList(IReadOnlyList<PreviewElement> elements, string? pluginDirectory)
    {
        if (elements.Count == 0) return new StackPanel();

        var panel = new StackPanel();
        foreach (var element in elements)
        {
            var rendered = BuildElement(element, pluginDirectory);
            if (rendered is null) continue;
            panel.Children.Add(rendered);
        }
        return panel;
    }

    private static FrameworkElement? BuildElement(PreviewElement element, string? pluginDirectory) => element switch
    {
        PreviewText text => BuildText(text),
        PreviewKeyValue pair => BuildKeyValue(pair),
        PreviewChips chips => BuildChips(chips),
        PreviewLinkElement link => BuildHyperlink(link.Label, link.Url, link.Icon),
        PreviewButtonElement button => BuildButton(button),
        PreviewImage image => BuildImage(image, pluginDirectory),
        PreviewRow row => BuildRow(row, pluginDirectory),
        PreviewColumn column => BuildColumn(column, pluginDirectory),
        PreviewSpacer spacer => new Border { Height = Math.Max(0, spacer.Height) },
        PreviewDivider => new Border
        {
            Height = 1,
            Background = Brush("BorderBrush"),
            Margin = new Thickness(0, 6, 0, 6),
        },
        _ => null,
    };

    private static FrameworkElement BuildText(PreviewText text)
    {
        var size = text.Size switch
        {
            PreviewTextSize.Caption => 11.0,
            PreviewTextSize.Subtitle => 12.5,
            _ => 12.0,
        };
        return new TextBlock
        {
            Text = text.Value,
            FontSize = size,
            FontWeight = text.Size == PreviewTextSize.Subtitle ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = text.IsSecondary ? Brush("SecondaryTextBrush") : Brush("TextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4),
        };
    }

    private static FrameworkElement BuildKeyValue(PreviewKeyValue pair)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var label = new TextBlock
        {
            Text = pair.Name,
            Style = Resource("PreviewFieldLabel") as Style,
        };
        Grid.SetColumn(label, 0);
        grid.Children.Add(label);

        var value = new TextBlock
        {
            Text = pair.Value,
            Style = Resource("PreviewFieldValue") as Style,
        };
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);

        return grid;
    }

    private static FrameworkElement BuildChips(PreviewChips chips)
    {
        var panel = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        foreach (var chip in chips.Items)
        {
            var border = new Border { Style = Resource("PreviewChip") as Style };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            if (!string.IsNullOrWhiteSpace(chip.Namespace))
                row.Children.Add(new TextBlock
                {
                    Text = chip.Namespace,
                    FontSize = 10,
                    Margin = new Thickness(0, 0, 3, 0),
                    Foreground = Brush("SecondaryTextBrush"),
                });
            row.Children.Add(new TextBlock { Text = chip.Text, FontSize = 11 });
            border.Child = row;
            panel.Children.Add(border);
        }
        return panel;
    }

    private static FrameworkElement BuildRow(PreviewRow row, string? pluginDirectory)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 4),
        };
        foreach (var child in row.Children)
        {
            var rendered = BuildElement(child, pluginDirectory);
            if (rendered is null) continue;
            if (panel.Children.Count > 0) rendered.Margin = new Thickness(row.Spacing, 0, 0, 0);
            panel.Children.Add(rendered);
        }
        return panel;
    }

    private static FrameworkElement BuildColumn(PreviewColumn column, string? pluginDirectory)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        foreach (var child in column.Children)
        {
            var rendered = BuildElement(child, pluginDirectory);
            if (rendered is null) continue;
            if (panel.Children.Count > 0) rendered.Margin = new Thickness(0, column.Spacing, 0, 0);
            panel.Children.Add(rendered);
        }
        return panel;
    }

    private static FrameworkElement BuildHyperlink(string label, string url, ToolbarIcon icon)
    {
        var link = new Hyperlink(new Run(label)) { NavigateUri = new Uri(url) };
        link.RequestNavigate += (_, e) =>
        {
            e.Handled = true;
            OpenUrl(url);
        };

        var text = new TextBlock { Margin = new Thickness(0, 0, 0, 4), FontSize = 12 };
        text.Inlines.Add(link);

        var iconElement = BuildIcon(icon);
        if (iconElement is null) return text;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        iconElement.Margin = new Thickness(0, 0, 4, 0);
        row.Children.Add(iconElement);
        row.Children.Add(text);
        return row;
    }

    private static FrameworkElement BuildButton(PreviewButtonElement element)
    {
        var button = new Button
        {
            Content = element.Label,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        if (element.Style == AboutButtonStyle.Primary
            && Application.Current?.TryFindResource("PrimaryButton") is Style primary)
        {
            button.Style = primary;
        }
        else if (Application.Current?.TryFindResource("ToolbarButton") is Style secondary)
        {
            button.Style = secondary;
        }

        button.Click += (_, _) =>
        {
            try { element.Invoke(); }
            catch (Exception ex) { DiagLog.Exception($"预览段落按钮「{element.Label}」执行失败", ex); }
        };
        return button;
    }

    private static FrameworkElement? BuildImage(PreviewImage image, string? pluginDirectory)
    {
        if (!AboutContentGuard.TryResolvePluginAsset(pluginDirectory, image.RelativePath, out var fullPath, out _)) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = (int)Math.Max(1, Math.Min(image.Width, PreviewContentGuard.MaxImageSize));
            bitmap.UriSource = new Uri(fullPath);
            bitmap.EndInit();
            bitmap.Freeze();
            return new Image
            {
                Source = bitmap,
                Width = image.Width,
                Height = image.Height,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 0, 4),
            };
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or System.IO.IOException)
        {
            DiagLog.Exception($"预览段落图片「{image.RelativePath}」加载失败", ex);
            return null;
        }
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

    // ==================== 资源与工具 ====================

    private static object? Resource(string key) => Application.Current?.TryFindResource(key);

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
