using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using KBEA.Core.Models;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「个人信息」面板：机器 ID（只读）与显示名称。
///
/// 纯视图——直接绑定宿主传入的 <see cref="AppConfiguration"/> 深拷贝，无独立 VM 状态。
/// 保存由 SettingsWindow.Save_Click 统一回写原配置，本面板不落盘。
/// </summary>
public partial class ProfilePanel : UserControl
{
    public ProfilePanel(AppConfiguration configuration)
    {
        InitializeComponent();
        Root.Content = Build(configuration);
    }

    private static FrameworkElement Build(AppConfiguration dc)
    {
        var panel = SettingsUi.Panel();

        panel.Children.Add(SettingsUi.Title("个人信息"));
        panel.Children.Add(SettingsUi.Hint(
            "这台机器的唯一标识和显示名称，仅用于内部区分不同设备。",
            new Thickness(0, 0, 0, 14)));

        panel.Children.Add(SettingsUi.MakeRow("机器 ID (只读)",
            new TextBox
            {
                Text = dc.MachineId,
                IsReadOnly = true,
                FontFamily = new FontFamily("Consolas"),
                Margin = new Thickness(0, 0, 0, 10)
            }));

        var nameBox = new TextBox();
        nameBox.SetBinding(TextBox.TextProperty,
            new Binding(nameof(AppConfiguration.MachineName))
            {
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
                Source = dc
            });
        panel.Children.Add(SettingsUi.MakeRow("显示名称", nameBox));

        return panel;
    }
}
