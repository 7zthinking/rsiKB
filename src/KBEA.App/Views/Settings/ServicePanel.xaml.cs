using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KBEA.App.Services;
using KBEA.Core.Models;
using System.Security.Cryptography;
using System.Text.Json;
using KBEA.Core.AutoStart;
using KBEA.Core.ServiceStatus;
using KBEA.Core.Storage;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「服务与进程」面板：Worker 后台进程、MCP 服务、团队共享三者的运行状态与启停。
/// 这些服务承载在 KBEA.Worker 进程，GUI 关闭后仍可用。
/// </summary>
public partial class ServicePanel : UserControl
{
    public ServicePanel(AppConfiguration configuration)
    {
        InitializeComponent();
        Root.Content = BuildServicePanel(configuration);
    }

    private FrameworkElement BuildServicePanel(AppConfiguration dc)
    {
        
        var panel = new StackPanel { Margin = new Thickness(0, 0, 12, 24) };

        panel.Children.Add(new TextBlock
        {
            Text = "服务与进程",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "KBEA 的常驻服务（MCP 知识访问、团队共享、元数据任务）运行在独立的后台服务进程里——关闭主界面后它们仍然可用。",
            Foreground = SettingsUi.SecondaryText(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        // ---- 卡片 1：后台服务 ----
        var workerCard = SettingsUi.AddCard(panel, "后台服务", "KBEA.Worker 进程：元数据任务、MCP 知识访问与团队共享的承载者。");
        var workerStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Action refreshWorker = () => workerStatus.Text = McpUi.DescribeWorkerStatus();
        refreshWorker();
        workerCard.Children.Add(workerStatus);

        var workerButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        workerButtons.Children.Add(SettingsUi.MakeLinkButton("刷新状态", refreshWorker));
        var restartBtn = SettingsUi.MakeLinkButton("重启后台服务");
        restartBtn.Click += (_, _) =>
        {
            var ok = WorkerClient.RestartWorker();
            MessageBox.Show(Window.GetWindow(this),
                ok ? "后台服务已重启；稍候几秒 MCP 即恢复可用。" : "重启失败：未找到 KBEA.Worker.exe（请从发布目录运行）。",
                "服务与进程", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            refreshWorker();
        };
        workerButtons.Children.Add(restartBtn);
        workerCard.Children.Add(workerButtons);

        var autoStartCheck = new CheckBox
        {
            Content = "随系统启动后台服务（不打开主界面，仅运行元数据任务与网络服务）",
            IsChecked = AutoStartManager.IsEnabled(),
            Margin = new Thickness(0, 10, 0, 0)
        };
        autoStartCheck.Checked += (_, _) =>
        {
            var workerPath = WorkerClient.ResolveWorkerPath();
            if (workerPath is null)
            {
                MessageBox.Show(Window.GetWindow(this), "未找到 KBEA.Worker.exe，无法设置自启。", "服务与进程", MessageBoxButton.OK, MessageBoxImage.Warning);
                autoStartCheck.IsChecked = false;
                return;
            }
            var dbPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KBEA", "metadata-jobs.db");
            if (!AutoStartManager.Enable(workerPath, dbPath, WorkerClient.ActiveConfigPath))
            {
                MessageBox.Show(Window.GetWindow(this), "写入注册表失败（权限不足）。", "服务与进程", MessageBoxButton.OK, MessageBoxImage.Warning);
                autoStartCheck.IsChecked = false;
            }
        };
        autoStartCheck.Unchecked += (_, _) => AutoStartManager.Disable();
        workerCard.Children.Add(autoStartCheck);

        // ---- 卡片 2：团队共享 ----
        var teamCard = SettingsUi.AddCard(panel, "团队共享", "运行时（服务端口、mDNS 广播、定时元数据同步）在后台服务进程里——关闭主界面后本机仍持续向团队提供共享元数据。");
        var teamStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Action refreshTeam = () => teamStatus.Text = McpUi.DescribeTeamStatus();
        refreshTeam();
        teamCard.Children.Add(teamStatus);
        teamCard.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { SettingsUi.MakeLinkButton("刷新状态", refreshTeam) }
        });
        teamCard.Children.Add(new TextBlock
        {
            Text = $"同步间隔 {dc.TeamSyncIntervalMinutes} 分钟；在线成员、共享配置与诊断见主界面「团队管理」「局域网诊断」。",
            Foreground = SettingsUi.SecondaryText(),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        });

        return panel;
    }

    // ==================== 状态描述 ====================

}
