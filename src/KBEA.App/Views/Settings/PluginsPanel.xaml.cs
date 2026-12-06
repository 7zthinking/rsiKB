using System.Windows;
using System.Windows.Controls;
using KBEA.App.Services;
using KBEA.Core.Plugins;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「插件管理」面板：列出随程序分发的插件，支持启用/禁用与恢复发行方默认。
///
/// 开关变更只记录到 manifest（UserModified = true），实际写回 plugin.json 由
/// SettingsWindow.Save_Click 统一处理——这样「取消」能真正放弃改动。
/// 「恢复默认」则立即落盘，因为它语义上就是丢弃本机显式设置。
/// </summary>
public partial class PluginsPanel : UserControl
{
    public PluginsPanel()
    {
        InitializeComponent();
        Root.Content = BuildPluginsPanel();
    }

    /// <summary>
    /// 凭证管理区：先展示 credential.helper 配置；已保存凭证分两组——
    /// 优先展示「工作空间远程仓库」涉及的凭证（标明来源空间），其余收在「其他凭证」折叠区。
    /// </summary>
    /// <summary>凭证卡片（与「关于我们」同视觉）：标题行为仓库地址，说明行为凭证内容（用户名）+ 来源空间 + 最后写入时间，底部删除按钮。</summary>
    /// <summary>大模型设置（LLM 端点与默认模型名）。</summary>
    /// <summary>
    /// P5 插件管理页：列出已发现的插件（名称/版本/能力/加载状态）+ 启用开关。
    /// 开关变更在「保存设置」时写回各自 plugin.json 的 enabled 字段；禁用/启用需重启后生效
    /// （插件 ALC 不可热卸载，见 src/KBEA.Core/Plugins/PluginLoader.cs 的 PluginLoadContext 注释）。
    /// </summary>
    private FrameworkElement BuildPluginsPanel()
    {
        var panel = new StackPanel();

        panel.Children.Add(SettingsUi.Title("插件管理"));
        panel.Children.Add(SettingsUi.Hint(
            "在此启用或禁用随程序分发的插件。保存设置后写入各插件目录的 plugin.json，重启应用后生效。",
            new Thickness(0, 0, 0, 14)));

        var statuses = PluginBridge.GetPluginStatuses();
        if (statuses.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "未发现插件。插件位于程序目录下的 plugins/ 子目录中。",
                Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush")
            });
            return panel;
        }

        foreach (var status in statuses)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel();
            info.Children.Add(new TextBlock
            {
                Text = $"{status.Name}  v{status.Version}",
                FontWeight = FontWeights.SemiBold
            });
            info.Children.Add(new TextBlock
            {
                Text = $"{status.Id} · 能力：{status.Capabilities} · {status.Status}",
                Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });
            info.Children.Add(new TextBlock
            {
                Text = $"启用来源：{status.EnableSourceText}",
                Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush"),
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0)
            });
            Grid.SetColumn(info, 0);

            // 恢复发行方默认：清除用户显式选择，回到策略/清单自带的默认值
            var toggle = new CheckBox
            {
                Content = "启用",
                IsChecked = status.Enabled,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = status
            };
            // 变更记录到 manifest（保存时统一写回 plugin.json）
            toggle.Checked += (_, _) => { status.Manifest.Enabled = true; status.Manifest.UserModified = true; };
            toggle.Unchecked += (_, _) => { status.Manifest.Enabled = false; status.Manifest.UserModified = true; };

            var reset = new Button
            {
                Content = "恢复默认",
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(8, 2, 8, 2),
                ToolTip = "清除本机对该插件的显式设置，回到发行方策略或插件自带的默认值",
                Tag = status
            };
            reset.Click += (_, _) => ResetPluginToDefault(status, toggle);
            Grid.SetColumn(reset, 1);
            Grid.SetColumn(toggle, 2);

            row.Children.Add(info);
            row.Children.Add(reset);
            row.Children.Add(toggle);
            panel.Children.Add(row);
        }

        var tip = new Border
        {
            Background = (System.Windows.Media.Brush)FindResource("AccentSoftBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 12, 0, 0)
        };
        tip.Child = new TextBlock
        {
            Text = "提示：插件的启用状态保存在其 plugin.json 中。禁用后重启应用不再加载该插件（工具栏按钮、扩展点一并消失）。发行方可在程序目录的 plugins.defaults.json 中预设默认启用的插件；用户在此处的显式选择优先于该预设，可用「恢复默认」清除。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush")
        };
        panel.Children.Add(tip);

        return panel;
    }

    /// <summary>「恢复默认」：清除用户对该插件的显式设置，回到发行方策略或插件自带的默认值。</summary>
    private void ResetPluginToDefault(PluginStatusVm status, CheckBox toggle)
    {
        try
        {
            KBEA.Core.Plugins.PluginCatalog.ResetToDefault(status.Manifest);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), $"恢复默认失败：{ex.Message}", "插件管理", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // 勾选框同步到策略给出的状态
        toggle.IsChecked = status.Enabled;
    }

}
