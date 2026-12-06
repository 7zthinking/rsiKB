using System.Windows;
using System.Windows.Controls;
using KBEA.Core.Models;
using KBEA.Core.Services;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「组织与共享」面板（已并入原「共享设置」内容）：团队同步参数、缓存限额、
/// 服务端口，以及组织列表与共享空间管理。
///
/// 面板直接操作 <see cref="OrganizationService"/> 单例并 <c>AttachConfiguration</c>，
/// 改动经宿主 Save_Click 回写原配置。
/// </summary>
public partial class OrganizationPanel : UserControl
{
    private readonly AppConfiguration _dc;

    public OrganizationPanel(AppConfiguration configuration)
    {
        InitializeComponent();
        _dc = configuration;
        Root.Content = BuildOrganizationPanel();
    }

    private FrameworkElement BuildOrganizationPanel()
    {
        var dc = _dc;
        var service = OrganizationService.Instance;
        service.AttachConfiguration(dc);
        var panel = new StackPanel();

        panel.Children.Add(new TextBlock
        {
            Text = "组织与共享",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "组织是局域网中共享工作空间的一组 KBEA 实例（发现协议基于 UDP 广播，端口 4719），当前为预留 stub。下方同时包含团队共享的本地参数，修改后重启应用生效。",
            Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        });

        // 本机 MachineId 只读展示
        panel.Children.Add(SettingsUi.MakeRow("本机 MachineId (只读)",
            new TextBox
            {
                Text = dc.MachineId,
                IsReadOnly = true,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                Margin = new Thickness(0, 0, 0, 10)
            }));

        // 操作按钮行
        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 4, 0, 12)
        };

        // itemsControl 提前定义，按钮回调需要引用它
        var itemsControl = new ItemsControl();

        var newOrgBtn = new Button { Content = "＋ 新建组织", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 10, 0) };
        newOrgBtn.Click += (_, _) =>
        {
            var dialog = new TextBox
            {
                Height = 32,
                Width = 260,
                Margin = new Thickness(0, 6, 0, 10)
            };
            var win = new Window
            {
                Title = "新建组织",
                Width = 340,
                Height = 140,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window.GetWindow(this),
                Content = new StackPanel
                {
                    Margin = new Thickness(16),
                    Children =
                    {
                        new TextBlock { Text = "组织名称", FontWeight = FontWeights.SemiBold },
                        dialog,
                        new Button
                        {
                            Content = "创建",
                            Width = 100,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Padding = new Thickness(14, 6, 14, 6),
                            IsDefault = true
                        }
                    }
                }
            };
            dialog.Focus();
            ((Button)((StackPanel)win.Content).Children[2]).Click += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(dialog.Text))
                {
                    service.CreateOrganization(dialog.Text.Trim());
                    win.DialogResult = true;
                    win.Close();
                    RebindOrganizationList(itemsControl, dc, service);
                }
            };
            win.ShowDialog();
        };

        var joinOrgBtn = new Button { Content = "＋ 按 ID 加入组织", Padding = new Thickness(14, 6, 14, 6) };
        joinOrgBtn.Click += (_, _) =>
        {
            var dialog = new TextBox
            {
                Height = 32,
                Width = 260,
                Margin = new Thickness(0, 6, 0, 10)
            };
            var win = new Window
            {
                Title = "加入组织",
                Width = 340,
                Height = 140,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window.GetWindow(this),
                Content = new StackPanel
                {
                    Margin = new Thickness(16),
                    Children =
                    {
                        new TextBlock { Text = "组织名称或 ID", FontWeight = FontWeights.SemiBold },
                        dialog,
                        new Button
                        {
                            Content = "加入",
                            Width = 100,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Padding = new Thickness(14, 6, 14, 6),
                            IsDefault = true
                        }
                    }
                }
            };
            dialog.Focus();
            ((Button)((StackPanel)win.Content).Children[2]).Click += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(dialog.Text))
                {
                    var joined = service.JoinOrganization(dialog.Text.Trim());
                    if (joined is null)
                        MessageBox.Show(Window.GetWindow(this), "未找到该组织。", "加入组织", MessageBoxButton.OK, MessageBoxImage.Warning);
                    win.DialogResult = true;
                    win.Close();
                    RebindOrganizationList(itemsControl, dc, service);
                }
            };
            win.ShowDialog();
        };

        actionRow.Children.Add(newOrgBtn);
        actionRow.Children.Add(joinOrgBtn);
        panel.Children.Add(actionRow);

        // 组织列表标题
        panel.Children.Add(new TextBlock
        {
            Text = "我所在的组织",
            FontWeight = FontWeights.SemiBold,
            Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush"),
            Margin = new Thickness(0, 6, 0, 6)
        });

        RebindOrganizationList(itemsControl, dc, service);
        panel.Children.Add(itemsControl);

        // ===== 共享参数（原「共享设置」页并入本页） =====
        panel.Children.Add(new TextBlock
        {
            Text = "共享参数",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 16, 0, 8)
        });

        panel.Children.Add(SettingsUi.MakeNumberRow("内容缓存限额 (GB)",
            nameof(AppConfiguration.TeamCacheLimitGb), dc, "取回过的团队文件按 LRU 缓存在本地，超出限额自动淘汰。0.1–100。"));

        panel.Children.Add(SettingsUi.MakeNumberRow("同步间隔 (分钟)",
            nameof(AppConfiguration.TeamSyncIntervalMinutes), dc,
            "定时拉取团队成员元数据的周期；成员上线和手动刷新也会触发。1–120。"));

        panel.Children.Add(SettingsUi.MakeNumberRow("服务端口",
            nameof(AppConfiguration.TeamServicePort), dc,
            "文件服务起始端口（默认 52235），被占用时自动向后尝试 6 个。防火墙放行规则会按此端口添加。1–65535。"));

        // MCP 配置已整体迁至「服务与进程」面板（承载在 Worker 后台进程，状态/测试/代码段都在那里）

        // 共享开关说明区（预留，暂仅配置占位）
        var shareTip = new Border
        {
            Background = (System.Windows.Media.Brush)FindResource("AccentSoftBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 12, 0, 0)
        };
        shareTip.Child = new TextBlock
        {
            Text = "提示：昵称在「团队管理」窗口修改；防火墙放行引导在「新建团队」时弹出，之后也可在团队管理里重试。空间级共享开关在主界面的「工作空间」标签中提供。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush")
        };
        panel.Children.Add(shareTip);

        return panel;
    }

    private void RebindOrganizationList(ItemsControl host, AppConfiguration dc, OrganizationService service)
    {
        host.Items.Clear();
        var myOrgs = service.GetMyOrganizations();
        foreach (var org in myOrgs)
        {
            var row = new Grid
            {
                Margin = new Thickness(0, 4, 0, 4)
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBlock = new TextBlock
            {
                Text = $"{org.Name}  ·  {org.MemberIds.Count} 名成员",
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(nameBlock, 0);

            var leaveBtn = new Button
            {
                Content = "退出",
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(8, 0, 0, 0),
                Tag = org
            };
            leaveBtn.Click += (_, _) =>
            {
                service.LeaveOrganization(org.Id);
                RebindOrganizationList(host, dc, service);
            };
            Grid.SetColumn(leaveBtn, 1);

            row.Children.Add(nameBlock);
            row.Children.Add(leaveBtn);
            host.Items.Add(row);
        }
        if (myOrgs.Count == 0)
        {
            host.Items.Add(new TextBlock
            {
                Text = "当前未加入任何组织。",
                Foreground = (System.Windows.Media.Brush)FindResource("SecondaryTextBrush"),
                Margin = new Thickness(0, 4, 0, 4)
            });
        }
    }

}
