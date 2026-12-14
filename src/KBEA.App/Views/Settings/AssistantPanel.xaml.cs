using System.Windows;
using System.Windows.Controls;
using KBEA.App.ViewModels;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「助手」设置面板：
/// <list type="bullet">
/// <item>静默提醒总开关（关闭后助手只保留点击展开的知识库搜索）。</item>
/// <item>列出插件声明的推送类型（id / 标题 / 类型 / 频率），逐源开关。</item>
/// </list>
/// 推送源列表来自 <see cref="AssistantViewModel.GetSources"/>（已过宿主护栏）。
/// </summary>
public partial class AssistantPanel : UserControl
{
    private readonly AssistantViewModel _assistant;
    private StackPanel _sourceHost = null!;

    public AssistantPanel(AssistantViewModel assistant)
    {
        InitializeComponent();
        _assistant = assistant;
        Root.Content = Build();
    }

    private FrameworkElement Build()
    {
        var panel = SettingsUi.Panel();

        panel.Children.Add(SettingsUi.Title("智能助手"));
        panel.Children.Add(SettingsUi.Hint(
            "右下角助手有两种模式：静默提醒（间歇气泡）与知识库搜索（点击圆钮展开对话）。" +
            "打开搜索时静默提醒自动暂停；点别处收起对话框即回到静默提醒。",
            new Thickness(0, 0, 0, 12)));

        panel.Children.Add(SettingsUi.Section("静默提醒"));
        var silentToggle = new CheckBox
        {
            Content = "开启静默提醒（间歇弹出气泡）",
            IsChecked = _assistant.SilentEnabled,
            Margin = new Thickness(0, 0, 0, 8)
        };
        silentToggle.Checked += (_, _) => _assistant.SilentEnabled = true;
        silentToggle.Unchecked += (_, _) => _assistant.SilentEnabled = false;
        panel.Children.Add(silentToggle);
        panel.Children.Add(SettingsUi.Hint(
            $"关闭后不再弹出任何气泡。开启时每条推送源至少间隔 {AssistantViewModel.MinIntervalSeconds} 秒，" +
            "推广类气泡强制标注来源插件。",
            new Thickness(0, 0, 0, 16)));

        panel.Children.Add(SettingsUi.Section("插件推送类型"));
        _sourceHost = new StackPanel();
        panel.Children.Add(_sourceHost);
        RefreshSources();

        return panel;
    }

    private void RefreshSources()
    {
        _sourceHost.Children.Clear();
        var sources = _assistant.GetSources();
        if (sources.Count == 0)
        {
            _sourceHost.Children.Add(SettingsUi.Hint("当前没有插件声明推送类型（插件需实现 IAssistantNotificationContribution 并声明 assistantnotification 能力）。"));
            return;
        }

        foreach (var source in sources)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            text.Children.Add(new TextBlock
            {
                Text = $"{source.Title}（{source.KindLabel}）",
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            text.Children.Add(SettingsUi.Mono($"{source.Id} · 每 {source.IntervalSeconds} 秒"));
            Grid.SetColumn(text, 0);
            row.Children.Add(text);

            var toggle = new CheckBox
            {
                Content = "启用",
                IsChecked = source.Enabled,
                VerticalAlignment = VerticalAlignment.Center
            };
            var id = source.Id;
            toggle.Checked += (_, _) => _assistant.SetSourceEnabled(id, true);
            toggle.Unchecked += (_, _) => _assistant.SetSourceEnabled(id, false);
            Grid.SetColumn(toggle, 1);
            row.Children.Add(toggle);

            _sourceHost.Children.Add(row);
        }
    }
}
