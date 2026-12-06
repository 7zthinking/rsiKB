using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using KBEA.Core.Models;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「外观与行为」面板：主题切换与文件变化监听开关。
///
/// 主题下拉只列 Light / Dark 两项；HighContrast 虽已由 ThemeService 与
/// Themes/HighContrast.xaml 支持，但需经配置直接写入（见 SettingsWindow 的主题校验），
/// 未在此暴露为选项——避免用户误入后无法通过界面切回。
/// </summary>
public partial class AppearancePanel : UserControl
{
    public AppearancePanel(AppConfiguration configuration)
    {
        InitializeComponent();
        Root.Content = Build(configuration);
    }

    private static FrameworkElement Build(AppConfiguration dc)
    {
        var panel = SettingsUi.Panel();

        panel.Children.Add(SettingsUi.Title("外观与行为"));
        panel.Children.Add(SettingsUi.Hint("在这里切换主题和调整一些自动行为。",
            new Thickness(0, 0, 0, 14)));

        var themeBox = new ComboBox
        {
            ItemsSource = new[] { "Light", "Dark" },
            SelectedItem = dc.Theme,
            Width = 180,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        themeBox.SetBinding(ComboBox.SelectedItemProperty,
            new Binding(nameof(AppConfiguration.Theme))
            {
                Source = dc,
                Mode = BindingMode.TwoWay
            });
        panel.Children.Add(SettingsUi.MakeRow("主题", themeBox));

        var autoCheck = new CheckBox
        {
            Content = "监听文件变化并提示（默认不自动上传）",
            IsChecked = dc.AutoDetect,
            Margin = new Thickness(0, 10, 0, 0)
        };
        autoCheck.SetBinding(CheckBox.IsCheckedProperty,
            new Binding(nameof(AppConfiguration.AutoDetect))
            {
                Source = dc,
                Mode = BindingMode.TwoWay
            });
        panel.Children.Add(autoCheck);

        return panel;
    }
}
